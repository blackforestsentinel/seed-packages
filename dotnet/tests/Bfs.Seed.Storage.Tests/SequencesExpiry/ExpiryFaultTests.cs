namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>SPEC E-3 to E-5 under failures, lost answers, crashes, cancellation and races; and what they cost.</summary>
[Trait("Area", "Expiry")]
public sealed class ExpiryFaultTests() : FakeStorageTest
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private static Func<BackendCall, bool> Deletes(string rowKey) =>
        c => c.IsRecordWrite && c.Operations.Any(o => o.Kind == RowOperationKind.Delete && o.RowKey == rowKey);

    private static Func<BackendCall, bool> Inserts(string rowKey) =>
        c => c.IsRecordWrite && c.Operations.Any(o => o.Kind == RowOperationKind.Insert && o.RowKey == rowKey);

    private static bool IsExpiryWrite(BackendCall call) => call.Kind == CallKind.Execute && call.PartitionKey!.StartsWith("~x(", StringComparison.Ordinal);

    private TestHost Instance() => Host<Session>(Session.Declare);

    private static void Declare(StoreBuilder<CacheEntry> store) => store.Partition(c => c.Area).Key(c => c.Key).ExpiresAt(c => c.Until);

    private DateTimeOffset In(TimeSpan time) => Time.GetUtcNow() + time;

    private static Session Create(string id, DateTimeOffset? expiresAt, string? token = null) => new("ann", id, expiresAt) { Token = token, Tag = "t" };

    private async Task<int> RecordsLeftAsync() => (await RawRowsAsync()).Count(r => r.PartitionKey == "ann" && !r.RowKey.StartsWith('~'));

    private async Task<int> ExpiryRowsAsync() => (await RawRowsAsync()).Count(r => r.PartitionKey.StartsWith("~x(", StringComparison.Ordinal));

    private async Task<TestHost> ExpiredAsync(params string[] ids)
    {
        var host = Instance();
        foreach (var id in ids)
        {
            await host.Store<Session>().AddAsync(Create(id, In(Hour), token: "tok-" + id) with { Body = new string('x', 40_000) });
        }

        Time.Advance(Hour);
        return Instance();
    }

    // E-5

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task Purge_reads_only_the_expiry_rows_that_are_due_never_the_records()
    {
        var host = Instance();
        for (var i = 0; i < 40; i++)
        {
            await host.Store<Session>().AddAsync(Create($"live{i:00}", In(2 * Hour)));
        }

        for (var i = 0; i < 3; i++)
        {
            await host.Store<Session>().AddAsync(Create($"gone{i}", In(Hour)));
        }

        Time.Advance(Hour);
        host = Instance();
        Check.Equal(3, await host.PurgeAsync(), "Three are due.");

        var queries = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).ToList();
        Check.Equal(1, queries.Count, $"One query, for the due rows. Calls:\n{host.Fake.Log}");
        Check.Equal(3, queries.Sum(q => q.RowsReturned), "It returns the three due rows and none of the 40 live ones.");
        Check.Equal(40, (await host.Store<Session>().In("ann").Query().ToListAsync()).Count, "The live ones stay.");
    }

    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [InlineData("crash")]
    [Trait("Rule", "E-5")]
    [Trait("Rule", "B-8")]
    public async Task A_purge_that_fails_or_dies_is_finished_by_the_next_and_the_record_never_shows_again(string fault)
    {
        var host = await ExpiredAsync("s1", "s2");
        var error = new InvalidDataException("injected");
        switch (fault)
        {
            case "failure":
                host.Fake.FailBefore(Deletes("s1"), error);
                break;
            case "lost answer":
                host.Fake.FailAfter(Deletes("s1"), error);
                break;
            default:
                host.Fake.CrashAfter(Deletes("s1"));
                break;
        }

        var exception = await Check.Capture(() => host.PurgeAsync());
        Assert.True(exception is InvalidDataException or SimulatedCrashException, $"The purge fails with the {fault}: {exception}");
        var other = Instance();
        Check.Null(await other.Store<Session>().In("ann").GetAsync("s1"), "The record does not show in between.");

        var left = await RecordsLeftAsync();
        if (fault != "crash")
        {
            Check.Equal(fault == "failure" ? 1 : 0, left, "The first purge went on with s2 after the trouble with s1 (E-5).");
        }

        var second = await other.PurgeAsync();
        Check.Equal(left, second, $"The next purge removes what is left. Calls:\n{other.Fake.Log}");
        Check.Equal(0, await ExpiryRowsAsync(), "No expiry row is left.");
        Check.Equal(0, (await RawRowsAsync()).Count(r => r.PartitionKey == "ann"), "No record and no index row is left.");
        await other.Store<Session>().AddAsync(new Session("bob", "x", null) { Token = "tok-s1" });
        await other.Store<Session>().AddAsync(new Session("bob", "y", null) { Token = "tok-s2" });
        if (fault != "crash")
        {
            Check.Sequence([], Storage.BlobNames, "The long values went with their records.");
        }
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task A_record_written_again_while_it_is_purged_stays_with_its_new_expiry()
    {
        var host = await ExpiredAsync("s1");
        var other = Instance();
        host.Fake.RunBefore(Deletes("s1"), async () => await other.Store<Session>().UpsertAsync(Create("s1", In(Hour)) with { Tag = "again" }));

        Check.Equal(0, await host.PurgeAsync(), $"The purge loses: another instance purged and wrote the record anew. Calls:\n{host.Fake.Log}");

        Check.Equal("again", (await host.Store<Session>().In("ann").GetAsync("s1"))?.Value.Tag, "The new record is there.");
        Check.Equal(0, await host.PurgeAsync(), "Nothing is due.");
        Time.Advance(Hour);
        Check.Equal(1, await host.PurgeAsync(), "An hour later it is purged.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-4")]
    [Trait("Rule", "E-5")]
    public async Task A_purge_during_a_write_keeps_the_young_expiry_row_the_write_relies_on()
    {
        var writer = Instance();
        var purger = Instance();
        var during = -1;
        writer.Fake.RunBefore(Inserts("s1"), async () => during = await purger.PurgeAsync());

        await writer.Store<Session>().AddAsync(Create("s1", In(-TimeSpan.FromSeconds(1))));

        Check.Equal(0, during, "The record was not there yet.");
        Check.Equal(1, await ExpiryRowsAsync(), "Its expiry row was kept, because it is young.");
        Check.Equal(1, await purger.PurgeAsync(), "Afterwards purge finds the record, which was expired on arrival.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-4")]
    [Trait("Rule", "E-5")]
    public async Task A_writer_that_dies_before_its_record_leaves_an_expiry_row_that_purge_removes_after_ClaimTimeout()
    {
        var writer = Instance();
        writer.Fake.CrashBefore(Inserts("s1"));
        await Check.ThrowsAsync<SimulatedCrashException>(() => writer.Store<Session>().AddAsync(Create("s1", In(TimeSpan.FromMinutes(1)))), "Dies before the record.");
        var purger = Instance();

        Time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
        Check.Equal(0, await purger.PurgeAsync(), "Nothing to remove.");
        Check.Equal(1, await ExpiryRowsAsync(), "One tick before ClaimTimeout the row stays: a slow write may still rely on it.");
        Time.Advance(TimeSpan.FromTicks(1));
        Check.Equal(0, await purger.PurgeAsync(), "Still no record to remove ...");
        Check.Equal(0, await ExpiryRowsAsync(), "... but the row goes after ClaimTimeout.");
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task Two_purges_at_once_remove_every_record_once()
    {
        var first = await ExpiredAsync("s1", "s2", "s3", "s4", "s5", "s6");
        var second = Instance();
        var counted = 0;
        first.Fake.RunBefore(Deletes("s1"), async () => counted = await second.PurgeAsync());

        var own = await first.PurgeAsync();

        Check.Equal(6, own + counted, $"Together they removed all six, each once ({own} + {counted}).");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
        Check.Sequence([], Storage.BlobNames, "No long value is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    [Trait("Rule", "B-7")]
    public async Task Cancellation_stops_a_purge_and_the_next_one_finishes()
    {
        var host = await ExpiredAsync("s1", "s2", "s3");
        await Check.ThrowsAsync<OperationCanceledException>(() => host.Expired().PurgeAsync(new CancellationToken(true)), "Cancelled before it starts.");
        Check.Equal(0, host.Fake.Calls.Count(c => c.Kind == CallKind.Execute), "Nothing was written.");

        using var cancellation = new CancellationTokenSource();
        host.Fake.RunAfter(Deletes("s1"), () =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        });
        await Check.ThrowsAsync<OperationCanceledException>(() => host.Expired().PurgeAsync(cancellation.Token), "Cancelled after the first record.");

        var left = await RecordsLeftAsync();
        Assert.True(left is 1 or 2, $"The first purge stopped right after s1; {left} left.");
        Check.Equal(left, await host.PurgeAsync(), "The next purge removes the rest.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    // E-3

    [StorageFact]
    [Trait("Rule", "E-3")]
    public async Task A_write_whose_removal_of_the_expired_record_fails_fails_and_changes_nothing()
    {
        var host = await ExpiredAsync("s1");
        host.Fake.FailBefore(Deletes("s1"), new InvalidDataException("injected"));

        await Check.ThrowsAsync<InvalidDataException>(() => host.Store<Session>().AddAsync(Create("s1", null) with { Tag = "new" }), "The failure of the removal.");

        Check.Null(await host.Store<Session>().In("ann").GetAsync("s1"), "Nothing shows.");
        Check.NotNull(await Raw.GetRowAsync(Table, "ann", "s1"), "The expired record is still stored.");
        await host.Store<Session>().AddAsync(Create("s1", null) with { Tag = "new" });
        Check.Equal("new", (await host.Store<Session>().In("ann").GetAsync("s1"))?.Value.Tag, "The next attempt succeeds.");
        Check.Sequence([], Storage.BlobNames, "The long value of the expired record is gone.");
    }

    [StorageFact]
    [Trait("Rule", "E-3")]
    [Trait("Rule", "B-8")]
    public async Task A_lost_answer_of_an_Add_that_replaced_an_expired_record_leaves_the_new_one()
    {
        var host = await ExpiredAsync("s1");
        host.Fake.FailAfter(Inserts("s1"), new InvalidDataException("injected"));

        var lost = await Check.Capture(() => host.Store<Session>().AddAsync(Create("s1", null, token: "fresh")));
        Assert.True(lost is InvalidDataException, $"The answer of the Insert that succeeds, after the removal, is lost: {lost}. Calls:\n{host.Fake.Log}");

        var now = await Instance().Store<Session>().FindByUniqueAsync("Token", "fresh");
        Check.Equal("s1", now?.Value.Id, $"The new record is there with its unique value. Calls:\n{host.Fake.Log}");
        Check.Null(await host.Store<Session>().FindByUniqueAsync("Token", "tok-s1"), "The old value is free.");
        await host.Store<Session>().AddAsync(new Session("bob", "b", null) { Token = "tok-s1" });
    }

    [StorageFact]
    [Trait("Rule", "E-3")]
    public async Task A_write_that_keeps_meeting_expired_records_gives_up_with_a_ConcurrencyException()
    {
        var host = Host<CacheEntry>(Declare);
        var past = Time.GetUtcNow().AddDays(-1);
        host.Fake.RunBefore(Inserts("k"), () => WriteRawAsync("a", "k", ("Until", past), ("_expires", past)), times: 100);

        var exception = await Check.ThrowsAsync<ConcurrencyException>(() => host.Store<CacheEntry>().AddAsync(new CacheEntry("a", "k", null)), "Each attempt meets a new expired record.");

        Check.Equal(11, host.Fake.Calls.Count(c => Inserts("k")(c)), "The first attempt and ten more after removing ten expired records.");
        Assert.False(exception.Deleted, "Not deleted.");
    }

    // E-4: what it costs

    [StorageFact]
    [Trait("Rule", "E-4")]
    [Trait("Rule", "W-2")]
    public async Task Writes_list_a_record_only_when_its_expiry_changes()
    {
        var host = Host<CacheEntry>(Declare);
        var cache = host.Store<CacheEntry>();
        var until = In(Hour);

        await cache.AddAsync(new CacheEntry("a", "k", null) { Until = until });
        Check.Sequence(["~x()", "a"], host.Fake.Calls.Select(c => c.PartitionKey), $"Add: the expiry row, then the record. Calls:\n{host.Fake.Log}");

        host = Host<CacheEntry>(Declare);
        cache = host.Store<CacheEntry>();
        await cache.UpsertAsync(new CacheEntry("a", "k", null) { Until = until, Value = "v" });
        Check.Sequence([CallKind.Get, CallKind.Execute], host.Fake.Calls.Select(c => c.Kind), $"Upsert with the same expiry: it reads (E-3), but lists nothing. Calls:\n{host.Fake.Log}");

        host = Host<CacheEntry>(Declare);
        cache = host.Store<CacheEntry>();
        await cache.UpsertAsync(new CacheEntry("a", "k", null) { Until = until.AddHours(1) });
        Check.Sequence(["a", "~x()", "a"], host.Fake.Calls.Select(c => c.PartitionKey), $"A new expiry is listed before the record. Calls:\n{host.Fake.Log}");

        host = Host<CacheEntry>(Declare);
        cache = host.Store<CacheEntry>();
        await cache.AddAsync(new CacheEntry("a", "never", null));
        Check.Sequence(["a"], host.Fake.Calls.Select(c => c.PartitionKey), "Without expiry Add stays one call (W-2).");

        host = Host<CacheEntry>(Declare);
        cache = host.Store<CacheEntry>();
        Check.NotNull(await cache.In("a").GetAsync("k"), "Reading.");
        Check.Equal(1, host.Fake.Calls.Count, "Reading costs one call as before.");
    }
}
