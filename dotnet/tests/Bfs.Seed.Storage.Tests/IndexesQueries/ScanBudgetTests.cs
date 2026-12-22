using System.Linq.Expressions;
using Bfs.Seed.Storage.Testing;

namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC Q-29 to Q-31: a limit on the records one call examines.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class ScanBudgetTests(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>Budget and page size; the first reads one record per call, the last has room for everything.</summary>
    private static readonly (int Budget, int Size)[] Steps = [(1, 10), (2, 1), (3, 3), (7, 10), (10, 3), (1000, 4)];

    protected async Task<IStore<Article>> FilledAsync()
    {
        var store = Host<Article>(s => Article.Declare(s)).Store<Article>();
        await store.FillAsync();
        return store;
    }

    private static string Show<T>(IEnumerable<Page<T>> pages) where T : class =>
        string.Join(" ", pages.Select(p => $"{p.Items.Count}{(p.ScanBudgetEnded ? "+" : "")}{(p.Cursor is null ? "." : "")}"));

    // The budget (Q-29)

    [StorageTheory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    [Trait("Rule", "Q-29")]
    public async Task A_budget_below_1_is_rejected_at_the_call(int count)
    {
        var query = Host<Article>(s => Article.Declare(s)).Store<Article>().In("a").Query();

        var exception = Check.Throws<ArgumentOutOfRangeException>(() => query.MaxScanned(count), $"MaxScanned({count}).");

        Check.Equal("count", exception.ParamName, "The parameter the exception names.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing was read or written.");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    public async Task A_later_budget_replaces_an_earlier_one_and_a_query_keeps_its_own()
    {
        var store = await FilledAsync();
        var query = store.In("b").Query();
        var narrow = query.MaxScanned(1000).MaxScanned(2);
        var wide = narrow.MaxScanned(1000);

        var two = await narrow.PageAsync(10);
        var all = await wide.ToListAsync();
        var unlimited = await query.ToListAsync();

        Check.Equal((2, true), (two.Items.Count, two.ScanBudgetEnded), "MaxScanned(1000).MaxScanned(2): two records are examined.");
        Check.Equal(7, all.Count, "MaxScanned(2).MaxScanned(1000): all seven records.");
        Check.Equal(7, unlimited.Count, "The query the others were made from has no budget (Q-14).");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    public async Task A_budget_replaces_neither_AllowScan_nor_AllowClientEvaluation()
    {
        var store = await FilledAsync();

        await Check.ThrowsAsync<ScanNotAllowedException>(() => store.QueryAllPartitions().MaxScanned(5).PageAsync(3), "All partitions with a budget but without AllowScan.");
        await Check.ThrowsAsync<NotSupportedException>(() => store.In("a").Query().Where(x => x.Body!.Contains("needle")).MaxScanned(5).PageAsync(3), "A condition for the client with a budget but without AllowClientEvaluation.");
        var page = await store.QueryAllPartitions().AllowScan().MaxScanned(5).PageAsync(3);
        Check.Equal(3, page.Items.Count, "With AllowScan the page is read.");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    [Trait("Rule", "E-2")]
    public async Task Every_record_read_counts_whether_it_matches_or_not_and_also_if_it_has_expired()
    {
        var store = Host<Article>(s => Article.DeclareExpiring(s)).Store<Article>();
        var soon = Time.GetUtcNow().AddHours(1);
        await store.FillAsync(Enumerable.Range(0, 12).Select(i => Articles.Create("x", i) with { Until = i % 2 == 1 ? soon : null }));
        Time.Advance(TimeSpan.FromHours(2));
        var query = store.In("x").Query().Where(x => x.Words % 4 == 0).AllowClientEvaluation().MaxScanned(5);

        var first = await query.PageAsync(10);
        var second = await query.PageAsync(10, first.Cursor);
        var third = await query.PageAsync(10, second.Cursor);

        Check.Sequence(["x00", "x04"], first.Items.Ids(), "The matches among the first five records: x01 and x03 have expired and x02 does not match, but all five count.");
        Check.Equal((true, true), (first.ScanBudgetEnded, first.Cursor is not null), "The first page ended with the budget and has a cursor.");
        Check.Sequence(["x08"], second.Items.Ids(), "The matches among the records x05 to x09.");
        Check.Equal((true, true), (second.ScanBudgetEnded, second.Cursor is not null), "The second page ended with the budget and has a cursor.");
        Check.Sequence([], third.Items.Ids(), "The matches among x10 and x11: none.");
        Check.Equal((false, true), (third.ScanBudgetEnded, third.Cursor is null), "The third page reached the end within its budget: no cursor.");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    public async Task Rows_that_the_server_excludes_do_not_count()
    {
        var store = await FilledAsync();

        var page = await store.In("a").Query().Where(x => x.Words > 30).MaxScanned(5).PageAsync(10);

        Check.Sequence(["a31", "a32", "a33", "a34", "a35"], page.Items.Ids(), "Words > 30 is evaluated by the server (Q-4): the five records examined are the first five it returns, not a00 to a04.");
        Check.Equal(true, page.ScanBudgetEnded, "Four more matches are left.");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    public async Task A_point_read_is_never_stopped()
    {
        var store = await FilledAsync();
        var query = store.In("a").Query().Where(x => x.Id == "a07").MaxScanned(1);

        Check.Sequence(["a07"], (await query.ToListAsync()).Ids(), "ToListAsync of a point read with a budget of 1.");
        Check.Equal(1, await query.CountAsync(), "CountAsync of a point read with a budget of 1.");
        var page = await query.PageAsync(5);
        Check.Equal((1, false, true), (page.Items.Count, page.ScanBudgetEnded, page.Cursor is null), "PageAsync of a point read with a budget of 1.");
    }

    // Pages (Q-30)

    [StorageTheory, MemberData(nameof(Articles.QueryNames), MemberType = typeof(Articles))]
    [Trait("Rule", "Q-30")]
    public async Task Following_the_cursors_returns_every_match_once_and_in_order_for_every_budget_and_page_size(string what)
    {
        var query = Articles.Queries[what](await FilledAsync());
        var expected = (await query.ToListAsync()).Ids().ToList();
        Assert.True(expected.Count > 0, $"{what}: the query of the test must have matches.");

        foreach (var (budget, size) in Steps)
        {
            var pages = await Articles.PagesAsync((s, cursor) => query.MaxScanned(budget).PageAsync(s, cursor), size, $"{what}, budget {budget}");

            Check.Sequence(expected, pages.SelectMany(p => p.Items.Ids()), $"{what}: all pages of size {size} with a budget of {budget} together. Pages (items, + budget ended, . last): {Show(pages)}");
            Assert.True(budget < 1000 || pages.All(p => !p.ScanBudgetEnded), $"{what}: a budget of 1000 never ends here. Pages: {Show(pages)}");
        }

        // Budget and page size change from call to call.
        var call = 0;
        var mixed = await Articles.PagesAsync((_, cursor) =>
        {
            var (budget, size) = Steps[call++ % Steps.Length];
            return query.MaxScanned(budget).PageAsync(size, cursor);
        }, 10, $"{what}, changing budgets");
        Check.Sequence(expected, mixed.SelectMany(p => p.Items.Ids()), $"{what}: all pages together with another budget and size for every call. Pages: {Show(mixed)}");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    public async Task A_budget_of_1_examines_one_record_per_call()
    {
        var store = await FilledAsync();
        var query = store.In("b").Query().Where(x => x.Body!.Contains("needle")).AllowClientEvaluation().MaxScanned(1);

        var pages = await Articles.PagesAsync((size, cursor) => query.PageAsync(size, cursor), 10, "Budget 1");

        Check.Equal("1+ 0+ 0+ 1+ 1+ 0+ 0.", Show(pages), "One page per record of the shelf (items, + budget ended, . last): b00, b03 and b04 match; the seventh call finds the end.");
        Check.Sequence(["b00", "b03", "b04"], pages.SelectMany(p => p.Items.Ids()), "The matches.");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    public async Task The_end_of_the_data_within_the_budget_is_the_end_also_when_the_last_record_uses_it_up()
    {
        var store = await FilledAsync();
        var shelf = store.In("b").Query();

        var exact = await shelf.MaxScanned(7).PageAsync(10);
        var more = await shelf.MaxScanned(8).PageAsync(10);
        var less = await shelf.MaxScanned(6).PageAsync(10);
        var rest = await shelf.MaxScanned(6).PageAsync(10, less.Cursor);

        Check.Equal((7, false, true), (exact.Items.Count, exact.ScanBudgetEnded, exact.Cursor is null), "Seven records with a budget of 7: all of them, and the end (items, budget ended, no cursor).");
        Check.Equal((7, false, true), (more.Items.Count, more.ScanBudgetEnded, more.Cursor is null), "Seven records with a budget of 8.");
        Check.Equal((6, true, false), (less.Items.Count, less.ScanBudgetEnded, less.Cursor is null), "Seven records with a budget of 6: one is left.");
        Check.Sequence(["b06"], rest.Items.Ids(), "The page behind the cursor.");
        Check.Equal((false, true), (rest.ScanBudgetEnded, rest.Cursor is null), "The page behind the cursor is the end.");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    public async Task A_page_that_is_full_when_the_budget_ends_has_a_cursor_and_says_so()
    {
        var store = await FilledAsync();
        var shelf = store.In("b").Query();

        var atPageEnd = await shelf.MaxScanned(5).PageAsync(5);
        var oneMore = await shelf.MaxScanned(6).PageAsync(5);
        var before = await shelf.MaxScanned(4).PageAsync(5);
        var afterPageEnd = await shelf.PageAsync(5, atPageEnd.Cursor);
        var afterOneMore = await shelf.PageAsync(5, oneMore.Cursor);
        var afterBefore = await shelf.PageAsync(5, before.Cursor);

        Check.Equal((5, true, false), (atPageEnd.Items.Count, atPageEnd.ScanBudgetEnded, atPageEnd.Cursor is null), "Budget 5, page size 5: the page is full, records are left, and no further match is known (items, budget ended, no cursor).");
        Check.Equal((5, false, false), (oneMore.Items.Count, oneMore.ScanBudgetEnded, oneMore.Cursor is null), "Budget 6, page size 5: the sixth record is a further match, so this is a page as without a budget.");
        Check.Equal((4, true, false), (before.Items.Count, before.ScanBudgetEnded, before.Cursor is null), "Budget 4, page size 5: the budget ends before the page is full.");
        Check.Sequence(["b05", "b06"], afterPageEnd.Items.Ids(), "Behind the cursor of the full page whose budget ended.");
        Check.Sequence(["b05", "b06"], afterOneMore.Items.Ids(), "Behind the cursor of the page as without a budget.");
        Check.Sequence(["b04", "b05", "b06"], afterBefore.Items.Ids(), "Behind the cursor of the page of four.");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    public async Task A_cursor_of_a_page_whose_budget_ended_can_lead_to_an_empty_last_page()
    {
        var store = await FilledAsync();

        // The library evaluates this condition, because the default of Words fulfils it (Q-4): all seven records are read.
        var query = store.In("b").Query().Where(x => x.Words < 5).MaxScanned(5);

        var first = await query.PageAsync(5);
        var second = await query.PageAsync(5, first.Cursor);

        Check.Equal((5, true, false), (first.Items.Count, first.ScanBudgetEnded, first.Cursor is null), "The five matches are the first five records: the page is full and the budget used up, b05 and b06 are not examined.");
        Check.Equal((0, false, true), (second.Items.Count, second.ScanBudgetEnded, second.Cursor is null), "Behind the cursor nothing matches: an empty last page.");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    [Trait("Rule", "Q-10")]
    public async Task The_cursor_is_that_of_the_query_with_or_without_a_budget()
    {
        var store = await FilledAsync();
        var query = store.In("a").Query().Where(x => x.Body!.Contains("needle")).AllowClientEvaluation();
        var expected = (await query.ToListAsync()).Ids().ToList();

        var first = await query.MaxScanned(7).PageAsync(5);
        var second = await query.PageAsync(4, first.Cursor);
        var third = await query.MaxScanned(3).PageAsync(4, second.Cursor);
        var rest = await query.PageAsync(100, third.Cursor);
        var again = await query.MaxScanned(7).PageAsync(5, first.Cursor);

        Check.Equal(true, first.ScanBudgetEnded, "The first page ends with its budget of 7.");
        Check.Equal((4, false), (second.Items.Count, second.ScanBudgetEnded), "The cursor of a page whose budget ended, used without a budget: a full page.");
        Check.Sequence(expected, new[] { first, second, third, rest }.SelectMany(p => p.Items.Ids()), "Pages with a budget of 7, without, with 3 and without, each behind the cursor of the one before.");
        Check.Sequence(second.Items.Ids().Take(again.Items.Count), again.Items.Ids(), "The same cursor used a second time starts at the same place (Q-16).");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("a").Query().MaxScanned(7).PageAsync(5, first.Cursor), "The cursor of a query with other conditions.");
    }

    // Calls without a cursor (Q-31)

    public static TheoryData<string> CallNames => [.. Calls.Keys];

    private static readonly Dictionary<string, Func<IStoreQuery<Article>, Task<int>>> Calls = new()
    {
        ["ToListAsync"] = async q => (await q.ToListAsync()).Count,
        ["AsAsyncEnumerable"] = async q => await q.AsAsyncEnumerable().CountAsync(),
        ["FirstOrDefaultAsync"] = async q => await q.FirstOrDefaultAsync() is null ? 0 : 1,
        ["CountAsync"] = q => q.CountAsync(),
        ["PageAtAsync"] = async q => (await q.PageAtAsync(1, 5)).TotalCount!.Value,
        ["PageAtAsync without the total"] = async q => (await q.PageAtAsync(1, 5, withTotal: false)).Items.Count,
        ["ToListAsync with Select"] = async q => (await q.Select(x => x.Id).ToListAsync()).Count,
        ["FirstOrDefaultAsync with Select"] = async q => await q.Select(x => x.Id).FirstOrDefaultAsync() is null ? 0 : 1,
        ["PageAtAsync with Select"] = async q => (await q.Select(x => x.Id).PageAtAsync(1, 5)).TotalCount!.Value,
    };

    [StorageTheory, MemberData(nameof(CallNames))]
    [Trait("Rule", "Q-31")]
    public async Task A_call_that_cannot_return_a_cursor_throws_instead_of_returning_an_incomplete_result(string call)
    {
        var store = await FilledAsync();
        var search = store.In("a").Query().Where(x => x.Body!.Contains("no such text")).AllowClientEvaluation();

        var exception = await Check.ThrowsAsync<ScanBudgetExceededException>(() => Calls[call](search.MaxScanned(Articles.OnShelfA - 1)), $"{call} of a search without a match in 40 records, with a budget of 39.");
        var enough = await Calls[call](search.MaxScanned(Articles.OnShelfA));

        Check.Equal(Articles.OnShelfA - 1, exception.MaxScanned, "The exception names the budget.");
        Check.Contains("39", exception.Message, "The message names the budget.");
        Check.Equal(0, enough, $"{call} with a budget of 40, which the last record uses up: no match, and no exception.");
    }

    [StorageFact]
    [Trait("Rule", "Q-31")]
    public async Task A_call_that_is_done_within_the_budget_succeeds()
    {
        var store = await FilledAsync();
        var shelf = store.In("a").Query();
        var fromThird = shelf.Where(x => x.Words % 100 >= 3).AllowClientEvaluation();
        var byBob = shelf.Where(x => x.Author == "bob");

        Check.Equal("a03", (await fromThird.MaxScanned(4).FirstOrDefaultAsync())?.Value.Id, "FirstOrDefaultAsync finds its match as the fourth record of a budget of 4.");
        await Check.ThrowsAsync<ScanBudgetExceededException>(() => fromThird.MaxScanned(3).FirstOrDefaultAsync(), "FirstOrDefaultAsync with a budget of 3: the first three records do not match.");
        Check.Sequence(["a00", "a01", "a02"], (await shelf.MaxScanned(3).PageAtAsync(1, 3, withTotal: false)).Items.Ids(), "PageAtAsync without the total: the page is complete within the budget of 3.");
        await Check.ThrowsAsync<ScanBudgetExceededException>(() => shelf.MaxScanned(2).PageAtAsync(1, 3, withTotal: false), "PageAtAsync without the total with a budget of 2 for a page of 3.");
        await Check.ThrowsAsync<ScanBudgetExceededException>(() => shelf.MaxScanned(3).PageAtAsync(1, 3), "PageAtAsync with the total needs all records.");
        Check.Equal(Articles.OnShelfA, await shelf.MaxScanned(Articles.OnShelfA).CountAsync(), "CountAsync of a shelf of 40 with a budget of 40.");
        await Check.ThrowsAsync<ScanBudgetExceededException>(() => shelf.MaxScanned(Articles.OnShelfA - 1).CountAsync(), "CountAsync of a shelf of 40 with a budget of 39.");
        Check.Equal(12, (await byBob.MaxScanned(12).ToListAsync()).Count, "ToListAsync through an index with twelve rows and a budget of 12.");
        await Check.ThrowsAsync<ScanBudgetExceededException>(() => byBob.MaxScanned(11).ToListAsync(), "ToListAsync through an index with twelve rows and a budget of 11.");
        var numbered = await byBob.MaxScanned(12).PageAtAsync(2, 5);
        Check.Equal((5, (int?)12), (numbered.Items.Count, numbered.TotalCount), "PageAtAsync that counts index rows (Q-17), with a budget of 12 for twelve rows.");
        await Check.ThrowsAsync<ScanBudgetExceededException>(() => byBob.MaxScanned(11).PageAtAsync(2, 5), "PageAtAsync that counts index rows, with a budget of 11 for twelve rows.");
    }

    [StorageFact]
    [Trait("Rule", "Q-31")]
    public async Task AsAsyncEnumerable_returns_the_matches_among_the_records_of_the_budget_and_then_throws()
    {
        var store = await FilledAsync();
        var ids = new List<string>();

        var exception = await Check.ThrowsAsync<ScanBudgetExceededException>(async () =>
        {
            await foreach (var article in store.In("b").Query().MaxScanned(4).AsAsyncEnumerable())
                ids.Add(article.Value.Id);
        }, "Streaming seven records with a budget of 4.");

        Check.Sequence(["b00", "b01", "b02", "b03"], ids, "The records returned before the exception.");
        Check.Equal(4, exception.MaxScanned, "The budget.");
    }

    [StorageFact]
    [Trait("Rule", "Q-31")]
    [Trait("Rule", "Q-24")]
    public async Task DeleteAllAsync_stops_with_a_cursor_when_the_budget_ends()
    {
        var store = await FilledAsync();
        var query = store.In("a").Query().Where(x => x.Words % 3 == 0).AllowClientEvaluation();

        var first = await query.MaxScanned(10).DeleteAllAsync();
        var afterFirst = (await store.In("a").Query().ToListAsync()).Ids().ToList();
        var results = new List<DeleteAllResult> { first };
        while (results[^1].Cursor is { } cursor)
        {
            results.Add(await query.MaxScanned(10).DeleteAllAsync(new DeleteAllOptions { Cursor = cursor }));
            Assert.True(results.Count < 50, "Deleting does not end.");
        }

        Check.Equal(4, first.Deleted, "Deleted by the first call: the matches among the first ten records, a00, a03, a06 and a09.");
        Assert.True(first.Cursor is not null, "The first call stopped with a cursor.");
        Check.Sequence(Articles.All().Where(a => a.Shelf == "a" && a.Words is not (0 or 3 or 6 or 9)).Select(a => a.Id), afterFirst, "The records left after the first call.");
        Check.Sequence([4, 3, 3, 4], results.Select(r => r.Deleted), "Deleted by each call with a budget of 10 on 40 records; the last one finds the end.");
        Check.Sequence(Articles.All().Where(a => a.Shelf == "a" && a.Words % 3 != 0).Select(a => a.Id), (await store.In("a").Query().ToListAsync()).Ids(), "The records left at the end: those that do not match.");
    }

    public static TheoryData<string> IndexPaths => ["newest first", "an index in key order"];

    [StorageTheory, MemberData(nameof(IndexPaths))]
    [Trait("Rule", "Q-31")]
    [Trait("Rule", "Q-29")]
    public async Task DeleteAllAsync_through_an_index_examines_all_candidates_of_its_budget_when_it_deletes_in_several_chunks(string path)
    {
        const int Budget = 125;
        var store = Host<Article>(s => Article.Declare(s)).Store<Article>();
        await store.FillAsync(Enumerable.Range(0, 400).Select(i => Articles.Create("s", i) with { Id = $"s{i:000}", Isbn = $"isbn-{i}" }));
        var candidates = path == "newest first" ? store.In("s").Query().NewestFirst() : store.In("s").Query().Where(x => x.Author == "bob");
        Check.Equal(AccessPath.Index, candidates.Explain().Path, "The query reads index rows and, several at a time, their records.");

        // Ten of eleven candidates match: the hundredth match, with which the first chunk of deletes is full, is about candidate 110,
        // and the records of some candidates behind it have been read by then. They are examined by the next chunk, not lost to the budget.
        var query = candidates.Where(x => x.Words % 11 != 0).AllowClientEvaluation();
        var inOrder = (await candidates.ToListAsync()).Select(x => x.Value).ToList();
        var others = (await store.In("s").Query().ToListAsync()).Ids().Except(inOrder.Select(a => a.Id)).ToList();
        var within = inOrder.Take(Budget).Where(a => a.Words % 11 != 0).Select(a => a.Id).ToList();
        Assert.True(within.Count > 100 && inOrder.Count > Budget, $"The test needs more than one chunk of 100 matches within the budget, not {within.Count}, and candidates behind it.");

        var first = await query.MaxScanned(Budget).DeleteAllAsync();
        var left = (await store.In("s").Query().ToListAsync()).Ids().ToList();
        var calls = 1;
        for (var cursor = first.Cursor; cursor is not null; calls++)
        {
            cursor = (await query.MaxScanned(Budget).DeleteAllAsync(new DeleteAllOptions { Cursor = cursor })).Cursor;
            Assert.True(calls < 50, "Deleting does not end.");
        }

        Check.Equal(within.Count, first.Deleted, $"Deleted by the first call: the matches among the first {Budget} candidates.");
        Assert.True(first.Cursor is not null, "The first call stopped with a cursor.");
        Check.Sequence(inOrder.Select(a => a.Id).Except(within).Concat(others).Order(StringComparer.Ordinal), left, $"The records left after the first call: all but the matches among the first {Budget} candidates.");
        Check.Equal((inOrder.Count + Budget - 1) / Budget, calls, $"Calls until the end for {inOrder.Count} candidates: each examines {Budget} candidates.");
        Check.Sequence(
            inOrder.Where(a => a.Words % 11 == 0).Select(a => a.Id).Concat(others).Order(StringComparer.Ordinal), (await store.In("s").Query().ToListAsync()).Ids(),
            "The records left at the end: those that do not match.");
    }

    [StorageFact]
    [Trait("Rule", "Q-31")]
    [Trait("Rule", "Q-24")]
    public async Task DeleteAllAsync_within_its_budget_ends_without_a_cursor_and_MaxRecords_still_stops_it()
    {
        var store = await FilledAsync();
        var query = store.In("b").Query();

        var two = await query.MaxScanned(7).DeleteAllAsync(new DeleteAllOptions { MaxRecords = 2 });
        var rest = await query.MaxScanned(5).DeleteAllAsync(new DeleteAllOptions { Cursor = two.Cursor });

        Check.Equal((2, true), (two.Deleted, two.Cursor is not null), "MaxRecords 2 with a budget of 7: two are deleted and a cursor leads on.");
        Check.Equal((5, true), (rest.Deleted, rest.Cursor is null), "The five that are left with a budget of 5: all deleted, and the end.");
        Check.Equal(0, await query.CountAsync(), "Records left on the shelf.");
    }

    [StorageFact]
    [Trait("Rule", "Q-31")]
    [Trait("Rule", "Q-28")]
    public async Task A_query_with_Select_keeps_the_budget()
    {
        var store = await FilledAsync();
        var ids = store.In("b").Query().MaxScanned(3).Select(x => x.Id);

        var pages = await Articles.PagesAsync((size, cursor) => ids.PageAsync(size, cursor), 10, "Select with a budget of 3");

        Check.Equal("3+ 3+ 1.", Show(pages), "Pages of seven records with a budget of 3 (items, + budget ended, . last).");
        Check.Sequence(["b00", "b01", "b02", "b03", "b04", "b05", "b06"], pages.SelectMany(p => p.Items.Select(x => x.Value)), "The ids of all pages.");
        await Check.ThrowsAsync<ScanBudgetExceededException>(() => ids.ToListAsync(), "ToListAsync with Select and a budget of 3 for seven records.");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    [Trait("Rule", "Q-26")]
    public void A_query_of_another_implementation_says_that_it_has_neither_budget_nor_Select()
    {
        IStoreQuery<Article> foreign = new ForeignQuery();

        Check.Throws<NotSupportedException>(() => foreign.MaxScanned(5), "MaxScanned of an implementation from before it.");
        Check.Throws<NotSupportedException>(() => foreign.Select(x => x.Id), "Select of an implementation from before it.");
    }

    /// <summary>An implementation of the interface as it was before MaxScanned and Select.</summary>
    private sealed class ForeignQuery : IStoreQuery<Article>
    {
        public IStoreQuery<Article> Where(Expression<Func<Article, bool>> predicate) => this;

        public IStoreQuery<Article> OrderBy<TProperty>(Expression<Func<Article, TProperty>> property) => this;

        public IStoreQuery<Article> OrderByDescending<TProperty>(Expression<Func<Article, TProperty>> property) => this;

        public IStoreQuery<Article> NewestFirst() => this;

        public IStoreQuery<Article> AllowScan() => this;

        public IStoreQuery<Article> AllowClientEvaluation() => this;

        public QueryPlan Explain() => new(AccessPath.TableScan, null, false);

        public IAsyncEnumerable<Stored<Article>> AsAsyncEnumerable(CancellationToken cancellationToken = default) => AsyncEnumerable.Empty<Stored<Article>>();

        public Task<IReadOnlyList<Stored<Article>>> ToListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<Stored<Article>>>([]);

        public Task<Stored<Article>?> FirstOrDefaultAsync(CancellationToken cancellationToken = default) => Task.FromResult<Stored<Article>?>(null);

        public Task<int> CountAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);

        public Task<Page<Article>> PageAsync(int size, string? cursor = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<Article>([], null));
    }
}

public sealed class ScanBudgetTests_FakeWithShortPages() : ScanBudgetTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

public sealed class ScanBudgetTests_Fake() : ScanBudgetTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class ScanBudgetTests_Azurite() : ScanBudgetTests(new AzuriteEnvironment());

/// <summary>SPEC T-2, T-8: on the in-memory account, which returns only the columns a call asks for and cuts pages short.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class ScanBudgetTests_InMemory() : ScanBudgetTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));
