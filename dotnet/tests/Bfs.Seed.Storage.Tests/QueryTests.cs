using System.Linq.Expressions;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q: conditions, order and scans.</summary>
[Trait("Area", "Queries")]
public abstract class QueryTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly Dictionary<string, (Expression<Func<Document, bool>> Condition, string Names)> Unsupported = new()
    {
        ["string.Contains"] = (x => x.Name.Contains("b"), "Contains"),
        ["string.EndsWith"] = (x => x.Name.EndsWith("b"), "EndsWith"),
        ["string.ToLower"] = (x => x.Name.ToLower() == "ab", "ToLower"),
        ["string.Length"] = (x => x.Name.Length > 1, "Length"),
        ["StartsWith ignoring case"] = (x => x.Name.StartsWith("AB", StringComparison.OrdinalIgnoreCase), "StartsWith"),
        ["two properties compared"] = (x => x.Left == x.Right, "Left"),
        ["member of a JSON property"] = (x => x.Address.City == 2, "City"),
        ["list property contains a value"] = (x => x.Tags.Contains("a"), "Contains"),
        ["calculation with a property"] = (x => x.Left % 2 == 0, "Left"),
        ["own method"] = (x => IsNice(x.Name), "IsNice"),
        ["supported and unsupported with ||"] = (x => x.Left == 1 || x.Name.Contains("b"), "Contains"),
        ["supported and unsupported with &&"] = (x => x.Left == 1 && x.Name.Contains("b"), "Contains"),
    };

    public static TheoryData<string> ConditionNames => [.. ItemConditions.All.Keys];

    public static TheoryData<string> UnsupportedNames => [.. Unsupported.Keys];

    [StorageTheory, MemberData(nameof(ConditionNames))]
    [Trait("Rule", "Q-1")]
    [Trait("Rule", "Q-2")]
    public async Task Conditions_give_the_results_of_CSharp(string condition)
    {
        var (_, expression, matches) = ItemConditions.All[condition];
        var items = ItemConditions.Items(50, seed: 1);
        foreach (var indexes in new[] { false, true })
        {
            var store = Host(s => s.AddStore<Item>(indexes ? Env.OtherTable : Table, indexes ? Item.DeclareWithIndexes : Item.Declare)).Store<Item>();
            await AddAllAsync(store.In("g"), items);

            var query = store.In("g").Query().Where(expression);
            var result = await query.ToListAsync();

            var because = $"Where({expression}) on 50 records {(indexes ? "with" : "without")} indexes";
            Check.Sequence(items.Where(matches).Select(Show), result.Select(r => Show(r.Value)), $"{because}, in key order.");
            Check.Sequence(items.Where(matches), result.Select(r => r.Value), $"{because}: whole records.");
            Check.Equal(items.Count(matches), await query.CountAsync(), $"{because}: CountAsync.");
            Check.Equal(items.FirstOrDefault(matches), (await query.FirstOrDefaultAsync())?.Value, $"{because}: FirstOrDefaultAsync.");
        }

        static string Show(Item x) => $"{x.Id}({x.Name ?? "null"}|{x.Number}|{x.Score?.ToString() ?? "null"}|{x.Price}|{x.Status}|{x.Previous?.ToString() ?? "null"})";
    }

    [StorageFact]
    [Trait("Rule", "Q-1")]
    public async Task Conditions_on_awkward_text_keys_compare_ordinally()
    {
        string[] ids = ["a", "a/b", "a%2Fb", "a|b", "A", "ab", "a b", "~a", "~", "ä", "äb", "a'b", "a-b", "a_b", "😀", "😀b", "￮b", "z", "Z", "0", "a\nb", "a~"];
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var id in ids)
        {
            await store.AddAsync(new Note("f", id));
        }

        foreach (var text in ids.Append("a%").Append("b").Append("\ud83d"))
        {
            await ExpectAsync(x => x.Id.StartsWith(text), id => id.StartsWith(text, StringComparison.Ordinal), $"Id starts with '{text}'");
            await ExpectAsync(x => string.Compare(x.Id, text) > 0, id => string.CompareOrdinal(id, text) > 0, $"Id > '{text}'");
            await ExpectAsync(x => string.Compare(x.Id, text) <= 0, id => string.CompareOrdinal(id, text) <= 0, $"Id <= '{text}'");
            await ExpectAsync(x => x.Id == text, id => id == text, $"Id == '{text}'");
            await ExpectAsync(x => x.Id != text, id => id != text, $"Id != '{text}'");
        }

        async Task ExpectAsync(Expression<Func<Note, bool>> condition, Func<string, bool> matches, string what) =>
            Check.Sequence(
                ids.Where(matches).Order(StringComparer.Ordinal),
                (await store.In("f").Query().Where(condition).ToListAsync()).Select(n => n.Value.Id).Order(StringComparer.Ordinal),
                $"{what} (the order of such keys is not checked).");
    }

    [StorageFact]
    [Trait("Rule", "Q-1")]
    public async Task Conditions_on_keys_of_several_parts()
    {
        var store = Host<Booking>(s => s.Partition(x => x.Room).Key(x => x.Day, x => x.Slot)).Store<Booking>();
        var start = new DateOnly(2026, 1, 1);
        var bookings = Enumerable.Range(0, 5).SelectMany(d => Enumerable.Range(-2, 5).Select(s => new Booking("r", start.AddDays(d), s, $"g{d}"))).ToArray();
        await AddAllAsync(store.In("r"), bookings);
        var day = start.AddDays(2);
        foreach (var (what, condition) in new (string, Expression<Func<Booking, bool>>)[]
        {
            ("the whole key", x => x.Day == day && x.Slot == -1),
            ("the whole key, the other way round", x => x.Slot == -1 && x.Day == day),
            ("the whole key, no match", x => x.Day == day && x.Slot == 100),
            ("the first part", x => x.Day == day),
            ("a range of the first part", x => x.Day > start && x.Day <= day),
            ("the first part and a range of the second", x => x.Day == day && x.Slot >= -1 && x.Slot < 2),
            ("a range of the first and the second part", x => x.Day >= day && x.Slot == 0),
            ("the second part", x => x.Slot < 0),
            ("a key part and another property", x => x.Day <= day && x.Guest == "g1"),
            ("key parts with ||", x => x.Day == day || x.Slot == 2),
            ("another day than", x => x.Day != day),
        })
        {
            Check.Sequence(bookings.Where(condition.Compile()), (await store.In("r").Query().Where(condition).ToListAsync()).Select(b => b.Value), $"Condition on {what}: {condition}");
        }
    }

    [StorageFact]
    [Trait("Rule", "M-8")]
    public async Task Conditions_on_keys_work_for_rows_without_key_columns()
    {
        await WriteRawAsync("f", "a", ("Count", 1));
        await WriteRawAsync("f", "b", ("Count", 2));
        await WriteRawAsync("f", "c", ("Count", 3));
        var partition = Host<Note>(Note.Declare).Store<Note>().In("f");
        foreach (var (condition, expected) in new (Expression<Func<Note, bool>>, string[])[]
        {
            (x => x.Id == "b", ["b"]),
            (x => x.Id != "b", ["a", "c"]),
            (x => string.Compare(x.Id, "b") >= 0, ["b", "c"]),
            (x => x.Folder == "f" && x.Count > 1, ["b", "c"]),
            (x => x.Id == "a" || x.Count == 3, ["a", "c"]),
            (x => new[] { "a", "b" }.Contains(x.Id), ["a", "b"]),
        })
        {
            Check.Sequence(expected, (await partition.Query().Where(condition).ToListAsync()).Select(n => n.Value.Id), $"Where({condition}) on rows from before the library, which have no columns Folder and Id.");
        }
    }

    [StorageTheory, MemberData(nameof(UnsupportedNames))]
    [Trait("Rule", "Q-3")]
    public async Task Other_conditions_need_AllowClientEvaluation(string what)
    {
        var (condition, names) = Unsupported[what];
        Document[] documents =
        [
            new("f", "1", "ab", 1, 1, new(1), ["a"]), new("f", "2", "abc", 1, 2, new(2), []), new("f", "3", "AB", 2, 2, new(2), ["b", "a"]), new("f", "4", "c", 4, 3, new(3), ["c"]),
        ];
        var store = Host<Document>(s => s.Partition(x => x.Folder).Key(x => x.Id)).Store<Document>();
        await AddAllAsync(store.In("f"), documents);

        var query = store.In("f").Query().Where(condition);

        foreach (var (method, run) in new (string, Func<Task>)[]
        {
            ("ToListAsync", () => query.ToListAsync()), ("FirstOrDefaultAsync", () => query.FirstOrDefaultAsync()), ("CountAsync", () => query.CountAsync()),
            ("PageAsync", () => query.PageAsync(1)), ("AsAsyncEnumerable", async () => await query.AsAsyncEnumerable().GetAsyncEnumerator().MoveNextAsync()),
        })
        {
            var exception = await Check.ThrowsAsync<NotSupportedException>(run, $"{method} with the condition {condition}, without AllowClientEvaluation().");
            Check.Contains(names, exception.Message, "The exception must name the expression.");
        }

        var allowed = query.AllowClientEvaluation();
        var expected = documents.Where(condition.Compile()).Select(d => d.Id).ToArray();
        Check.Sequence(expected, (await allowed.ToListAsync()).Select(d => d.Value.Id), $"{condition} with AllowClientEvaluation().");
        Check.Equal(expected.Length, await allowed.CountAsync(), $"CountAsync of {condition} with AllowClientEvaluation().");
        Check.Sequence(expected.Take(1), (await allowed.PageAsync(1)).Items.Select(d => d.Value.Id), $"First page of one of {condition} with AllowClientEvaluation().");
    }

    // Order

    [StorageFact]
    [Trait("Rule", "Q-5")]
    public async Task Without_OrderBy_results_are_in_key_order_whatever_the_access_path()
    {
        var partition = Host<Member>(Member.Declare).Store<Member>().In("t");
        await AddAllAsync(partition, [
            new Member("t", "1") { City = "c", Score = 1, Badge = "z" }, new Member("t", "2") { City = "a", Score = 3, Badge = "y" },
            new Member("t", "3") { City = "b", Score = 2, Badge = "x" }, new Member("t", "4") { City = "a", Score = 5, Badge = "w" }]);

        Check.Sequence(["1", "2", "3", "4"], (await partition.Query().Where(x => string.Compare(x.City, "a") >= 0).ToListAsync()).Select(m => m.Value.Id), "Range on the index City.");
        Check.Sequence(["1", "2", "4"], (await partition.Query().Where(x => new[] { "c", "a" }.Contains(x.City)).ToListAsync()).Select(m => m.Value.Id), "Contains on the index City.");
        Check.Sequence(["2", "3", "4"], (await partition.Query().Where(x => x.Score > 1).ToListAsync()).Select(m => m.Value.Id), "Range on the descending index Score.");
        Check.Sequence(["1", "3", "4"], (await partition.Query().Where(x => new[] { "w", "x", "z" }.Contains(x.Badge)).ToListAsync()).Select(m => m.Value.Id), "Contains on the unique index Badge.");
        Check.Equal("1", (await partition.Query().Where(x => string.Compare(x.City, "a") >= 0).FirstOrDefaultAsync())?.Value.Id, "FirstOrDefaultAsync: the first in key order, not in index order.");
        Check.Sequence(["1", "2"], (await partition.Query().Where(x => string.Compare(x.City, "a") >= 0).PageAsync(2)).Items.Select(m => m.Value.Id), "First page: the first two in key order.");
    }

    [StorageFact]
    [Trait("Rule", "Q-5")]
    public async Task OrderBy_sorts_by_index_or_key_with_nulls_last_and_ties_in_key_order()
    {
        var items = ItemConditions.Items(60, seed: 2).Select(x => x with { Name = x.Name is null or "" or "a" or "A" or "ab" or "b" ? x.Name : "B" }).ToArray();
        var partition = Host<Item>(Item.DeclareWithIndexes).Store<Item>().In("g");
        await AddAllAsync(partition, items);

        await ExpectAsync(q => q.OrderBy(x => x.Id), items, "OrderBy(Id), the key");
        await ExpectAsync(q => q.OrderBy(x => x.Name), items.OrderBy(x => x.Name is null).ThenBy(x => x.Name, StringComparer.Ordinal), "OrderBy(Name)");
        await ExpectAsync(q => q.OrderBy(x => x.Number), items.OrderBy(x => x.Number), "OrderBy(Number)");
        await ExpectAsync(q => q.OrderByDescending(x => x.Score), items.OrderBy(x => x.Score is null).ThenByDescending(x => x.Score), "OrderByDescending(Score)");
        await ExpectAsync(q => q.OrderBy(x => x.Finished), items.OrderBy(x => x.Finished is null).ThenBy(x => x.Finished), "OrderBy(Finished)");
        await ExpectAsync(q => q.Where(x => x.Number > 0).OrderBy(x => x.Number), items.Where(x => x.Number > 0).OrderBy(x => x.Number), "Number > 0, OrderBy(Number)");
        await ExpectAsync(q => q.OrderBy(x => x.Name).Where(x => x.Active && x.Number != 2), items.Where(x => x.Active && x.Number != 2).OrderBy(x => x.Name is null).ThenBy(x => x.Name, StringComparer.Ordinal), "OrderBy(Name) with conditions on other properties");
        await ExpectAsync(q => q.OrderByDescending(x => x.Score).Where(x => x.Score != 0), items.Where(x => x.Score != 0).OrderBy(x => x.Score is null).ThenByDescending(x => x.Score), "OrderByDescending(Score), Score != 0, which includes null");
        await ExpectAsync(q => q.OrderBy(x => x.Number).Where(x => x.Name == "a"), items.Where(x => x.Name == "a").OrderBy(x => x.Number), "OrderBy(Number), Name == a, which has an index of its own");

        async Task ExpectAsync(Func<IStoreQuery<Item>, IStoreQuery<Item>> query, IEnumerable<Item> expected, string what)
        {
            Item[] all = [.. expected];
            Check.Sequence(all.Select(x => x.Id), (await query(partition.Query()).ToListAsync()).Select(x => x.Value.Id), $"{what}: ids in order; nulls last, ties in key order.");
            Check.Equal(all[0], (await query(partition.Query()).FirstOrDefaultAsync())?.Value, $"{what}: FirstOrDefaultAsync.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-5")]
    public void Orders_without_an_index_are_rejected_at_the_call()
    {
        var host = Host(s => s.AddStore<Item>(Table, b => Item.DeclareWithIndexes(b)).AddStore<Booking>(Env.OtherTable, b => b.Partition(x => x.Room).Key(x => x.Day, x => x.Slot)));
        IStoreQuery<Item> Query() => host.Store<Item>().In("g").Query();

        Check.Throws<NotSupportedException>(() => Query().OrderBy(x => x.Weight), "OrderBy on a property without an index.");
        Check.Throws<NotSupportedException>(() => Query().OrderByDescending(x => x.Weight), "OrderByDescending on a property without an index.");
        Check.Throws<NotSupportedException>(() => Query().OrderByDescending(x => x.Name), "OrderByDescending on an ascending index.");
        Check.Throws<NotSupportedException>(() => Query().OrderBy(x => x.Score), "OrderBy on a descending index.");
        Check.Throws<NotSupportedException>(() => Query().OrderByDescending(x => x.Id), "OrderByDescending by the key.");
        Check.Throws<NotSupportedException>(() => Query().OrderBy(x => x.Name).OrderBy(x => x.Number), "A second OrderBy.");
        Check.Throws<NotSupportedException>(() => Query().OrderBy(x => x.Name).OrderByDescending(x => x.Score), "OrderByDescending after OrderBy.");
        Check.Throws<NotSupportedException>(() => Query().OrderBy(x => x.Name!.Length), "OrderBy on an expression that is no property.");
        Check.Throws<NotSupportedException>(() => host.Store<Booking>().In("r").Query().OrderBy(x => x.Day), "OrderBy on one part of a key of several parts.");
        Check.Throws<NotSupportedException>(() => host.Store<Item>().QueryAllPartitions().OrderBy(x => x.Name), "OrderBy over all partitions.");
        Check.Throws<NotSupportedException>(() => host.Store<Item>().QueryAllPartitions().OrderBy(x => x.Id), "OrderBy the key over all partitions.");
        Check.Throws<NotSupportedException>(() => host.Store<Item>().QueryAllPartitions().OrderByDescending(x => x.Score), "OrderByDescending over all partitions.");
    }

    [StorageFact]
    [Trait("Rule", "Q-5")]
    [Trait("Rule", "Q-7")]
    public async Task Only_a_non_unique_index_orders()
    {
        var members = Host<Member>(Member.Declare).Store<Member>().In("t");
        Check.Throws<NotSupportedException>(() => members.Query().OrderBy(x => x.Badge), "OrderBy on a property that has only a unique index: only a non-unique index orders (Q-5).");
        Check.Throws<NotSupportedException>(() => members.Query().OrderByDescending(x => x.Badge), "OrderByDescending on a property that has only a unique index.");
        Check.Throws<NotSupportedException>(() => members.Query().OrderBy(x => x.Email), "OrderBy on a property that has only a unique index with normalize.");
        Check.Throws<NotSupportedException>(() => members.Query().OrderBy(x => x.Passport), "OrderBy on a property that has only a global unique index.");

        // With both kinds of index on one property, the non-unique one orders.
        var both = Host(s => s.AddStore<Item>(Env.OtherTable, b => b.Partition(x => x.Group).Key(x => x.Id).UniqueIndex(x => x.Name, name: "UniqueName").Index(x => x.Name))).Store<Item>().In("g");
        await AddAllAsync(both, [new Item { Group = "g", Id = "1", Name = "c" }, new Item { Group = "g", Id = "2", Name = "a" }, new Item { Group = "g", Id = "3" }, new Item { Group = "g", Id = "4", Name = "b" }]);

        Check.Equal(new QueryPlan(AccessPath.Index, "Name", false), both.Query().OrderBy(x => x.Name).Explain(), "Plan of OrderBy(Name) with a unique index UniqueName and a non-unique index Name on the property.");
        Check.Sequence(["2", "4", "1", "3"], (await both.Query().OrderBy(x => x.Name).ToListAsync()).Select(x => x.Value.Id), "OrderBy(Name): a, b, c, then null.");
        Check.Sequence(["4", "1"], (await both.Query().Where(x => string.Compare(x.Name, "a") > 0).OrderBy(x => x.Name).ToListAsync()).Select(x => x.Value.Id), "Name > a, OrderBy(Name).");
    }

    // Scans

    [StorageFact]
    [Trait("Rule", "Q-6")]
    public async Task A_query_over_all_partitions_needs_AllowScan()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        foreach (var (folder, id) in new[] { ("b", "1"), ("a", "2"), ("a", "10"), ("C", "3") })
        {
            await store.AddAsync(new Note(folder, id));
        }

        var query = store.QueryAllPartitions().Where(x => x.Id != "3");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => query.ToListAsync(), "ToListAsync without AllowScan().");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => query.CountAsync(), "CountAsync without AllowScan().");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => query.FirstOrDefaultAsync(), "FirstOrDefaultAsync without AllowScan().");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => query.PageAsync(1), "PageAsync without AllowScan().");

        Check.Sequence(["a/10", "a/2", "b/1"], (await query.AllowScan().ToListAsync()).Select(n => $"{n.Value.Folder}/{n.Value.Id}"), "With AllowScan() the order is partition, then key.");
        Check.Sequence(["C/3", "a/10", "a/2", "b/1"], (await store.QueryAllPartitions().AllowScan().ToListAsync()).Select(n => $"{n.Value.Folder}/{n.Value.Id}"), "All records.");
    }

    [StorageFact]
    [Trait("Rule", "Q-1")]
    public async Task Conditions_work_over_all_partitions_too()
    {
        var store = Host<Item>(Item.DeclareWithIndexes).Store<Item>();
        Item[] items = [.. ItemConditions.Items(15, 3, "g"), .. ItemConditions.Items(15, 4, "h")];
        await AddAllAsync(store.In("g"), items[..15]);
        await AddAllAsync(store.In("h"), items[15..]);

        foreach (var condition in new[] { "Name != a", "Score == null", "Price > 9", "Id starts with 01", "Group == g", "Status > Closed", "array contains Number" }.Select(n => ItemConditions.All[n]))
        {
            Check.Sequence(items.Where(condition.Matches), (await store.QueryAllPartitions().Where(condition.Expression).AllowScan().ToListAsync()).Select(x => x.Value), $"{condition.Text} over two partitions.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-4")]
    [Trait("Rule", "K-5")]
    public async Task Kinds_with_columns_of_one_name_and_different_types_do_not_disturb_each_other()
    {
        var host = Host(s => s
            .AddStore<Parcel>(Table, b => b.Kind("parcel").Partition(x => x.Depot).Key(x => x.Id))
            .AddStore<Pallet>(Table, b => b.Kind("pallet").Partition(x => x.Depot).Key(x => x.Id)));
        Parcel[] parcels = [new("d", "1", 7, "x"), new("d", "2", 10), new("d", "3", 3, "10"), new("e", "1", 10, "x")];
        Pallet[] pallets = [new("d", "1", "7", 5), new("d", "2", "10", 10), new("d", "3", "x"), new("e", "1", "10", 7)];
        foreach (var parcel in parcels)
        {
            await host.Store<Parcel>().AddAsync(parcel);
        }

        foreach (var pallet in pallets)
        {
            await host.Store<Pallet>().AddAsync(pallet);
        }

        const string Layout = "Parcels and pallets share table and partitions and have the same keys; Code is a number for a parcel and text for a pallet, Tag the other way round.";
        foreach (var condition in new Expression<Func<Parcel, bool>>[] { x => x.Code == 10, x => x.Code > 5, x => x.Code != 7, x => x.Tag == "x", x => x.Tag == "10", x => x.Tag != "x", x => string.CompareOrdinal(x.Tag, "5") < 0, x => x.Code == 7 || x.Tag == "10", x => new[] { 7, 5 }.Contains(x.Code) })
        {
            Check.Sequence(parcels.Where(x => x.Depot == "d").Where(condition.Compile()), (await host.Store<Parcel>().In("d").Query().Where(condition).ToListAsync()).Select(x => x.Value), $"Parcels of depot d with Where({condition}). {Layout}");
            Check.Sequence(parcels.Where(condition.Compile()), (await host.Store<Parcel>().QueryAllPartitions().AllowScan().Where(condition).ToListAsync()).Select(x => x.Value), $"Parcels of all depots with Where({condition}). {Layout}");
        }

        foreach (var condition in new Expression<Func<Pallet, bool>>[] { x => x.Code == "10", x => string.CompareOrdinal(x.Code, "5") > 0, x => x.Code != "7", x => x.Tag == 10, x => x.Tag > 5, x => x.Tag != 5, x => x.Code == "x" || x.Tag == 5, x => new[] { "7", "x" }.Contains(x.Code) })
        {
            Check.Sequence(pallets.Where(x => x.Depot == "d").Where(condition.Compile()), (await host.Store<Pallet>().In("d").Query().Where(condition).ToListAsync()).Select(x => x.Value), $"Pallets of depot d with Where({condition}). {Layout}");
            Check.Sequence(pallets.Where(condition.Compile()), (await host.Store<Pallet>().QueryAllPartitions().AllowScan().Where(condition).ToListAsync()).Select(x => x.Value), $"Pallets of all depots with Where({condition}). {Layout}");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-4")]
    public async Task Contains_works_with_many_values()
    {
        var partition = Host<Item>(s => s.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Name)).Store<Item>().In("g");
        var items = Enumerable.Range(0, 60).Select(i => new Item { Group = "g", Id = $"{i:D3}", Name = $"n{i}", Number = i }).ToArray();
        await AddAllAsync(partition, items);
        var numbers = Enumerable.Range(0, 500).Where(i => i % 2 == 0).ToList();
        var names = numbers.Select(i => $"n{i}").Append("n0").ToList();
        var ids = numbers.Select(i => $"{i:D3}").ToHashSet();
        var expected = items.Where(i => i.Number % 2 == 0).ToArray();

        Check.Sequence(expected, (await partition.Query().Where(x => numbers.Contains(x.Number)).ToListAsync()).Select(x => x.Value), "250 numbers, no index.");
        Check.Sequence(expected, (await partition.Query().Where(x => names.Contains(x.Name!)).ToListAsync()).Select(x => x.Value), "251 names with a duplicate, by index.");
        Check.Sequence(expected, (await partition.Query().Where(x => ids.Contains(x.Id)).ToListAsync()).Select(x => x.Value), "250 keys.");
        Check.Sequence(items.Except(expected), (await partition.Query().Where(x => !numbers.Contains(x.Number)).ToListAsync()).Select(x => x.Value), "None of 250 numbers.");
        Check.Sequence(expected[..5], (await partition.Query().Where(x => numbers.Contains(x.Number)).PageAsync(5)).Items.Select(x => x.Value), "First page of five.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "B-3")]
    [Trait("Rule", "Q-2")]
    public async Task Conditions_too_long_for_one_filter_work(bool index)
    {
        Assert.SkipWhen(index && Env is not FakeEnvironment, "Azurite allows keys of 512 characters only, the service 1,024; the row of an index for a long text may need more than 512.");
        var (a, umlauts) = (new string('a', 9_000), new string('ä', 2_000));
        string[] many = [.. Enumerable.Range(0, 14).Select(i => new string((char)('b' + i), 900))];
        string?[] names = [a, a[..^1] + "b", a[..8_990], umlauts, umlauts + "ä", many[0], many[5], many[13], many[13] + "x", "short", null];
        var items = names.Select((name, i) => new Item { Group = "g", Id = $"{i:D2}", Name = name, Number = i }).ToArray();
        var partition = Host<Item>(s =>
        {
            s.Partition(x => x.Group).Key(x => x.Id);
            if (index)
            {
                s.Index(x => x.Name);
            }
        }).Store<Item>().In("g");
        await AddAllAsync(partition, items);
        var start = a[..8_500];

        foreach (var (what, condition) in new (string, Expression<Func<Item, bool>>)[]
        {
            ("Name == 9,000 times a", x => x.Name == a),
            ("Name == 2,000 times ä, which are 12,000 characters after URL encoding", x => x.Name == umlauts),
            ("Name > 9,000 times a", x => string.CompareOrdinal(x.Name, a) > 0),
            ("Name != null && Name starts with 8,500 times a", x => x.Name != null && x.Name.StartsWith(start)),
            ("14 names of 900 characters contain Name: few enough comparisons for one filter, but 12,600 characters", x => many.Contains(x.Name)),
            ("Name == 9,000 times a || Number == 9", x => x.Name == a || x.Number == 9),
            ("Name == 9,000 times a && Number == 0", x => x.Name == a && x.Number == 0),
            ("Number > 2 && Name == 2,000 times ä", x => x.Number > 2 && x.Name == umlauts),
            ("Name != 9,000 times a", x => x.Name != a),
        })
        {
            var expected = items.Where(condition.Compile()).Select(x => x.Id).ToArray();

            Check.Sequence(expected, (await partition.Query().Where(condition).ToListAsync()).Select(x => x.Value.Id), $"{what}{(index ? ", with an index on Name" : "")}. A filter holds at most 8,000 characters after URL encoding (B-3); longer conditions are split or evaluated by the library. Ids of the matches among names of 9,000, 9,000, 8,990, 2,000, 2,001, 900, 900, 900, 901 and 5 characters and null.");
            Check.Equal(expected.Length, await partition.Query().Where(condition).CountAsync(), $"CountAsync with {what}{(index ? ", with an index on Name" : "")}.");
        }
    }

    public static TheoryData<int> ComparisonCounts => [2, 13, 14, 15, 16, 17, 30, 31, 46];

    [StorageTheory, MemberData(nameof(ComparisonCounts))]
    [Trait("Rule", "B-3")]
    [Trait("Rule", "Q-2")]
    public async Task Conditions_with_any_number_of_comparisons_work(int comparisons)
    {
        var items = Enumerable.Range(0, 80).Select(i => new Item { Group = "g", Id = $"{i:D3}", Name = $"n{i % 7}", Number = i, Score = i % 5 == 0 ? null : i % 3 }).ToArray();
        int[] numbers = [.. Enumerable.Range(0, comparisons).Select(i => i * 3)];
        Condition<Item> Is(int n) => new($"Number == {n}", x => x.Number == n, x => x.Number == n);
        Condition<Item> IsNot(int n) => new($"Number != {n}", x => x.Number != n, x => x.Number != n);
        Condition<Item> Between(int n) => new($"Number in [{n}, {n + 2})", x => x.Number >= n && x.Number < n + 2, x => x.Number >= n && x.Number < n + 2);
        Condition<Item> named = new("Name == n1", x => x.Name == "n1", x => x.Name == "n1");
        Condition<Item> keys = new("Id >= 010 and Id < 070", x => string.Compare(x.Id, "010") >= 0 && string.Compare(x.Id, "070") < 0, x => string.CompareOrdinal(x.Id, "010") >= 0 && string.CompareOrdinal(x.Id, "070") < 0);
        Condition<Item> withoutScore = new("Score == null", x => x.Score == null, x => x.Score == null);
        var any = numbers.Select(Is).Aggregate((a, b) => a.Or(b));
        var none = numbers.Select(IsNot).Aggregate((a, b) => a.And(b));
        var ranges = numbers.Take(Math.Max(1, comparisons / 2)).Select(n => Between(n * 2)).Aggregate((a, b) => a.Or(b));
        var cases = new (string What, Condition<Item> Condition)[]
        {
            ($"{comparisons} comparisons Number == n joined by ||", any),
            ($"{comparisons} comparisons Number != n joined by &&", none),
            ($"{Math.Max(1, comparisons / 2)} ranges of Number joined by ||", ranges),
            ($"Name == n1 && ({comparisons} comparisons Number == n joined by ||)", named.And(any)),
            ($"a range of the key && ({comparisons} comparisons Number == n joined by ||)", keys.And(any)),
            ($"({comparisons} comparisons Number == n joined by ||) || Score == null", any.Or(withoutScore)),
            ($"!({comparisons} comparisons Number == n joined by ||)", any.Not()),
        };

        foreach (var indexes in new[] { false, true })
        {
            var store = Host(s => s.AddStore<Item>(indexes ? Env.OtherTable : Table, indexes ? Item.DeclareWithIndexes : Item.Declare)).Store<Item>();
            await AddAllAsync(store.In("g"), items);
            await AddAllAsync(store.In("h"), items.Take(20).Select(x => x with { Group = "h" }));
            foreach (var (what, condition) in cases)
            {
                var because = $"{what}, {(indexes ? "with" : "without")} indexes";
                await ExpectAsync(store.In("g").Query().Where(condition.Expression), items.Where(condition.Matches), because);
            }

            await ExpectAsync(store.In("g").Query().Where(any.Expression).Where(none.Not().Expression).Where(x => x.Number < 60), items.Where(x => any.Matches(x) && x.Number < 60), $"three Where calls with {comparisons}, {comparisons} and one comparison, {(indexes ? "with" : "without")} indexes");
            await ExpectAsync(store.QueryAllPartitions().AllowScan().Where(any.Expression), items.Where(any.Matches).Concat(items.Take(20).Where(any.Matches)), $"{comparisons} comparisons Number == n joined by ||, over all partitions, {(indexes ? "with" : "without")} indexes");
        }

        static async Task ExpectAsync(IStoreQuery<Item> query, IEnumerable<Item> expected, string because)
        {
            IReadOnlyList<Stored<Item>>? result = null;
            var exception = await Check.Capture(async () => result = await query.ToListAsync());
            Assert.True(exception is null, $"{because}: a filter holds at most 15 comparisons (B-3), and those the library adds for partition, keys and kind count too. A condition beyond that must be split over several queries or evaluated by the library, but the query threw: {exception}");
            Check.Sequence(expected.Select(x => x.Id), result!.Select(x => x.Value.Id), $"{because}: ids of the matches in order.");
            Check.Equal(expected.Count(), await query.CountAsync(), $"{because}: CountAsync.");
        }
    }

    // Reuse

    [StorageFact]
    [Trait("Rule", "Q-14")]
    public async Task Queries_are_immutable_and_can_be_run_again()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        await AddAllAsync(store.In("f"), [new Note("f", "1", "a", 1), new Note("f", "2", "b", 2), new Note("f", "3", "a", 3)]);
        var all = store.In("f").Query();
        var a = all.Where(x => x.Text == "a");
        var both = a.Where(x => x.Count > 1);

        Check.Sequence(["3"], await IdsAsync(both), "Two Where calls are combined with and.");
        Check.Sequence(["1", "3"], await IdsAsync(a), "The query the second Where was called on.");
        Check.Sequence(["1", "2", "3"], await IdsAsync(all), "The query the first Where was called on.");
        await store.AddAsync(new Note("f", "4", "a"));
        Check.Sequence(["1", "3", "4"], await IdsAsync(a), "Running a query again gives the current records.");

        static async Task<IEnumerable<string>> IdsAsync(IStoreQuery<Note> query) => (await query.ToListAsync()).Select(n => n.Value.Id);
    }

    [StorageFact]
    [Trait("Rule", "Q-14")]
    public async Task Captured_variables_are_evaluated_when_the_query_runs()
    {
        var store = Host<Note>(Note.Declare).Store<Note>();
        await AddAllAsync(store.In("f"), [new Note("f", "1", "a"), new Note("f", "2", "b")]);
        var text = "a";
        var query = store.In("f").Query().Where(x => x.Text == text);

        Check.Sequence(["1"], (await query.ToListAsync()).Select(n => n.Value.Id), "text is a.");
        text = "b";
        Check.Sequence(["2"], (await query.ToListAsync()).Select(n => n.Value.Id), "text was changed to b after the query was built.");
    }

    [StorageFact]
    [Trait("Rule", "Q-15")]
    public async Task Count_and_First_and_streaming_agree_with_ToList()
    {
        var partition = Host<Item>(Item.DeclareWithIndexes).Store<Item>().In("g");
        Check.Equal(0, await partition.Query().CountAsync(), "CountAsync of an empty partition.");
        Check.Null(await partition.Query().FirstOrDefaultAsync(), "FirstOrDefaultAsync of an empty partition.");
        Check.Equal(0, (await partition.Query().ToListAsync()).Count, "ToListAsync of an empty partition.");
        await AddAllAsync(partition, ItemConditions.Items(40, seed: 5));
        var query = partition.Query().Where(x => x.Number >= 0).OrderBy(x => x.Name);

        var all = await query.ToListAsync();
        var streamed = new List<Stored<Item>>();
        await foreach (var item in query.AsAsyncEnumerable())
        {
            streamed.Add(item);
        }

        Check.Sequence(all, streamed, "AsAsyncEnumerable.");
        Check.Equal(all.Count, await query.CountAsync(), "CountAsync.");
        Check.Equal(all[0], await query.FirstOrDefaultAsync(), "FirstOrDefaultAsync.");
        foreach (var item in all)
        {
            Check.Equal(item, await partition.GetAsync(item.Value.Id), "Values and ETags of an index query are those of the records (Q-8).");
        }
    }

    internal static async Task AddAllAsync<T>(IPartition<T> partition, IEnumerable<T> values) where T : class
    {
        foreach (var chunk in values.Chunk(12))
        {
            var unit = partition.BeginUnitOfWork();
            foreach (var value in chunk)
            {
                unit.Add(value);
            }

            await unit.CommitAsync();
        }
    }

    /// <summary>Only meaningful on a machine whose time zone is not UTC, but correct on every one.</summary>
    [StorageFact]
    [Trait("Rule", "Q-2")]
    public async Task A_local_DateTime_in_a_condition_means_its_instant()
    {
        foreach (var indexed in new[] { false, true })
        {
            var store = Host(s => s.AddStore<Visit>(indexed ? Env.OtherTable : Table, e =>
            {
                e.Partition(x => x.Folder).Key(x => x.Id);
                if (indexed)
                {
                    e.Index(x => x.At);
                }
            })).Store<Visit>();
            foreach (var month in new[] { 1, 7 })
            {
                var noon = new DateTime(2026, month, 15, 12, 0, 0, DateTimeKind.Utc);
                var folder = $"m{month}";
                await AddAllAsync(store.In(folder), [new Visit(folder, "before", noon.AddMinutes(-30)), new Visit(folder, "noon", noon), new Visit(folder, "after", noon.AddMinutes(30))]);
                var local = noon.ToLocalTime();

                var because = $"The condition compares with {local:O}, which is {noon:O}; {(indexed ? "with" : "without")} an index.";
                Check.Sequence(["after"], (await store.In(folder).Query().Where(x => x.At > local).ToListAsync()).Select(r => r.Value.Id), $"At > local time. {because}");
                Check.Sequence(["before"], (await store.In(folder).Query().Where(x => x.At < local).ToListAsync()).Select(r => r.Value.Id), $"At < local time. {because}");
                Check.Sequence(["noon"], (await store.In(folder).Query().Where(x => x.At == local).ToListAsync()).Select(r => r.Value.Id), $"At == local time. {because}");
                Check.Sequence(["after", "before"], (await store.In(folder).Query().Where(x => x.At != local).ToListAsync()).Select(r => r.Value.Id), $"At != local time. {because}");
                Check.Sequence(["noon"], (await store.In(folder).Query().Where(x => new[] { local }.Contains(x.At)).ToListAsync()).Select(r => r.Value.Id), $"Contains(At) with a local time. {because}");
            }
        }
    }

    public sealed record Visit(string Folder, string Id, DateTime At);

    private static bool IsNice(string name) => name.StartsWith('a');

    public sealed record Document(string Folder, string Id, string Name, int Left, int Right, Place Address, List<string> Tags);

    public sealed record Place(int City);
}

/// <summary>A kind whose column Code is a number and whose column Tag is text.</summary>
public sealed record Parcel(string Depot, string Id, int Code, string? Tag = null);

/// <summary>A kind in the same table whose column Code is text and whose column Tag is a number.</summary>
public sealed record Pallet(string Depot, string Id, string Code, int? Tag = null);

public sealed class QueryTests_Fake() : QueryTests(new FakeEnvironment());

public sealed class QueryTests_FakeWithShortPages() : QueryTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class QueryTests_Azurite() : QueryTests(new AzuriteEnvironment());
