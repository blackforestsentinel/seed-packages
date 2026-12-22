namespace Bfs.Seed.Storage.Tests.SequencesExpiry;

/// <summary>SPEC E-9 under races, crashes and large units of work, and what a handler costs.</summary>
[Trait("Area", "Expiry")]
[Trait("Rule", "E-9")]
public sealed class ExpiryHandlerFaultTests() : FakeStorageTest
{
    private static readonly TimeSpan Hour = TimeSpan.FromHours(1);

    private readonly PurgeLog log = new();

    private static bool IsQuery(BackendCall call) => call.Kind == CallKind.Query;

    private static Func<BackendCall, bool> Deletes(string rowKey) =>
        c => c.IsRecordWrite && c.Operations.Any(o => o.Kind == RowOperationKind.Delete && o.RowKey == rowKey);

    private static bool CommitsJournal(BackendCall call) =>
        call.Kind == CallKind.Execute && call.Operations.Any(o => o.RowKey == "~wj" && o.Columns?.GetValueOrDefault("State") is "committed" && o.Columns.GetValueOrDefault("Next") is 0 or 0L);

    private TestHost Instance(PurgeLog? own = null) => Host(s => s.AddLogged(own ?? log).AddStore<Session>(Table, Session.Declare));

    private TestHost OldRelease() => Host<Session>(Session.DeclareForever);

    private static Session Create(string id, DateTimeOffset? expiresAt) => new("ann", id, expiresAt) { Tag = "t" };

    private async Task<TestHost> ExpiredAsync(params string[] ids)
    {
        foreach (var id in ids)
            await Instance().Store<Session>().AddAsync(Create(id, Time.GetUtcNow() + Hour));
        Time.Advance(Hour);
        return Instance();
    }

    private Task RenewAsync() => OldRelease().Store<Session>().In("ann").ModifyAsync("s1", s => s with { ExpiresAt = Time.GetUtcNow() + Hour });

    [StorageTheory]
    [InlineData("renewed")]
    [InlineData("deleted")]
    [InlineData("purged")]
    [InlineData("changed")]
    public async Task The_handler_does_not_run_for_a_record_that_is_gone_or_not_as_it_was_found(string what)
    {
        var host = await ExpiredAsync("s1");
        var others = new PurgeLog();

        // Between the read that finds the record expired and the one right before the handler.
        host.Fake.RunAfter(c => c.Kind == CallKind.Get && c.Name == "s1", () => what switch
        {
            "renewed" => RenewAsync(),
            "deleted" => OldRelease().Store<Session>().In("ann").DeleteAsync("s1"),
            "purged" => Instance(others).PurgeAsync(),
            _ => OldRelease().Store<Session>().In("ann").ModifyAsync("s1", s => s with { Tag = "changed" }),
        });

        Check.Equal(0, await host.PurgeAsync(), $"This purge removes nothing. Calls:\n{host.Fake.Log}");
        Check.Equal(0, log.Records.Count, "Its handler did not run.");
        Check.Equal(what == "purged" ? 1 : 0, others.Records.Count, "That of the other purge.");

        Time.Advance(2 * Hour);
        Check.Equal(what is "renewed" or "changed" ? 1 : 0, await host.PurgeAsync() + await host.PurgeAsync(), "Later the record goes, if there still is one.");
        Check.Equal(what is "renewed" or "changed" ? 1 : 0, log.Records.Count, "With its handler, as it is then.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task A_record_that_an_older_release_renews_while_the_handler_runs_is_not_deleted()
    {
        var host = await ExpiredAsync("s1");
        log.Action = (_, _) => RenewAsync();

        Check.Equal(0, await host.PurgeAsync(), "Not the version the handler got any more.");

        Check.NotNull(await host.Store<Session>().In("ann").GetAsync("s1"), "The renewed record lives.");
        log.Action = (_, _) => Task.CompletedTask;
        Time.Advance(Hour);
        Check.Equal(1, await host.PurgeAsync() + await host.PurgeAsync(), "An hour later it goes.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "E-3")]
    public async Task A_new_record_added_while_a_handler_runs_for_the_old_one_stays()
    {
        var host = await ExpiredAsync("s1");
        var others = new PurgeLog();
        log.Action = async (_, _) => await Instance(others).Store<Session>().AddAsync(Create("s1", null) with { Tag = "new" });

        Check.Equal(0, await host.PurgeAsync(), "The write has removed it.");

        Check.Equal("new", (await host.Store<Session>().In("ann").GetAsync("s1"))?.Value.Tag, "The new record is untouched.");
        Check.Sequence(["t"], others.Records.Select(r => r.Tag), "The write ran the handler too, for the old record.");
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task Of_two_purges_at_once_both_may_run_the_handler_but_one_deletes_and_counts()
    {
        var first = await ExpiredAsync("s1", "s2");
        var others = new PurgeLog();
        var counted = 0;
        log.Action = async (_, _) => counted += await Instance(others).PurgeAsync();

        var own = await first.PurgeAsync();

        Check.Equal(2, own + counted, "Each record is counted once.");
        Check.Sequence(["s1", "s2"], log.Ids.Concat(others.Ids).Distinct().Order(StringComparer.Ordinal), "The handler ran for both, for one of them twice.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left.");
    }

    [StorageFact]
    public async Task A_purge_that_dies_behind_the_handler_is_finished_by_the_next_which_runs_it_again()
    {
        var host = await ExpiredAsync("s1");
        host.Fake.CrashBefore(Deletes("s1"));
        await Check.ThrowsAsync<SimulatedCrashException>(() => host.PurgeAsync(), "Dies before the delete.");

        Check.Equal(1, await Instance().PurgeAsync(), "The next purge.");
        Check.Sequence(["s1", "s1"], log.Ids, "The handler ran twice.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "E-10")]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-18")]
    public async Task The_handler_does_not_run_for_a_record_that_a_committed_large_unit_is_about_to_renew(bool byScan)
    {
        TestHost Large(Action<StoreBuilder<Session>> declare) => Host(s =>
        {
            if (declare != Session.DeclareForever)
                s.AddLogged(log);
            s.AddStore<Session>(Table, b =>
            {
                declare(b);
                b.LargeUnitsOfWork();
            });
        });
        var app = Large(byScan ? s => s.Partition(x => x.User).Key(x => x.Id).ExpiresAt(x => x.ExpiresAt, o => o.PurgeByScan()) : Session.Declare);
        var added = await app.Store<Session>().AddAsync(Create("s1", Time.GetUtcNow() + Hour));
        Time.Advance(Hour);

        // A release without the expiry commits a large unit and dies before it applies it.
        var old = Large(Session.DeclareForever);
        var unit = old.Store<Session>().In("ann").BeginUnitOfWork().Replace(added.Value with { ExpiresAt = Time.GetUtcNow() + Hour }, added.ETag);
        for (var i = 0; i < 60; i++)
            unit.Add(Create($"x{i}", null));
        old.Fake.CrashAfter(CommitsJournal);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), "Dies behind the commit point.");
        Check.Equal(added.ETag, (await Raw.GetRowAsync(Table, "ann", "s1"))?.ETag, "The row still is the expired one.");

        Check.Equal(0, await app.PurgeAsync(), "The unit comes first and renews the record.");
        Check.Equal(0, log.Records.Count, "No handler ran.");
        Check.NotNull(await app.Store<Session>().In("ann").GetAsync("s1"), "The record lives.");
    }

    [StorageFact]
    [Trait("Rule", "E-5")]
    public async Task A_handler_costs_one_more_read_per_record()
    {
        async Task<List<string>> CallsAsync(TestHost host)
        {
            Check.Equal(1, await host.PurgeAsync(), "Purged.");
            return [.. host.Fake.Calls.Select(c => $"{c.Kind} {c.PartitionKey}")];
        }

        await ExpiredAsync("s1");
        var with = await CallsAsync(Instance());
        await ExpiredAsync("s1");
        var without = await CallsAsync(Host<Session>(Session.Declare));

        Check.Equal(without.Count + 1, with.Count, $"With: {string.Join(", ", with)}. Without: {string.Join(", ", without)}.");
    }

    [StorageFact]
    [Trait("Rule", "M-6")]
    public async Task A_record_whose_long_value_is_lost_stays_and_does_not_reach_the_handler()
    {
        await Instance().Store<Session>().AddAsync(Create("s1", Time.GetUtcNow() + Hour) with { Body = new string('x', 40_000) });
        Time.Advance(Hour);
        await Raw.DeleteBlobAsync(Env.OverflowContainer, Assert.Single(Storage.BlobNames).Split('/')[^1]);

        await Check.ThrowsAsync<InvalidOperationException>(() => Instance().PurgeAsync(), "The record cannot be read.");
        Check.Equal(0, log.Records.Count, "No handler gets half a record.");
        Check.NotNull(await Raw.GetRowAsync(Table, "ann", "s1"), "It stays.");
    }
}
