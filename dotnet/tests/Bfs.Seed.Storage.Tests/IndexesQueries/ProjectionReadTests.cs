namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC Q-27: what a query with Select reads. Needs the log and the hooks of the fake, which returns only the columns asked for.</summary>
[Trait("Area", "IndexesQueries")]
public sealed class ProjectionReadTests() : FakeStorageTest
{
    /// <summary>The columns of the library that every selection asks for: nulls, long values, creation and expiry.</summary>
    private static readonly string[] LibraryColumns = ["_overflow", "_null", "_added", "_creation", "_expires"];

    private static Func<BackendCall, bool> BlobRead => c => c.Kind == CallKind.ReadBlob;

    private async Task<TestHost> FilledAsync(Func<StoreBuilder<Article>, StoreBuilder<Article>>? declare = null)
    {
        var host = Host<Article>(s => (declare ?? Article.Declare)(s));
        await host.Store<Article>().FillAsync();
        host.Fake.ClearLog();
        return host;
    }

    private static string Columns(BackendCall call) => call.Columns is null ? "whole rows" : string.Join(",", call.Columns.Order(StringComparer.Ordinal));

    private static string Expected(params string[] columns) => string.Join(",", columns.Concat(LibraryColumns).Order(StringComparer.Ordinal));

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task A_scan_asks_for_the_columns_of_the_selector_and_those_of_the_library()
    {
        var host = await FilledAsync();

        var result = await host.Store<Article>().In("a").Query().Select(x => new { x.Id, x.Title, x.Words }).ToListAsync();

        Check.Equal(Articles.OnShelfA, result.Count, "All records of the shelf.");
        var queries = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).ToList();
        Assert.True(queries.Count > 0, $"The scan queries the table. Calls:\n{host.Fake.Log}");
        Assert.All(queries, q => Check.Equal(Expected("Id", "Headline", "Words"), Columns(q), $"Columns of a query: Id, Title (stored as Headline), Words and those of the library. Calls:\n{host.Fake.Log}"));
        Check.Equal(0, host.Fake.Calls.Count(BlobRead), $"Blobs read: Body and Scan are not selected. Calls:\n{host.Fake.Log}");
        Check.Equal(0, host.Fake.Calls.Count(c => c.Kind == CallKind.Get), $"Rows read one by one. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task A_query_without_Select_reads_whole_rows_as_before()
    {
        var host = await FilledAsync();

        await host.Store<Article>().In("a").Query().ToListAsync();
        var blobs = host.Fake.Calls.Count(BlobRead);
        await host.Store<Article>().In("a").Query().OrderBy(x => x.Author).PageAsync(5);

        Assert.All(host.Fake.Calls.Where(c => c.IsRead), c => Check.Equal("whole rows", Columns(c), $"Columns of a read without Select. Calls:\n{host.Fake.Log}"));
        Check.Equal(4 + 1, blobs, $"Blobs read by a full read of the shelf: four long bodies and one scan. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "M-6")]
    public async Task Long_values_are_fetched_only_for_properties_that_are_read()
    {
        var host = await FilledAsync();
        var shelf = host.Store<Article>().In("a").Query();

        var bodies = await shelf.Select(x => new { x.Id, x.Body }).ToListAsync();
        var afterBodies = host.Fake.Calls.Count(BlobRead);
        var scans = await shelf.Where(x => x.Id == "a05").Select(x => new { x.Scan }).ToListAsync();
        var afterScans = host.Fake.Calls.Count(BlobRead);
        var searched = await shelf.Where(x => x.Body!.Contains("needle 23")).AllowClientEvaluation().Select(x => new { x.Id }).ToListAsync();
        var afterSearch = host.Fake.Calls.Count(BlobRead);

        Check.Sequence(Articles.All().Where(a => a.Shelf == "a").Select(a => a.Body), bodies.Select(x => x.Value.Body), "The bodies, long ones included.");
        Check.Equal(4, afterBodies, $"Blobs read for the bodies: the four that are too long for a column, not the scan. Calls:\n{host.Fake.Log}");
        Check.Equal(70_000, scans.Single().Value.Scan?.Length, "The scan of a05.");
        Check.Equal(4 + 1, afterScans, $"Blobs read after the scan of one record: one more. Calls:\n{host.Fake.Log}");
        Check.Sequence(["a23"], searched.Select(x => x.Value.Id), "The record whose long body contains the text.");
        Check.Equal(4 + 1 + 4, afterSearch, $"Blobs read by a search in the body: the four long bodies, for the condition; not the scan. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task The_columns_of_the_conditions_are_read_too_and_a_condition_on_the_whole_record_reads_whole_rows()
    {
        var host = await FilledAsync(Article.DeclarePlain);
        var shelf = host.Store<Article>().In("a").Query();

        await shelf.Where(x => x.Words > 30 && x.Rating != 1).Select(x => x.Id).ToListAsync();
        var conditions = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();
        host.Fake.ClearLog();
        await shelf.Where(x => x.Summary.Length > 3).AllowClientEvaluation().Select(x => x.Id).ToListAsync();
        var computed = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();
        host.Fake.ClearLog();
        await shelf.Where(x => x.Words > 30).Select(x => new { x.Shelf, x.Id, x.Title, x.Body, x.Scan, x.Words, x.Rating, x.Author, x.Language, x.Isbn, x.Labels, x.State, x.Price, x.Until }).ToListAsync();
        var everything = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();

        Check.Sequence([Expected("Id", "Words", "Rating")], conditions, "Columns of a query that selects the id, with conditions on Words and Rating.");
        Check.Sequence(["whole rows"], computed, "Columns of a query with a condition on a computed property: it can depend on any column.");
        Check.Sequence(["whole rows"], everything, "Columns of a query whose selector reads every property.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task Through_an_index_the_records_are_read_with_the_columns_of_selector_conditions_and_index()
    {
        var host = await FilledAsync();
        var store = host.Store<Article>();

        var ordered = await store.In("a").Query().OrderBy(x => x.Author).Where(x => x.Words > 3).Select(x => x.Id).PageAsync(5);
        var inOrder = host.Fake.Calls.ToList();
        host.Fake.ClearLog();
        var newest = await store.In("a").Query().NewestFirst().Select(x => x.Title!).PageAsync(5);
        var newestFirst = host.Fake.Calls.ToList();
        host.Fake.ClearLog();
        var global = await store.QueryAllPartitions().Where(x => x.Language == "de").Select(x => x.Id).PageAsync(5);
        var globally = host.Fake.Calls.ToList();

        Check.Equal(5, ordered.Items.Count, "A page in the order of the index on Author.");
        Assert.All(inOrder.Where(c => c.Kind == CallKind.Query), c => Check.Equal("whole rows", Columns(c), "Index rows are read whole: they are narrow."));
        Assert.All(inOrder.Where(c => c.Kind == CallKind.Get), c => Check.Equal(Expected("Id", "Words", "Author"), Columns(c), "Columns of a record read through the index on Author, selecting the id with a condition on Words."));
        Assert.True(inOrder.Count(c => c.Kind == CallKind.Get) >= 5, "The records are read one by one.");
        Check.Equal(0, inOrder.Count(BlobRead), "Blobs read: Body is not selected.");

        Check.Sequence(["Title a39", "Title a38", "Title a37", "Title a36", "Title a35"], newest.Items.Select(x => x.Value), "The newest five.");
        Assert.All(newestFirst.Where(c => c.Kind == CallKind.Get), c => Check.Equal(Expected("Headline"), Columns(c), "Columns of a record read newest first, selecting the title."));

        Check.Equal(5, global.Items.Count, "A page of the global index on Language.");
        Assert.All(globally.Where(c => c.Kind == CallKind.Get), c => Check.Equal(Expected("Id", "Language"), Columns(c), "Columns of a record read through the global index on Language, selecting the id."));
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task An_expiring_store_also_asks_for_the_property_that_tells_the_expiry()
    {
        var host = await FilledAsync(Article.DeclareExpiring);

        await host.Store<Article>().In("a").Query().Select(x => x.Id).ToListAsync();

        Assert.All(host.Fake.Calls.Where(c => c.Kind == CallKind.Query), c => Check.Equal(Expected("Id", "Until"), Columns(c), "Columns of a scan of a store with ExpiresAt(Until), selecting the id."));
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task A_type_that_does_not_reveal_its_defaults_gets_the_columns_of_its_constructor_for_properties_it_initializes()
    {
        var host = Host<Strict>(Strict.Declare);
        var store = host.Store<Strict>();
        await store.AddAsync(new Strict("g", "1", "one") { Count = 1, Text = "t" });
        host.Fake.ClearLog();

        await store.In("g").Query().Select(x => new { x.Count }).ToListAsync();
        var initialized = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();
        host.Fake.ClearLog();
        await store.In("g").Query().Where(x => x.Level > 0).Select(x => new { x.Name }).ToListAsync();
        var conditional = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();
        host.Fake.ClearLog();
        await store.In("g").Query().Where(x => x.Name != "two").Select(x => new { x.Name }).ToListAsync();
        var parameters = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();

        Check.Sequence([Expected("Count", "Group", "Id", "Name")], initialized,
            "Columns for a property the constructor does not take: its own and those of the constructor parameters, with which the type says what a missing column stands for; not Text, Level, Tags.");
        Check.Sequence([Expected("Level", "Group", "Id", "Name")], conditional, "Columns for a condition on such a property.");
        Check.Sequence([Expected("Name")], parameters, "Columns for a constructor parameter, whose default the parameter tells (M-5): only its own.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task A_constructor_with_parameters_does_not_make_a_query_with_conditions_read_their_columns()
    {
        var host = Host<Span>(Span.Declare);
        var store = host.Store<Span>();
        var start = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        await store.AddAsync(new Span("g", "1", start, start.AddDays(1)) { Note = "n" });
        host.Fake.ClearLog();

        await store.In("g").Query().Where(x => x.From >= start).Select(x => new { x.Note }).ToListAsync();
        var compared = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();
        host.Fake.ClearLog();
        await store.In("g").Query().Where(x => x.From.Day == 1).AllowClientEvaluation().Select(x => new { x.Note }).ToListAsync();
        var written = host.Fake.Calls.Where(c => c.Kind == CallKind.Query).Select(Columns).Distinct().ToList();

        Check.Sequence([Expected("Note", "From")], compared, "Columns for a condition on From, selecting Note: not To, Group, Id, which only a constructor would need.");
        Check.Sequence([Expected("Note", "From")], written, "The same for a condition evaluated as written.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "Q-12")]
    public async Task A_record_that_changes_while_an_index_query_runs_is_decided_in_its_current_state()
    {
        var host = await FilledAsync();
        var other = Host<Article>(s => Article.Declare(s)).Store<Article>();
        var changed = false;

        // After the index rows of bob are read: one record moves to another author, one gets a new title, one is deleted.
        host.Fake.RunAfter(c => c.Kind == CallKind.Query && c.RowsReturned > 0 && !changed, async () =>
        {
            changed = true;
            await other.In("a").ModifyAsync("a01", a => a with { Author = "ann" });
            await other.In("a").ModifyAsync("a04", a => a with { Title = "Changed" });
            await other.In("a").DeleteAsync("a07");
        });

        var titles = await host.Store<Article>().In("a").Query().Where(x => x.Author == "bob").Select(x => new { x.Id, x.Title }).ToListAsync();

        Assert.True(changed, "The other instance wrote while the query ran.");
        Assert.DoesNotContain(titles, t => t.Value.Id is "a01" or "a07");
        Check.Equal("Changed", titles.Single(t => t.Value.Id == "a04").Value.Title, "The record that still matches comes in its current state (Q-12).");
        Check.Equal(12 - 2, titles.Count, "The matches: twelve by bob, without the one that changed its author and the one that was deleted.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "M-6")]
    public async Task A_long_value_replaced_while_it_is_read_is_read_again_with_the_selection()
    {
        var host = await FilledAsync();
        var other = Host<Article>(s => Article.Declare(s)).Store<Article>();
        var replaced = false;

        // Between the row and its blob the body is replaced, which deletes the old blob (M-6).
        host.Fake.RunBefore(c => c.Kind == CallKind.ReadBlob && !replaced, async () =>
        {
            replaced = true;
            await other.In("a").ModifyAsync("a03", a => a with { Body = new string('y', Articles.LongBody) });
        });

        var bodies = await host.Store<Article>().In("a").Query().Where(x => x.Id.StartsWith("a0")).Select(x => new { x.Id, x.Body }).ToListAsync();

        Assert.True(replaced, "The other instance replaced the body while the query ran.");
        Check.Equal(new string('y', Articles.LongBody), bodies.Single(b => b.Value.Id == "a03").Value.Body, "The body of a03: the new one, read again.");
        Check.Equal(10, bodies.Count, "All ten records of the range.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "B-6")]
    public async Task A_failure_of_the_backend_passes_through_and_the_query_can_be_run_again()
    {
        var host = await FilledAsync();
        var query = host.Store<Article>().In("a").Query().NewestFirst().Select(x => x.Id);
        host.Fake.FailBefore(c => c.Kind == CallKind.Get, new IOException("The network is down."), nth: 3);

        var exception = await Check.ThrowsAsync<IOException>(() => query.PageAsync(10), "The third read of a record fails.");
        var page = await query.PageAsync(10);

        Check.Equal("The network is down.", exception.Message, "The exception of the backend, unchanged.");
        Check.Sequence(Enumerable.Range(30, 10).Reverse().Select(i => $"a{i}"), page.Items.Select(x => x.Value), "The page, read again.");
    }
}
