using Bfs.Seed.Storage.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-30 to F-32: listing only the files the library tracks (<see cref="FileListOptions.OnlyTracked"/>).</summary>
[Trait("Area", "Files")]
public abstract class FileListTrackedTests(StorageEnvironment environment) : FileTestBase(environment)
{
    private static FileListOptions Tracked(string? prefix = null, string? container = null) => new() { Prefix = prefix, Container = container, OnlyTracked = true };

    private static FileListOptions All(string? prefix = null, string? container = null) => new() { Prefix = prefix, Container = container };

    private FileAdoptOptions InNamed => new() { Container = Named };

    /// <summary>Every page of a listing, so that a test also sees how the pages were cut.</summary>
    private async Task<List<List<FileEntry>>> PagesAsync(int size, FileListOptions options)
    {
        var pages = new List<List<FileEntry>>();
        string? cursor = null;
        do
        {
            var page = await Files.ListAsync(size, cursor, options);
            pages.Add([.. page.Items]);
            cursor = page.Cursor;
            Assert.True(pages.Count < 200, "The listing does not end.");
        }
        while (cursor is not null);
        return pages;
    }

    private async Task<List<string>> NamesAsync(FileListOptions options) => [.. (await PagesAsync(1000, options)).SelectMany(p => p).Select(e => e.Name)];

    /// <summary>Changes the state in the tracking row of a file past the library, as a delete that got as far as marking it does.</summary>
    private async Task SetStateAsync(string name, string state)
    {
        var row = (await TrackingRowsAsync()).Single(r => (string)r.Columns["Name"] == name);
        await Raw.ExecuteAsync(Env.FilesTable, [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey, new Dictionary<string, object>(row.Columns) { ["State"] = state }, row.ETag)]);
    }

    // F-30

    [StorageFact]
    [Trait("Rule", "F-30")]
    public async Task Only_the_files_the_library_tracks_are_listed_with_the_values_of_their_blobs()
    {
        var attached = await Files.UploadAsync(Text("attached"), "text/csv", new FileUploadOptions("a.csv") { Folder = "t" });
        await Docs.AddAsync(new Document("f", "1") { Main = attached });
        var free = await Files.UploadAsync(Text("free"), "text/plain", new FileUploadOptions { Folder = "t" });
        await PutBlobAsync(Env.FilesContainer, "t/foreign.bin", "foreign", "application/octet-stream");
        await PutBlobAsync(Env.FilesContainer, "foreign-at-the-top", "foreign");
        await PutBlobAsync(Named, "legacy/adopted.jpg", "adopted", "image/jpeg");
        await PutBlobAsync(Named, "legacy/unknown.jpg", "unknown", "image/jpeg");
        await Files.AdoptAsync("legacy/adopted.jpg", "image/png", InNamed);
        var rows = (await TrackingRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}|{r.ETag}").ToList();

        var own = (await Files.ListAsync(10, options: Tracked())).Items;
        var legacy = (await Files.ListAsync(10, options: Tracked(container: Named))).Items;

        Check.Sequence(new[] { attached.Name, free.Name }.Order(StringComparer.Ordinal), own.Select(e => e.Name), "The file of a record and the one that belongs to none; not the blobs other code wrote.");
        Check.Sequence(["legacy/adopted.jpg"], legacy.Select(e => e.Name), "The adopted blob; not the one beside it that nobody adopted.");
        var everything = (await Files.ListAsync(10)).Items.Concat((await Files.ListAsync(10, options: All(container: Named))).Items).ToList();
        Check.Equal(6, everything.Count, "Without OnlyTracked all six blobs are listed (F-27).");
        Assert.All(own.Concat(legacy), e => Check.Equal(everything.Single(x => x.Name == e.Name), e, "An entry is the same with and without OnlyTracked: name, container, size, content type and time of the blob."));
        Check.Equal(("image/jpeg", Named, 7L), (legacy[0].ContentType, legacy[0].Container, legacy[0].Size), "The adopted blob's entry: the content type of the blob, not of the adoption (F-27).");
        Check.Sequence(own, await Files.ListAllAsync(Tracked()).ToListAsync(), "ListAllAsync streams the same entries.");
        Check.Sequence(rows, (await TrackingRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}|{r.ETag}"), "Listing neither starts nor ends nor touches any tracking.");
    }

    [StorageFact]
    [Trait("Rule", "F-30")]
    [Trait("Rule", "F-26")]
    public async Task A_prefix_restricts_the_tracked_files_as_it_restricts_all()
    {
        var one = await Files.UploadAsync(Text("1"), "text/plain", new FileUploadOptions { Folder = "tenant/1" });
        var deep = await Files.UploadAsync(Text("2"), "text/plain", new FileUploadOptions { Folder = "tenant/1/deep" });
        var ten = await Files.UploadAsync(Text("3"), "text/plain", new FileUploadOptions { Folder = "tenant/10" });
        var top = await Files.UploadAsync(Text("4"), "text/plain");
        foreach (var name in new[] { "tenant/1/x", "tenant/10/x", "tenant/2/x", "Tenant/1/x" })
            await PutBlobAsync(Env.FilesContainer, name, name);

        Check.Sequence(new[] { one.Name, deep.Name }.Order(StringComparer.Ordinal), await NamesAsync(Tracked("tenant/1/")), "A folder with its slash.");
        Check.Sequence(new[] { one.Name, deep.Name, ten.Name }.Order(StringComparer.Ordinal), await NamesAsync(Tracked("tenant/1")), "Without the slash the prefix also matches tenant/10.");
        Check.Sequence([deep.Name], await NamesAsync(Tracked(deep.Name)), "A whole name.");
        Check.Sequence([], await NamesAsync(Tracked("tenant/2/")), "A folder with blobs, none of them tracked.");
        Check.Sequence([], await NamesAsync(Tracked("Tenant/")), "Prefixes are compared ordinally.");
        Check.Sequence([], await NamesAsync(Tracked("nothing/")), "A folder without blobs.");
        Check.Sequence(new[] { one.Name, deep.Name, ten.Name, top.Name }.Order(StringComparer.Ordinal), await NamesAsync(Tracked("")), "An empty prefix lists all tracked files.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(10, options: Tracked("a\nb")), "A prefix with a control character.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(10, options: Tracked(container: "undeclared")), "A container that is not declared.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.ListAsync(1001, options: Tracked()), "Size 1,001.");
    }

    [StorageFact]
    [Trait("Rule", "F-30")]
    [Trait("Rule", "F-20")]
    public async Task Tracking_counts_per_container_also_for_blobs_of_the_same_name()
    {
        foreach (var container in new[] { Env.FilesContainer, Named, Other })
            await PutBlobAsync(container, "same/name.txt", container);
        await Files.AdoptAsync("same/name.txt", "text/plain", InNamed);
        var own = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Container = Other, Folder = "same" });

        Check.Sequence([], await NamesAsync(Tracked()), "FilesContainer: its blob of that name is not tracked.");
        Check.Sequence(["same/name.txt"], await NamesAsync(Tracked("same/", Named)), "The container where it was adopted.");
        Check.Sequence([own.Name], await NamesAsync(Tracked("same/", Other)), "The third container: only the file uploaded there.");

        await Files.AdoptAsync("same/name.txt", "text/plain");
        var inDefault = Assert.Single((await Files.ListAsync(10, options: Tracked(container: Env.FilesContainer))).Items);
        Check.Equal(("same/name.txt", null), (inDefault.Name, inDefault.Container), "Adopted in FilesContainer too, it is listed there, by the container's name as well.");
    }

    [StorageFact]
    [Trait("Rule", "F-30")]
    [Trait("Rule", "F-6")]
    public async Task A_direct_upload_is_listed_once_its_content_is_there_and_a_tracking_row_without_a_blob_lists_nothing()
    {
        var waiting = await Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1), new FileUploadOptions { Folder = "d" });
        var ticket = await Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1), new FileUploadOptions { Folder = "d" });
        Check.Sequence([], await NamesAsync(Tracked("d/")), "Two direct uploads the client has not sent: tracking rows without blobs.");

        var put = await Env.PutLinkAsync(ticket.Url, ticket.Headers, "direct"u8.ToArray());
        Assert.True(put.IsSuccess, $"The client's PUT failed with {put.Status}.");
        var sent = Assert.Single(await NamesAsync(Tracked("d/")));
        var completed = await Files.CompleteUploadAsync(ticket.UploadId);
        Check.Equal(completed.Name, sent, "Once the client has put it, it is listed, before CompleteUploadAsync.");
        Check.Sequence([completed.Name], await NamesAsync(Tracked("d/")), "And after it.");

        var lost = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = "d" });
        await RawFiles.DeleteAsync(Env.FilesContainer, lost.Name);
        Check.Sequence([completed.Name], await NamesAsync(Tracked("d/")), "A file whose blob was deleted past the library is not listed, although its tracking row is still there.");
        Check.Equal(3, (await TrackingRowsAsync()).Count, $"Tracking rows of {waiting.UploadId}, the completed upload and the lost file.");
    }

    [StorageFact]
    [Trait("Rule", "F-30")]
    [Trait("Rule", "F-24")]
    public async Task A_file_is_listed_until_its_tracking_ends_or_it_is_being_deleted()
    {
        Env.TrackFlow();
        var kept = await Files.UploadAsync(Text("kept"), "text/plain", new FileUploadOptions { Folder = "u" });
        var deleting = await Files.UploadAsync(Text("deleting"), "text/plain", new FileUploadOptions { Folder = "u" });
        var deleted = await Files.UploadAsync(Text("deleted"), "text/plain", new FileUploadOptions { Folder = "u" });
        var gone = await Files.UploadAsync(Text("gone"), "text/plain", new FileUploadOptions { Folder = "u" });
        await PutBlobAsync(Named, "given-back.png", "x");
        await PutBlobAsync(Named, "dropped.png", "x");
        await PutBlobAsync(Named, "held.png", "x");
        await Files.AdoptAsync("given-back.png", "image/png", InNamed);
        var dropped = await Files.AdoptAsync("dropped.png", "image/png", new FileAdoptOptions { Container = Named, DeleteWithRecord = false });
        var held = await Files.AdoptAsync("held.png", "image/png", InNamed);
        await Docs.AddAsync(new Document("f", "held") { Main = held });
        await Docs.AddAsync(new Document("f", "dropped") { Main = dropped });
        Check.Sequence(new[] { kept.Name, deleting.Name, deleted.Name, gone.Name }.Order(StringComparer.Ordinal), await NamesAsync(Tracked("u/")), "Four uploads.");
        Check.Sequence(["dropped.png", "given-back.png", "held.png"], await NamesAsync(Tracked(container: Named)), "Three adopted blobs.");

        // A delete marks the file first and deletes the blob then (F-11); a crash in between leaves the blob.
        await SetStateAsync(deleting.Name, "Deleting");
        await SetStateAsync(deleted.Name, "Deleted");
        Check.Sequence(new[] { kept.Name, gone.Name }.Order(StringComparer.Ordinal), await NamesAsync(Tracked("u/")), "A file that is being deleted is not listed while its blob is still there, nor one whose blob came back after the delete.");
        Check.Equal(4, (await NamesAsync(All("u/"))).Count, "All four blobs are there.");
        await Files.DeleteAsync(gone);
        await Docs.In("f").DeleteAsync("dropped");
        await Docs.AddAsync(new Document("f", "kept") { Main = kept });
        Time.Advance(Grace + TimeSpan.FromSeconds(1));
        await Files.CleanupAsync();

        Check.Sequence([kept.Name], await NamesAsync(Tracked("u/")), "The file a record has. Not those being deleted, whose blobs the cleanup may not have reached, and not the deleted one.");
        Check.Sequence(["held.png"], await NamesAsync(Tracked(container: Named)), "The adopted blob a record has. Not the one the cleanup gave back, nor the one its record dropped without deleting it (F-24).");
        Check.Sequence(["dropped.png", "given-back.png", "held.png"], await NamesAsync(All(container: Named)), "All three blobs are still there, and listed without OnlyTracked.");
    }

    [StorageFact]
    [Trait("Rule", "F-30")]
    public async Task A_blob_whose_name_cannot_be_tracked_is_passed_over()
    {
        // Other characters than ASCII take five characters each in a tracking key (K-2), so this name cannot have one.
        var untrackable = "n/" + new string('ä', 300);
        await PutBlobAsync(Named, untrackable, "x");
        await PutBlobAsync(Named, "n/a", "x");
        await PutBlobAsync(Named, "n/z", "x");
        await Files.AdoptAsync("n/a", "text/plain", InNamed);
        await Files.AdoptAsync("n/z", "text/plain", InNamed);

        Check.Sequence(["n/a", "n/z"], await NamesAsync(Tracked("n/", Named)), "The tracked blobs around it.");
        Check.Sequence(["n/a", "n/z", untrackable], await NamesAsync(All("n/", Named)), "Without OnlyTracked it is listed.");
    }

    // F-31

    [StorageTheory]
    [Trait("Rule", "F-31")]
    [InlineData(12, 1, 0, 5)]
    [InlineData(30, 3, 0, 4)]
    [InlineData(30, 3, 2, 5)]
    [InlineData(30, 2, 0, 1)]
    [InlineData(40, 10, 9, 3)]
    [InlineData(12, 2, 1, 1000)]
    [InlineData(9, 1, 0, 3)]
    [InlineData(8, 100, 50, 3)]
    public async Task Pages_are_full_until_the_last_and_cursors_lead_through_the_tracked_files_once(int count, int every, int offset, int size)
    {
        var names = Enumerable.Range(0, count).Select(i => $"p/{i:000}").ToList();
        foreach (var name in names)
            await PutBlobAsync(Named, name, name);
        var tracked = names.Where((_, i) => i % every == offset).ToList();
        foreach (var name in tracked)
            await Files.AdoptAsync(name, "text/plain", InNamed);
        await Files.AdoptAsync(await PutBlobAsync(Named, "q/other", "other"), "text/plain", InNamed);

        var pages = await PagesAsync(size, Tracked("p/", Named));

        Check.Sequence(tracked, pages.SelectMany(p => p).Select(e => e.Name), $"{tracked.Count} tracked among {count} blobs, in pages of {size}: every tracked file once, in name order.");
        Assert.All(pages.SkipLast(1), p => Check.Equal(size, p.Count, "Every page but the last is full, however many blobs between the tracked ones are passed over."));
        Assert.True(pages.Count <= tracked.Count / size + 2, $"{tracked.Count} files in pages of {size} came in {pages.Count} pages: at most one empty page at the end.");
    }

    [StorageTheory]
    [Trait("Rule", "F-31")]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public async Task Tracked_files_behind_many_untracked_blobs_and_in_clusters_come_in_full_pages(int size)
    {
        var names = Enumerable.Range(0, 60).Select(i => $"c/{i:000}").ToList();
        foreach (var name in names)
            await PutBlobAsync(Named, name, name);
        int[] clusters = [0, 1, 2, 3, 4, 40, 41, 42, 43, 44, 45, 46, 59];
        var tracked = clusters.Select(i => names[i]).ToList();
        foreach (var name in tracked)
            await Files.AdoptAsync(name, "text/plain", InNamed);

        var pages = await PagesAsync(size, Tracked("c/", Named));

        Check.Sequence(tracked, pages.SelectMany(p => p).Select(e => e.Name), $"Pages of {size}: every tracked file once, in name order.");
        Assert.All(pages.SkipLast(1), p => Check.Equal(size, p.Count, "Every page but the last is full."));
    }

    [StorageFact]
    [Trait("Rule", "F-31")]
    public async Task A_cursor_belongs_to_its_container_prefix_and_OnlyTracked_and_the_page_size_may_change()
    {
        foreach (var name in new[] { "a/1", "a/2", "a/3", "a/4", "a/5", "a/6", "b/1", "b/2" })
        {
            await PutBlobAsync(Named, name, name);
            await PutBlobAsync(Other, name, name);
            if (name != "a/2")
            {
                await Files.AdoptAsync(name, "text/plain", InNamed);
                await Files.AdoptAsync(name, "text/plain", new FileAdoptOptions { Container = Other });
            }
        }

        var first = await Files.ListAsync(2, options: Tracked("a/", Named));
        Check.Sequence(["a/1", "a/3"], first.Items.Select(e => e.Name), "The first page.");
        Check.NotNull(first.Cursor, "More files follow.");

        Check.Sequence(["a/4", "a/5", "a/6"], (await Files.ListAsync(10, first.Cursor, Tracked("a/", Named))).Items.Select(e => e.Name), "The next page with another size goes on behind the first.");
        var one = await Files.ListAsync(1, first.Cursor, Tracked("a/", Named));
        Check.Sequence(["a/4"], one.Items.Select(e => e.Name), "A cursor can be used again.");
        Check.Sequence(["a/5", "a/6"], (await Files.ListAsync(2, one.Cursor, Tracked("a/", Named))).Items.Select(e => e.Name), "And so can the cursor of a page of one.");

        var plain = await Files.ListAsync(2, options: All("a/", Named));
        Check.Sequence(["a/1", "a/2"], plain.Items.Select(e => e.Name), "The first page without OnlyTracked.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, plain.Cursor, Tracked("a/", Named)), "The cursor of a listing without OnlyTracked.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, first.Cursor, All("a/", Named)), "The cursor of a listing with OnlyTracked, without it.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, first.Cursor, Tracked("b/", Named)), "Another prefix.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, first.Cursor, Tracked(null, Named)), "No prefix.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, first.Cursor, Tracked("a/", Other)), "Another container.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, "not-a-cursor", Tracked("a/", Named)), "Text that is no cursor.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, "", Tracked("a/", Named)), "An empty cursor.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, (first.Cursor![0] == 'A' ? "B" : "A") + first.Cursor[1..], Tracked("a/", Named)), "A changed cursor.");
        Check.Sequence(["a/3", "a/4"], (await Files.ListAsync(2, plain.Cursor, All("a/", Named))).Items.Select(e => e.Name), "The cursor without OnlyTracked still continues its own listing (F-28).");
    }

    [StorageFact]
    [Trait("Rule", "F-31")]
    public async Task A_tracked_file_that_exists_throughout_is_listed_exactly_once_while_others_come_and_go()
    {
        Env.TrackFlow();
        var stable = Enumerable.Range(0, 8).Select(i => $"s/{i:00}-stable").ToList();
        string[] others =
        [
            "s/01-deleted-after-its-page", "s/02-untracked-throughout", "s/05-deleted-before-its-page", "s/06-adopted-before-its-page",
            "s/06-given-back-before-its-page",
        ];
        foreach (var name in stable.Concat(others))
            await PutBlobAsync(Named, name, name);
        await Files.AdoptAsync("s/06-given-back-before-its-page", "text/plain", InNamed);
        Time.Advance(TimeSpan.FromHours(2));
        var deletedLater = await Files.AdoptAsync("s/01-deleted-after-its-page", "text/plain", InNamed);
        var deletedFirst = await Files.AdoptAsync("s/05-deleted-before-its-page", "text/plain", InNamed);
        foreach (var name in stable)
            await Files.AdoptAsync(name, "text/plain", InNamed);

        var first = await Files.ListAsync(3, options: Tracked("s/", Named));
        Check.Sequence(["s/00-stable", "s/01-deleted-after-its-page", "s/01-stable"], first.Items.Select(e => e.Name), "The first page.");
        await Files.DeleteAsync(deletedLater);
        await Files.DeleteAsync(deletedFirst);
        await Files.AdoptAsync("s/06-adopted-before-its-page", "text/plain", InNamed);
        await Files.AdoptAsync(await PutBlobAsync(Named, "s/00-comes-behind-the-cursor", "x"), "text/plain", InNamed);
        await Files.AdoptAsync(await PutBlobAsync(Named, "s/07-comes-ahead-of-the-cursor", "x"), "text/plain", InNamed);
        Time.Advance(Grace - TimeSpan.FromHours(1));
        await Files.CleanupAsync();

        var listed = first.Items.Select(e => e.Name).ToList();
        for (var cursor = first.Cursor; cursor is not null;)
        {
            var page = await Files.ListAsync(3, cursor, Tracked("s/", Named));
            listed.AddRange(page.Items.Select(e => e.Name));
            cursor = page.Cursor;
        }

        Check.Sequence(stable, listed.Where(n => n.EndsWith("-stable", StringComparison.Ordinal)), "Every tracked file that was there all the time, once and in order.");
        Check.Equal(listed.Count, listed.Distinct().Count(), "No file twice.");
        Check.Sequence(listed.Order(StringComparer.Ordinal), listed, "The order holds across pages.");
        Assert.DoesNotContain("s/02-untracked-throughout", listed);
        Assert.DoesNotContain("s/05-deleted-before-its-page", listed);
        Assert.DoesNotContain("s/06-given-back-before-its-page", listed);
        Assert.DoesNotContain("s/00-comes-behind-the-cursor", listed);
        Assert.Contains("s/06-adopted-before-its-page", listed);
        Assert.Contains("s/07-comes-ahead-of-the-cursor", listed);
    }
}

public sealed class FileListTrackedTests_Fake() : FileListTrackedTests(new FakeEnvironment());

public sealed class FileListTrackedTests_FakeWithShortPages() : FileListTrackedTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

/// <summary>On Azurite (SENTINEL_STORAGE_AZURITE=true).</summary>
[Trait("Backend", "Azurite")]
public sealed class FileListTrackedTests_Azurite() : FileListTrackedTests(new AzuriteEnvironment());

/// <summary>SPEC T-2: on the in-memory account of Bfs.Seed.Storage.Testing.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class FileListTrackedTests_InMemory() : FileListTrackedTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class FileListTrackedTests_InMemoryWithShortPages() : FileListTrackedTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

/// <summary>SPEC F-30 to F-32: what a listing of tracked files costs, how it fails, and environments that share an account. Needs the call log and the faults of the fake.</summary>
[Trait("Area", "Files")]
public sealed class FileListTrackedFakeTests() : FakeStorageTest
{
    private static readonly FileListOptions InT = new() { Prefix = "t/", OnlyTracked = true };

    private TestHost App(string prefix = "", string suffix = "", params string[] containers) => Host<Document>(Document.Declare, o =>
    {
        o.NamePrefix = prefix;
        o.NameSuffix = suffix;
        o.NameScope = NameScope.Library;
        o.FileContainers = [.. containers];
    });

    /// <summary>Blobs t/000 and so on in FilesContainer; those of <paramref name="tracked"/> are adopted.</summary>
    private async Task<List<string>> FillAsync(TestHost app, int count, Func<int, bool> tracked)
    {
        var names = new List<string>();
        for (var i = 0; i < count; i++)
        {
            await RawFiles.UploadAsync(Env.FilesContainer, $"t/{i:000}", new MemoryStream([1]), "text/plain");
            if (tracked(i))
                names.Add((await app.Files.AdoptAsync($"t/{i:000}", "text/plain")).Name);
        }

        app.Fake.ClearLog();
        return names;
    }

    [StorageFact]
    [Trait("Rule", "F-32")]
    public async Task Where_every_blob_is_tracked_a_page_is_one_list_call_and_one_query_of_tracking_rows()
    {
        var app = App();
        await FillAsync(app, 8, _ => true);

        var page = await app.Files.ListAsync(5, options: InT);

        Check.Equal(5, page.Items.Count, "A full page.");
        Check.Equal(2, app.Fake.Calls.Count, $"Two calls. Calls:\n{app.Fake.Log}");
        var (list, query) = (app.Fake.Calls[0], app.Fake.Calls[1]);
        Check.Equal((CallKind.FileList, Env.FilesContainer, "t/", 5), (list.Kind, list.Target, list.Name, list.MaxRows), "One list call with the prefix, for the 5 blobs the page needs.");
        Check.Equal((CallKind.Query, Env.FilesTable, 5), (query.Kind, query.Target, query.RowsReturned), "One query of the tracking table that returns the rows of those 5 files, not those of the files behind them.");
        Check.Sequence(["State"], query.Columns ?? [], "It asks for the state alone (B-9).");
    }

    [StorageFact]
    [Trait("Rule", "F-32")]
    public async Task Where_few_blobs_are_tracked_the_requests_grow_instead_of_shrinking_with_the_page()
    {
        var app = App();
        var tracked = await FillAsync(app, 400, i => i % 50 == 49);

        var page = await app.Files.ListAsync(3, options: InT);

        Check.Sequence(tracked.Take(3), page.Items.Select(e => e.Name), "The first three tracked files, behind 149 blobs that are not.");
        var lists = app.Fake.Calls.Where(c => c.Kind == CallKind.FileList).ToList();
        Assert.True(lists.Count <= 4, $"150 blobs were passed in {lists.Count} list calls for a page of 3. Calls:\n{app.Fake.Log}");
        Check.Equal(3, lists[0].MaxRows, "The first asks for what the page needs.");
        Assert.All(lists.Skip(1), c => Assert.True(c.MaxRows is > 3 and <= 5000, $"Later calls ask for more, at most 5,000; one asked for {c.MaxRows}."));
        Check.Equal(lists.Count, app.Fake.Calls.Count(c => c.Kind == CallKind.Query), "One query of tracking rows per list call.");
        Assert.All(app.Fake.Calls, c => Assert.True(c.Kind is CallKind.FileList or CallKind.Query, $"No other call: no read per file, no write. Calls:\n{app.Fake.Log}"));
        Check.Equal(3, app.Fake.Calls.Where(c => c.Kind == CallKind.Query).Sum(c => c.RowsReturned), "The queries return the rows of the tracked files among the blobs passed, and no other.");

        var all = new List<string>();
        string? cursor = null;
        do
        {
            var next = await app.Files.ListAsync(3, cursor, InT);
            all.AddRange(next.Items.Select(e => e.Name));
            cursor = next.Cursor;
        }
        while (cursor is not null);
        Check.Sequence(tracked, all, "And page by page all eight, each once, although pages end within what a request returned.");
    }

    [StorageFact]
    [Trait("Rule", "F-31")]
    [Trait("Rule", "F-32")]
    public async Task A_page_that_ends_within_what_a_request_returned_goes_on_behind_its_last_file()
    {
        var app = App();
        var tracked = await FillAsync(app, 16, i => i >= 10);

        var first = await app.Files.ListAsync(2, options: InT);
        var firstLists = app.Fake.Calls.Where(c => c.Kind == CallKind.FileList).Select(c => c.MaxRows).ToList();
        app.Fake.ClearLog();
        var second = await app.Files.ListAsync(2, first.Cursor, InT);

        Check.Sequence(tracked.Take(2), first.Items.Select(e => e.Name), "The first page: two of the six tracked files that the third request returned.");
        Check.Sequence([2, 4, 12], firstLists, "Requests of the first page: 2 blobs, then more, because none of them was tracked.");
        Check.Sequence(tracked.Skip(2).Take(2), second.Items.Select(e => e.Name), "The second page goes on behind the last file of the first.");
        Check.Equal(
            (3, 1), (app.Fake.Calls.Count(c => c.Kind == CallKind.FileList), app.Fake.Calls.Count(c => c.Kind == CallKind.Query)),
            $"It reads the blobs of that request again, and tracking rows only for those behind the first page. Calls:\n{app.Fake.Log}");
        Check.Equal(4, app.Fake.Calls.Single(c => c.Kind == CallKind.Query).RowsReturned, "The rows of the four files not yet returned.");
        Check.Sequence(tracked.Skip(4), (await app.Files.ListAsync(10, second.Cursor, InT)).Items.Select(e => e.Name), "And the third page the rest.");
    }

    [StorageFact]
    [Trait("Rule", "F-32")]
    public async Task A_listing_that_finds_no_blob_reads_no_tracking_rows()
    {
        var app = App();
        await FillAsync(app, 3, _ => true);

        var page = await app.Files.ListAsync(10, options: new FileListOptions { Prefix = "nothing/", OnlyTracked = true });

        Check.Equal((0, null), (page.Items.Count, page.Cursor), "An empty last page.");
        Check.Equal(CallKind.FileList, Assert.Single(app.Fake.Calls).Kind, "One list call, no query.");
    }

    [StorageFact]
    [Trait("Rule", "F-32")]
    public async Task A_failed_request_fails_the_call_and_the_next_call_lists_again()
    {
        var app = App();
        var tracked = await FillAsync(app, 6, i => i != 2);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        app.Fake.FailBefore(c => c.Kind == CallKind.Query && c.Target == Env.FilesTable, new IOException("connection reset"));
        await Check.ThrowsAsync<IOException>(() => app.Files.ListAsync(4, options: InT), "The query of the tracking rows fails.");
        app.Fake.FailBefore(c => c.Kind == CallKind.FileList, new IOException("connection reset"));
        await Check.ThrowsAsync<IOException>(() => app.Files.ListAsync(4, options: InT), "The list request fails.");
        var first = await app.Files.ListAsync(4, options: InT);
        app.Fake.FailBefore(c => c.Kind == CallKind.Query && c.Target == Env.FilesTable, new IOException("connection reset"));
        await Check.ThrowsAsync<IOException>(() => app.Files.ListAsync(4, first.Cursor, InT), "The second page fails.");
        var second = await app.Files.ListAsync(4, first.Cursor, InT);
        app.Fake.ClearLog();
        await Check.ThrowsAsync<OperationCanceledException>(() => app.Files.ListAsync(4, options: InT, cancellationToken: cancelled.Token), "A cancelled token.");

        Check.Sequence(tracked, first.Items.Concat(second.Items).Select(e => e.Name), "A call that failed returned nothing and kept nothing: the same call again lists the page.");
        Check.Equal(0, app.Fake.Calls.Count, "A cancelled call asks the backend nothing.");
    }

    [StorageFact]
    [Trait("Rule", "F-32")]
    [Trait("Rule", "S-1")]
    public async Task With_NamePrefix_and_NameSuffix_an_app_lists_the_tracked_files_of_its_environment()
    {
        var shared = Env.FilesContainer + "-shared";
        var (dev, prod) = (App("dev", "01", shared), App("", "", shared));
        var inDev = await dev.Files.UploadAsync(new MemoryStream([1]), "text/plain", new FileUploadOptions { Folder = "t" });
        var inProd = await prod.Files.UploadAsync(new MemoryStream([2, 2]), "text/plain", new FileUploadOptions { Folder = "t" });
        await RawFiles.UploadAsync(shared, "t/legacy", new MemoryStream([3]), "text/plain");
        await RawFiles.UploadAsync("dev" + Env.FilesContainer + "01", "t/foreign", new MemoryStream([4]), "text/plain");
        var adoptedByDev = await dev.Files.AdoptAsync("t/legacy", "text/plain", new FileAdoptOptions { Container = shared });
        dev.Fake.ClearLog();

        var ofDev = (await dev.Files.ListAsync(10, options: InT)).Items;

        Check.Sequence([(inDev.Name, null, 1L)], ofDev.Select(e => (e.Name, e.Container, e.Size)), "The app with prefix and suffix lists the tracked files of its own FilesContainer.");
        Check.Sequence(
            [(CallKind.FileList, "dev" + Env.FilesContainer + "01"), (CallKind.Query, "dev" + Env.FilesTable + "01")], dev.Fake.Calls.Select(c => (c.Kind, c.Target)),
            "It reads the container and the tracking table of its environment.");
        Check.Sequence([(inProd.Name, null, 2L)], (await prod.Files.ListAsync(10, options: InT)).Items.Select(e => (e.Name, e.Container, e.Size)), "The app without them lists the other.");
        Check.Sequence(
            [adoptedByDev.Name], (await dev.Files.ListAsync(10, options: InT with { Container = shared })).Items.Select(e => e.Name),
            "A container of FileContainers is shared, but tracking is per environment: the blob is tracked where it was adopted.");
        Check.Sequence([], (await prod.Files.ListAsync(10, options: InT with { Container = shared })).Items.Select(e => e.Name), "And not in the other environment.");
    }
}
