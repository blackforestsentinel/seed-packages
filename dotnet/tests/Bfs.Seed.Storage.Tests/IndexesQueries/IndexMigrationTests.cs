using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC G-10: adding and changing indexes of the new kinds on a store that has records.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class IndexMigrationTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected static readonly IndexOptions Global = new() { Scope = IndexScope.Global };

    protected static void All(StoreBuilder<Ticket> store) => Ticket.Plain(store)
        .Index(x => new { x.Status, x.Priority })
        .Index(x => x.Due, new IndexOptions { Descending = true, KeysDescending = true })
        .UniqueIndex(x => new { x.Assignee, x.Due }, name: "Slot")
        .IndexEach(x => x.Tags)
        .Index(x => x.Assignee, Global)
        .IndexEach(x => x.Sprints, Global);

    protected static List<Ticket> Sample(int count) =>
    [
        .. Enumerable.Range(0, count).Select(i => new Ticket($"p{i % 3}", $"t{i:00}")
        {
            Status = (i % 4) switch { 0 => null, 1 => "open", 2 => "done", _ => new string('s', 260) + (i % 8) },
            Priority = i % 5 == 0 ? null : i % 7,
            Assignee = i % 6 == 0 ? null : $"a{i % 4}",
            Due = i % 9 == 0 ? null : new DateOnly(2026, 1, 1).AddDays(i),
            Tags = i % 5 == 1 ? null : [$"t{i % 3}", "all", $"t{i % 2}"],
            Sprints = [i % 4, i % 3],
        }),
    ];

    /// <summary>Every query the indexes of <see cref="All"/> serve returns what the records say.</summary>
    protected async Task AssertQueriesAsync(IReadOnlyList<Ticket> expected, string when)
    {
        var store = Host<Ticket>(All).Store<Ticket>();
        static string Path(Ticket t) => $"{t.Project}/{t.Id}";
        foreach (var partition in expected.Select(t => t.Project).Append("none").Distinct())
        {
            var own = expected.Where(t => t.Project == partition).OrderBy(t => t.Id, StringComparer.Ordinal).ToList();
            var query = store.In(partition).Query();
            Check.Sequence(
                own.OrderBy(t => t.Status is null).ThenBy(t => t.Status, StringComparer.Ordinal).ThenBy(t => t.Priority is null).ThenBy(t => t.Priority).Select(t => t.Id),
                await query.OrderBy(x => new { x.Status, x.Priority }).IdsAsync(), $"{when}: {partition} ordered by Status and Priority.");
            Check.Sequence(own.Where(t => t.Status == "open" && t.Priority > 2).Select(t => t.Id), (await query.Where(x => x.Status == "open" && x.Priority > 2).IdsAsync()).Order(StringComparer.Ordinal), $"{when}: {partition}, open with a priority above 2.");
            Check.Sequence(
                own.OrderBy(t => t.Due is null).ThenByDescending(t => t.Due).ThenByDescending(t => t.Id, StringComparer.Ordinal).Select(t => t.Id),
                await query.OrderByDescending(x => x.Due).IdsAsync(), $"{when}: {partition} by Due descending.");
            Check.Sequence(own.Where(t => t.Tags?.Contains("t1") == true).Select(t => t.Id), await query.Where(x => x.Tags!.Contains("t1")).IdsAsync(), $"{when}: {partition} with the tag t1.");
            foreach (var ticket in own.Where(t => t is { Assignee: not null, Due: not null }))
                Check.Equal(ticket.Id, (await store.In(partition).FindByUniqueAsync("Slot", Key.Of(ticket.Assignee!, ticket.Due!.Value)))?.Value.Id, $"{when}: owner of the slot of {Path(ticket)}.");
        }

        var all = expected.OrderBy(t => t.Project, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        foreach (var assignee in new[] { "a0", "a1", "a2", "a3", null, "nobody" })
            Check.Sequence(all.Where(t => t.Assignee == assignee).Select(Path), await store.QueryAllPartitions().Where(x => x.Assignee == assignee).PathsAsync(), $"{when}: all partitions, assignee {assignee ?? "null"}.");
        for (var sprint = 0; sprint < 4; sprint++)
            Check.Sequence(all.Where(t => t.Sprints!.Contains(sprint)).Select(Path), await store.QueryAllPartitions().Where(x => x.Sprints!.Contains(sprint)).PathsAsync(), $"{when}: all partitions, sprint {sprint}.");
        Check.Sequence(
            all.OrderBy(t => t.Assignee is null).ThenBy(t => t.Assignee, StringComparer.Ordinal).Select(Path),
            await store.QueryAllPartitions().AllowScan().OrderBy(x => x.Assignee).PathsAsync(), $"{when}: all partitions ordered by Assignee.");
    }

    protected async Task<int> ReindexAsync(Action<StoreBuilder<Ticket>>? declare = null)
    {
        var count = -1;
        Exception? error = null;
        var host = Host(
            s => s.AddStore<Ticket>(Table, declare ?? All).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => error = await Check.Capture(async () => count = await c.ReindexAsync<Ticket>()))).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = Env.NewTable());
        await host.MigrateAsync();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return count;
    }

    protected async Task<IReadOnlyList<string>> SnapshotAsync() =>
        [.. (await RawRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}|{string.Join(";", r.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}")];

    protected async Task<List<Ticket>> FillWithoutIndexesAsync(int count)
    {
        var tickets = Sample(count);
        var plain = Host<Ticket>(s => Ticket.Plain(s)).Store<Ticket>();
        foreach (var group in tickets.GroupBy(t => t.Project))
        {
            foreach (var chunk in group.Chunk(50))
                await chunk.Aggregate(plain.In(group.Key).BeginUnitOfWork(), (work, ticket) => work.Add(ticket)).CommitAsync();
        }

        return tickets;
    }

    [StorageFact]
    [Trait("Rule", "G-10")]
    [Trait("Rule", "G-5")]
    public async Task ReindexAsync_fills_indexes_of_every_new_kind_for_records_written_before_them()
    {
        var tickets = await FillWithoutIndexesAsync(60);
        var rowsBefore = (await RawRowsAsync()).Count;
        var indexed = Host<Ticket>(All).Store<Ticket>();

        Check.Equal(60, rowsBefore, "Without indexes there are only the records.");
        Check.Sequence([], await indexed.QueryAllPartitions().Where(x => x.Assignee == "a1").PathsAsync(), "Before ReindexAsync an index knows nothing of records written before it was declared.");
        Check.Sequence([], await indexed.In("p0").Query().Where(x => x.Tags!.Contains("all")).IdsAsync(), "The same for an index over elements.");

        Check.Equal(60, await ReindexAsync(), "ReindexAsync returns the number of records read.");

        await AssertQueriesAsync(tickets, "After ReindexAsync");
        var snapshot = await SnapshotAsync();
        Check.Equal(60, await ReindexAsync(), "Second ReindexAsync.");
        Check.Sequence(snapshot, await SnapshotAsync(), "Running ReindexAsync twice must change nothing (G-5).");
        await Check.ThrowsAsync<UniqueConstraintException>(
            () => indexed.AddAsync(new Ticket(tickets[1].Project, "new") { Assignee = tickets[1].Assignee, Due = tickets[1].Due }),
            "The unique index over two properties is enforced for the old records.");
    }

    [StorageFact]
    [Trait("Rule", "G-10")]
    public async Task Records_keep_working_with_the_new_indexes_after_ReindexAsync()
    {
        var tickets = await FillWithoutIndexesAsync(30);
        await ReindexAsync();
        var store = Host<Ticket>(All).Store<Ticket>();

        // Old records change, go and come back; new ones join them.
        tickets[0] = tickets[0] with { Status = "open", Priority = 6, Assignee = "a1", Tags = ["t1"], Sprints = [3] };
        await store.UpsertAsync(tickets[0]);
        tickets[1] = (await store.In(tickets[1].Project).ModifyAsync(tickets[1].Id, t => t with { Assignee = null, Due = null, Tags = null, Sprints = [] }))!.Value;
        await store.In(tickets[2].Project).DeleteAsync(tickets[2].Id);
        await store.In(tickets[3].Project).DeleteAsync(tickets[3].Id);
        tickets[3] = tickets[3] with { Assignee = "a2", Sprints = [1] };
        await store.AddAsync(tickets[3]);
        tickets.RemoveAt(2);
        tickets.Add(new Ticket("p1", "new") { Status = "open", Priority = 9, Assignee = "a3", Tags = ["t1", "all"], Sprints = [0, 1, 2, 3] });
        await store.AddAsync(tickets[^1]);

        await AssertQueriesAsync(tickets, "After writes to reindexed records");
        var snapshot = await SnapshotAsync();
        Time.Advance(TimeSpan.FromHours(1));
        await ReindexAsync();
        Check.Sequence(snapshot, await SnapshotAsync(), "Completed writes leave nothing for ReindexAsync to correct.");
    }

    [StorageFact]
    [Trait("Rule", "G-10")]
    public async Task Changing_the_properties_of_an_index_needs_ReindexAsync_which_removes_the_old_rows()
    {
        var before = Host<Ticket>(s => Ticket.Plain(s).Index(x => x.Status, name: "Board").IndexEach(x => x.Tags)).Store<Ticket>();
        var tickets = Sample(24);
        foreach (var ticket in tickets)
            await before.AddAsync(ticket);
        static void Changed(StoreBuilder<Ticket> s) => Ticket.Plain(s).Index(x => new { x.Status, x.Priority }, name: "Board");

        Check.Equal(24, await ReindexAsync(Changed), "ReindexAsync with the changed declaration.");

        var after = Host<Ticket>(Changed).Store<Ticket>();
        foreach (var partition in new[] { "p0", "p1", "p2" })
        {
            var own = tickets.Where(t => t.Project == partition).OrderBy(t => t.Id, StringComparer.Ordinal);
            Check.Sequence(
                own.OrderBy(t => t.Status is null).ThenBy(t => t.Status, StringComparer.Ordinal).ThenBy(t => t.Priority is null).ThenBy(t => t.Priority).Select(t => t.Id),
                await after.In(partition).Query().OrderBy(x => new { x.Status, x.Priority }).IdsAsync(), $"{partition} in the order of the changed index.");
        }

        Check.Equal(48, (await RawRowsAsync()).Count, "Rows after ReindexAsync: 24 records and one row each in Board. The rows of the old Board and of the index over Tags, which is no longer declared, are gone.");
    }

    [StorageFact]
    [Trait("Rule", "G-10")]
    [Trait("Rule", "I-17")]
    public async Task ReindexAsync_reports_existing_duplicates_of_a_unique_index_over_two_properties()
    {
        var plain = Host<Ticket>(s => Ticket.Plain(s)).Store<Ticket>();
        var day = new DateOnly(2026, 2, 2);
        await plain.AddAsync(new Ticket("p", "a") { Assignee = "kim", Due = day });
        await plain.AddAsync(new Ticket("p", "b") { Assignee = "kim", Due = day });
        await plain.AddAsync(new Ticket("p", "c") { Assignee = "kim", Due = null });
        await plain.AddAsync(new Ticket("p", "d") { Assignee = "kim", Due = null });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => ReindexAsync(), "Records a and b share the pair; c and d are exempt.");

        Check.Equal("Slot", exception.IndexName, "The index in the exception.");
    }
}

public sealed class IndexMigrationTests_Fake() : IndexMigrationTests(new FakeEnvironment())
{
    private FakeStorage Storage => ((FakeEnvironment)Env).Storage;

    /// <summary>
    /// G-10 with writes while ReindexAsync runs: before each of its calls to storage in turn, another instance that already
    /// knows the indexes changes, deletes and adds records. Whatever the moment, every record is found by what it has.
    /// </summary>
    [StorageTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [Trait("Rule", "G-10")]
    [Trait("Rule", "I-28")]
    public async Task Writes_during_ReindexAsync_at_every_step_leave_indexes_and_records_in_agreement(int group)
    {
        // Six cases share the steps, so that each stays within its time.
        for (var step = group + 1; ; step += 6)
        {
            Assert.True(step < 3000, "ReindexAsync does not end.");
            await using var test = new IndexMigrationTests_Fake();
            if (!await test.ReindexWithWritesAtAsync(step))
                break;
        }
    }

    private async Task<bool> ReindexWithWritesAtAsync(int step)
    {
        var tickets = await FillWithoutIndexesAsync(12);
        var writer = Host<Ticket>(All).Store<Ticket>();
        var hit = false;
        var count = -1;
        Exception? error = null;
        var host = Host(
            s => s.AddStore<Ticket>(Table, All).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => error = await Check.Capture(async () => count = await c.ReindexAsync<Ticket>()))).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = Env.NewTable());
        host.Fake.RunBefore(c => c.Target == Table, WriteAsync, nth: step);
        await host.MigrateAsync();

        var when = $"Writes before call {step} of ReindexAsync ({(hit ? host.Fake.Calls.Where(c => c.Target == Table).ElementAt(step - 1).ToString() : "never reached")})";
        Check.Null(error, $"{when}: ReindexAsync must not fail.");
        await AssertQueriesAsync(tickets, when);

        // Whatever was left over is young; later another ReindexAsync makes the rows exact.
        Time.Advance(TimeSpan.FromHours(1));
        await ReindexAsync();
        await AssertQueriesAsync(tickets, $"{when}, after a second ReindexAsync");
        var snapshot = await SnapshotAsync();
        Time.Advance(TimeSpan.FromHours(1));
        await ReindexAsync();
        Check.Sequence(snapshot, await SnapshotAsync(), $"{when}: a third ReindexAsync changes nothing.");
        var expectedRows = tickets.Sum(t => 1 + 2 + (t is { Assignee: not null, Due: not null } ? 1 : 0) + (t.Tags?.Distinct().Count() ?? 0) + 1 + t.Sprints!.Distinct().Count());
        Check.Equal(expectedRows, Storage.Rows(Table).Count, $"{when}: rows at the end; per record itself, two ordered rows, its slot, its tags, its assignee row and its sprints. Nothing may be left over or missing.");
        return hit;

        async Task WriteAsync()
        {
            hit = true;
            tickets[0] = tickets[0] with { Status = "open", Priority = 6, Assignee = "a1", Due = new DateOnly(2027, 1, 1), Tags = ["t1", "fresh"], Sprints = [3] };
            await writer.UpsertAsync(tickets[0]);
            tickets[4] = (await writer.In(tickets[4].Project).ModifyAsync(tickets[4].Id, t => t with { Assignee = null, Tags = null, Sprints = [] }))!.Value;
            await writer.In(tickets[7].Project).DeleteAsync(tickets[7].Id);
            await writer.In(tickets[8].Project).DeleteAsync(tickets[8].Id);
            tickets[8] = tickets[8] with { Assignee = "a2", Due = new DateOnly(2027, 2, 2), Sprints = [1] };
            await writer.AddAsync(tickets[8]);
            tickets.RemoveAt(7);
            tickets.Add(new Ticket("p1", "new") { Status = "done", Assignee = "a3", Due = new DateOnly(2027, 3, 3), Tags = ["all"], Sprints = [0, 2] });
            await writer.AddAsync(tickets[^1]);
        }
    }
}

public sealed class IndexMigrationTests_FakeWithShortPages() : IndexMigrationTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class IndexMigrationTests_Azurite() : IndexMigrationTests(new AzuriteEnvironment());
