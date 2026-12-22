namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC Q-17: pages by number with the total count.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class NumberedPagingTests(StorageEnvironment environment) : StorageTest(environment)
{
    protected static void Declare(StoreBuilder<Ticket> store) => Ticket.Plain(store)
        .Index(x => x.Status)
        .Index(x => x.Priority, descending: true)
        .Index(x => x.Assignee, new IndexOptions { Scope = IndexScope.Global })
        .TrackAdded();

    /// <summary>47 records in partition p and 5 in q; every third is done, the others open; the status of two is 300 characters long.</summary>
    protected async Task<(IStore<Ticket> Store, List<Ticket> All)> FillAsync(TestHost? host = null)
    {
        var store = (host ?? Host<Ticket>(Declare)).Store<Ticket>();
        var all = new List<Ticket>();
        for (var i = 0; i < 52; i++)
        {
            var status = i is 10 or 11 ? new string('o', 299) + (i % 2) : i % 3 == 0 ? "done" : "open";
            all.Add(new Ticket(i < 47 ? "p" : "q", $"t{i:00}") { Status = status, Priority = i % 10, Assignee = i % 2 == 0 ? "kim" : null, Notes = i % 4 == 0 ? "note" : null });
        }

        foreach (var group in all.GroupBy(t => t.Project))
        {
            foreach (var chunk in group.Chunk(20))
                await chunk.Aggregate(store.In(group.Key).BeginUnitOfWork(), (work, ticket) => work.Add(ticket)).CommitAsync();
        }

        return (store, all);
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task Every_page_number_returns_its_part_of_the_query_and_the_total()
    {
        var (store, all) = await FillAsync();
        var expected = all.Where(t => t.Project == "p").Select(t => t.Id).ToList();
        var query = store.In("p").Query();

        for (var number = 1; number <= 6; number++)
        {
            var page = await query.PageAtAsync(number, 10);

            Check.Sequence(expected.Skip((number - 1) * 10).Take(10), Ticket.Ids(page.Items), $"Page {number} of size 10 of 47 records in key order.");
            Check.Equal((number, 10, (int?)47, (int?)5), (page.PageNumber, page.PageSize, page.TotalCount, page.PageCount), $"Number, size, total and number of pages of page {number}.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task Pages_follow_conditions_and_order_of_the_query()
    {
        var (store, all) = await FillAsync();
        var inP = all.Where(t => t.Project == "p").ToList();
        var partition = store.In("p");

        var open = await partition.Query().Where(x => x.Status == "open").PageAtAsync(2, 7);
        var byPriority = await partition.Query().OrderByDescending(x => x.Priority).PageAtAsync(3, 8);
        var filtered = await partition.Query().Where(x => x.Status == "done" && x.Notes == "note").PageAtAsync(1, 3);
        var prefix = await partition.Query().Where(x => x.Status!.StartsWith("o")).PageAtAsync(4, 10);
        var newest = await partition.Query().NewestFirst().PageAtAsync(2, 5);
        var client = await partition.Query().Where(x => x.Notes != null && x.Notes.Contains("ot")).AllowClientEvaluation().PageAtAsync(2, 5);

        var openIds = inP.Where(t => t.Status == "open").Select(t => t.Id).ToList();
        Check.Sequence(openIds.Skip(7).Take(7), Ticket.Ids(open.Items), "Page 2 of the open ones (index on Status), in key order.");
        Check.Equal(openIds.Count, open.TotalCount, "Total of the open ones.");
        var ordered = inP.OrderByDescending(t => t.Priority).ThenBy(t => t.Id, StringComparer.Ordinal).Select(t => t.Id).ToList();
        Check.Sequence(ordered.Skip(16).Take(8), Ticket.Ids(byPriority.Items), "Page 3 in descending order of Priority, ties in key order.");
        Check.Equal(47, byPriority.TotalCount, "Total of the ordered query.");
        var doneWithNote = inP.Where(t => t.Status == "done" && t.Notes == "note").Select(t => t.Id).ToList();
        Check.Sequence(doneWithNote.Take(3), Ticket.Ids(filtered.Items), "Page 1 with a condition beyond the index.");
        Check.Equal(doneWithNote.Count, filtered.TotalCount, "Total with a condition beyond the index: only matches count.");
        var startsWithO = inP.Where(t => t.Status!.StartsWith('o')).Select(t => t.Id).ToList();
        Check.Sequence(startsWithO.Skip(30).Take(10), Ticket.Ids(prefix.Items), "Page 4 of a prefix that covers values of 300 characters too.");
        Check.Equal(startsWithO.Count, prefix.TotalCount, "Total of the prefix: records with long values count once.");
        Check.Sequence(inP.Select(t => t.Id).Reverse().Skip(5).Take(5), Ticket.Ids(newest.Items), "Page 2 newest first.");
        Check.Sequence(inP.Where(t => t.Notes is not null).Select(t => t.Id).Skip(5).Take(5), Ticket.Ids(client.Items), "Page 2 of a condition evaluated by the client.");
        Check.Equal(12, client.TotalCount, "Total of a condition evaluated by the client.");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task Long_values_do_not_distort_pages_and_totals()
    {
        var (store, all) = await FillAsync();
        var longStatus = all[10].Status!;

        var one = await store.In("p").Query().Where(x => x.Status == longStatus).PageAtAsync(1, 5);
        var range = await store.In("p").Query().Where(x => x.Status!.CompareTo("o") > 0 && x.Status!.CompareTo("op") < 0).PageAtAsync(1, 5);

        Check.Sequence(["t10"], Ticket.Ids(one.Items), "Equality on a value of 300 characters whose first 299 another record shares.");
        Check.Equal(1, one.TotalCount, "Its total: the record with the other long value does not count.");
        Check.Sequence(["t10", "t11"], Ticket.Ids(range.Items).Order(StringComparer.Ordinal), "A range between 'o' and 'op', whose rows all have cut values.");
        Check.Equal(2, range.TotalCount, "Total of the range.");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task Pages_behind_the_end_are_empty_and_still_tell_the_total()
    {
        var (store, _) = await FillAsync();
        var query = store.In("q").Query();

        var last = await query.PageAtAsync(2, 3);
        var behind = await query.PageAtAsync(3, 3);
        var none = await store.In("empty").Query().PageAtAsync(1, 10);
        var exact = await query.PageAtAsync(1, 5);

        Check.Sequence(["t50", "t51"], Ticket.Ids(last.Items), "The last page has the rest.");
        Check.Equal((0, (int?)5, (int?)2), (behind.Items.Count, behind.TotalCount, behind.PageCount), "A page behind the last: no items, but the total and the number of pages.");
        Check.Equal((0, (int?)0, (int?)1), (none.Items.Count, none.TotalCount, none.PageCount), "An empty partition: total 0 and one (empty) page.");
        Check.Equal((5, (int?)5, (int?)1), (exact.Items.Count, exact.TotalCount, exact.PageCount), "A page that holds exactly everything.");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task Without_the_total_the_page_is_the_same_and_TotalCount_is_null()
    {
        var (store, all) = await FillAsync();

        var page = await store.In("p").Query().Where(x => x.Status == "open").PageAtAsync(2, 7, withTotal: false);

        Check.Sequence(all.Where(t => t.Project == "p" && t.Status == "open").Select(t => t.Id).Skip(7).Take(7), Ticket.Ids(page.Items), "Page 2 without total.");
        Check.Equal(((int?)null, (int?)null), (page.TotalCount, page.PageCount), "TotalCount and PageCount without total.");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task Arguments_out_of_range_are_rejected_before_anything_is_read()
    {
        var (store, _) = await FillAsync();
        var query = store.In("p").Query();

        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(0, 10), "Page numbers start at 1.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(-1, 10), "A negative page number.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(1, 0), "Page size 0.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(1, 1001), "Page size 1,001; the limit is that of PageAsync (Q-9).");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(1, 10, maxSkip: -1), "A negative maxSkip.");
        var exception = await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(4, 10, maxSkip: 29), "Page 4 of size 10 skips 30 matches; 29 are allowed.");
        Check.Contains("30", exception.Message, "The message names the number of matches to skip.");
        Check.Equal(10, (await query.PageAtAsync(3, 10, maxSkip: 20)).Items.Count, "Page 3 skips 20, which maxSkip 20 allows.");
        Check.Equal(10, (await query.PageAtAsync(1, 10, maxSkip: 0)).Items.Count, "The first page skips nothing.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(1002, 10), "The default of maxSkip is 10,000: page 1,002 of size 10 skips 10,010.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => query.PageAtAsync(int.MaxValue, 1000), "The number of matches to skip does not overflow.");
        Check.Equal(0, (await query.PageAtAsync(1001, 10)).Items.Count, "Page 1,001 of size 10 skips exactly 10,000.");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    [Trait("Rule", "Q-6")]
    public async Task Pages_across_partitions_follow_the_rules_of_the_query()
    {
        var (store, all) = await FillAsync();

        await Check.ThrowsAsync<ScanNotAllowedException>(() => store.QueryAllPartitions().PageAtAsync(1, 10), "Across partitions without an index or AllowScan (Q-6).");
        var scan = await store.QueryAllPartitions().AllowScan().PageAtAsync(5, 10);
        var kim = await store.QueryAllPartitions().Where(x => x.Assignee == "kim").PageAtAsync(3, 10);

        Check.Sequence(all.Select(t => t.Id).Skip(40).Take(10), Ticket.Ids(scan.Items), "Page 5 of the whole table, partition p before q.");
        Check.Equal(52, scan.TotalCount, "Total of the table.");
        Check.Sequence(all.Where(t => t.Assignee == "kim").Select(t => t.Id).Skip(20).Take(10), Ticket.Ids(kim.Items), "Page 3 through the global index.");
        Check.Equal(26, kim.TotalCount, "Total through the global index.");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_token_stops_the_page()
    {
        var (store, _) = await FillAsync();
        using var source = new CancellationTokenSource();
        await source.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(() => store.In("p").Query().PageAtAsync(1, 10, cancellationToken: source.Token), "The token is cancelled.");
    }
}

public sealed class NumberedPagingTests_Fake() : NumberedPagingTests(new FakeEnvironment())
{
    /// <summary>What the cost of a page depends on, which only the log of the fake shows.</summary>
    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task Skipped_matches_cost_an_index_row_each_where_an_index_answers_the_query()
    {
        var host = Host<Ticket>(Declare);
        var (store, all) = await FillAsync(host);
        var matches = all.Count(t => t.Project == "p" && t.Status == "open");
        var query = store.In("p").Query().Where(x => x.Status == "open");

        host.Fake.ClearLog();
        var page = await query.PageAtAsync(4, 5);
        var withTotal = host.Fake.RowsReturned;
        host.Fake.ClearLog();
        var plain = await query.PageAtAsync(4, 5, withTotal: false);
        var withoutTotal = host.Fake.RowsReturned;
        host.Fake.ClearLog();
        await query.ToListAsync();
        var everything = host.Fake.RowsReturned;

        Check.Sequence(Ticket.Ids(page.Items), Ticket.Ids(plain.Items), "The same page with and without the total.");
        Check.Equal(matches, page.TotalCount, "Total.");
        Assert.True(withTotal <= matches + 5 + 2, $"With the total: one index row per match ({matches}) and the 5 records of the page; it read {withTotal} rows. Calls:\n{host.Fake.Log}");
        Assert.True(withoutTotal <= 20 + 5 + 4, $"Without the total: the index rows up to the end of page 4 (20) and the 5 records of the page; it read {withoutTotal} rows.");
        Assert.True(everything >= 2 * matches, $"For comparison, reading all matches takes an index row and a record each: {everything} rows.");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    public async Task A_page_and_its_total_come_from_one_pass()
    {
        var host = Host<Ticket>(Declare);
        var (store, _) = await FillAsync(host);
        host.Fake.ClearLog();

        await store.In("p").Query().PageAtAsync(2, 10);

        Check.Equal(1, host.Fake.Calls.Count(c => c.Kind == CallKind.Query), $"Queries to the backend for page 2 and the total of 47 records in one partition. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-17")]
    [Trait("Rule", "Q-12")]
    public async Task A_record_deleted_while_the_page_is_read_is_left_out()
    {
        var host = Host<Ticket>(Declare);
        var (store, _) = await FillAsync(host);
        var other = Host<Ticket>(Declare).Store<Ticket>();
        host.Fake.RunAfter(c => c.Kind == CallKind.Query, () => other.In("q").DeleteAsync("t48"));

        var page = await store.In("q").Query().Where(x => x.Status == "open").PageAtAsync(1, 10);

        // q has t47 (open), t48 (done), t49 (open), t50 (open), t51 (done). Deleting one that does not match changes nothing.
        Check.Sequence(["t47", "t49", "t50"], Ticket.Ids(page.Items), "The open records of q.");

        host.Fake.RunAfter(c => c.Kind == CallKind.Query, () => other.In("q").DeleteAsync("t49"));
        page = await store.In("q").Query().Where(x => x.Status == "open").PageAtAsync(1, 10);
        Check.Sequence(["t47", "t50"], Ticket.Ids(page.Items), "t49 was deleted after its index row was read: the page leaves it out (Q-12).");
    }

    /// <summary>Another implementation of the interface gets the same result through its public members.</summary>
    [Fact]
    [Trait("Rule", "Q-17")]
    public async Task A_query_of_another_implementation_is_paged_through_its_enumeration()
    {
        var query = new ListQuery([.. Enumerable.Range(0, 23).Select(i => new Stored<Ticket>(new Ticket("p", $"t{i:00}"), default))]);

        var page = await query.PageAtAsync(3, 10);
        var plain = await query.PageAtAsync(2, 10, withTotal: false);

        Check.Sequence(["t20", "t21", "t22"], Ticket.Ids(page.Items), "Page 3 of 23.");
        Check.Equal(((int?)23, (int?)3), (page.TotalCount, page.PageCount), "Total and pages.");
        Check.Sequence(Enumerable.Range(10, 10).Select(i => $"t{i}"), Ticket.Ids(plain.Items), "Page 2 without the total.");
        Check.Equal(20, query.Enumerated, "Without the total the enumeration stops at the end of the page.");
    }

    private sealed class ListQuery(List<Stored<Ticket>> items) : IStoreQuery<Ticket>
    {
        public int Enumerated { get; private set; }

        public async IAsyncEnumerable<Stored<Ticket>> AsAsyncEnumerable([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Enumerated = 0;
            foreach (var item in items)
            {
                await Task.Yield();
                Enumerated++;
                yield return item;
            }
        }

        public IStoreQuery<Ticket> Where(System.Linq.Expressions.Expression<Func<Ticket, bool>> predicate) => throw new NotSupportedException();

        public IStoreQuery<Ticket> OrderBy<TProperty>(System.Linq.Expressions.Expression<Func<Ticket, TProperty>> property) => throw new NotSupportedException();

        public IStoreQuery<Ticket> OrderByDescending<TProperty>(System.Linq.Expressions.Expression<Func<Ticket, TProperty>> property) => throw new NotSupportedException();

        public IStoreQuery<Ticket> NewestFirst() => throw new NotSupportedException();

        public IStoreQuery<Ticket> AllowScan() => throw new NotSupportedException();

        public IStoreQuery<Ticket> AllowClientEvaluation() => throw new NotSupportedException();

        public QueryPlan Explain() => throw new NotSupportedException();

        public Task<IReadOnlyList<Stored<Ticket>>> ToListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Stored<Ticket>?> FirstOrDefaultAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int> CountAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<Page<Ticket>> PageAsync(int size, string? cursor = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}

public sealed class NumberedPagingTests_FakeWithShortPages() : NumberedPagingTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class NumberedPagingTests_Azurite() : NumberedPagingTests(new AzuriteEnvironment());
