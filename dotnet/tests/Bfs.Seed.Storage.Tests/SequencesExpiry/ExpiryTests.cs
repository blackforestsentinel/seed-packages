using Microsoft.Extensions.Time.Testing;
using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>A login session: it expires at a given time and uses everything a record can use.</summary>
public sealed record Session(string User, string Id, DateTimeOffset? ExpiresAt)
{
    public string? Token { get; init; }

    public string? Slot { get; init; }

    public string? Tag { get; init; }

    public string? Body { get; init; }

    public FileRef? Avatar { get; init; }

    public static void Declare(StoreBuilder<Session> store) => store
        .Partition(s => s.User).Key(s => s.Id).ExpiresAt(s => s.ExpiresAt)
        .UniqueIndex(s => s.Token, IndexScope.Global).UniqueIndex(s => s.Slot).Index(s => s.Tag).TrackAdded(acrossPartitions: true);

    public static void DeclareForever(StoreBuilder<Session> store) => store
        .Partition(s => s.User).Key(s => s.Id)
        .UniqueIndex(s => s.Token, IndexScope.Global).UniqueIndex(s => s.Slot).Index(s => s.Tag).TrackAdded(acrossPartitions: true);
}

/// <summary>A cached value: it lives for a while after it was made or last written.</summary>
public sealed record CacheEntry(string Area, string Key, DateTime? Made)
{
    public string? Value { get; init; }

    public DateTimeOffset? Until { get; init; }
}

public static class ExpiryHosts
{
    public static IExpiredRecords Expired(this TestHost host) => host.Services.GetRequiredService<IExpiredRecords>();

    public static Task<int> PurgeAsync(this TestHost host) => host.Expired().PurgeAsync();
}

/// <summary>SPEC section E: records that expire.</summary>
[Trait("Area", "Expiry")]
public abstract class ExpiryTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    protected TestHost App => field ??= Host<Session>(Session.Declare);

    protected IStore<Session> Store => App.Store<Session>();

    protected DateTimeOffset In(TimeSpan time) => Time.GetUtcNow() + time;

    protected Session Create(string user, string id, DateTimeOffset? expiresAt, string? token = null, string? slot = null, string tag = "t") =>
        new(user, id, expiresAt) { Token = token, Slot = slot, Tag = tag };

    protected async Task<string[]> VisibleAsync(string because)
    {
        var all = await Store.QueryAllPartitions().AllowScan().ToListAsync();
        var newest = await Store.QueryAllPartitions().NewestFirst().AllowScan().ToListAsync();
        Check.Sequence(all.Select(Name).Order(StringComparer.Ordinal), newest.Select(Name).Order(StringComparer.Ordinal), $"{because}: NewestFirst finds the same.");
        Check.Equal(all.Count, await Store.QueryAllPartitions().AllowScan().CountAsync(), $"{because}: CountAsync.");
        return [.. all.Select(Name)];
    }

    protected static string Name(Stored<Session> session) => $"{session.Value.User}/{session.Value.Id}";

    protected async Task<IReadOnlyList<TableRow>> ExpiryRowsAsync() => [.. (await RawRowsAsync()).Where(r => r.PartitionKey.StartsWith("~x(", StringComparison.Ordinal))];

    protected async Task<IReadOnlyList<TableRow>> RecordRowsAsync() => [.. (await RawRowsAsync()).Where(r => !r.PartitionKey.StartsWith('~') && !r.RowKey.StartsWith('~'))];

    // E-1, E-2

    [StorageFact]
    [Trait("Rule", "E-1")]
    [Trait("Rule", "E-2")]
    public async Task A_record_is_found_everywhere_until_the_tick_before_its_expiry_and_nowhere_from_that_instant_on()
    {
        var expiry = In(Hour);
        var added = await Store.AddAsync(Create("ann", "s1", expiry, token: "tok", slot: "slot") with { Body = new string('b', 40_000) });
        await Store.AddAsync(Create("ann", "s2", null));
        var ann = Store.In("ann");

        Time.Advance(Hour - TimeSpan.FromTicks(1));
        Check.NotNull(await ann.GetAsync("s1"), "GetAsync one tick before.");
        Check.Equal(2, (await ann.GetManyAsync(["s1", "s2"])).Count, "GetManyAsync one tick before.");
        Check.NotNull(await Store.FindByUniqueAsync("Token", "tok"), "FindByUniqueAsync, global.");
        Check.NotNull(await ann.FindByUniqueAsync("Slot", "slot"), "FindByUniqueAsync, partition.");
        Check.Equal(2, await ann.Query().Where(s => s.Tag == "t").CountAsync(), "A query over the index.");
        Check.Equal(2, (await Store.LatestAsync(5)).Items.Count, "LatestAsync.");
        Check.Sequence(["ann/s1", "ann/s2"], (await VisibleAsync("One tick before")).Order(StringComparer.Ordinal), "Scans.");
        Check.Equal(40_000, (await ann.GetAsync("s1"))!.Value.Body!.Length, "The long value is read.");

        Time.Advance(TimeSpan.FromTicks(1));
        Check.Null(await ann.GetAsync("s1"), "GetAsync at the instant.");
        Check.Sequence(["s2"], (await ann.GetManyAsync(["s1", "s2"])).Select(s => s.Value.Id), "GetManyAsync at the instant.");
        Check.Null(await Store.FindByUniqueAsync("Token", "tok"), "FindByUniqueAsync, global.");
        Check.Null(await ann.FindByUniqueAsync("Slot", "slot"), "FindByUniqueAsync, partition.");
        Check.Equal(1, await ann.Query().Where(s => s.Tag == "t").CountAsync(), "A query over the index.");
        Check.Sequence(["s2"], (await ann.Query().ToListAsync()).Select(s => s.Value.Id), "A scan of the partition.");
        Check.Equal(1, await ann.Query().CountAsync(), "CountAsync of the partition without conditions.");
        Check.Null(await ann.Query().Where(s => s.Id == "s1").FirstOrDefaultAsync(), "A point read.");
        Check.Sequence(["s2"], (await Store.LatestAsync(5)).Items.Select(s => s.Value.Id), "LatestAsync.");
        Check.Sequence(["ann/s2"], await VisibleAsync("At the instant"), "Scans.");
        Check.Equal(added.ETag, (await Raw.GetRowAsync(Table, "ann", "s1"))?.ETag, "Reading leaves the record stored until it is purged.");
        var called = false;
        Check.Null(await ann.ModifyAsync("s1", s => { called = true; return s; }), "ModifyAsync finds nothing.");
        Assert.False(called, "ModifyAsync does not call the change for an expired record.");
        Check.Null(await Raw.GetRowAsync(Table, "ann", "s1"), "ModifyAsync removed it, as every write that meets an expired record (E-3).");
    }

    [StorageFact]
    [Trait("Rule", "E-1")]
    [Trait("Rule", "M-3")]
    public async Task ExpireAfter_counts_from_the_property_or_where_it_is_null_from_the_last_write_and_ExpiresAt_wins()
    {
        var host = Host<CacheEntry>(s => s.Partition(c => c.Area).Key(c => c.Key).ExpiresAt(c => c.Until).ExpireAfter(Hour, from: c => c.Made));
        var cache = host.Store<CacheEntry>();
        var now = Time.GetUtcNow();
        await cache.AddAsync(new CacheEntry("a", "made", DateTime.SpecifyKind(now.UtcDateTime.AddMinutes(-30), DateTimeKind.Unspecified)));
        await cache.AddAsync(new CacheEntry("a", "written", null));
        await cache.AddAsync(new CacheEntry("a", "until", now.UtcDateTime.AddDays(-1)) { Until = now.AddHours(5) });

        Time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
        Check.Equal(3, await cache.In("a").Query().CountAsync(), "Made 30 minutes ago: one tick left.");
        await cache.In("a").ModifyAsync("written", c => c with { Value = "touched" });
        Time.Advance(TimeSpan.FromTicks(1));
        Check.Sequence(["until", "written"], (await cache.In("a").Query().ToListAsync()).Select(c => c.Value.Key), "Made an hour ago: gone; Until wins over Made.");

        Time.Advance(Hour - TimeSpan.FromTicks(1));
        Check.Sequence(["until"], (await cache.In("a").Query().ToListAsync()).Select(c => c.Value.Key), "Without Made the hour counts from the last write, the change 30 minutes in.");
        Time.Advance(TimeSpan.FromHours(4));
        Check.Equal(0, await cache.In("a").Query().CountAsync(), "Until passed.");
    }

    [StorageFact]
    [Trait("Rule", "E-1")]
    public async Task Sliding_expiry_renews_with_every_write_and_never_expires_while_written_in_time()
    {
        var host = Host<CacheEntry>(s => s.Partition(c => c.Area).Key(c => c.Key).ExpireAfter(Hour));
        var cache = host.Store<CacheEntry>();
        await cache.UpsertAsync(new CacheEntry("a", "k", null) { Value = "0" });
        for (var i = 1; i <= 5; i++)
        {
            Time.Advance(Hour - TimeSpan.FromTicks(1));
            Check.NotNull(await cache.UpsertAsync(new CacheEntry("a", "k", null) { Value = $"{i}" }), $"Write {i}.");
        }

        Time.Advance(Hour - TimeSpan.FromTicks(1));
        Check.Equal("5", (await cache.In("a").GetAsync("k"))?.Value.Value, "Still there.");
        Time.Advance(TimeSpan.FromTicks(1));
        Check.Null(await cache.In("a").GetAsync("k"), "An hour after the last write.");
        Check.Equal(1, await host.PurgeAsync(), "Purged once.");
        Check.Equal(0, (await RawRowsAsync()).Count, "No row is left, none of the expiry rows of earlier writes either.");
    }

    [StorageFact]
    [Trait("Rule", "E-1")]
    public async Task Extreme_times_neither_fail_nor_overflow()
    {
        var host = Host<CacheEntry>(s => s.Partition(c => c.Area).Key(c => c.Key).ExpiresAt(c => c.Until).ExpireAfter(TimeSpan.FromDays(365 * 1000), from: c => c.Made));
        var cache = host.Store<CacheEntry>();
        await cache.AddAsync(new CacheEntry("a", "late", new DateTime(9999, 12, 30, 0, 0, 0, DateTimeKind.Utc)));
        await cache.AddAsync(new CacheEntry("a", "early", null) { Until = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero) });
        await cache.AddAsync(new CacheEntry("a", "far", null) { Until = new DateTimeOffset(9999, 12, 30, 0, 0, 0, TimeSpan.Zero) });

        Check.Sequence(["far", "late"], (await cache.In("a").Query().ToListAsync()).Select(c => c.Value.Key), "The one of 1601 is long expired; the lifetime after 9999 is capped.");
        Check.Equal(1, await host.PurgeAsync(), "The one of 1601 is purged.");
    }

    public static TheoryData<string> WrongDeclarations =>
        ["string", "int", "ignored", "not a property", "ExpiresAt twice", "ExpireAfter twice", "zero", "negative", "longer than 1000 years", "from a string"];

    [StorageTheory, MemberData(nameof(WrongDeclarations))]
    [Trait("Rule", "E-1")]
    [Trait("Rule", "M-9")]
    public void A_wrong_declaration_is_a_StoreConfigurationException(string what)
    {
        var services = new ServiceCollection().AddSentinelStorage();
        Action<StoreBuilder<Dated>> declare = what switch
        {
            "string" => s => s.ExpiresAt(d => d.Text),
            "int" => s => s.ExpiresAt(d => d.Number),
            "ignored" => s => s.Ignore(d => d.At).ExpiresAt(d => d.At),
            "not a property" => s => s.ExpiresAt(d => d.At.AddDays(1)),
            "ExpiresAt twice" => s => s.ExpiresAt(d => d.At).ExpiresAt(d => d.Other),
            "ExpireAfter twice" => s => s.ExpireAfter(Hour).ExpireAfter(Hour),
            "zero" => s => s.ExpireAfter(TimeSpan.Zero),
            "negative" => s => s.ExpireAfter(-Hour),
            "longer than 1000 years" => s => s.ExpireAfter(TimeSpan.FromDays(365 * 1000) + TimeSpan.FromTicks(1)),
            _ => s => s.ExpireAfter(Hour, from: d => d.Text),
        };

        var exception = Check.Throws<StoreConfigurationException>(() => services.AddStore<Dated>(Table, s => declare(s.Partition(d => d.P).Key(d => d.K))), $"{what}.");
        Check.Contains("Dated", exception.Message, "The message names the type.");
    }

    // E-3

    public static TheoryData<string> Writes =>
        ["AddAsync", "UpsertAsync", "ReplaceAsync", "ModifyAsync", "DeleteAsync", "DeleteAsync with ETag", "unit of work, Add", "unit of work, Upsert", "unit of work, Replace", "unit of work, Delete"];

    [StorageTheory, MemberData(nameof(Writes))]
    [Trait("Rule", "E-3")]
    public async Task Every_write_treats_an_expired_record_as_absent(string write)
    {
        var old = await Store.AddAsync(Create("ann", "s1", In(Hour), token: "tok", slot: "slot") with { Body = new string('b', 40_000) });
        Time.Advance(Hour);
        var fresh = Create("ann", "s1", In(Hour), token: "tok2", slot: "slot2", tag: "new");
        var ann = Store.In("ann");

        Stored<Session>? result = null;
        switch (write)
        {
            case "AddAsync":
                result = await Store.AddAsync(fresh);
                break;
            case "UpsertAsync":
                result = await Store.UpsertAsync(fresh);
                break;
            case "ReplaceAsync":
                Assert.True((await Check.ThrowsAsync<ConcurrencyException>(() => Store.ReplaceAsync(fresh, old.ETag), write)).Deleted, "As for a deleted record.");
                break;
            case "ModifyAsync":
                Check.Null(await ann.ModifyAsync("s1", _ => fresh), write);
                break;
            case "DeleteAsync":
                Assert.False(await ann.DeleteAsync("s1"), "DeleteAsync returns false as for a missing record.");
                break;
            case "DeleteAsync with ETag":
                Assert.False(await ann.DeleteAsync("s1", old.ETag), "DeleteAsync with an ETag also returns false as for a missing record.");
                break;
            case "unit of work, Add":
                await ann.BeginUnitOfWork().Add(fresh).Add(Create("ann", "s3", null)).CommitAsync();
                break;
            case "unit of work, Upsert":
                await ann.BeginUnitOfWork().Upsert(fresh).Add(Create("ann", "s3", null)).CommitAsync();
                break;
            case "unit of work, Replace":
                Assert.True((await Check.ThrowsAsync<ConcurrencyException>(() => ann.BeginUnitOfWork().Replace(fresh, old.ETag).Add(Create("ann", "s3", null)).CommitAsync(), write)).Deleted, "As for a deleted record.");
                break;
            default:
                await ann.BeginUnitOfWork().Delete<Session>("s1").Add(Create("ann", "s3", null)).CommitAsync();
                break;
        }

        var creates = write is "AddAsync" or "UpsertAsync" or "unit of work, Add" or "unit of work, Upsert";
        var now = await ann.GetAsync("s1");
        if (creates)
        {
            Check.Equal("new", now?.Value.Tag, $"{write} created the record anew.");
            Assert.True(now!.AddedAt >= Time.GetUtcNow() && now.AddedAt < Time.GetUtcNow().AddMilliseconds(1), $"With a new AddedAt (N-1, N-2: a few ticks ahead at most): it is a new record. AddedAt: {now.AddedAt:O}");
            if (result is not null)
            {
                Check.Equal(now.ETag, result.ETag, "The result is the stored record.");
            }

            Check.NotNull(await Store.FindByUniqueAsync("Token", "tok2"), "The new unique value is there.");
            Check.Null(await Store.FindByUniqueAsync("Token", "tok"), "The old one is gone.");
            Check.Equal(1, await ann.Query().Where(s => s.Tag == "new").CountAsync(), "The new index row.");
        }
        else
        {
            Check.Null(now, $"After {write} there is no record.");
        }

        var rows = await RawRowsAsync();
        Check.Equal(creates ? 1 : 0, rows.Count(r => r.PartitionKey.StartsWith("~u(", StringComparison.Ordinal)), "Only the claim of the new record: that of the expired one is gone.");
        Check.Equal(creates ? 2 : 1, (await ExpiryRowsAsync()).Count(r => r.Columns.GetValueOrDefault("_rk") as string == "s1"), "The expiry row of the expired record stays until PurgeAsync (E-4).");
        Check.Equal(0, await App.PurgeAsync(), "PurgeAsync removes no record: the write did.");
        Check.Equal(creates ? 1 : 0, rows.Count(r => r.RowKey.Contains("uSlot,", StringComparison.Ordinal)), "Only the index row of the new Slot.");
        Check.Equal(creates ? 1 : 0, (await ExpiryRowsAsync()).Count(r => r.Columns.GetValueOrDefault("_rk") as string == "s1"), "After PurgeAsync only the expiry row of the new record is left.");
        if (write is "unit of work, Add" or "unit of work, Upsert" or "unit of work, Delete")
        {
            Check.NotNull(await ann.GetAsync("s3"), "The rest of the unit of work is written.");
        }
        else if (write == "unit of work, Replace")
        {
            Check.Null(await ann.GetAsync("s3"), "Nothing of the unit of work is written.");
        }
    }

    [StorageTheory]
    [InlineData("global")]
    [InlineData("partition")]
    [Trait("Rule", "E-3")]
    [Trait("Rule", "I-2")]
    [Trait("Rule", "I-10")]
    public async Task A_unique_value_is_free_from_the_expiry_instant_and_taking_it_removes_the_expired_holder(string scope)
    {
        await Store.AddAsync(Create("ann", "old", In(Hour), token: "tok", slot: "slot"));
        var (user, taker) = scope == "global" ? ("bob", Create("bob", "new", null, token: "tok")) : ("ann", Create("ann", "new", null, slot: "slot"));

        Time.Advance(Hour - TimeSpan.FromTicks(1));
        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => Store.AddAsync(taker), "One tick before the instant the value is taken.");
        Check.Equal(scope == "global" ? "Token" : "Slot", exception.IndexName, "The index.");

        Time.Advance(TimeSpan.FromTicks(1));
        await Store.AddAsync(taker);

        Check.Equal("new", (scope == "global" ? await Store.FindByUniqueAsync("Token", "tok") : await Store.In("ann").FindByUniqueAsync("Slot", "slot"))?.Value.Id, "The value belongs to the new record.");
        Check.Null(await Raw.GetRowAsync(Table, "ann", "old"), "The expired holder was removed.");
        Check.Equal(0, await App.PurgeAsync(), "Nothing is left to purge.");
        Check.Sequence(["new"], (await RecordRowsAsync()).Select(r => r.RowKey), $"Only the new record of {user} is stored.");
    }

    // E-5

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task Purge_removes_expired_records_with_their_rows_and_files_and_nothing_else()
    {
        var keep = await App.UploadAsync("keep");
        var drop = await App.UploadAsync("drop");
        await Store.AddAsync(Create("ann", "gone", In(Hour), token: "t1", slot: "s1") with { Avatar = drop, Body = new string('x', 40_000) });
        await Store.AddAsync(Create("bob", "gone", In(Hour - TimeSpan.FromMinutes(1)), token: "t2", slot: "s1"));
        await Store.AddAsync(Create("ann", "later", In(Hour + TimeSpan.FromTicks(1)), token: "t3", slot: "s2") with { Avatar = keep });
        await Store.AddAsync(Create("bob", "never", null, token: "t4", slot: "s2"));
        var before = Store.In("ann");

        Time.Advance(Hour);
        Check.Equal(2, await App.PurgeAsync(), "Two have expired.");

        Check.Sequence(["ann/later", "bob/never"], (await VisibleAsync("After purging")).Order(StringComparer.Ordinal), "The others are untouched.");
        var rows = await RawRowsAsync();
        Check.Sequence(["later", "never"], (await RecordRowsAsync()).Select(r => r.RowKey).Order(StringComparer.Ordinal), "Records.");
        Check.Equal(2, rows.Count(r => r.PartitionKey.StartsWith("~u(", StringComparison.Ordinal)), "Claims of t3 and t4 only.");
        Check.Equal(2, rows.Count(r => r.PartitionKey.StartsWith("~n(", StringComparison.Ordinal)), "Rows of N-7 of the two.");
        Check.Equal(1, (await ExpiryRowsAsync()).Count, "The expiry row of 'later' only.");
        Assert.False((await before.GetAsync("later"))!.Value.Avatar is null, "The live record keeps its file.");
        Assert.True(await RawFiles.GetSizeAsync(Env.FilesContainer, keep.Name) is not null, "Its file is there.");
        Check.Null(await RawFiles.GetSizeAsync(Env.FilesContainer, drop.Name), "The file of the purged record is deleted.");
        Check.Equal(0, await App.PurgeAsync(), "Purging again removes nothing.");

        Time.Advance(TimeSpan.FromTicks(1));
        Check.Equal(1, await App.PurgeAsync(), "One tick later the next one.");
        Check.Equal(0, (await ExpiryRowsAsync()).Count, "No expiry row is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task PurgeAsync_of_one_type_purges_only_it_and_needs_an_expiring_registered_store()
    {
        var host = Host(s =>
        {
            s.AddStore<Session>(Table, Session.Declare);
            s.AddStore<CacheEntry>(Table, c => c.Kind("cache").Partition(x => x.Area).Key(x => x.Key).ExpireAfter(Hour));
            s.AddStore<Dated>(Table, d => d.Kind("dated").Partition(x => x.P).Key(x => x.K));
        });
        await host.Store<Session>().AddAsync(Create("ann", "s", In(Hour)));
        await host.Store<CacheEntry>().AddAsync(new CacheEntry("a", "k", null));
        Time.Advance(Hour);

        Check.Equal(1, await host.Expired().PurgeAsync<CacheEntry>(), "Only the cache entry.");
        Check.NotNull(await Raw.GetRowAsync(Table, "ann", "s"), "The session stays stored.");
        Check.Equal(1, await host.Expired().PurgeAsync(), "PurgeAsync without a type purges every store.");
        await Check.ThrowsAsync<InvalidOperationException>(() => host.Expired().PurgeAsync<Dated>(), "A store without expiry.");
        await Check.ThrowsAsync<InvalidOperationException>(() => host.Expired().PurgeAsync<Occurrence>(), "A type that is not registered.");
    }

    // E-2, E-8

    [StorageFact]
    [Trait("Rule", "E-2")]
    [Trait("Rule", "Q-9")]
    public async Task Pages_of_LatestAsync_skip_expired_records_and_stay_full()
    {
        for (var i = 0; i < 12; i++)
        {
            await Store.AddAsync(Create(i % 2 == 0 ? "ann" : "bob", $"s{i:00}", i % 3 == 0 ? null : In(Hour)));
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        Time.Advance(Hour);
        var seen = new List<string>();
        string? cursor = null;
        do
        {
            var page = await Store.LatestAsync(2, cursor);
            Assert.True(page.Items.Count == 2 || page.Cursor is null, "Every page but the last is full.");
            seen.AddRange(page.Items.Select(s => s.Value.Id));
            cursor = page.Cursor;
        }
        while (cursor is not null);

        Check.Sequence(["s09", "s06", "s03", "s00"], seen, "Only those without expiry, newest first.");
        Check.Equal(4, await Store.QueryAllPartitions().AllowScan().CountAsync(), "CountAsync counts only those.");
        Check.Equal(2, await Store.In("ann").Query().CountAsync(), "Also within a partition.");
    }

    // E-2, E-7

    [StorageFact]
    [Trait("Rule", "E-2")]
    [Trait("Rule", "E-7")]
    [Trait("Rule", "G-5")]
    public async Task Records_from_before_the_declaration_expire_by_their_property_and_purge_finds_them_after_ReindexAsync()
    {
        var forever = Host<Session>(Session.DeclareForever).Store<Session>();
        await forever.AddAsync(Create("ann", "old", In(Hour), token: "tok"));
        await forever.AddAsync(Create("ann", "none", null));

        Check.Equal(2, (await Store.In("ann").Query().ToListAsync()).Count, "Before the instant.");
        Time.Advance(Hour);
        Check.Sequence(["none"], (await Store.In("ann").Query().ToListAsync()).Select(s => s.Value.Id), "Expired by its property, though written without expiry.");
        Check.Equal(0, await App.PurgeAsync(), "There is no expiry row yet.");

        var migrations = Env.NewTable();
        var count = 0;
        await using (var host = new TestHost(Env, Time, s =>
        {
            s.AddStore<Session>(Table, Session.Declare);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async context => count = await context.ReindexAsync<Session>()));
            s.AddMigration<FirstMigration>();
        }, o => o.MigrationsTable = migrations))
        {
            await host.MigrateAsync();
        }

        Check.Equal(2, count, "ReindexAsync counts both.");
        Check.Equal(1, (await ExpiryRowsAsync()).Count, "ReindexAsync wrote the expiry row.");
        Check.Equal(1, await App.PurgeAsync(), "Now purge finds it.");
        Check.Null(await Store.FindByUniqueAsync("Token", "tok"), "With its claim.");
        Check.Equal(1, (await RecordRowsAsync()).Count, "The other one stays.");
    }

    // E-6

    [StorageFact]
    [Trait("Rule", "E-6")]
    public async Task Every_instance_decides_by_its_own_clock()
    {
        var ahead = new FakeTimeProvider(Time.GetUtcNow() + TimeSpan.FromMinutes(10));
        var other = Host(ahead, s => s.AddStore<Session>(Table, Session.Declare));
        await Store.AddAsync(Create("ann", "s", In(TimeSpan.FromMinutes(5))));

        Check.NotNull(await Store.In("ann").GetAsync("s"), "Five minutes left on this clock.");
        Check.Null(await other.Store<Session>().In("ann").GetAsync("s"), "Five minutes over on the other.");
        Check.Equal(0, await App.PurgeAsync(), "This one purges nothing.");
        Check.Equal(1, await other.PurgeAsync(), "The other one purges it.");
        Check.Null(await Store.In("ann").GetAsync("s"), "Then it is gone for both.");
    }

    [StorageFact]
    [Trait("Rule", "E-4")]
    [Trait("Rule", "E-5")]
    public async Task Changing_the_expiry_later_keeps_the_record_until_then_and_earlier_lets_it_go_then()
    {
        await Store.AddAsync(Create("ann", "s", In(Hour)));
        await Store.In("ann").ModifyAsync("s", s => s with { ExpiresAt = In(3 * Hour) });
        await Store.AddAsync(Create("ann", "t", In(3 * Hour)));
        await Store.In("ann").ModifyAsync("t", s => s with { ExpiresAt = In(Hour) });

        Time.Advance(Hour);
        Check.Equal(1, await App.PurgeAsync(), "Only t, whose expiry was moved forward.");
        Check.NotNull(await Store.In("ann").GetAsync("s"), "s lives on.");
        Time.Advance(2 * Hour);
        Check.Equal(1, await App.PurgeAsync(), "Now s.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-2")]
    [Trait("Rule", "Q-17")]
    public async Task Numbered_pages_over_an_index_neither_show_nor_count_expired_records()
    {
        foreach (var (id, expires) in new[] { ("a", Hour), ("b", 3 * Hour), ("c", Hour), ("d", 3 * Hour), ("e", 3 * Hour) })
            await Store.AddAsync(Create("ann", id, In(expires)));
        Time.Advance(Hour);

        foreach (var (query, name) in new[]
        {
            (Store.In("ann").Query().Where(s => s.Tag == "t"), "in key order"),
            (Store.In("ann").Query().OrderBy(s => s.Tag), "in index order"),
        })
        {
            var first = await query.PageAtAsync(1, 2);
            var second = await query.PageAtAsync(2, 2);
            var open = await query.PageAtAsync(1, 2, withTotal: false);

            Check.Sequence(["ann/b", "ann/d"], first.Items.Select(Name), $"Page 1 {name} is full.");
            Check.Sequence(["ann/e"], second.Items.Select(Name), $"Page 2 {name}.");
            Check.Equal(3, first.TotalCount, $"The total {name}.");
            Check.Equal(2, first.PageCount, $"The pages {name}.");
            Check.Sequence(["ann/b", "ann/d"], open.Items.Select(Name), $"Page 1 {name} without a total.");
        }
    }
}

public sealed class ExpiryTests_Fake() : ExpiryTests(new FakeEnvironment());

[Trait("Category", "Azurite")]
public sealed class ExpiryTests_Azurite() : ExpiryTests(new AzuriteEnvironment());


[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class ExpiryTests_InMemory() : ExpiryTests(new InMemoryEnvironment());
