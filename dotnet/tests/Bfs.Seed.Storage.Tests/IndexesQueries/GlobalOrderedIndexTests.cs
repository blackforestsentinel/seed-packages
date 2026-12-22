namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC I-25, Q-20: non-unique indexes across partitions and the queries they serve.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class GlobalOrderedIndexTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly IndexOptions Global = new() { Scope = IndexScope.Global };

    protected TestHost NewHost() => Host<Ticket>(s => Ticket.Plain(s)
        .Index(x => x.Assignee, Global)
        .Index(x => new { x.Status, x.Priority }, Global with { Name = "Board" })
        .Index(x => x.Due, Global with { Descending = true, KeysDescending = true })
        .IndexEach(x => x.Tags, Global));

    private async Task<IStore<Ticket>> FillAsync()
    {
        var store = NewHost().Store<Ticket>();
        await store.AddAsync(new Ticket("p", "a") { Assignee = "kim", Status = "open", Priority = 2, Due = new DateOnly(2026, 3, 1), Tags = ["x", "y"] });
        await store.AddAsync(new Ticket("q", "a") { Assignee = "kim", Status = "open", Priority = 1, Due = new DateOnly(2026, 3, 2), Tags = ["y"] });
        await store.AddAsync(new Ticket("p", "b") { Assignee = "lee", Status = "done", Priority = 1, Due = new DateOnly(2026, 3, 1) });
        await store.AddAsync(new Ticket("r", "c") { Assignee = null, Status = "open", Priority = null, Due = null, Tags = ["x"] });
        await store.AddAsync(new Ticket("o", "d") { Assignee = "kim", Status = null, Priority = 2, Due = new DateOnly(2026, 3, 1) });
        return store;
    }

    [StorageFact]
    [Trait("Rule", "Q-20")]
    public async Task A_condition_on_a_global_index_finds_records_of_all_partitions_without_a_scan()
    {
        var store = await FillAsync();

        var kim = store.QueryAllPartitions().Where(x => x.Assignee == "kim");

        Check.Equal(new QueryPlan(AccessPath.Index, "Assignee", false), kim.Explain(), "The plan of a condition on a property with a global index; no AllowScan is needed.");
        Check.Sequence(["o/d", "p/a", "q/a"], await kim.PathsAsync(), "Records of all partitions with the value, in the order partition, then key.");
        Check.Sequence(["p/b"], await store.QueryAllPartitions().Where(x => x.Assignee == "lee").PathsAsync(), "Another value.");
        Check.Sequence([], await store.QueryAllPartitions().Where(x => x.Assignee == "ann").PathsAsync(), "A value no record has.");
        Check.Sequence(["r/c"], await store.QueryAllPartitions().Where(x => x.Assignee == null).PathsAsync(), "Null is a value of a non-unique index (I-2).");
        Check.Sequence(["o/d", "p/a", "q/a"], await store.QueryAllPartitions().Where(x => x.Assignee!.StartsWith("k")).PathsAsync(), "A prefix.");
        Check.Sequence(["o/d", "p/a", "q/a", "p/b"], await store.QueryAllPartitions().Where(x => x.Assignee!.CompareTo("kim") >= 0).PathsAsync(), "A range over two values comes in index order: value, partition, key.");
        Check.Sequence(["p/a"], await store.QueryAllPartitions().Where(x => x.Assignee == "kim" && x.Priority == 2 && x.Status != null).PathsAsync(), "Further conditions filter the records the index names.");
        Check.Equal(3, await kim.CountAsync(), "CountAsync (Q-15).");
        Check.Equal("o/d", Ticket.Paths([(await kim.FirstOrDefaultAsync())!]).Single(), "FirstOrDefaultAsync returns the first in index order.");
    }

    [StorageFact]
    [Trait("Rule", "Q-20")]
    public async Task Without_a_condition_on_a_global_index_all_partitions_still_need_AllowScan()
    {
        var store = await FillAsync();

        var query = store.QueryAllPartitions().Where(x => x.Priority == 2);

        await Check.ThrowsAsync<ScanNotAllowedException>(() => query.ToListAsync(), "Priority is the second property of Board; no index finds its records without reading everything (Q-6).");
        Check.Sequence(["o/d", "p/a"], await query.AllowScan().PathsAsync(), "With AllowScan the table is read as before.");
        Check.Equal(AccessPath.TableScan, query.AllowScan().Explain().Path, "The plan with AllowScan.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => store.QueryAllPartitions().ToListAsync(), "No condition at all.");
    }

    [StorageFact]
    [Trait("Rule", "Q-20")]
    public async Task A_global_index_is_not_used_within_a_partition()
    {
        var store = await FillAsync();

        var query = store.In("p").Query().Where(x => x.Assignee == "kim");

        Check.Equal(AccessPath.PartitionScan, query.Explain().Path, "The rows of a global index are outside the partition; a query within it reads the partition.");
        Check.Sequence(["a"], await query.IdsAsync(), "The results are right all the same.");
        Check.Throws<NotSupportedException>(() => store.In("p").Query().OrderBy(x => x.Assignee), "Ordering within a partition needs an index of scope Partition.");
    }

    [StorageFact]
    [Trait("Rule", "Q-20")]
    public async Task QueryAllPartitions_can_be_ordered_by_a_global_index()
    {
        var store = await FillAsync();

        var board = store.QueryAllPartitions().AllowScan().OrderBy(x => new { x.Status, x.Priority });

        // Status then Priority, null last in each; ties by partition, then key.
        Check.Sequence(["p/b", "q/a", "p/a", "r/c", "o/d"], await board.PathsAsync(), "All records in the order of the index over two properties.");
        Check.Equal(new QueryPlan(AccessPath.Index, "Board", false), board.Explain(), "The plan of the ordered query.");
        Check.Sequence(["q/a", "p/a", "r/c"], await board.Where(x => x.Status == "open").PathsAsync(), "With equality on the first property.");
        Check.Sequence(["q/a", "p/b", "p/a", "o/d", "r/c"], await store.QueryAllPartitions().AllowScan().OrderByDescending(x => x.Due).PathsAsync(), "Descending by Due with KeysDescending: on one day the greatest partition and key first, null last.");
        Check.Sequence(["o/d", "p/a", "q/a", "p/b", "r/c"], await store.QueryAllPartitions().AllowScan().OrderBy(x => x.Assignee).PathsAsync(), "Ascending by Assignee, null last.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => store.QueryAllPartitions().OrderBy(x => x.Assignee).ToListAsync(), "Reading all records in index order reads the whole table, which needs AllowScan like every such read (Q-6).");
        Check.Sequence(["o/d", "p/a"], Ticket.Paths((await store.QueryAllPartitions().OrderBy(x => x.Assignee).PageAsync(2)).Items), "A page of the ordered query reads only as far as it needs and works without AllowScan.");
        Check.Equal("o/d", Ticket.Paths([(await store.QueryAllPartitions().OrderBy(x => x.Assignee).FirstOrDefaultAsync())!]).Single(), "FirstOrDefaultAsync too.");
        Check.Throws<NotSupportedException>(() => store.QueryAllPartitions().OrderBy(x => x.Priority), "No global index begins with Priority.");
        Check.Throws<NotSupportedException>(() => store.QueryAllPartitions().OrderByDescending(x => x.Assignee), "The index on Assignee is ascending.");
    }

    [StorageFact]
    [Trait("Rule", "Q-20")]
    [Trait("Rule", "Q-9")]
    public async Task Paging_across_partitions_follows_the_global_index()
    {
        var store = NewHost().Store<Ticket>();
        var expected = new List<Ticket>();
        for (var i = 0; i < 30; i++)
        {
            var ticket = new Ticket($"p{i % 4}", $"t{i:00}") { Assignee = (i % 3) switch { 0 => "ann", 1 => new string('b', 220) + (i % 2), _ => null }, Priority = i };
            expected.Add(ticket);
            await store.AddAsync(ticket);
        }

        var ordered = store.QueryAllPartitions().OrderBy(x => x.Assignee);
        var (items, pages) = await ordered.AllPagesAsync(7);
        var (ann, annPages) = await store.QueryAllPartitions().Where(x => x.Assignee == "ann").AllPagesAsync(3);

        var order = expected.OrderBy(t => t.Assignee is null).ThenBy(t => t.Assignee, StringComparer.Ordinal).ThenBy(t => t.Project, StringComparer.Ordinal).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
        Check.Sequence(order.Select(t => $"{t.Project}/{t.Id}"), Ticket.Paths(items), "All pages of 7 in index order: value, partition, key; long values compared in full.");
        Check.Equal(5, pages, "30 records in pages of 7.");
        Check.Sequence(order.Where(t => t.Assignee == "ann").Select(t => $"{t.Project}/{t.Id}"), Ticket.Paths(ann), "The pages of one value.");
        Check.Equal(4, annPages, "10 records in pages of 3.");
    }

    [StorageFact]
    [Trait("Rule", "I-25")]
    public async Task The_index_follows_every_kind_of_write()
    {
        var host = NewHost();
        var store = host.Store<Ticket>();
        Task<List<string>> OfAsync(string? assignee) => store.QueryAllPartitions().Where(x => x.Assignee == assignee).PathsAsync();

        var a = await store.AddAsync(new Ticket("p", "a") { Assignee = "kim", Tags = ["x"] });
        await store.AddAsync(new Ticket("q", "b") { Assignee = "kim" });
        a = await store.ReplaceAsync(a.Value with { Assignee = "lee" }, a.ETag);
        Check.Sequence(["q/b"], await OfAsync("kim"), "ReplaceAsync moved p/a from kim.");
        Check.Sequence(["p/a"], await OfAsync("lee"), "ReplaceAsync moved p/a to lee.");
        await store.In("q").ModifyAsync("b", t => t with { Assignee = null });
        Check.Sequence([], await OfAsync("kim"), "ModifyAsync to null.");
        Check.Sequence(["q/b"], await OfAsync(null), "The record is found under null.");
        await store.UpsertAsync(new Ticket("q", "b") { Assignee = "lee", Tags = ["x", "z"] });
        await store.In("p").BeginUnitOfWork().Upsert(a.Value with { Assignee = "kim" }).Add(new Ticket("p", "c") { Assignee = "lee" }).CommitAsync();
        Check.Sequence(["p/a"], await OfAsync("kim"), "After UpsertAsync and a unit of work: kim.");
        Check.Sequence(["p/c", "q/b"], await OfAsync("lee"), "After UpsertAsync and a unit of work: lee.");
        Check.Sequence(["p/a", "q/b"], await store.QueryAllPartitions().Where(x => x.Tags!.Contains("x")).PathsAsync(), "The global index over elements across partitions (I-22).");
        await store.In("p").DeleteAsync("c");
        await store.In("q").DeleteAsync("b");
        await store.In("p").DeleteAsync("a");

        Check.Sequence([], await OfAsync("lee"), "After deleting everything.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Completed writes leave no row behind: the table is empty after deleting all records.");
    }

    [StorageFact]
    [Trait("Rule", "I-25")]
    public async Task The_rows_live_in_reserved_partitions_of_the_same_table()
    {
        var host = Host<Ticket>(s => Ticket.Plain(s).Index(x => x.Assignee, Global));
        await host.Store<Ticket>().AddAsync(new Ticket("p", "a") { Assignee = "kim" });
        await host.Store<Ticket>().AddAsync(new Ticket("q", "b") { Assignee = "kim" });

        var rows = await RawRowsAsync();

        Check.Equal(2, rows.Count(r => !r.PartitionKey.StartsWith('~')), "Rows outside reserved partitions: the two records.");
        Check.Equal(2, rows.Count(r => r.PartitionKey.StartsWith('~')), "Rows in reserved partitions (K-5): one per record.");
        Check.Equal(1, rows.Where(r => r.PartitionKey.StartsWith('~')).Select(r => r.PartitionKey).Distinct().Count(), "All rows of one index are in one partition, so a value is one range read.");
    }

    [StorageFact]
    [Trait("Rule", "I-26")]
    public async Task A_record_deleted_and_added_again_is_found_once_under_its_new_value_only()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).Index(x => x.Assignee, Global)).Store<Ticket>();
        for (var round = 0; round < 3; round++)
        {
            await store.AddAsync(new Ticket("p", "a") { Assignee = round % 2 == 0 ? "kim" : "lee" });
            Check.Sequence(round % 2 == 0 ? ["p/a"] : [], await store.QueryAllPartitions().Where(x => x.Assignee == "kim").PathsAsync(), $"Round {round}: kim.");
            Check.Sequence(round % 2 == 0 ? [] : ["p/a"], await store.QueryAllPartitions().Where(x => x.Assignee == "lee").PathsAsync(), $"Round {round}: lee.");
            await store.In("p").DeleteAsync("a");
        }

        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing is left of three creations.");
    }

    [StorageFact]
    [Trait("Rule", "I-25")]
    public async Task Keys_and_partitions_of_any_permitted_form_work_with_a_global_index()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).Index(x => x.Assignee, Global)).Store<Ticket>();
        (string Partition, string Id)[] keys = [("p", "a"), ("p)", "a"), ("p", ")a"), ("a|b", "c"), ("a", "b|c"), (new string('p', 150), new string('k', 150)), ("ä ö", "\ud83d\ude00"), ("~x", "y~"), ("p", "a)b")];
        foreach (var (partition, id) in keys)
            await store.AddAsync(new Ticket(partition, id) { Assignee = "same" });

        var found = await store.QueryAllPartitions().Where(x => x.Assignee == "same").PathsAsync();

        Check.Sequence(keys.Select(k => $"{k.Partition}/{k.Id}").Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal), "Every record is found exactly once; keys that look alike when joined do not collide (K-2).");
        foreach (var (partition, id) in keys)
            await store.In(partition).DeleteAsync(id);
        Check.Equal(0, (await RawRowsAsync()).Count, "All rows are removed with their records.");
    }
}

public sealed class GlobalOrderedIndexTests_Fake() : GlobalOrderedIndexTests(new FakeEnvironment());

public sealed class GlobalOrderedIndexTests_FakeWithShortPages() : GlobalOrderedIndexTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class GlobalOrderedIndexTests_Azurite() : GlobalOrderedIndexTests(new AzuriteEnvironment());
