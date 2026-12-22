namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC I-22 to I-24, Q-19: an index with one entry per element of a collection property.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class ElementIndexTests(StorageEnvironment environment) : StorageTest(environment)
{
    private TestHost NewHost() => Host<Ticket>(s => Ticket.Plain(s).IndexEach(x => x.Tags).IndexEach(x => x.Sprints));

    [StorageFact]
    [Trait("Rule", "I-22")]
    [Trait("Rule", "Q-19")]
    public async Task Contains_on_the_collection_finds_the_records_with_the_element_through_the_index()
    {
        var store = NewHost().Store<Ticket>();
        await store.AddAsync(new Ticket("p", "a") { Tags = ["bug", "ui"], Sprints = [1, 2] });
        await store.AddAsync(new Ticket("p", "b") { Tags = ["ui"], Sprints = [2, -3] });
        await store.AddAsync(new Ticket("p", "c") { Tags = [], Sprints = null });
        await store.AddAsync(new Ticket("p", "d") { Tags = null, Sprints = [] });
        await store.AddAsync(new Ticket("q", "e") { Tags = ["ui"], Sprints = [2] });
        var tickets = store.In("p");

        var ui = tickets.Query().Where(x => x.Tags!.Contains("ui"));

        Check.Equal(new QueryPlan(AccessPath.Index, "Tags", false), ui.Explain(), "Contains with a value on a property with IndexEach uses its index; the name defaults to the property name.");
        Check.Sequence(["a", "b"], await ui.IdsAsync(), "Records of partition p with the tag ui, in key order.");
        Check.Sequence(["a"], await tickets.Query().Where(x => x.Tags!.Contains("bug")).IdsAsync(), "One record has the tag bug.");
        Check.Sequence([], await tickets.Query().Where(x => x.Tags!.Contains("none")).IdsAsync(), "No record has the tag.");
        Check.Sequence([], await tickets.Query().Where(x => x.Tags!.Contains("UI")).IdsAsync(), "Elements are case-sensitive like all values.");
        Check.Sequence(["a", "b"], await tickets.Query().Where(x => x.Sprints!.Contains(2)).IdsAsync(), "An index over the elements of an int array.");
        Check.Sequence(["b"], await tickets.Query().Where(x => x.Sprints!.Contains(-3)).IdsAsync(), "A negative element.");
        Check.Sequence(["a"], await tickets.Query().Where(x => x.Tags!.Contains("ui") && x.Sprints!.Contains(1)).IdsAsync(), "Two element conditions: one index reads, the other condition filters.");
        Check.Equal(2, await ui.CountAsync(), "CountAsync over the element index (Q-15).");
        Check.Equal("a", (await ui.FirstOrDefaultAsync())?.Value.Id, "FirstOrDefaultAsync over the element index.");
    }

    [StorageFact]
    [Trait("Rule", "I-22")]
    public async Task Equal_elements_count_once_and_null_elements_not_at_all()
    {
        var host = NewHost();
        var store = host.Store<Ticket>();

        await store.AddAsync(new Ticket("p", "a") { Tags = ["x", "x", "y", null!, "x"] });

        Check.Sequence(["a"], await store.In("p").Query().Where(x => x.Tags!.Contains("x")).IdsAsync(), "A record with the element three times is found once.");
        Check.Equal(3, (await RawRowsAsync()).Count, "Rows: the record and one index row each for x and y; none for null and repeated elements.");
        Check.Sequence(["x", "x", "y", null, "x"], (await store.In("p").GetAsync("a"))!.Value.Tags!, "The record keeps its list as it was written.");
    }

    [StorageFact]
    [Trait("Rule", "I-24")]
    public async Task The_entries_follow_the_collection_through_every_kind_of_write()
    {
        var host = NewHost();
        var store = host.Store<Ticket>();
        var tickets = store.In("p");
        Task<List<string>> WithAsync(string tag) => tickets.Query().Where(x => x.Tags!.Contains(tag)).IdsAsync();
        async Task<int> IndexRowsAsync() => (await RawRowsAsync()).Count - await tickets.Query().CountAsync();

        var a = await store.AddAsync(new Ticket("p", "a") { Tags = ["x", "y"] });
        await store.AddAsync(new Ticket("p", "b") { Tags = ["y"] });
        a = await store.ReplaceAsync(a.Value with { Tags = ["y", "z"] }, a.ETag);
        Check.Sequence([], await WithAsync("x"), "ReplaceAsync removed x.");
        Check.Sequence(["a", "b"], await WithAsync("y"), "y stayed.");
        Check.Sequence(["a"], await WithAsync("z"), "ReplaceAsync added z.");
        Check.Equal(3, await IndexRowsAsync(), "Index rows: a/y, a/z, b/y.");

        await tickets.ModifyAsync("a", t => t with { Tags = ["z", "y"] });
        Check.Equal(3, await IndexRowsAsync(), "Another order of the same elements changes no entry.");
        await store.UpsertAsync(new Ticket("p", "b") { Tags = null });
        Check.Sequence(["a"], await WithAsync("y"), "UpsertAsync with null removed all entries of b.");
        await tickets.BeginUnitOfWork().Upsert(new Ticket("p", "b") { Tags = ["x"] }).Add(new Ticket("p", "c") { Tags = ["x", "y"] }).Delete<Ticket>("a").CommitAsync();
        Check.Sequence(["b", "c"], await WithAsync("x"), "After a unit of work: x.");
        Check.Sequence(["c"], await WithAsync("y"), "After a unit of work: y.");
        Check.Sequence([], await WithAsync("z"), "After a unit of work: z went with a.");
        await tickets.DeleteAsync("c");
        await tickets.DeleteAsync("b");
        Check.Equal(0, (await RawRowsAsync()).Count, "Deleting the records removes their entries: the table is empty (I-1).");
    }

    [StorageFact]
    [Trait("Rule", "I-23")]
    public async Task A_record_may_have_40_distinct_elements_and_not_41()
    {
        var store = NewHost().Store<Ticket>();
        List<string> forty = [.. Enumerable.Range(0, 40).Select(i => $"t{i:00}")];

        await store.AddAsync(new Ticket("p", "a") { Tags = [.. forty, .. forty] });
        var exception = await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Ticket("p", "b") { Tags = [.. forty, "one-more"] }), "41 distinct elements.");

        Check.Contains("Tags", exception.Message, "The message names the index.");
        Check.Contains("40", exception.Message, "The message names the limit.");
        Check.Null(await store.In("p").GetAsync("b"), "Nothing is written.");
        Check.Sequence(["a"], await store.In("p").Query().Where(x => x.Tags!.Contains("t39")).IdsAsync(), "The record with 40 distinct elements, each twice, is stored and found by the last of them.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("p").ModifyAsync("a", t => t with { Tags = [.. forty, "one-more"] }), "ModifyAsync to 41 distinct elements.");
        Check.Equal(40, (await store.In("p").GetAsync("a"))!.Value.Tags!.Distinct().Count(), "The record is unchanged after the failed ModifyAsync.");
    }

    [StorageFact]
    [Trait("Rule", "I-24")]
    [Trait("Rule", "U-3")]
    public async Task The_entries_count_towards_the_100_operations_of_a_unit_of_work()
    {
        var store = NewHost().Store<Ticket>();
        var tickets = store.In("p");
        List<string> Tags(int count, string prefix) => [.. Enumerable.Range(0, count).Select(i => $"{prefix}{i}")];

        // U-3: at most 100 row operations including index rows. Three records with 32 entries each are 99.
        await tickets.BeginUnitOfWork().Add(new Ticket("p", "a") { Tags = Tags(32, "a") }).Add(new Ticket("p", "b") { Tags = Tags(32, "b") }).Add(new Ticket("p", "c") { Tags = Tags(32, "c") }).CommitAsync();
        Check.Equal(3, await tickets.Query().CountAsync(), "99 operations fit into one unit of work.");

        await Check.ThrowsAsync<UnitOfWorkTooLargeException>(
            () => tickets.BeginUnitOfWork().Add(new Ticket("p", "d") { Tags = Tags(33, "d") }).Add(new Ticket("p", "e") { Tags = Tags(33, "e") }).Add(new Ticket("p", "f") { Tags = Tags(32, "f") }).CommitAsync(),
            "Three records with 33, 33 and 32 entries are 101 operations.");
        Check.Equal(3, await tickets.Query().CountAsync(), "Nothing of the unit of work that was too large is written.");
        Check.Sequence([], await tickets.Query().Where(x => x.Tags!.Contains("d0")).IdsAsync(), "No entry of it either.");
    }

    [StorageFact]
    [Trait("Rule", "I-22")]
    public async Task Long_and_unusual_elements_are_found_exactly()
    {
        var store = NewHost().Store<Ticket>();
        var (longA, longB) = (new string('e', 400) + "a", new string('e', 400) + "b");
        string[] unusual = ["", " ", "a'b", "a,b", "ä", "\ud83d\ude00", "a|b", "~", "a;b"];
        await store.AddAsync(new Ticket("p", "a") { Tags = [longA, .. unusual] });
        await store.AddAsync(new Ticket("p", "b") { Tags = [longB] });
        var tickets = store.In("p");

        Check.Sequence(["a"], await tickets.Query().Where(x => x.Tags!.Contains(longA)).IdsAsync(), "An element of 401 characters; the index may store a prefix, the result is exact.");
        Check.Sequence(["b"], await tickets.Query().Where(x => x.Tags!.Contains(longB)).IdsAsync(), "Another element with the same first 400 characters.");
        foreach (var element in unusual)
            Check.Sequence(["a"], await tickets.Query().Where(x => x.Tags!.Contains(element)).IdsAsync(), $"The element '{element}'.");
        Check.Sequence([], await tickets.Query().Where(x => x.Tags!.Contains("a")).IdsAsync(), "A prefix of an element is not the element.");
    }

    [StorageFact]
    [Trait("Rule", "Q-19")]
    [Trait("Rule", "Q-9")]
    public async Task Paging_over_the_records_with_an_element_returns_each_once()
    {
        var store = NewHost().Store<Ticket>();
        for (var i = 0; i < 25; i++)
            await store.AddAsync(new Ticket("p", $"t{i:00}") { Tags = i % 2 == 0 ? ["even", "all"] : ["odd", "all"], Priority = i });

        var (items, pages) = await store.In("p").Query().Where(x => x.Tags!.Contains("even")).AllPagesAsync(4);

        Check.Sequence(Enumerable.Range(0, 25).Where(i => i % 2 == 0).Select(i => $"t{i:00}"), Ticket.Ids(items), "The 13 records with the tag in key order.");
        Check.Equal(4, pages, "13 records in pages of 4: three full pages and one of 1 (Q-9).");
    }

    [StorageFact]
    [Trait("Rule", "Q-19")]
    public async Task Without_an_element_index_Contains_on_a_collection_needs_client_evaluation()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).IndexEach(x => x.Tags)).Store<Ticket>();
        await store.AddAsync(new Ticket("p", "a") { Tags = ["x"], Sprints = [1] });
        var tickets = store.In("p");

        // Q-3: without an index over its elements, a condition on a collection is one the library cannot plan.
        await Check.ThrowsAsync<NotSupportedException>(() => tickets.Query().Where(x => x.Sprints!.Contains(1)).ToListAsync(), "Sprints has no index over its elements here.");
        Check.Sequence(["a"], await tickets.Query().Where(x => x.Sprints!.Contains(1)).AllowClientEvaluation().IdsAsync(), "With AllowClientEvaluation it works as before.");
        Check.Sequence([], await tickets.Query().Where(x => !x.Tags!.Contains("x")).IdsAsync(), "A negated element condition is evaluated on the records of the partition.");
        Check.Equal(AccessPath.PartitionScan, tickets.Query().Where(x => !x.Tags!.Contains("x")).Explain().Path, "An index cannot find the records without an element.");
        Check.Throws<NotSupportedException>(() => tickets.Query().OrderBy(x => x.Tags), "An index over elements has no order of records.");
    }
}

public sealed class ElementIndexTests_Fake() : ElementIndexTests(new FakeEnvironment());

public sealed class ElementIndexTests_FakeWithShortPages() : ElementIndexTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class ElementIndexTests_Azurite() : ElementIndexTests(new AzuriteEnvironment());
