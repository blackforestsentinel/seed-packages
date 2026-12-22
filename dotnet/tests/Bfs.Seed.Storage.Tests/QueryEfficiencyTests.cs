using System.Linq.Expressions;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC Q-4, Q-8, Q-11, Q-12: what a query reads, and changes while it runs. Needs the log of the fake.</summary>
[Trait("Area", "Queries")]
public sealed class QueryEfficiencyTests() : FakeStorageTest
{
    private const int Count = 300;
    private static readonly DateTimeOffset Base = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Conditions that neither null nor the default value of the property fulfils (the defaults of <see cref="Item"/>:
    /// 0, false, null, 2026-01-01, Open): only those go to the server (Q-4).
    /// </summary>
    private static readonly Dictionary<string, Expression<Func<Item, bool>>> ServerConditions = new()
    {
        ["string equality"] = x => x.Name == "n007",
        ["string range"] = x => string.Compare(x.Name, "n290") > 0,
        ["string StartsWith"] = x => x.Name!.StartsWith("n29"),
        ["bool"] = x => x.Active,
        ["int equality"] = x => x.Number == 7,
        ["int range"] = x => x.Number > 290,
        ["nullable int equality"] = x => x.Score == 7,
        ["nullable int range"] = x => x.Score < 5,
        ["long equality"] = x => x.Size == 7_000_000_000L,
        ["long range"] = x => x.Size >= 290_000_000_000L,
        ["double equality"] = x => x.Weight == 7.5,
        ["double range"] = x => x.Weight > 290,
        ["Guid equality"] = x => x.Reference == new Guid(7, 0, 0, new byte[8]),
        ["DateTime equality"] = x => x.Created == Base.UtcDateTime.AddDays(7),
        ["DateTime range"] = x => x.Created > Base.UtcDateTime.AddDays(290),
        ["DateTimeOffset equality"] = x => x.Due == Base.AddDays(7),
        ["DateTimeOffset range"] = x => x.Due > Base.AddDays(290),
        ["DateOnly equality"] = x => x.Day == new DateOnly(2026, 1, 8),
        ["DateOnly range"] = x => x.Day >= new DateOnly(2026, 10, 18),
        ["enum equality"] = x => x.Status == Status.Archived,
        ["decimal equality"] = x => x.Price == 7.5m,
        ["two conditions with &&"] = x => x.Number > 290 && x.Name != "n295",
        ["two conditions with ||"] = x => x.Number == 7 || x.Name == "n008",
    };

    public static TheoryData<string> ServerConditionNames => [.. ServerConditions.Keys];

    [StorageTheory, MemberData(nameof(ServerConditionNames))]
    [Trait("Rule", "Q-4")]
    public async Task Conditions_are_evaluated_by_the_server(string what)
    {
        var host = await HostWithItemsAsync(Item.Declare);
        var condition = ServerConditions[what];

        var result = await host.Store<Item>().In("g").Query().Where(condition).ToListAsync();

        Check.Sequence(Items().Where(condition.Compile()).Select(x => x.Id), result.Select(x => x.Value.Id), $"{what}: {condition}.");
        Assert.True(host.Fake.RowsReturned < Count, $"{what}: the backend returned {host.Fake.RowsReturned} rows for {result.Count} match(es) in a partition of {Count} records, so the condition {condition} was not sent to it. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-4")]
    public async Task A_client_condition_does_not_keep_the_others_from_the_server()
    {
        var host = await HostWithItemsAsync(Item.Declare);

        var result = await host.Store<Item>().In("g").Query().Where(x => x.Number > 280).Where(x => x.Name!.EndsWith("5")).AllowClientEvaluation().ToListAsync();

        Check.Sequence(["285", "295"], result.Select(x => x.Value.Id), "Number > 280 and Name ends with 5.");
        Assert.True(host.Fake.RowsReturned < Count, $"Number > 280 can be evaluated by the server, but it returned {host.Fake.RowsReturned} of {Count} rows. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-4")]
    public async Task Contains_is_evaluated_by_the_server_also_with_many_values()
    {
        var host = await HostWithItemsAsync(Item.Declare);
        var numbers = Enumerable.Range(1, 100).ToList();

        var result = await host.Store<Item>().In("g").Query().Where(x => numbers.Contains(x.Number)).ToListAsync();

        Check.Equal(100, result.Count, "Matches.");
        Assert.True(host.Fake.RowsReturned < Count, $"Contains with the 100 values 1 to 100: the server returned {host.Fake.RowsReturned} of {Count} rows. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-7")]
    public async Task Point_reads_and_key_ranges_read_only_what_they_need()
    {
        var host = await HostWithItemsAsync(Item.Declare);
        var partition = host.Store<Item>().In("g");

        Check.Equal(1, (await partition.Query().Where(x => x.Id == "007").ToListAsync()).Count, "Id == 007.");
        Assert.True(host.Fake.RowsReturned <= 1, $"A point read returned {host.Fake.RowsReturned} rows:\n{host.Fake.Log}");
        host.Fake.ClearLog();

        Check.Equal(10, (await partition.Query().Where(x => x.Id.StartsWith("29")).ToListAsync()).Count, "Id starts with 29.");
        AssertRows(host, 10, "A key range with 10 records");
    }

    [StorageFact]
    [Trait("Rule", "Q-8")]
    public async Task An_index_query_reads_only_its_range_and_the_records_named()
    {
        var host = await HostWithItemsAsync(Item.DeclareWithIndexes);
        var partition = host.Store<Item>().In("g");
        foreach (var (what, query, matches) in new[]
        {
            ("equality", partition.Query().Where(x => x.Name == "n007"), 1),
            ("a range", partition.Query().Where(x => x.Number >= 290), 10),
            ("StartsWith", partition.Query().Where(x => x.Name!.StartsWith("n29")), 10),
            ("Contains", partition.Query().Where(x => new[] { 5, 250, 1000 }.Contains(x.Number)), 2),
            ("a range on a descending index", partition.Query().Where(x => x.Score < 5), 5),
            ("no match", partition.Query().Where(x => x.Name == "missing"), 0),
        })
        {
            host.Fake.ClearLog();
            Check.Equal(matches, (await query.ToListAsync()).Count, $"Matches of an index query with {what}.");
            AssertRows(host, 2 * matches, $"An index query with {what} and {matches} match(es): an index row and a record each");
        }
    }

    [StorageTheory]
    [InlineData("partition scan")]
    [InlineData("order by index")]
    [InlineData("descending order by index")]
    [InlineData("table scan")]
    [Trait("Rule", "Q-11")]
    public async Task First_and_Page_stop_reading_when_they_have_enough(string what)
    {
        var host = await HostWithItemsAsync(Item.DeclareWithIndexes);
        host.Fake.Paging = new FakePaging(10);
        var store = host.Store<Item>();
        var query = what switch
        {
            "partition scan" => store.In("g").Query(),
            "order by index" => store.In("g").Query().OrderBy(x => x.Name),
            "descending order by index" => store.In("g").Query().OrderByDescending(x => x.Score),
            _ => store.QueryAllPartitions().AllowScan(),
        };

        Check.NotNull(await query.FirstOrDefaultAsync(), "There are records.");
        Assert.True(host.Fake.RowsReturned <= Count / 3, $"FirstOrDefaultAsync ({what}) read {host.Fake.RowsReturned} rows of {Count} records, although the backend returns them 10 at a time. Calls:\n{host.Fake.Log}");
        host.Fake.ClearLog();
        Check.Equal(5, (await query.PageAsync(5)).Items.Count, "Size of the page.");
        Assert.True(host.Fake.RowsReturned <= Count / 3, $"PageAsync(5) ({what}) read {host.Fake.RowsReturned} rows of {Count} records, although the backend returns them 10 at a time. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-11")]
    public async Task The_next_page_does_not_read_the_earlier_ones_again()
    {
        var host = await HostWithItemsAsync(Item.Declare);
        host.Fake.Paging = new FakePaging(10);
        var query = host.Store<Item>().In("g").Query();
        var first = await query.PageAsync(250);
        host.Fake.ClearLog();

        var second = await query.PageAsync(5, first.Cursor);

        Check.Sequence(["250", "251", "252", "253", "254"], second.Items.Select(x => x.Value.Id), "Second page.");
        Assert.True(host.Fake.RowsReturned <= Count / 3, $"A page of 5 after 250 records read {host.Fake.RowsReturned} rows. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-6")]
    public async Task Refused_queries_do_not_touch_storage()
    {
        var host = Host<Item>(Item.Declare);

        await Check.ThrowsAsync<ScanNotAllowedException>(() => host.Store<Item>().QueryAllPartitions().ToListAsync(), "No AllowScan().");
        await Check.ThrowsAsync<NotSupportedException>(() => host.Store<Item>().In("g").Query().Where(x => x.Name!.Contains("a")).ToListAsync(), "No AllowClientEvaluation().");

        Check.Equal(0, host.Fake.Calls.Count, $"Backend calls of two refused queries:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-12")]
    public async Task Records_that_change_during_an_index_query_count_with_their_current_state()
    {
        var (host, other) = (Host<Member>(Member.Declare), Host<Member>(Member.Declare));
        var theirs = other.Store<Member>();
        foreach (var id in new[] { "leaves", "deleted", "changes", "stays" })
        {
            await theirs.AddAsync(new Member("t", id) { City = "Ulm" });
        }

        host.Fake.RunAfter(c => c.IsRead && c.RowsReturned > 0, async () =>
        {
            await theirs.UpsertAsync(new Member("t", "leaves") { City = "Bonn" });
            await theirs.In("t").DeleteAsync("deleted");
            await theirs.UpsertAsync(new Member("t", "changes") { City = "Ulm", Visits = 9 });
        });

        var result = await host.Store<Member>().In("t").Query().Where(x => x.City == "Ulm").ToListAsync();

        Check.Sequence(["changes:9", "stays:0"], result.Select(m => $"{m.Value.Id}:{m.Value.Visits}"), "Records with City == Ulm. After the index was read, 'leaves' moved to Bonn, 'deleted' was deleted, and 'changes' got Visits 9.");
        Check.Equal((await theirs.In("t").GetAsync("changes"))!.ETag, result[0].ETag, "ETag of the changed record.");
    }

    private static Item[] Items() =>
    [
        .. Enumerable.Range(0, Count).Select(i => new Item
        {
            Group = "g", Id = $"{i:D3}", Name = $"n{i:D3}", Number = i, Score = i, Size = i * 1_000_000_000L, Weight = i + 0.5, Price = i + 0.5m, Active = i == 7,
            Reference = new Guid(i, 0, 0, new byte[8]), Created = Base.UtcDateTime.AddDays(i), Due = Base.AddDays(i), Finished = Base.AddDays(i), Day = new DateOnly(2026, 1, 1).AddDays(i),
            Status = i == 7 ? Status.Archived : Status.Open,
        }),
    ];

    private static void AssertRows(TestHost host, int needed, string what)
    {
        // A few more are fine, e.g. the row after the range.
        var allowed = needed + 5;
        Assert.True(host.Fake.RowsReturned <= allowed, $"{what} needs about {needed} rows, but the backend returned {host.Fake.RowsReturned}. Calls:\n{host.Fake.Log}");
    }

    private async Task<TestHost> HostWithItemsAsync(Action<StoreBuilder<Item>> declare)
    {
        var host = Host(declare);
        await QueryTests.AddAllAsync(host.Store<Item>().In("g"), Items());
        host.Fake.ClearLog();
        return host;
    }
}
