using System.Text.RegularExpressions;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q-9, Q-10: pages and cursors.</summary>
[Trait("Area", "Queries")]
public abstract partial class PagingTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly Dictionary<string, (Func<IStore<Item>, IStoreQuery<Item>> Query, Func<IEnumerable<Item>, IEnumerable<Item>> Model)> Queries = new()
    {
        ["key order"] = (s => s.In("g").Query(), i => i),
        ["OrderBy the key"] = (s => s.In("g").Query().OrderBy(x => x.Id), i => i),
        ["condition without an index"] = (s => s.In("g").Query().Where(x => x.Active), i => i.Where(x => x.Active)),
        ["key range"] = (s => s.In("g").Query().Where(x => string.Compare(x.Id, "010") > 0), i => i.Where(x => string.CompareOrdinal(x.Id, "010") > 0)),
        ["index range in key order"] = (s => s.In("g").Query().Where(x => x.Number >= 0), i => i.Where(x => x.Number >= 0)),
        ["Contains on an index in key order"] = (s => s.In("g").Query().Where(x => new[] { 1, -1, 2 }.Contains(x.Number)), i => i.Where(x => x.Number is 1 or -1 or 2)),
        ["order by index"] = (s => s.In("g").Query().OrderBy(x => x.Number), i => i.OrderBy(x => x.Number)),
        ["order by index with nulls"] = (s => s.In("g").Query().OrderBy(x => x.Finished), i => i.OrderBy(x => x.Finished is null).ThenBy(x => x.Finished)),
        ["descending order with nulls"] = (s => s.In("g").Query().OrderByDescending(x => x.Score), i => i.OrderBy(x => x.Score is null).ThenByDescending(x => x.Score)),
        ["order by index with a condition"] = (s => s.In("g").Query().OrderByDescending(x => x.Score).Where(x => x.Active), i => i.Where(x => x.Active).OrderBy(x => x.Score is null).ThenByDescending(x => x.Score)),
        ["client evaluation"] = (s => s.In("g").Query().Where(x => x.Id.EndsWith("1") || x.Id.EndsWith("2")).AllowClientEvaluation(), i => i.Where(x => x.Id[^1] is '1' or '2')),
        ["all partitions"] = (s => s.QueryAllPartitions().AllowScan(), i => i),
    };

    public static TheoryData<string> QueryNames => [.. Queries.Keys];

    [StorageTheory, MemberData(nameof(QueryNames))]
    [Trait("Rule", "Q-9")]
    public async Task Pages_are_full_except_the_last_and_give_every_record_once(string what)
    {
        var (query, model) = Queries[what];
        var store = Host<Item>(Item.DeclareWithIndexes).Store<Item>();
        var items = ItemConditions.Items(36, seed: 6);
        await QueryTests.AddAllAsync(store.In("g"), items);
        string[] expected = [.. model(items).Select(x => x.Id)];

        foreach (var size in new[] { 1, 5, expected.Length - 1, expected.Length, expected.Length + 1, 1000 })
        {
            var ids = new List<string>();
            string? cursor = null;
            do
            {
                var page = await query(store).PageAsync(size, cursor);
                ids.AddRange(page.Items.Select(x => x.Value.Id));
                var left = expected.Length - ids.Count;
                Check.Equal(left > 0, page.Cursor is not null, $"{what}, size {size}: after {ids.Count} of {expected.Length} records the cursor must be {(left > 0 ? "set" : "null, because nothing follows")}.");
                Assert.True(page.Cursor is null || page.Items.Count == size, $"{what}, size {size}: a page that is not the last has {page.Items.Count} records.");
                cursor = page.Cursor;
            }
            while (cursor is not null);

            Check.Sequence(expected, ids, $"{what}, size {size}: all pages together.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-9")]
    public async Task A_page_of_no_records_has_no_cursor()
    {
        var page = await Host<Item>(Item.DeclareWithIndexes).Store<Item>().In("g").Query().PageAsync(10);

        Check.Equal((0, null), (page.Items.Count, page.Cursor), "Items and cursor of an empty partition.");
    }

    [StorageTheory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1001)]
    [Trait("Rule", "Q-9")]
    public async Task Sizes_outside_of_1_to_1000_are_rejected(int size) =>
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Host<Item>(Item.Declare).Store<Item>().In("g").Query().PageAsync(size), $"PageAsync({size}).");

    [StorageTheory]
    [InlineData("key order")]
    [InlineData("condition without an index")]
    [InlineData("index range in key order")]
    [InlineData("order by index")]
    [InlineData("order by index with nulls")]
    [InlineData("descending order with nulls")]
    [InlineData("all partitions")]
    [Trait("Rule", "Q-9")]
    public async Task Records_that_stay_come_exactly_once_while_others_are_added_and_deleted(string what)
    {
        var (query, model) = Queries[what];
        var store = Host<Item>(Item.DeclareWithIndexes).Store<Item>();
        var random = new Random(11);
        var items = ItemConditions.Items(36, seed: 7).ToList();
        await QueryTests.AddAllAsync(store.In("g"), items);
        var stay = items.ToHashSet();
        var current = items.ToDictionary(x => x.Id);
        var seen = new List<Item>();
        string? cursor = null;
        var round = 0;
        do
        {
            var page = await query(store).PageAsync(4, cursor);
            seen.AddRange(page.Items.Select(x => x.Value));
            cursor = page.Cursor;

            // Delete the record the cursor is at, the next one and another; add three with neighbouring values.
            Item[] order = [.. model(current.Values.OrderBy(x => x.Id, StringComparer.Ordinal))];
            var last = page.Items.Count == 0 ? -1 : Array.FindIndex(order, x => x.Id == page.Items[^1].Value.Id);
            foreach (var victim in new[] { last, last + 1, random.Next(order.Length) }.Where(i => i >= 0 && i < order.Length).Select(i => order[i]).Distinct())
            {
                await store.In("g").DeleteAsync(victim.Id);
                current.Remove(victim.Id);
                stay.Remove(victim);
            }

            foreach (var item in ItemConditions.Items(3, seed: 100 + round).Select((x, i) => x with { Id = $"{random.Next(36):D3}-{round}{i}" }))
            {
                await store.AddAsync(item);
                current.Add(item.Id, item);
            }

            Assert.True(++round < 100, "The cursors lead nowhere: 100 pages of 4 for 36 records.");
        }
        while (cursor is not null && round < 8);

        // From here on nothing changes, so the rest must come to an end.
        while (cursor is not null)
        {
            var page = await query(store).PageAsync(50, cursor);
            seen.AddRange(page.Items.Select(x => x.Value));
            cursor = page.Cursor;
        }

        Check.Equal(seen.Count, seen.Select(x => x.Id).Distinct().Count(), $"{what}: no record may come twice: {string.Join(", ", seen.Select(x => x.Id))}");
        Check.Sequence(model(stay.OrderBy(x => x.Id, StringComparer.Ordinal)).Select(x => x.Id), seen.Where(stay.Contains).Select(x => x.Id), $"{what}: the records that existed all the time, in order.");
        Check.Sequence(model(seen.OrderBy(x => x.Id, StringComparer.Ordinal)).Select(x => x.Id), seen.Select(x => x.Id), $"{what}: all records seen are in the order of the query.");
    }

    [StorageTheory, MemberData(nameof(QueryNames))]
    [Trait("Rule", "Q-10")]
    public async Task Cursors_need_no_escaping_in_a_URL_and_work_in_another_instance(string what)
    {
        var query = Queries[what].Query;
        await QueryTests.AddAllAsync(Host<Item>(Item.DeclareWithIndexes).Store<Item>().In("g"), ItemConditions.Items(36, seed: 8));

        var first = await query(Host<Item>(Item.DeclareWithIndexes).Store<Item>()).PageAsync(3);
        var cursor = Check.NotNull(first.Cursor, "More than 3 records match.");
        var all = await query(Host<Item>(Item.DeclareWithIndexes).Store<Item>()).ToListAsync();
        var second = await query(Host<Item>(Item.DeclareWithIndexes).Store<Item>()).PageAsync(6, cursor);

        Assert.True(UrlSafe().IsMatch(cursor), $"The cursor must consist of letters, digits and - . _ ~ only: {cursor}");
        Check.Sequence(all.Skip(3).Take(6), second.Items, "The cursor works in another instance of the app with the same query and another page size.");
    }

    [StorageFact]
    [Trait("Rule", "Q-10")]
    public async Task Awkward_keys_and_values_work_in_cursors()
    {
        string[] texts = ["a/b", "a b", "ä", "😀", "~", "a'b", "a\nb", "+", "=", "&a=b", "\"", new string('ü', 20)];
        var store = Host<Note>(s => s.Partition(x => x.Folder).Key(x => x.Id).Index(x => x.Text)).Store<Note>();
        await QueryTests.AddAllAsync(store.In("f/ü"), texts.Select((t, i) => new Note("f/ü", t, texts[^(i + 1)])));
        foreach (var (what, query) in new[] { ("key order", store.In("f/ü").Query()), ("order by index", store.In("f/ü").Query().OrderBy(x => x.Text)) })
        {
            var all = await query.ToListAsync();
            var paged = new List<Stored<Note>>();
            string? cursor = null;
            do
            {
                var page = await query.PageAsync(1, cursor);
                paged.AddRange(page.Items);
                cursor = page.Cursor;
                Assert.True(cursor is null || UrlSafe().IsMatch(cursor), $"The cursor must be safe in a URL: {cursor}");
                Assert.True(paged.Count <= texts.Length, $"{what}: more pages than records.");
            }
            while (cursor is not null);

            Check.Equal(texts.Length, all.Count, $"{what}: records of the query.");
            Check.Sequence(all, paged, $"{what}: pages of one record, compared with ToListAsync.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-10")]
    public async Task Malformed_and_foreign_cursors_are_rejected()
    {
        var store = Host<Item>(Item.DeclareWithIndexes).Store<Item>();
        await QueryTests.AddAllAsync(store.In("g"), ItemConditions.Items(36, seed: 9));
        await QueryTests.AddAllAsync(store.In("h"), ItemConditions.Items(36, seed: 9, group: "h"));
        IStoreQuery<Item> Over(int limit) => store.In("g").Query().Where(x => x.Number > limit);
        var cursor = Check.NotNull((await Over(0).PageAsync(2)).Cursor, "More than 2 records match.");

        foreach (var malformed in new[] { " ", "x", "nonsense", "AAAA", "ä", "%" })
        {
            await Check.ThrowsAsync<ArgumentException>(() => Over(0).PageAsync(2, malformed), $"The malformed cursor '{malformed}'.");
        }

        foreach (var (what, query) in new[]
        {
            ("another value in the condition", Over(1)),
            ("another operator", store.In("g").Query().Where(x => x.Number >= 0)),
            ("another property", store.In("g").Query().Where(x => x.Score > 0)),
            ("no condition", store.In("g").Query()),
            ("one more condition", Over(0).Where(x => x.Active)),
            ("another order", Over(0).OrderBy(x => x.Number)),
            ("another partition", store.In("h").Query().Where(x => x.Number > 0)),
            ("all partitions", store.QueryAllPartitions().Where(x => x.Number > 0).AllowScan()),
        })
        {
            await Check.ThrowsAsync<ArgumentException>(() => query.PageAsync(2, cursor), $"The cursor of the query Number > 0 in a query with {what}.");
        }

        Check.Equal(2, (await Over(0).PageAsync(2, cursor)).Items.Count, "The cursor still works with its own query.");
    }

    [GeneratedRegex(@"^[A-Za-z0-9\-._~]+$")]
    private static partial Regex UrlSafe();
}

public sealed class PagingTests_Fake() : PagingTests(new FakeEnvironment());

public sealed class PagingTests_FakeWithShortPages() : PagingTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class PagingTests_Azurite() : PagingTests(new AzuriteEnvironment());
