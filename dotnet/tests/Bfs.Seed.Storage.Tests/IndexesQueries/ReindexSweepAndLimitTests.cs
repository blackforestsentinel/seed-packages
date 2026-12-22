using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>
/// SPEC I-28 and G-11: ReindexAsync removes the rows of global indexes that are no longer declared, and reports records with
/// more elements than an index over elements allows.
/// </summary>
[Trait("Area", "IndexesQueries")]
public abstract class ReindexSweepAndLimitTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected static readonly IndexOptions Global = new() { Scope = IndexScope.Global };
    protected static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(5);

    /// <summary>Three global indexes; <see cref="Kept"/> drops two of them and adds one.</summary>
    protected static void Before(StoreBuilder<Ticket> store) => Ticket.Plain(store).Kind("Ticket")
        .Index(x => x.Assignee, Global)
        .Index(x => new { x.Status, x.Priority }, Global with { Name = "Board" })
        .IndexEach(x => x.Sprints, Global);

    protected static void Kept(StoreBuilder<Ticket> store) => Ticket.Plain(store).Kind("Ticket")
        .Index(x => x.Assignee, Global)
        .Index(x => x.Status, Global);

    protected static Ticket Of(int i) => new($"p{i % 3}", $"t{i:000}") { Assignee = i % 4 == 0 ? null : $"a{i % 3}", Status = i % 2 == 0 ? "open" : "done", Priority = i % 5, Sprints = [i % 2, 7] };

    protected async Task<List<Ticket>> FillAsync(int count, Action<StoreBuilder<Ticket>>? declare = null)
    {
        var store = Host<Ticket>(declare ?? Before).Store<Ticket>();
        List<Ticket> tickets = [.. Enumerable.Range(0, count).Select(Of)];
        foreach (var group in tickets.GroupBy(t => t.Project))
        {
            foreach (var chunk in group.Chunk(50))
                await chunk.Aggregate(store.In(group.Key).BeginUnitOfWork(), (work, ticket) => work.Add(ticket)).CommitAsync();
        }

        return tickets;
    }

    /// <summary>Runs ReindexAsync in a migration of its own and returns what it threw, also if the instance died in it.</summary>
    protected async Task<Exception?> TryReindexAsync(Action<StoreBuilder<Ticket>> declare, Action<TestHost>? arrange = null, Action<IServiceCollection>? more = null)
    {
        Exception? error = null;
        var host = Host(
            s =>
            {
                s.AddStore<Ticket>(Table, declare).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => error = await Check.Capture(() => c.ReindexAsync<Ticket>()))).AddMigration<FirstMigration>();
                more?.Invoke(s);
            },
            o => o.MigrationsTable = Env.NewTable());
        arrange?.Invoke(host);
        var outer = await Check.Capture(() => host.MigrateAsync());
        return error ?? outer;
    }

    protected async Task ReindexAsync(Action<StoreBuilder<Ticket>> declare, Action<IServiceCollection>? more = null)
    {
        if (await TryReindexAsync(declare, null, more) is { } error)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    /// <summary>The reserved partitions of global indexes with the number of their rows.</summary>
    protected async Task<Dictionary<string, int>> GlobalPartitionsAsync() =>
        (await RawRowsAsync()).Where(r => r.PartitionKey.StartsWith("~i(", StringComparison.Ordinal)).GroupBy(r => r.PartitionKey).ToDictionary(g => g.Key, g => g.Count());

    protected async Task<IReadOnlyList<string>> SnapshotAsync() =>
        [.. (await RawRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}|{string.Join(";", r.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}")];

    /// <summary>Every record is found through the indexes of <see cref="Kept"/> under what it has.</summary>
    protected async Task AssertKeptIndexesAsync(IReadOnlyList<Ticket> tickets, string when)
    {
        var store = Host<Ticket>(Kept).Store<Ticket>();
        var all = tickets.OrderBy(t => t.Project, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        foreach (var assignee in new[] { "a0", "a1", "a2", null })
            Check.Sequence(all.Where(t => t.Assignee == assignee).Select(t => $"{t.Project}/{t.Id}"), await store.QueryAllPartitions().Where(x => x.Assignee == assignee).PathsAsync(), $"{when}: records with assignee {assignee ?? "null"} through the declared index.");
        foreach (var status in new[] { "open", "done" })
            Check.Sequence(all.Where(t => t.Status == status).Select(t => $"{t.Project}/{t.Id}"), await store.QueryAllPartitions().Where(x => x.Status == status).PathsAsync(), $"{when}: records with status {status} through the index declared anew.");
    }

    // I-28: rows of global indexes that are no longer declared

    [StorageFact]
    [Trait("Rule", "I-28")]
    public async Task ReindexAsync_removes_the_rows_of_global_indexes_that_are_no_longer_declared()
    {
        var tickets = await FillAsync(30);
        var before = await GlobalPartitionsAsync();
        Check.Sequence([30, 30, 60], before.Values.Order(), "Before: a partition each for Assignee and Board with a row per record, and one for Sprints with two rows per record.");
        Time.Advance(ClaimTimeout + TimeSpan.FromSeconds(1));

        await ReindexAsync(Kept);

        var after = await GlobalPartitionsAsync();
        Check.Sequence([30, 30], after.Values, "After: the partitions of Assignee and Status, a row per record each. Those of Board and Sprints, which are not declared any more, are gone.");
        Check.Equal(1, after.Keys.Count(before.ContainsKey), "The partition of Assignee is the one from before.");
        await AssertKeptIndexesAsync(tickets, "After ReindexAsync with two indexes dropped");
        var snapshot = await SnapshotAsync();
        await ReindexAsync(Kept);
        Check.Sequence(snapshot, await SnapshotAsync(), "Running ReindexAsync twice must change nothing (G-5).");
    }

    [StorageFact]
    [Trait("Rule", "I-28")]
    [Trait("Rule", "I-27")]
    public async Task Rows_of_a_dropped_index_younger_than_ClaimTimeout_stay_for_a_later_run()
    {
        await FillAsync(6);
        Time.Advance(ClaimTimeout - TimeSpan.FromSeconds(1));

        await ReindexAsync(Kept);
        Check.Equal(4, (await GlobalPartitionsAsync()).Count, "A second before ClaimTimeout the rows may belong to an instance of the deployment before, which still knows the index: all three old partitions and the new one are there.");

        Time.Advance(TimeSpan.FromSeconds(2));
        await ReindexAsync(Kept);
        Check.Sequence([6, 6], (await GlobalPartitionsAsync()).Values, "After ClaimTimeout the rows of the dropped indexes are removed.");
    }

    [StorageFact]
    [Trait("Rule", "I-28")]
    [Trait("Rule", "K-5")]
    public async Task The_sweep_leaves_other_kinds_and_other_rows_of_the_table_alone()
    {
        // A second kind in the same table has a global index with the name of one the tickets drop, and one whose kind begins like theirs.
        static void Others(IServiceCollection s, string table) => s
            .AddStore<Note>(table, n => n.Kind("Note").Partition(x => x.Folder).Key(x => x.Id).Index(x => x.Text, Global with { Name = "Board" }))
            .AddStore<Order>(table, o => o.Kind("Ticket2").Partition(x => x.Customer).Key(x => x.Number).Index(x => x.Reference, Global with { Name = "Board" }).UniqueIndex(x => x.Reference, IndexScope.Global, name: "Sprints"));
        var host = Host(s =>
        {
            s.AddStore<Ticket>(Table, Before);
            Others(s, Table);
        });
        for (var i = 0; i < 5; i++)
        {
            await host.Store<Ticket>().AddAsync(Of(i));
            await host.Store<Note>().AddAsync(new Note("f", $"n{i}", $"text{i % 2}"));
            await host.Store<Order>().AddAsync(new Order("c", $"o{i}", $"ref{i}"));
        }

        var foreign = (await RawRowsAsync()).Where(r => !r.PartitionKey.Contains("(Ticket)", StringComparison.Ordinal) && !r.RowKey.Contains("(Ticket)", StringComparison.Ordinal)).Select(r => $"{r.PartitionKey}|{r.RowKey}").ToList();
        Time.Advance(ClaimTimeout + TimeSpan.FromSeconds(1));

        await ReindexAsync(Kept, s => Others(s, Table));

        var rows = await RawRowsAsync();
        Check.Sequence(foreign, rows.Select(r => $"{r.PartitionKey}|{r.RowKey}").Where(foreign.Contains), "Rows of the kinds Note and Ticket2, their global indexes and claims included, are all still there.");
        Check.Sequence(["n0", "n2", "n4"], (await host.Store<Note>().QueryAllPartitions().Where(x => x.Text == "text0").ToListAsync()).Select(n => n.Value.Id), "The index Board of the notes still finds its records.");
        Check.Sequence(["o3"], (await host.Store<Order>().QueryAllPartitions().Where(x => x.Reference == "ref3").ToListAsync()).Select(o => o.Value.Number), "The index Board of the kind Ticket2 too.");
        Check.Equal("o3", (await host.Store<Order>().FindByUniqueAsync("Sprints", "ref3"))?.Value.Number, "And its unique index named like the dropped one.");
        Check.Sequence([5, 5], (await GlobalPartitionsAsync()).Where(p => p.Key.StartsWith("~i(Ticket)", StringComparison.Ordinal)).Select(p => p.Value), "Of the tickets the partitions of Assignee and Status are left.");
    }

    // G-11: more elements than an index over elements allows

    protected static void WithElements(StoreBuilder<Ticket> store) => Ticket.Plain(store)
        .IndexEach(x => x.Tags)
        .IndexEach(x => x.Sprints, Global)
        .Index(x => new { x.Status, x.Priority });

    protected static List<string> Tags(int count) => [.. Enumerable.Range(0, count).Select(i => $"tag{i:00}")];

    [StorageFact]
    [Trait("Rule", "G-11")]
    [Trait("Rule", "I-23")]
    public async Task ReindexAsync_reports_the_records_with_more_elements_than_the_index_allows_after_it_has_finished()
    {
        var plain = Host<Ticket>(s => Ticket.Plain(s)).Store<Ticket>();
        await plain.AddAsync(new Ticket("p", "a") { Tags = Tags(41), Status = "open", Priority = 1 });
        await plain.AddAsync(new Ticket("p", "b") { Tags = [.. Tags(40), .. Tags(40)], Sprints = [.. Enumerable.Range(0, 40)], Status = "open", Priority = 2 });
        await plain.AddAsync(new Ticket("q", "c") { Sprints = [.. Enumerable.Range(0, 130)], Status = "done" });
        await plain.AddAsync(new Ticket("q", "d") { Tags = ["x"], Sprints = [1], Status = "open" });

        var exception = Assert.IsType<IndexElementLimitException>(await TryReindexAsync(WithElements));

        Check.Equal((Table, 40, 2), (exception.Table, exception.Limit, exception.RecordCount), "Store, limit and number of records over it; b has exactly 40 distinct elements in both indexes.");
        Check.Sequence(
            [("Tags", "p", "a", 41), ("Sprints", "q", "c", 130)],
            exception.Records.Select(r => (r.IndexName, r.PartitionKey, r.RowKey, r.ElementCount)).OrderByDescending(r => r.IndexName), "Index, stored keys and number of distinct elements of each record over the limit.");
        Check.Contains(Table, exception.Message, "The message names the store.");
        Check.Contains("(p, a)", exception.Message, "The message names the first record.");
        Check.Contains("(q, c)", exception.Message, "The message names the second record.");
        Check.Contains("Tags", exception.Message, "The message names the index.");

        // The reindex has finished all the same: nothing is hidden, also not the records over the limit.
        var store = Host<Ticket>(WithElements).Store<Ticket>();
        Check.Sequence(["a", "b"], await store.In("p").Query().Where(x => x.Tags!.Contains("tag39")).IdsAsync(), "Records are found by their elements.");
        Check.Sequence(["a"], await store.In("p").Query().Where(x => x.Tags!.Contains("tag40")).IdsAsync(), "The record over the limit is found by its 41st element too.");
        Check.Sequence(["q/c"], await store.QueryAllPartitions().Where(x => x.Sprints!.Contains(129)).PathsAsync(), "Across partitions the record with 130 elements is found by its last.");
        Check.Sequence(["p/b", "q/c", "q/d"], await store.QueryAllPartitions().Where(x => x.Sprints!.Contains(1)).PathsAsync(), "And all records by an element they share.");
        Check.Sequence(["a", "b"], await store.In("p").Query().OrderBy(x => new { x.Status, x.Priority }).IdsAsync(), "The other indexes of the store are complete.");

        var snapshot = await SnapshotAsync();
        Assert.IsType<IndexElementLimitException>(await TryReindexAsync(WithElements));
        Check.Sequence(snapshot, await SnapshotAsync(), "A second run reports the same and changes nothing.");

        // I-23 holds for every write, so the records have to be brought under the limit; then ReindexAsync succeeds.
        await Check.ThrowsAsync<ArgumentException>(() => store.In("p").ModifyAsync("a", t => t with { Notes = "touched" }), "A write that keeps 41 elements.");
        await store.In("p").ModifyAsync("a", t => t with { Tags = Tags(40) });
        await store.In("q").DeleteAsync("c");
        Check.Null(await TryReindexAsync(WithElements), "With all records within the limit ReindexAsync succeeds.");
        Check.Sequence([], await store.In("p").Query().Where(x => x.Tags!.Contains("tag40")).IdsAsync(), "The entry of the element that was dropped is gone.");
        Check.Sequence([], await store.QueryAllPartitions().Where(x => x.Sprints!.Contains(129)).PathsAsync(), "The entries of the deleted record are gone.");
    }

    [StorageFact]
    [Trait("Rule", "G-11")]
    public async Task The_exception_lists_the_first_20_records_and_counts_all()
    {
        var plain = Host<Ticket>(s => Ticket.Plain(s)).Store<Ticket>();
        for (var i = 0; i < 23; i++)
            await plain.AddAsync(new Ticket($"p{i % 2}", $"t{i:00}") { Tags = Tags(41 + i) });
        await plain.AddAsync(new Ticket("p0", "fine") { Tags = Tags(3) });

        var exception = Assert.IsType<IndexElementLimitException>(await TryReindexAsync(WithElements));

        Check.Equal((23, 20), (exception.RecordCount, exception.Records.Count), "All 23 records are counted, the first 20 listed.");
        Check.Contains("23", exception.Message, "The message names the total.");
        Assert.All(exception.Records, r => Assert.True(r is { IndexName: "Tags", ElementCount: > 40 }, $"Unexpected entry {r}."));
        Check.Equal(20, exception.Records.Select(r => (r.PartitionKey, r.RowKey)).Distinct().Count(), "The listed records are different ones.");
    }

    [StorageFact]
    [Trait("Rule", "G-11")]
    [Trait("Rule", "G-2")]
    public async Task The_migration_fails_and_runs_again_until_the_records_are_within_the_limit()
    {
        var plain = Host<Ticket>(s => Ticket.Plain(s)).Store<Ticket>();
        await plain.AddAsync(new Ticket("p", "a") { Tags = Tags(41) });
        var migrations = Env.NewTable();
        TestHost NewHost(MigrationScript script) => Host(
            s => s.AddStore<Ticket>(Table, WithElements).AddSingleton(script.On(FirstMigration.Name, c => c.ReindexAsync<Ticket>())).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = migrations);

        var failure = await Check.ThrowsAsync<MigrationFailedException>(() => NewHost(new MigrationScript()).MigrateAsync(), "The migration with the reindex fails.");
        Assert.IsType<IndexElementLimitException>(failure.InnerException);
        var fixing = NewHost(new MigrationScript());
        await fixing.Store<Ticket>().In("p").ModifyAsync("a", t => t with { Tags = Tags(5) });
        var again = new MigrationScript();

        Check.Sequence([FirstMigration.Name], await NewHost(again).MigrateAsync(), "The failed migration is not completed, so it runs again and now succeeds (G-2).");
        Check.Sequence([FirstMigration.Name], again.Started, "It ran once more.");
    }
}

public sealed class ReindexSweepAndLimitTests_Fake() : ReindexSweepAndLimitTests(new FakeEnvironment())
{
    private static Func<BackendCall, bool> SweepWrite => c => c.Kind == CallKind.Execute && c.PartitionKey!.StartsWith("~i(", StringComparison.Ordinal) && c.Operations.All(o => o.Kind == RowOperationKind.Delete);

    /// <summary>
    /// I-28 under faults: the instance dies, or the backend fails or loses the answer, at each write of the sweep in turn.
    /// The rows of the declared indexes are complete at every moment, and the next run finishes the sweep.
    /// </summary>
    [StorageTheory]
    [InlineData("crash before")]
    [InlineData("crash after")]
    [InlineData("failure before")]
    [InlineData("lost answer")]
    [Trait("Rule", "I-28")]
    [Trait("Rule", "B-6")]
    [Trait("Rule", "B-8")]
    public async Task A_sweep_interrupted_at_any_write_is_finished_by_the_next_run(string fault)
    {
        for (var nth = 1; ; nth++)
        {
            Assert.True(nth < 200, "The sweep does not end.");
            await using var test = new ReindexSweepAndLimitTests_Fake();
            if (!await test.SweepWithFaultAsync(fault, nth))
            {
                Assert.True(nth > 3, $"230 records have 690 rows in dropped indexes, which takes several writes; only {nth - 1} were seen.");
                break;
            }
        }
    }

    private async Task<bool> SweepWithFaultAsync(string fault, int nth)
    {
        var tickets = await FillAsync(230);
        Time.Advance(ClaimTimeout + TimeSpan.FromSeconds(1));
        var error = new RequestFailedException(503, "injected");
        TestHost? reindexing = null;

        var failure = await TryReindexAsync(Kept, host =>
        {
            reindexing = host;
            switch (fault)
            {
                case "crash before": host.Fake.CrashBefore(SweepWrite, nth); break;
                case "crash after": host.Fake.CrashAfter(SweepWrite, nth); break;
                case "failure before": host.Fake.FailBefore(SweepWrite, error, nth); break;
                default: host.Fake.FailAfter(SweepWrite, error, nth); break;
            }
        });

        var hit = reindexing!.Fake.Calls.Count(SweepWrite) >= nth;
        var when = $"{fault} at write {nth} of the sweep";
        if (hit && fault.StartsWith("crash", StringComparison.Ordinal))
            Assert.IsType<SimulatedCrashException>(failure);
        else if (hit)
            Assert.Same(error, failure);
        else
            Check.Null(failure, $"{when}: the sweep has fewer writes, so nothing went wrong.");

        await AssertKeptIndexesAsync(tickets, $"After {when}");
        await ReindexAsync(Kept);
        Check.Sequence([230, 230], (await GlobalPartitionsAsync()).Values, $"After {when} and another run: the partitions of the two declared indexes with a row per record; nothing of the dropped ones.");
        await AssertKeptIndexesAsync(tickets, $"After {when} and another run");
        return hit;
    }

    [StorageFact]
    [Trait("Rule", "I-28")]
    public async Task The_sweep_removes_rows_in_batches_and_reads_only_the_partitions_of_global_indexes()
    {
        await FillAsync(230);
        Time.Advance(ClaimTimeout + TimeSpan.FromSeconds(1));
        TestHost? reindexing = null;

        Check.Null(await TryReindexAsync(Kept, host => reindexing = host), "ReindexAsync.");

        var writes = reindexing!.Fake.Calls.Count(SweepWrite);
        Assert.True(writes <= 12, $"690 rows in two dropped partitions take about 8 batches of 100, not a call per row; there were {writes}.");
    }

    [StorageFact]
    [Trait("Rule", "I-28")]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_sweep_stops_and_the_next_run_finishes_it()
    {
        var tickets = await FillAsync(230);
        Time.Advance(ClaimTimeout + TimeSpan.FromSeconds(1));
        using var source = new CancellationTokenSource();
        Exception? error = null;
        var host = Host(
            s => s.AddStore<Ticket>(Table, Kept).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => error = await Check.Capture(() => c.ReindexAsync<Ticket>(source.Token)))).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = Env.NewTable());
        host.Fake.RunAfter(SweepWrite, () => source.CancelAsync(), nth: 2);

        await host.MigrateAsync();

        Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.True((await GlobalPartitionsAsync()).Values.Sum() > 460, "The sweep stopped early: rows of the dropped indexes are left.");
        await AssertKeptIndexesAsync(tickets, "After a cancelled sweep");
        await ReindexAsync(Kept);
        Check.Sequence([230, 230], (await GlobalPartitionsAsync()).Values, "The next run finishes the sweep.");
    }
}

public sealed class ReindexSweepAndLimitTests_FakeWithShortPages() : ReindexSweepAndLimitTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class ReindexSweepAndLimitTests_Azurite() : ReindexSweepAndLimitTests(new AzuriteEnvironment());
