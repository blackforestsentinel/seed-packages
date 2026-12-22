namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC Q-29: what a query with a scan budget reads. Needs the log and the faults of the fake.</summary>
[Trait("Area", "IndexesQueries")]
public sealed class ScanBudgetReadTests() : FakeStorageTest
{
    private const int Many = 300;

    private static Func<BackendCall, bool> Query => c => c.Kind == CallKind.Query;

    private static Func<BackendCall, bool> Get => c => c.Kind == CallKind.Get;

    /// <summary>300 records on shelf s, in key order s000 to s299.</summary>
    private async Task<TestHost> FilledAsync(Func<StoreBuilder<Article>, StoreBuilder<Article>> declare)
    {
        var host = Host<Article>(s => declare(s));
        await host.Store<Article>().FillAsync(Enumerable.Range(0, Many).Select(i => Articles.Create("s", i) with { Id = $"s{i:000}", Isbn = $"isbn-{i}" }));
        host.Fake.ClearLog();
        return host;
    }

    [StorageTheory]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(64)]
    [Trait("Rule", "Q-29")]
    public async Task A_scan_asks_the_backend_for_no_more_rows_than_the_budget_has_left_and_one(int budget)
    {
        var host = await FilledAsync(Article.DeclarePlain);
        var search = host.Store<Article>().In("s").Query().Where(x => x.Title!.Contains("no such title")).AllowClientEvaluation().MaxScanned(budget);

        var page = await search.PageAsync(100);

        Check.Equal((0, true, false), (page.Items.Count, page.ScanBudgetEnded, page.Cursor is null), "A search without a match in 300 records: no items, the budget ended, a cursor.");
        Check.Equal(budget + 1, host.Fake.RowsReturned, $"Rows the backend returned for a budget of {budget}: those of the budget and the one that tells that more follow. Calls:\n{host.Fake.Log}");
        Assert.All(host.Fake.Calls.Where(Query), c => Assert.True(c.MaxRows <= budget + 1, $"A query asked for {c.MaxRows} rows with a budget of {budget}. Calls:\n{host.Fake.Log}"));
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    public async Task Each_call_reads_on_behind_the_last_record_examined_so_all_calls_together_read_every_row_once()
    {
        var host = await FilledAsync(Article.DeclarePlain);
        var search = host.Store<Article>().In("s").Query().Where(x => x.Title!.EndsWith("7")).AllowClientEvaluation().MaxScanned(40);

        var pages = await Articles.PagesAsync((size, cursor) => search.PageAsync(size, cursor), 50, "A search with a budget of 40");

        Check.Equal(30, pages.Sum(p => p.Items.Count), "Matches: the titles that end with 7.");
        Check.Equal(8, pages.Count, "Calls for 300 records with a budget of 40: seven that use it up and one for the last 20.");
        Check.Equal(Many + 7, host.Fake.RowsReturned, $"Rows the backend returned to all calls: every record once, and for each call that stopped the row that told it that more follow. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    public async Task Through_an_index_the_budget_limits_index_rows_and_records()
    {
        var host = await FilledAsync(Article.Declare);
        var search = host.Store<Article>().In("s").Query().NewestFirst().Where(x => x.Title!.Contains("no such title")).AllowClientEvaluation().MaxScanned(6);

        var page = await search.PageAsync(20);

        Check.Equal((0, true), (page.Items.Count, page.ScanBudgetEnded), "A search newest first without a match: no items, the budget ended.");
        Check.Equal(6, host.Fake.Calls.Count(Get), $"Records read with a budget of 6. Calls:\n{host.Fake.Log}");
        Check.Equal(7, host.Fake.Calls.Where(Query).Sum(c => c.RowsReturned), $"Index rows read with a budget of 6: six and the one that tells that more follow. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-29")]
    public async Task An_index_range_in_key_order_reads_all_its_index_rows_but_only_the_records_of_the_budget()
    {
        var host = await FilledAsync(Article.Declare);
        var range = host.Store<Article>().In("s").Query().Where(x => string.Compare(x.Author, "b") >= 0);
        Check.Equal(AccessPath.Index, range.Explain().Path, "The query reads the index on Author.");
        var matches = (await range.ToListAsync()).Count;
        host.Fake.ClearLog();

        var page = await range.MaxScanned(4).PageAsync(20);

        Check.Equal((4, true), (page.Items.Count, page.ScanBudgetEnded), "The first four records by key, and the budget ended.");
        Check.Equal(4, host.Fake.Calls.Count(Get), $"Records read with a budget of 4. Calls:\n{host.Fake.Log}");
        Check.Equal(matches, host.Fake.Calls.Where(Query).Sum(c => c.RowsReturned), $"Index rows read: all of the range, which only then can be put in key order (the exception of Q-29). Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    [Trait("Rule", "B-6")]
    public async Task A_failure_of_the_backend_passes_through_and_the_cursor_before_it_still_works()
    {
        var host = await FilledAsync(Article.DeclarePlain);
        var search = host.Store<Article>().In("s").Query().Where(x => x.Title!.EndsWith("7")).AllowClientEvaluation().MaxScanned(40);
        var first = await search.PageAsync(50);
        host.Fake.FailBefore(Query, new IOException("The network is down."));

        var exception = await Check.ThrowsAsync<IOException>(() => search.PageAsync(50, first.Cursor), "The query of the second call fails.");
        var second = await search.PageAsync(50, first.Cursor);

        Check.Equal("The network is down.", exception.Message, "The exception of the backend, unchanged.");
        Check.Sequence(["s007", "s017", "s027", "s037"], first.Items.Ids(), "The matches among the first 40 records.");
        Check.Sequence(["s047", "s057", "s067", "s077"], second.Items.Ids(), "The matches among the next 40, read with the same cursor after the failure.");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_token_cancels_a_query_with_a_budget()
    {
        var host = await FilledAsync(Article.DeclarePlain);
        using var cancellation = new CancellationTokenSource();
        var search = host.Store<Article>().In("s").Query().Where(x => x.Title!.EndsWith("7")).AllowClientEvaluation().MaxScanned(40);
        host.Fake.RunBefore(Query, () => cancellation.CancelAsync());

        await Check.ThrowsAsync<OperationCanceledException>(() => search.PageAsync(50, null, cancellation.Token), "The token is cancelled while the page is read.");
        await Check.ThrowsAsync<OperationCanceledException>(() => search.Select(x => x.Id).ToListAsync(cancellation.Token), "A token that is cancelled already, with Select.");
    }

    [StorageFact]
    [Trait("Rule", "Q-30")]
    [Trait("Rule", "Q-9")]
    public async Task Records_added_and_deleted_between_two_calls_do_not_disturb_the_cursor()
    {
        var host = await FilledAsync(Article.DeclarePlain);
        var store = host.Store<Article>();
        var search = store.In("s").Query().Where(x => x.Title!.EndsWith("7")).AllowClientEvaluation().MaxScanned(40);
        var first = await search.PageAsync(50);

        // The last record examined (s039) goes, one comes before the cursor and one behind it.
        await store.In("s").DeleteAsync("s039");
        await store.AddAsync(Articles.Create("s", 0) with { Id = "s0007", Title = "before the cursor 7" });
        await store.AddAsync(Articles.Create("s", 0) with { Id = "s0407", Title = "behind the cursor 7" });
        var second = await search.PageAsync(50, first.Cursor);

        Check.Sequence(["s0407", "s047", "s057", "s067", "s077"], second.Items.Ids(), "The next 40 records behind the deleted s039: the new one behind the cursor is found, the one before it is not (Q-9).");
    }
}
