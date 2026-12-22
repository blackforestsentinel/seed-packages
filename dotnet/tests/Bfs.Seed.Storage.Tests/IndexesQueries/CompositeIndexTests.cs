namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC I-17 to I-21, Q-18: indexes over several properties, unique and not, and the order of ties.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class CompositeIndexTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly Ticket[] Sample =
    [
        new("p", "a") { Status = "open", Priority = 2 },
        new("p", "b") { Status = "open", Priority = 1 },
        new("p", "c") { Status = "done", Priority = 3 },
        new("p", "d") { Status = "open", Priority = null },
        new("p", "e") { Status = null, Priority = 1 },
        new("p", "f") { Status = "open", Priority = 2 },
        new("p", "g") { Status = null, Priority = null },
        new("p", "h") { Status = "open", Priority = -7 },
        new("p", "i") { Status = "", Priority = 0 },
        new("q", "z") { Status = "open", Priority = 2 },
    ];

    private async Task<IPartition<Ticket>> FillAsync(Action<StoreBuilder<Ticket>> indexes)
    {
        var store = Host<Ticket>(s => indexes(Ticket.Plain(s))).Store<Ticket>();
        foreach (var ticket in Sample)
            await store.AddAsync(ticket);
        return store.In("p");
    }

    [StorageFact]
    [Trait("Rule", "I-18")]
    [Trait("Rule", "Q-18")]
    public async Task An_index_over_two_properties_orders_by_the_first_then_the_second_then_the_key()
    {
        var tickets = await FillAsync(s => s.Index(x => new { x.Status, x.Priority }));

        var ordered = tickets.Query().OrderBy(x => new { x.Status, x.Priority });

        // K-4 per property: "" < "done" < "open", numbers by value, null last in each property; ties (a, f) in key order.
        Check.Sequence(["i", "c", "h", "b", "a", "f", "d", "e", "g"], await ordered.IdsAsync(), "Order by Status, then Priority, then key.");
        Check.Equal(new QueryPlan(AccessPath.Index, "Status_Priority", false), ordered.Explain(), "The default name joins the property names with _.");
        Check.Sequence(["i", "c", "h", "b", "a", "f", "d", "e", "g"], await tickets.Query().OrderBy(x => x.Status).IdsAsync(), "OrderBy on the first property alone uses the same index, so ties come in the order of the second.");
    }

    [StorageFact]
    [Trait("Rule", "I-18")]
    [Trait("Rule", "Q-18")]
    public async Task A_descending_index_over_two_properties_reverses_both_and_keeps_null_last()
    {
        var tickets = await FillAsync(s => s.Index(x => new { x.Status, x.Priority }, descending: true));

        var ordered = tickets.Query().OrderByDescending(x => new { x.Status, x.Priority });

        Check.Sequence(["a", "f", "b", "h", "d", "c", "i", "e", "g"], await ordered.IdsAsync(), "Both properties descending, null last in each (Q-5), ties in ascending key order.");
        Check.Throws<NotSupportedException>(() => tickets.Query().OrderBy(x => new { x.Status, x.Priority }), "The index is descending, so there is none for ascending order.");
    }

    [StorageFact]
    [Trait("Rule", "I-19")]
    public async Task Equality_on_the_first_property_and_a_range_on_the_second_reads_only_that_part_of_the_index()
    {
        var tickets = await FillAsync(s => s.Index(x => new { x.Status, x.Priority }));

        var query = tickets.Query().Where(x => x.Status == "open" && x.Priority >= 1 && x.Priority < 3);

        Check.Equal(new QueryPlan(AccessPath.Index, "Status_Priority", false), query.Explain(), "Plan of equality on the first and a range on the second property.");
        Check.Sequence(["a", "b", "f"], (await query.IdsAsync()).Order(), "open with priority 1 or 2.");
        Check.Sequence(["b", "a", "f"], await query.OrderBy(x => new { x.Status, x.Priority }).IdsAsync(), "The same in index order.");
        Check.Sequence(["a", "b", "d", "f", "h"], (await tickets.Query().Where(x => x.Status == "open").IdsAsync()).Order(), "Equality on the first property alone, null priority included (I-2).");
        Check.Sequence(["d"], await tickets.Query().Where(x => x.Status == "open" && x.Priority == null).IdsAsync(), "Null in the second property.");
        Check.Sequence(["e"], await tickets.Query().Where(x => x.Status == null && x.Priority == 1).IdsAsync(), "Null in the first property.");
        Check.Sequence(["c", "i"], (await tickets.Query().Where(x => x.Status != null && x.Status.CompareTo("open") < 0).IdsAsync()).Order(), "A range on the first property.");
        Check.Sequence(["c", "e", "g", "i"], (await tickets.Query().Where(x => string.CompareOrdinal(x.Status, "open") < 0).IdsAsync()).Order(), "For string.CompareOrdinal null is below every string (Q-2).");
        Check.Sequence(["a", "b", "d", "f", "h"], (await tickets.Query().Where(x => x.Status!.StartsWith("op")).IdsAsync()).Order(), "A prefix of the first property.");
        Check.Sequence(["h"], await tickets.Query().Where(x => x.Status == "open" && x.Priority < 0).IdsAsync(), "Negative numbers order before positive ones.");
        Check.Sequence([], await tickets.Query().Where(x => x.Status == "open" && x.Priority > 2).IdsAsync(), "No match.");
    }

    [StorageFact]
    [Trait("Rule", "I-19")]
    public async Task A_condition_on_the_second_property_alone_does_not_use_the_index()
    {
        var tickets = await FillAsync(s => s.Index(x => new { x.Status, x.Priority }));

        var query = tickets.Query().Where(x => x.Priority == 2);

        Check.Equal(AccessPath.PartitionScan, query.Explain().Path, "The index is ordered by Status first, so a condition on Priority alone cannot use it.");
        Check.Sequence(["a", "f"], await query.IdsAsync(), "The results are right all the same.");
        Check.Throws<NotSupportedException>(() => tickets.Query().OrderBy(x => x.Priority), "No index begins with Priority.");
        Check.Throws<NotSupportedException>(() => tickets.Query().OrderBy(x => new { x.Priority, x.Status }), "The properties are in another order than in the index.");
    }

    [StorageFact]
    [Trait("Rule", "I-18")]
    public async Task The_index_rows_follow_every_kind_of_write()
    {
        var host = Host<Ticket>(s => Ticket.Plain(s).Index(x => new { x.Status, x.Priority }));
        var store = host.Store<Ticket>();
        var tickets = store.In("p");
        Task<List<string>> OpenAsync() => tickets.Query().Where(x => x.Status == "open").OrderBy(x => new { x.Status, x.Priority }).IdsAsync();

        var a = await store.AddAsync(new Ticket("p", "a") { Status = "open", Priority = 5 });
        await store.AddAsync(new Ticket("p", "b") { Status = "open", Priority = 3 });
        Check.Sequence(["b", "a"], await OpenAsync(), "After two adds.");
        a = await store.ReplaceAsync(a.Value with { Priority = 1 }, a.ETag);
        Check.Sequence(["a", "b"], await OpenAsync(), "After changing the second property only.");
        await tickets.ModifyAsync("b", t => t with { Status = "done" });
        Check.Sequence(["a"], await OpenAsync(), "After changing the first property.");
        await tickets.BeginUnitOfWork().Upsert(new Ticket("p", "b") { Status = "open", Priority = 0 }).Add(new Ticket("p", "c") { Status = "open" }).Delete<Ticket>("a").CommitAsync();
        Check.Sequence(["b", "c"], await OpenAsync(), "After a unit of work that changes, adds and deletes.");
        await tickets.DeleteAsync("b");
        Check.Sequence(["c"], await OpenAsync(), "After a delete.");

        var rows = (await RawRowsAsync()).Count(r => r.PartitionKey == "p");
        Check.Equal(2, rows, "Rows in the partition: record c and its one index row. Rows of old values must be gone (I-1).");
    }

    [StorageFact]
    [Trait("Rule", "I-20")]
    public async Task Long_values_in_an_index_over_two_properties_are_found_and_ordered()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).Index(x => new { x.Status, x.Assignee })).Store<Ticket>();
        var tickets = store.In("p");
        var (longA, longB) = (new string('s', 300) + "a", new string('s', 300) + "b");
        await store.AddAsync(new Ticket("p", "1") { Status = longB, Assignee = "x" });
        await store.AddAsync(new Ticket("p", "2") { Status = longA, Assignee = "y" });
        await store.AddAsync(new Ticket("p", "3") { Status = longA, Assignee = "x" });
        await store.AddAsync(new Ticket("p", "4") { Status = "s", Assignee = new string('n', 400) + "b" });
        await store.AddAsync(new Ticket("p", "5") { Status = "s", Assignee = new string('n', 400) + "a" });

        Check.Sequence(["2", "3"], (await tickets.Query().Where(x => x.Status == longA).IdsAsync()).Order(), "Equality on a first value of 301 characters; the index may store a prefix (I-3).");
        Check.Sequence(["3"], await tickets.Query().Where(x => x.Status == longA && x.Assignee == "x").IdsAsync(), "Equality on both with a long first value.");
        Check.Sequence(["5"], await tickets.Query().Where(x => x.Status == "s" && x.Assignee == new string('n', 400) + "a").IdsAsync(), "Equality on a long second value.");
        Check.Sequence(["5", "4", "3", "2", "1"], await tickets.Query().OrderBy(x => new { x.Status, x.Assignee }).IdsAsync(), "Order by both properties compares the whole values, not the stored prefixes.");
    }

    [StorageFact]
    [Trait("Rule", "Q-18")]
    [Trait("Rule", "Q-9")]
    public async Task Paging_through_an_index_over_two_properties_returns_every_record_once_in_order()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).Index(x => new { x.Status, x.Priority })).Store<Ticket>();
        var expected = new List<Ticket>();
        for (var i = 0; i < 40; i++)
        {
            var ticket = new Ticket("p", $"t{i:00}") { Status = (i % 4) switch { 0 => "a", 1 => "b", 2 => null, _ => new string('c', 250) + (i % 8) }, Priority = i % 3 == 0 ? null : i % 5 };
            expected.Add(ticket);
            await store.AddAsync(ticket);
        }

        var query = store.In("p").Query().OrderBy(x => new { x.Status, x.Priority });
        var (items, pages) = await query.AllPagesAsync(7);

        var order = expected.OrderBy(t => t.Status is null).ThenBy(t => t.Status, StringComparer.Ordinal).ThenBy(t => t.Priority is null).ThenBy(t => t.Priority).ThenBy(t => t.Id, StringComparer.Ordinal).Select(t => t.Id);
        Check.Sequence(order, Ticket.Ids(items), "All pages of 7 in the order of the index.");
        Check.Equal(6, pages, "40 records in pages of 7: five full pages and one of 5 (Q-9).");
    }

    [StorageFact]
    [Trait("Rule", "Q-18")]
    public async Task With_KeysDescending_ties_come_in_descending_key_order()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s)
            .Index(x => x.Due, new IndexOptions { Descending = true, KeysDescending = true })
            .Index(x => x.Status, new IndexOptions { Name = "StatusKeysDown", KeysDescending = true })).Store<Ticket>();
        var (monday, tuesday) = (new DateOnly(2026, 3, 2), new DateOnly(2026, 3, 3));
        foreach (var (id, due, status) in new[] { ("a1", monday, "x"), ("a10", monday, "x"), ("a2", tuesday, "x"), ("b", monday, "y"), ("B", tuesday, null), ("0", monday, "x") })
            await store.AddAsync(new Ticket("p", id) { Due = due, Status = status });
        await store.AddAsync(new Ticket("p", "n") { Due = null, Status = "x" });
        await store.AddAsync(new Ticket("p", "m") { Due = null, Status = "y" });
        var tickets = store.In("p");

        // K-4: keys order ordinally: "0" < "B" < "a1" < "a10" < "a2" < "b" < "m" < "n"; here reversed within one value.
        Check.Sequence(["a2", "B", "b", "a10", "a1", "0", "n", "m"], await tickets.Query().OrderByDescending(x => x.Due).IdsAsync(), "Newest day first, on one day the greatest key first, null last.");
        Check.Sequence(["n", "a2", "a10", "a1", "0", "m", "b", "B"], await tickets.Query().OrderBy(x => x.Status).IdsAsync(), "Ascending values with descending keys.");
        Check.Sequence(["b", "a10", "a1", "0"], await tickets.Query().Where(x => x.Due == monday).OrderByDescending(x => x.Due).IdsAsync(), "One value, keys descending.");
        Check.Sequence(["0", "a1", "a10", "b"], (await tickets.Query().Where(x => x.Due == monday).IdsAsync()).Order(StringComparer.Ordinal), "Without OrderBy the same records.");
    }

    [StorageFact]
    [Trait("Rule", "Q-18")]
    [Trait("Rule", "Q-9")]
    public async Task Paging_with_KeysDescending_is_stable_while_records_come_and_go()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).Index(x => x.Priority, new IndexOptions { KeysDescending = true })).Store<Ticket>();
        var tickets = store.In("p");
        for (var i = 0; i < 12; i++)
            await store.AddAsync(new Ticket("p", $"k{i:00}") { Priority = i / 6 });
        var query = tickets.Query().OrderBy(x => x.Priority);

        var first = await query.PageAsync(4);
        Check.Sequence(["k05", "k04", "k03", "k02"], Ticket.Ids(first.Items), "First page: priority 0, greatest key first.");
        await tickets.DeleteAsync("k02");
        await tickets.DeleteAsync("k01");
        await store.AddAsync(new Ticket("p", "k05x") { Priority = 0 });
        await store.AddAsync(new Ticket("p", "k00a") { Priority = 0 });
        var second = await query.PageAsync(4, first.Cursor);

        // k01 was deleted, k05x lies before the cursor, k00a behind it.
        Check.Sequence(["k00a", "k00", "k11", "k10"], Ticket.Ids(second.Items), "Second page goes on behind the last record of the first, also after that one was deleted (Q-9).");
        var rest = await query.PageAsync(10, second.Cursor);
        Check.Sequence(["k09", "k08", "k07", "k06"], Ticket.Ids(rest.Items), "Last page.");
        Check.Null(rest.Cursor, "Nothing follows the last page.");
    }

    [StorageFact]
    [Trait("Rule", "Q-18")]
    [Trait("Rule", "K-4")]
    public async Task Keys_of_any_permitted_form_order_descending()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).Index(x => x.Status, new IndexOptions { KeysDescending = true })).Store<Ticket>();
        // The service allows keys of 1,024 characters, Azurite only 512.
        var longest = Env is FakeEnvironment ? 1024 : 300;
        string[] ordered = ["a", "ab", "A", "Z", "z", "0", "-1", "a.b", "a_b", "a@b", "a-b", "10", "9", new string('k', longest), new string('k', longest - 1) + "j"];
        string[] others = ["a ", " a", "ä", "z~", "~", "a,b", "a|b", "a;b", "a}b", "a=b", "\ud83d\ude00", "é", "a/b", "a%2Fb", "line\nbreak"];
        foreach (var id in ordered.Concat(others))
            await store.AddAsync(new Ticket("p", id) { Status = "same" });
        var query = store.In("p").Query().OrderBy(x => x.Status);

        var actual = await query.IdsAsync();

        // K-4 defines the order of keys from the characters of K-3; that of other keys is stable but undefined.
        Check.Sequence(ordered.OrderDescending(StringComparer.Ordinal), actual.Where(ordered.Contains), "All records have the same value, so they come in descending ordinal key order, whatever length the key has.");
        Check.Sequence(ordered.Concat(others).Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal), "Every key is returned exactly once, whatever characters it has (K-2).");
        Check.Sequence(actual, Ticket.Ids((await query.AllPagesAsync(4)).Items), "Paging returns the same order.");
    }

    [StorageFact]
    [Trait("Rule", "I-17")]
    public async Task A_unique_index_over_two_properties_rejects_the_same_pair_only()
    {
        var host = Host<Ticket>(s => Ticket.Plain(s).UniqueIndex(x => new { x.Assignee, x.Due }));
        var store = host.Store<Ticket>();
        var day = new DateOnly(2026, 5, 1);
        var first = await store.AddAsync(new Ticket("p", "a") { Assignee = "kim", Due = day });

        var exception = await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Ticket("p", "b") { Assignee = "kim", Due = day }), "The pair (kim, 1 May) is taken in partition p.");
        Check.Equal("Assignee_Due", exception.IndexName, "The default name joins the property names.");
        await store.AddAsync(new Ticket("p", "c") { Assignee = "kim", Due = day.AddDays(1) });
        await store.AddAsync(new Ticket("p", "d") { Assignee = "lee", Due = day });
        await store.AddAsync(new Ticket("q", "a") { Assignee = "kim", Due = day });
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.In("p").ModifyAsync("c", t => t with { Due = day }), "Changing one property so that the pair is taken.");
        await Check.ThrowsAsync<UniqueConstraintException>(
            () => store.In("p").BeginUnitOfWork().Add(new Ticket("p", "e") { Assignee = "ann", Due = day }).Add(new Ticket("p", "f") { Assignee = "ann", Due = day }).CommitAsync(),
            "Two records of one unit of work with the same pair.");
        Check.Null(await store.In("p").GetAsync("e"), "Nothing of the failed unit of work is written.");

        await store.ReplaceAsync(first.Value with { Due = day.AddDays(7) }, first.ETag);
        await store.AddAsync(new Ticket("p", "b") { Assignee = "kim", Due = day });
        Check.Equal("b", (await store.In("p").FindByUniqueAsync("Assignee_Due", Key.Of("kim", day)))?.Value.Id, "Changing a property frees the old pair at once (I-9).");
    }

    [StorageFact]
    [Trait("Rule", "I-17")]
    public async Task A_record_with_null_in_one_property_is_exempt_from_a_unique_index_over_two()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).UniqueIndex(x => new { x.Assignee, x.Due })).Store<Ticket>();
        var day = new DateOnly(2026, 5, 1);

        await store.AddAsync(new Ticket("p", "a") { Assignee = "kim", Due = null });
        await store.AddAsync(new Ticket("p", "b") { Assignee = "kim", Due = null });
        await store.AddAsync(new Ticket("p", "c") { Assignee = null, Due = day });
        await store.AddAsync(new Ticket("p", "d") { Assignee = null, Due = day });
        await store.AddAsync(new Ticket("p", "e"));
        await store.AddAsync(new Ticket("p", "f"));

        Check.Equal(6, await store.In("p").Query().CountAsync(), "Records with null in one or both properties never conflict.");
        Check.Equal(6, (await RawRowsAsync()).Count, "Exempt records have no row in the unique index: only the six records are stored.");
        await store.In("p").ModifyAsync("a", t => t with { Due = day });
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.In("p").ModifyAsync("b", t => t with { Due = day }), "Once both properties have a value the pair counts.");
    }

    [StorageFact]
    [Trait("Rule", "I-21")]
    public async Task FindByUnique_takes_the_values_of_an_index_over_two_properties_as_a_Key()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).UniqueIndex(x => new { x.Assignee, x.Priority }, name: "Slot")).Store<Ticket>();
        await store.AddAsync(new Ticket("p", "a") { Assignee = "kim", Priority = 1 });
        await store.AddAsync(new Ticket("p", "b") { Assignee = "kim,1", Priority = 2 });
        await store.AddAsync(new Ticket("p", "c") { Assignee = "kim", Priority = 12 });
        var tickets = store.In("p");

        Check.Equal("a", (await tickets.FindByUniqueAsync("Slot", Key.Of("kim", 1)))?.Value.Id, "Both values as Key.Of.");
        Check.Equal("b", (await tickets.FindByUniqueAsync("Slot", Key.Of("kim,1", 2)))?.Value.Id, "A value with the character that separates the values in storage.");
        Check.Null(await tickets.FindByUniqueAsync("Slot", Key.Of("kim,1", 1)), "No record has this pair; values cannot run into each other.");
        Check.Null(await tickets.FindByUniqueAsync("Slot", Key.Of("kim", 3)), "No record has this pair.");
        Check.Null(await store.In("q").FindByUniqueAsync("Slot", Key.Of("kim", 1)), "Another partition.");
        await Check.ThrowsAsync<ArgumentException>(() => tickets.FindByUniqueAsync("Slot", "kim"), "A single value for an index over two properties.");
        await Check.ThrowsAsync<ArgumentException>(() => tickets.FindByUniqueAsync("Slot", Key.Of("kim", 1, 2)), "Three values for two properties.");
        await Check.ThrowsAsync<ArgumentException>(() => tickets.FindByUniqueAsync("Slot", Key.Of("kim", "1")), "A string for the int property.");
    }

    [StorageFact]
    [Trait("Rule", "I-17")]
    [Trait("Rule", "Q-7")]
    public async Task Equality_on_all_properties_of_a_unique_index_reads_one_row()
    {
        var tickets = await FillUniqueAsync();

        var both = tickets.Query().Where(x => x.Assignee == "kim" && x.Priority == 2);
        var one = tickets.Query().Where(x => x.Assignee == "kim");

        Check.Equal(new QueryPlan(AccessPath.Index, "Assignee_Priority", false), both.Explain(), "Equality on both properties uses the unique index.");
        Check.Sequence(["b"], await both.IdsAsync(), "The record with the pair.");
        Check.Equal(AccessPath.PartitionScan, one.Explain().Path, "A unique index has one row per pair and no order, so one property alone cannot use it.");
        Check.Sequence(["a", "b"], await one.IdsAsync(), "The results are right all the same.");
        Check.Sequence([], await tickets.Query().Where(x => x.Assignee == "kim" && x.Priority == 9).IdsAsync(), "No record with the pair.");

        async Task<IPartition<Ticket>> FillUniqueAsync()
        {
            var store = Host<Ticket>(s => Ticket.Plain(s).UniqueIndex(x => new { x.Assignee, x.Priority })).Store<Ticket>();
            await store.AddAsync(new Ticket("p", "a") { Assignee = "kim", Priority = 1 });
            await store.AddAsync(new Ticket("p", "b") { Assignee = "kim", Priority = 2 });
            await store.AddAsync(new Ticket("p", "c") { Assignee = "lee", Priority = 2 });
            return store.In("p");
        }
    }

    [StorageFact]
    [Trait("Rule", "I-17")]
    [Trait("Rule", "I-5")]
    public async Task Normalize_applies_to_every_string_property_of_a_unique_index()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).UniqueIndex(x => new { x.Assignee, x.Status, x.Priority }, normalize: v => v.Trim().ToLowerInvariant() is { Length: > 0 } text ? text : null)).Store<Ticket>();
        await store.AddAsync(new Ticket("p", "a") { Assignee = " Kim ", Status = "OPEN", Priority = 1 });

        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Ticket("p", "b") { Assignee = "kim", Status = "open", Priority = 1 }), "Both strings are compared normalized.");
        await store.AddAsync(new Ticket("p", "c") { Assignee = "kim", Status = "  ", Priority = 1 });
        await store.AddAsync(new Ticket("p", "d") { Assignee = "KIM", Status = " ", Priority = 1 });

        Check.Equal(" Kim ", (await store.In("p").FindByUniqueAsync("Assignee_Status_Priority", Key.Of("KIM", " open", 1)))?.Value.Assignee, "FindByUniqueAsync normalizes its values; the record keeps the original (I-5).");
        Check.Null(await store.In("p").FindByUniqueAsync("Assignee_Status_Priority", Key.Of("kim", " ", 1)), "A value that normalizes to null finds nothing (I-6); c and d are exempt.");
    }

    [StorageFact]
    [Trait("Rule", "I-20")]
    public async Task The_values_of_a_unique_index_over_two_properties_may_have_256_characters_together()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).UniqueIndex(x => new { x.Assignee, x.Status })).Store<Ticket>();
        var (half, rest) = (new string('a', 128), new string('b', 128));

        await store.AddAsync(new Ticket("p", "a") { Assignee = half, Status = rest });
        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Ticket("p", "b") { Assignee = half, Status = rest }), "256 characters together are compared in full.");
        var exception = await Check.ThrowsAsync<ArgumentException>(() => store.AddAsync(new Ticket("p", "c") { Assignee = half + "a", Status = rest }), "257 characters together.");

        Check.Contains("Assignee_Status", exception.Message, "The message names the index.");
        Check.Null(await store.In("p").GetAsync("c"), "Nothing is written.");
        await store.AddAsync(new Ticket("p", "d") { Assignee = new string('a', 300), Status = null });
        Check.Equal(2, await store.In("p").Query().CountAsync(), "A record that is exempt because of null is not limited: its values are in no unique row.");
    }

    [StorageFact]
    [Trait("Rule", "I-17")]
    [Trait("Rule", "I-10")]
    public async Task A_global_unique_index_over_two_properties_holds_across_partitions()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).UniqueIndex(x => new { x.Assignee, x.Priority }, IndexScope.Global, name: "Slot")).Store<Ticket>();
        var first = await store.AddAsync(new Ticket("p", "a") { Assignee = "kim", Priority = 1 });

        await Check.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new Ticket("q", "b") { Assignee = "kim", Priority = 1 }), "The pair is taken in another partition.");
        await store.AddAsync(new Ticket("q", "c") { Assignee = "kim", Priority = 2 });
        await store.AddAsync(new Ticket("q", "d") { Assignee = "kim", Priority = null });
        await store.AddAsync(new Ticket("r", "d") { Assignee = "kim", Priority = null });

        Check.Equal(first, await store.FindByUniqueAsync("Slot", Key.Of("kim", 1)), "The owner of the pair, found across partitions.");
        Check.Equal(true, await store.In("p").DeleteAsync("a"), "DeleteAsync of the owner.");
        await store.AddAsync(new Ticket("q", "b") { Assignee = "kim", Priority = 1 });
        Check.Equal("b", (await store.FindByUniqueAsync("Slot", Key.Of("kim", 1)))?.Value.Id, "Deleting frees the pair at once (I-9).");
    }
}

public sealed class CompositeIndexTests_Fake() : CompositeIndexTests(new FakeEnvironment());

public sealed class CompositeIndexTests_FakeWithShortPages() : CompositeIndexTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class CompositeIndexTests_Azurite() : CompositeIndexTests(new AzuriteEnvironment());
