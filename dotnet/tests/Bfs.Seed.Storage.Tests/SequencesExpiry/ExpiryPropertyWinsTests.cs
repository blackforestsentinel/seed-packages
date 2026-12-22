using Bfs.Seed.Storage.Tests.KeysTables;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>SPEC E-11: a release that does not know the expiry changed the property and left <c>_expires</c> as it was.</summary>
[Trait("Area", "Expiry")]
[Trait("Rule", "E-11")]
public abstract class ExpiryPropertyWinsTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private TestHost App => field ??= Host<Session>(Session.Declare);

    private IStore<Session> Store => App.Store<Session>();

    private DateTimeOffset In(TimeSpan time) => Time.GetUtcNow() + time;

    private static Session Create(string id, DateTimeOffset? expiresAt) => new("ann", id, expiresAt) { Token = "tok-" + id, Slot = "slot-" + id, Tag = "t" };

    /// <summary>What a release from before the expiry does: it changes the column of the property and keeps those it does not know.</summary>
    private async Task MoveAsync(string partitionKey, string rowKey, string column, DateTimeOffset? to)
    {
        var row = (await Raw.GetRowAsync(Table, partitionKey, rowKey))!;
        var columns = row.Columns.ToDictionary(c => c.Key, c => c.Value);
        columns.Remove(column);
        if (to is { } time)
            columns[column] = time;
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Replace, partitionKey, rowKey, columns, row.ETag)]);
    }

    private async Task<DateTimeOffset[]> ListedAsync() =>
        [.. (await RawRowsAsync()).Where(r => r.PartitionKey.StartsWith("~x(", StringComparison.Ordinal)).Select(r => (DateTimeOffset)r.Columns["_expires"])];

    private async Task CheckVisibleAsync(bool expected, string id, string because)
    {
        var ann = Store.In("ann");
        Check.Equal(expected, await ann.GetAsync(id) is not null, $"{because}: GetAsync.");
        Check.Equal(expected, (await ann.GetManyAsync([id])).Count == 1, $"{because}: GetManyAsync.");
        Check.Equal(expected, await Store.FindByUniqueAsync("Token", "tok-" + id) is not null, $"{because}: FindByUniqueAsync.");
        Check.Equal(expected, await ann.Query().Where(s => s.Tag == "t").CountAsync() == 1, $"{because}: a query over the index.");
        Check.Equal(expected, await Store.QueryAllPartitions().AllowScan().CountAsync() == 1, $"{because}: a scan.");
        Check.Equal(expected, (await Store.LatestAsync(5)).Items.Count == 1, $"{because}: LatestAsync.");
        Check.Sequence(expected ? [id] : [], (await ann.Query().Select(s => s.Id).ToListAsync()).Select(s => s.Value), $"{because}: a query that selects another property.");
        Check.Sequence(expected ? [id] : [], (await ann.Query().Where(s => s.Tag == "t").Select(s => s.Id).ToListAsync()).Select(s => s.Value), $"{because}: the same over the index.");
    }

    [StorageFact]
    [Trait("Rule", "E-2")]
    [Trait("Rule", "E-5")]
    [Trait("Rule", "Q-27")]
    public async Task Moved_later_the_record_lives_until_then_and_is_purged_then()
    {
        await Store.AddAsync(Create("s", In(Hour)));
        await MoveAsync("ann", "s", "ExpiresAt", In(3 * Hour));
        var end = In(3 * Hour);

        Time.Advance(Hour);
        await CheckVisibleAsync(true, "s", "At the old time");
        Check.Equal(0, await App.PurgeAsync(), "It is not purged.");
        Check.Sequence([end], await ListedAsync(), "It is listed under its real expiry now, and no longer under the old one.");
        Check.Equal(0, await App.PurgeAsync(), "Another purge.");

        Time.Advance(2 * Hour);
        await CheckVisibleAsync(false, "s", "At the new time");
        Check.Equal(1, await App.PurgeAsync(), "Purged.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-3")]
    [Trait("Rule", "E-5")]
    public async Task Moved_earlier_the_record_is_gone_then_and_purged_at_the_time_listed()
    {
        await Store.AddAsync(Create("s", In(3 * Hour)));
        await Store.AddAsync(new Session("bob", "b", In(3 * Hour)));
        await MoveAsync("ann", "s", "ExpiresAt", In(Hour));
        await MoveAsync("bob", "b", "ExpiresAt", In(Hour));

        Time.Advance(Hour);
        await CheckVisibleAsync(false, "s", "At the new time");
        Check.Equal(0, await App.PurgeAsync(), "The purge does not know yet.");
        await Store.AddAsync(new Session("bob", "b", null));
        Check.Null((await Store.In("bob").GetAsync("b"))!.Value.ExpiresAt, "A write treats the record as absent (E-3).");
        Time.Advance(2 * Hour);
        Check.Equal(1, await App.PurgeAsync(), "At the time listed.");
        Check.Sequence(["b"], (await Store.QueryAllPartitions().AllowScan().ToListAsync()).Select(s => s.Value.Id), "Only the new record is left.");
        Check.Equal(0, (await ListedAsync()).Length, "No row lists anything.");
    }

    [StorageFact]
    [Trait("Rule", "E-1")]
    public async Task Without_a_value_the_record_never_expires_unless_ExpireAfter_is_declared()
    {
        await Store.AddAsync(Create("s", In(Hour)));
        await MoveAsync("ann", "s", "ExpiresAt", null);
        var host = Host<CacheEntry>(b => b.Kind("c").Partition(x => x.Area).Key(x => x.Key).ExpiresAt(x => x.Until).ExpireAfter(Hour, from: x => x.Made));
        var cache = host.Store<CacheEntry>();
        await cache.AddAsync(new CacheEntry("a", "from", Time.GetUtcNow().UtcDateTime));
        await MoveAsync("a", "(c)from", "Made", In(5 * Hour));
        await cache.AddAsync(new CacheEntry("a", "until", Time.GetUtcNow().UtcDateTime));
        await MoveAsync("a", "(c)until", "Until", In(2 * Hour));

        Time.Advance(Hour);
        Check.NotNull(await Store.In("ann").GetAsync("s"), "Null means never.");
        Check.Equal(0, await App.PurgeAsync(), "It is not purged.");
        Check.Sequence(["until"], (await cache.In("a").Query().ToListAsync()).Select(c => c.Value.Key), "What the library wrote counts, not the changed property of from; a value of ExpiresAt wins.");
        Check.Equal(1, await host.PurgeAsync(), "The one whose lifetime is over.");
        Time.Advance(Hour);
        Check.Equal(1, await host.PurgeAsync(), "The other one at its own time.");
        Time.Advance(100 * Hour);
        Check.NotNull(await Store.In("ann").GetAsync("s"), "Still there.");
        Check.Equal(0, (await ListedAsync()).Length, "No row lists anything.");
    }

    [StorageFact]
    [Trait("Rule", "E-4")]
    public async Task A_write_that_sets_the_expiry_the_library_once_wrote_lists_the_record_again()
    {
        var first = In(2 * Hour);
        await Store.AddAsync(Create("s", first));
        await MoveAsync("ann", "s", "ExpiresAt", null);
        // Another instance, whose clock is ahead, has dropped the row of the time nobody seemed to need.
        var ahead = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(first);
        await Host(ahead, s => s.AddStore<Session>(Table, Session.Declare)).PurgeAsync();
        Check.Equal(0, (await ListedAsync()).Length, "Not listed any more.");

        await Store.In("ann").ModifyAsync("s", s => s with { ExpiresAt = first });

        Check.Sequence([first], await ListedAsync(), "Listed again, although the column was the same all along.");
        Time.Advance(2 * Hour);
        Check.Equal(1, await App.PurgeAsync(), "And purged.");
    }

    [StorageFact]
    [Trait("Rule", "M-13")]
    public async Task A_property_with_a_codec_is_decoded_and_in_a_blob_or_unreadable_it_leaves_the_decision_to_the_library_column()
    {
        void Declare(StoreBuilder<Session> b) => b.Partition(x => x.User).Key(x => x.Id).ExpiresAt(x => x.ExpiresAt).Column(x => x.ExpiresAt, new DateText(ColumnComparisons.Order));
        var host = Host<Session>(Declare);
        var store = host.Store<Session>();
        await store.AddAsync(new Session("ann", "s", In(Hour)));
        await store.AddAsync(new Session("ann", "bad", In(Hour)));
        await store.AddAsync(new Session("ann", "blob", In(Hour)));
        await WriteRawAsync("ann", "s", ("ExpiresAt", In(3 * Hour).UtcDateTime.ToString("O")), ("_expires", In(Hour)));
        await WriteRawAsync("ann", "bad", ("ExpiresAt", "someday"), ("_expires", In(Hour)));
        await WriteRawAsync("ann", "blob", ("_overflow", "ExpiresAt:nowhere:t"), ("_expires", In(Hour)));

        Time.Advance(Hour);
        Check.Sequence(["s"], (await store.In("ann").Query().Select(s => s.Id).ToListAsync()).Select(s => s.Value), "The decoded property wins; the other two are expired by _expires.");
        Check.Equal(2, await host.PurgeAsync(), "And can be purged.");
        Time.Advance(2 * Hour);
        Check.Equal(1, await host.PurgeAsync(), "The first at its own time.");
    }

    [StorageFact]
    [Trait("Rule", "K-11")]
    [Trait("Rule", "E-5")]
    public async Task Confined_stores_that_share_the_listing_rows_purge_only_their_own_records()
    {
        var host = Host(s => s
            .AddStore<Session>(Table, b => b.RawKeys().PartitionFormat("s:{0}", x => x.User).Key(x => x.Id).ConfineToPartitions().ExpiresAt(x => x.ExpiresAt))
            .AddStore<CacheEntry>(Table, b => b.RawKeys().PartitionFormat("c:{0}", x => x.Area).Key(x => x.Key).ConfineToPartitions().ExpiresAt(x => x.Until).Index(x => x.Value)));
        await host.Store<Session>().AddAsync(new Session("1", "s", In(Hour)));
        await host.Store<CacheEntry>().AddAsync(new CacheEntry("1", "c", null) { Until = In(Hour), Value = "v" });
        Time.Advance(Hour);

        Check.Equal(1, await host.Expired().PurgeAsync<Session>(), "Its own.");
        Check.NotNull(await Raw.GetRowAsync(Table, "c:1", "c"), "The record of the other store stays.");
        Check.Equal(1, (await ListedAsync()).Length, "Listed as before.");
        Check.Equal(1, await host.PurgeAsync(), "Its own store purges it.");
        Check.Equal(0, (await RawRowsAsync()).Count, "With its index row.");
    }
}

public sealed class ExpiryPropertyWinsTests_Fake() : ExpiryPropertyWinsTests(new FakeEnvironment());

[Trait("Backend", "InMemory")]
public sealed class ExpiryPropertyWinsTests_InMemory() : ExpiryPropertyWinsTests(new InMemoryEnvironment());

[Trait("Category", "Azurite")]
public sealed class ExpiryPropertyWinsTests_Azurite() : ExpiryPropertyWinsTests(new AzuriteEnvironment());

/// <summary>SPEC E-11 under failures.</summary>
[Trait("Area", "Expiry")]
[Trait("Rule", "E-11")]
public sealed class ExpiryPropertyWinsFaultTests() : FakeStorageTest
{
    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [InlineData("crash")]
    [Trait("Rule", "E-5")]
    public async Task A_purge_that_cannot_list_the_record_anew_keeps_the_old_row_for_the_next_one(string fault)
    {
        var hour = TimeSpan.FromHours(1);
        var host = Host<Session>(Session.Declare);
        var end = Time.GetUtcNow() + 3 * hour;
        await host.Store<Session>().AddAsync(new Session("ann", "s", Time.GetUtcNow() + hour));
        var row = (await Raw.GetRowAsync(Table, "ann", "s"))!;
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Replace, "ann", "s", new Dictionary<string, object>(row.Columns) { ["ExpiresAt"] = end }, row.ETag)]);
        Time.Advance(hour);

        static bool Lists(BackendCall c) => c.Kind == CallKind.Execute && c.Operations.Any(o => o.Kind == RowOperationKind.Upsert && o.PartitionKey.StartsWith("~x(", StringComparison.Ordinal));
        var error = new InvalidDataException("injected");
        if (fault == "failure")
            host.Fake.FailBefore(Lists, error);
        else if (fault == "lost answer")
            host.Fake.FailAfter(Lists, error);
        else
            host.Fake.CrashAfter(Lists);
        Check.NotNull(await Check.Capture(() => host.PurgeAsync()), $"The purge reports the {fault}.");
        Assert.Contains(await RawRowsAsync(), r => r.PartitionKey.StartsWith("~x(", StringComparison.Ordinal) && (DateTimeOffset)r.Columns["_expires"] == end - 2 * hour);

        var next = Host<Session>(Session.Declare);
        Check.Equal(0, await next.PurgeAsync(), "The next purge lists it.");
        Time.Advance(2 * hour);
        Check.Equal(1, await next.PurgeAsync(), "And it is purged at its time.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }
}
