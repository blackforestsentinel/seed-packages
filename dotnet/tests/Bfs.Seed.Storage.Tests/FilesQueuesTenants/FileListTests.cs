using Bfs.Seed.Storage.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-26 to F-29: listing the files of a container by prefix.</summary>
[Trait("Area", "Files")]
public abstract class FileListTests(StorageEnvironment environment) : FileTestBase(environment)
{
    private static FileListOptions Under(string? prefix, string? container = null) => new() { Prefix = prefix, Container = container };

    /// <summary>Every page of a listing with its size, so that a test also sees how the pages were cut.</summary>
    private async Task<List<List<FileEntry>>> PagesAsync(int size, FileListOptions? options = null, IFileStore? files = null)
    {
        var pages = new List<List<FileEntry>>();
        string? cursor = null;
        do
        {
            var page = await (files ?? Files).ListAsync(size, cursor, options);
            pages.Add([.. page.Items]);
            cursor = page.Cursor;
            Assert.True(pages.Count < 100, "The listing does not end.");
        }
        while (cursor is not null);
        return pages;
    }

    private async Task<List<string>> NamesAsync(FileListOptions? options = null, IFileStore? files = null) =>
        [.. (await PagesAsync(1000, options, files)).SelectMany(p => p).Select(e => e.Name)];

    /// <summary>The clock blobs are stamped with: that of the test in memory, the real one on Azurite.</summary>
    private DateTimeOffset BlobClock() => Env is AzuriteEnvironment ? DateTimeOffset.UtcNow : Time.GetUtcNow();

    // F-26

    [StorageFact]
    [Trait("Rule", "F-26")]
    public async Task The_files_of_the_container_are_listed_by_name_with_size_content_type_and_time()
    {
        var before = BlobClock().AddSeconds(-2);
        var b = await Files.UploadAsync(Text("bb"), "text/csv", new FileUploadOptions("b.csv") { Folder = "b" });
        var a = await Files.UploadAsync(Text("a"), "text/plain", new FileUploadOptions { Folder = "a/x" });
        var none = await Files.UploadAsync(Text(""), "application/pdf");
        await PutBlobAsync(Env.FilesContainer, "Z/legacy.bin", "legacy", "application/octet-stream");
        var after = BlobClock().AddSeconds(2);

        var page = await Files.ListAsync(100);

        Check.Null(page.Cursor, "Everything fits the page: no cursor.");
        var expected = new[] { (none.Name, 0L, "application/pdf"), ("Z/legacy.bin", 6L, "application/octet-stream"), (a.Name, 1L, "text/plain"), (b.Name, 2L, "text/csv") }
            .OrderBy(e => e.Item1, StringComparer.Ordinal);
        Check.Sequence(expected, page.Items.Select(e => (e.Name, e.Size, e.ContentType)), "Name, size and content type of every blob, in ordinal name order.");
        Assert.All(page.Items, e => Check.Null(e.Container, "Files of FilesContainer have no container, like their references (F-20)."));
        Assert.All(page.Items, e => Assert.True(e.LastModified >= before && e.LastModified <= after, $"{e.Name} was written at {e.LastModified:O}, expected between {before:O} and {after:O}."));
        Check.Sequence(page.Items, await Files.ListAllAsync().ToListAsync(), "ListAllAsync streams the same entries.");
    }

    [StorageFact]
    [Trait("Rule", "F-26")]
    public async Task A_prefix_lists_a_folder_or_any_other_start_of_the_names()
    {
        foreach (var name in new[] { "tenant/1/a", "tenant/1/b/c", "tenant/10/a", "tenant/2/a", "Tenant/1/a", "tenant", "other" })
            await PutBlobAsync(Env.FilesContainer, name, name);
        var inFolder = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = "tenant/1" });

        Check.Sequence(new[] { "tenant/1/a", "tenant/1/b/c", inFolder.Name }.Order(StringComparer.Ordinal), await NamesAsync(Under("tenant/1/")), "A folder with its slash: everything below it, also in deeper folders.");
        Check.Sequence(new[] { "tenant/1/a", "tenant/1/b/c", "tenant/10/a", inFolder.Name }.Order(StringComparer.Ordinal), await NamesAsync(Under("tenant/1")), "Without the slash the prefix also matches tenant/10.");
        Check.Sequence(["tenant/1/b/c"], await NamesAsync(Under("tenant/1/b/c")), "A whole name is a prefix too.");
        Check.Sequence(["Tenant/1/a"], await NamesAsync(Under("Tenant")), "Prefixes are compared ordinally: case counts.");
        Check.Sequence([], await NamesAsync(Under("nothing/")), "No file under the prefix: an empty listing.");
        Check.Equal(8, (await NamesAsync(Under(""))).Count, "An empty prefix lists all, like none.");
        Check.Equal(8, (await NamesAsync()).Count, "No options: all files of FilesContainer.");
        Check.Sequence(["tenant/1/a", "tenant/1/b/c"], (await Files.ListAllAsync(Under("tenant/1/")).ToListAsync()).Select(e => e.Name).Where(n => n != inFolder.Name), "ListAllAsync with a prefix.");
    }

    [StorageFact]
    [Trait("Rule", "F-26")]
    [Trait("Rule", "F-20")]
    public async Task Each_declared_container_has_its_own_listing_and_others_cannot_be_listed()
    {
        await PutBlobAsync(Named, "images/1.jpg", "one", "image/jpeg");
        await PutBlobAsync(Other, "images/2.jpg", "two", "image/jpeg");
        var own = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Container = Named, Folder = "images" });
        var inDefault = await Files.UploadAsync(Text("y"), "text/plain");

        var named = (await Files.ListAsync(10, options: Under("images/", Named))).Items;

        Check.Sequence(new[] { "images/1.jpg", own.Name }.Order(StringComparer.Ordinal), named.Select(e => e.Name), "The files of the named container.");
        Assert.All(named, e => Check.Equal(Named, e.Container, "Entries name their container as references do."));
        Check.Sequence(["images/2.jpg"], await NamesAsync(Under(null, Other)), "The other container.");
        var byName = (await Files.ListAsync(10, options: Under(null, Env.FilesContainer))).Items;
        Check.Sequence([inDefault.Name], byName.Select(e => e.Name), "FilesContainer by its name.");
        Check.Null(byName[0].Container, "And its entries still have no container (F-20).");

        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(10, options: Under(null, "undeclared")), "A container that is not declared.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(10, options: Under(null, Env.OverflowContainer)), "The container of long values belongs to the library.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAllAsync(Under(null, "undeclared")).ToListAsync().AsTask(), "ListAllAsync, at the first read.");
    }

    [StorageFact]
    [Trait("Rule", "F-26")]
    public async Task Sizes_and_prefixes_out_of_range_are_refused()
    {
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.ListAsync(0), "Size 0.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.ListAsync(-1), "A negative size.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.ListAsync(1001), "Size 1,001.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(10, options: Under("a\nb")), "A prefix with a control character.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(10, options: Under(new string('a', 1025))), "A prefix longer than a blob name.");
        Check.Sequence([], (await Files.ListAsync(1000, options: Under(new string('a', 1024)))).Items, "Size 1,000 and a prefix of 1,024 characters are allowed.");
    }

    // F-27

    [StorageFact]
    [Trait("Rule", "F-27")]
    public async Task Files_of_records_files_of_no_record_adopted_blobs_and_blobs_the_library_never_saw_are_all_listed()
    {
        var attached = await Files.UploadAsync(Text("attached"), "text/plain");
        await Docs.AddAsync(new Document("f", "1") { Main = attached });
        var free = await Files.UploadAsync(Text("free"), "text/plain");
        await PutBlobAsync(Named, "adopted.jpg", "adopted", "image/jpeg");
        await PutBlobAsync(Named, "unknown.jpg", "unknown", "image/jpeg");
        var adopted = await Files.AdoptAsync("adopted.jpg", "image/png", new FileAdoptOptions { Container = Named });
        var rows = (await TrackingRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}|{r.ETag}").ToList();

        var own = (await Files.ListAsync(10)).Items;
        var legacy = (await Files.ListAsync(10, options: Under(null, Named))).Items;

        Check.Sequence(new[] { attached.Name, free.Name }.Order(StringComparer.Ordinal), own.Select(e => e.Name), "The file of a record and the one that belongs to none.");
        Check.Sequence(["adopted.jpg", "unknown.jpg"], legacy.Select(e => e.Name), "The adopted blob and the one the library never saw.");
        Check.Equal("image/jpeg", legacy[0].ContentType, "The content type is the blob's, not the one AdoptAsync was given.");
        Check.Equal("image/png", adopted.ContentType, "The reference of the adoption keeps the given one (F-22).");
        Check.Sequence(rows, (await TrackingRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}|{r.ETag}"), "Listing neither starts nor ends nor touches any tracking.");
    }

    [StorageFact]
    [Trait("Rule", "F-27")]
    public async Task A_file_is_listed_from_the_moment_its_content_is_there_until_it_is_deleted()
    {
        var ticket = await Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1), new FileUploadOptions { Folder = "direct" });
        Check.Sequence([], await NamesAsync(Under("direct/")), "A direct upload the client has not sent yet is no file.");

        var put = await Env.PutLinkAsync(ticket.Url, ticket.Headers, "direct"u8.ToArray());
        Assert.True(put.IsSuccess, $"The client's PUT failed with {put.Status}.");
        var sent = Assert.Single(await NamesAsync(Under("direct/")));
        var completed = await Files.CompleteUploadAsync(ticket.UploadId);
        Check.Equal(completed.Name, sent, "Once the client has put it, it is listed, before and after CompleteUploadAsync.");

        await Docs.AddAsync(new Document("f", "1") { Main = completed });
        await Docs.In("f").DeleteAsync("1");
        var free = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = "direct" });
        await Files.DeleteAsync(free);

        Check.Sequence([], await NamesAsync(Under("direct/")), "A file deleted with its record (F-9) or by DeleteAsync is gone from the listing.");
    }

    [StorageFact]
    [Trait("Rule", "F-27")]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-22")]
    public async Task An_entry_gives_a_reference_that_reads_the_file_and_a_record_takes_it_once_it_is_adopted()
    {
        await PutBlobAsync(Named, "legacy/report.txt", "the report");
        var entry = Assert.Single((await Files.ListAsync(10, options: Under("legacy/", Named))).Items);

        var reference = entry.ToFileRef("report.txt");

        Check.Equal(new FileRef { Name = "legacy/report.txt", Container = Named, Size = 10, ContentType = "text/plain", FileName = "report.txt", UploadedAt = entry.LastModified }, reference, "The reference has the values of the entry and no SHA-256.");
        Check.Equal("the report", await Files.ReadTextAsync(reference), "OpenReadAsync reads it.");
        Check.Equal(true, await Files.ExistsAsync(reference), "ExistsAsync.");
        var link = await Env.GetLinkAsync(await Files.GetReadUrlAsync(reference, TimeSpan.FromMinutes(5)));
        Check.Equal("the report", System.Text.Encoding.UTF8.GetString(link.Body), "A read link.");

        await Check.ThrowsAsync<FileNotFoundException>(() => Docs.AddAsync(new Document("f", "1") { Main = reference }), "A record cannot take a blob the library does not track (F-8).");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing was written.");
        var adopted = await Files.AdoptAsync(entry.Name, entry.ContentType, new FileAdoptOptions("report.txt") { Container = Named });
        await Docs.AddAsync(new Document("f", "1") { Main = adopted });
        Check.Equal("the report", await Files.ReadTextAsync((await Docs.In("f").GetAsync("1"))!.Value.Main!), "After AdoptAsync the record has it (F-22).");
        Check.Sequence(["legacy/report.txt"], await NamesAsync(Under(null, Named)), "And it is still listed, once.");
    }

    // F-28

    [StorageTheory]
    [Trait("Rule", "F-28")]
    [InlineData(7, 3)]
    [InlineData(6, 3)]
    [InlineData(5, 1)]
    [InlineData(3, 10)]
    [InlineData(0, 5)]
    public async Task Pages_are_full_until_the_last_and_cursors_lead_through_all_files_once(int count, int size)
    {
        var names = Enumerable.Range(0, count).Select(i => $"p/{i:00}").ToList();
        foreach (var name in names)
            await PutBlobAsync(Env.FilesContainer, name, name);
        await PutBlobAsync(Env.FilesContainer, "q/other", "other");

        var pages = await PagesAsync(size, Under("p/"));

        Check.Sequence(names, pages.SelectMany(p => p).Select(e => e.Name), $"{count} files in pages of {size}: every file once, in name order.");
        Assert.All(pages.SkipLast(1), p => Check.Equal(size, p.Count, "Every page but the last is full, however the backend cuts its pages (B-4)."));
        Assert.True(pages.Count <= count / size + 2, $"{count} files in pages of {size} came in {pages.Count} pages: at most one empty page at the end.");
    }

    [StorageFact]
    [Trait("Rule", "F-28")]
    public async Task A_cursor_belongs_to_its_container_and_prefix_and_the_page_size_may_change()
    {
        foreach (var name in new[] { "a/1", "a/2", "a/3", "a/4", "a/5", "b/1", "b/2" })
        {
            await PutBlobAsync(Env.FilesContainer, name, name);
            await PutBlobAsync(Named, name, name);
        }

        var first = await Files.ListAsync(2, options: Under("a/"));
        Check.NotNull(first.Cursor, "More files follow.");

        var rest = await Files.ListAsync(10, first.Cursor, Under("a/"));
        Check.Sequence(["a/3", "a/4", "a/5"], rest.Items.Select(e => e.Name), "The next page with another size goes on behind the first.");
        Check.Sequence(["a/3"], (await Files.ListAsync(1, first.Cursor, Under("a/"))).Items.Select(e => e.Name), "A cursor can be used again.");

        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, first.Cursor, Under("b/")), "Another prefix.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, first.Cursor), "No prefix.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, first.Cursor, Under("a/", Named)), "Another container.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, "not-a-cursor", Under("a/")), "Text that is no cursor.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, "", Under("a/")), "An empty cursor.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ListAsync(2, (first.Cursor![0] == 'A' ? "B" : "A") + first.Cursor[1..], Under("a/")), "A changed cursor.");
        Check.Sequence(["a/3", "a/4"], (await Files.ListAsync(2, first.Cursor, Under("a/", Env.FilesContainer))).Items.Select(e => e.Name), "FilesContainer by name is the same listing.");
    }

    [StorageFact]
    [Trait("Rule", "F-28")]
    public async Task A_file_that_exists_throughout_is_listed_exactly_once_while_others_come_and_go()
    {
        var stable = Enumerable.Range(0, 8).Select(i => $"s/{i:00}-stable").ToList();
        foreach (var name in stable)
            await PutBlobAsync(Env.FilesContainer, name, name);
        await PutBlobAsync(Env.FilesContainer, "s/01-leaves-after-its-page", "x");
        await PutBlobAsync(Env.FilesContainer, "s/06-leaves-before-its-page", "x");

        var first = await Files.ListAsync(4, options: Under("s/"));
        await RawFiles.DeleteAsync(Env.FilesContainer, "s/01-leaves-after-its-page");
        await RawFiles.DeleteAsync(Env.FilesContainer, "s/06-leaves-before-its-page");
        await PutBlobAsync(Env.FilesContainer, "s/00-comes-behind-the-cursor", "x");
        await PutBlobAsync(Env.FilesContainer, "s/07-comes-ahead-of-the-cursor", "x");

        var listed = first.Items.Select(e => e.Name).ToList();
        for (var cursor = first.Cursor; cursor is not null;)
        {
            var page = await Files.ListAsync(4, cursor, Under("s/"));
            listed.AddRange(page.Items.Select(e => e.Name));
            cursor = page.Cursor;
        }

        Check.Sequence(stable, listed.Where(n => n.EndsWith("-stable", StringComparison.Ordinal)), "Every file that was there all the time, once and in order.");
        Check.Equal(listed.Count, listed.Distinct().Count(), "No file twice.");
        Check.Sequence(listed.Order(StringComparer.Ordinal), listed, "The order holds across pages.");
    }

    // F-29

    [StorageFact]
    [Trait("Rule", "F-29")]
    [Trait("Rule", "B-6")]
    public async Task A_file_backend_that_cannot_list_says_so()
    {
        var connection = Env.Connect();
        var services = new ServiceCollection()
            .AddSingleton(connection.Backend)
            .AddSingleton<IFileBackend>(new BackendWithoutListing(connection.Files))
            .AddSingleton<TimeProvider>(Time)
            .AddSentinelStorage(o => (o.FilesContainer, o.FilesTable, o.OverflowContainer) = (Env.FilesContainer, Env.FilesTable, Env.OverflowContainer))
            .BuildServiceProvider();
        var files = services.GetRequiredService<IFileStore>();

        var exception = await Check.ThrowsAsync<NotSupportedException>(() => files.ListAsync(10), "The default of IFileBackend.ListAsync passes through (B-6).");

        Check.Contains(nameof(BackendWithoutListing), exception.Message, "The message names the backend.");
        Check.Equal("x", await files.ReadTextAsync(await files.UploadTextAsync("x")), "Everything else works without it.");
    }

    /// <summary>A file backend from before <see cref="IFileBackend.ListAsync"/>.</summary>
    private sealed class BackendWithoutListing(IFileBackend inner) : IFileBackend
    {
        public Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default) => inner.UploadAsync(container, name, content, contentType, cancellationToken);

        public Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default) => inner.GetSizeAsync(container, name, cancellationToken);

        public Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default) => inner.ReadRangeAsync(container, name, offset, count, cancellationToken);

        public Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default) => inner.DeleteAsync(container, name, cancellationToken);

        public Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default) =>
            inner.CreateReadUrlAsync(container, name, expiresAt, contentType, contentDisposition, cancellationToken);

        public Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) => inner.CreateUploadUrlAsync(container, name, expiresAt, cancellationToken);
    }
}

public sealed class FileListTests_Fake() : FileListTests(new FakeEnvironment());

public sealed class FileListTests_FakeWithShortPages() : FileListTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

/// <summary>On Azurite (SENTINEL_STORAGE_AZURITE=true).</summary>
[Trait("Backend", "Azurite")]
public sealed class FileListTests_Azurite() : FileListTests(new AzuriteEnvironment());

/// <summary>SPEC T-2: on the in-memory account of Bfs.Seed.Storage.Testing.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class FileListTests_InMemory() : FileListTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class FileListTests_InMemoryWithShortPages() : FileListTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

/// <summary>SPEC F-27 to F-29: what a listing costs, and listings of environments that share an account. Needs the call log and the storage of the fake.</summary>
[Trait("Area", "Files")]
public sealed class FileListFakeTests() : FakeStorageTest
{
    private TestHost App(string prefix = "", string suffix = "", params string[] containers) => Host<Document>(Document.Declare, o =>
    {
        o.NamePrefix = prefix;
        o.NameSuffix = suffix;
        o.NameScope = NameScope.Library;
        o.FileContainers = [.. containers];
    });

    [StorageFact]
    [Trait("Rule", "F-27")]
    [Trait("Rule", "F-28")]
    public async Task A_page_is_one_list_call_for_as_many_blobs_as_asked_and_reads_no_tracking_rows()
    {
        var app = App();
        for (var i = 0; i < 5; i++)
            await app.Files.UploadAsync(new MemoryStream([1]), "text/plain", new FileUploadOptions { Folder = "t" });
        app.Fake.ClearLog();

        var page = await app.Files.ListAsync(3, options: new FileListOptions { Prefix = "t/" });

        Check.Equal(3, page.Items.Count, "A full page.");
        var call = Assert.Single(app.Fake.Calls);
        Check.Equal((CallKind.FileList, Env.FilesContainer, "t/", 3), (call.Kind, call.Target, call.Name, call.MaxRows), $"One list call with the prefix, for 3 blobs. Calls:\n{app.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "F-29")]
    [Trait("Rule", "S-1")]
    public async Task With_NamePrefix_and_NameSuffix_an_app_lists_the_container_of_its_environment()
    {
        var shared = Env.FilesContainer + "-shared";
        var (dev, prod) = (App("dev", "01", shared), App("", "", shared));
        var inDev = await dev.Files.UploadAsync(new MemoryStream([1]), "text/plain", new FileUploadOptions { Folder = "t" });
        var inProd = await prod.Files.UploadAsync(new MemoryStream([2, 2]), "text/plain", new FileUploadOptions { Folder = "t" });
        var inShared = await dev.Files.UploadAsync(new MemoryStream([3]), "text/plain", new FileUploadOptions { Container = shared });

        var ofDev = (await dev.Files.ListAsync(10)).Items;
        var ofProd = (await prod.Files.ListAsync(10, options: new FileListOptions { Prefix = "t/" })).Items;

        Check.Sequence([(inDev.Name, null, 1L)], ofDev.Select(e => (e.Name, e.Container, e.Size)), "The app with prefix and suffix lists its own FilesContainer, and entries name it as references do (S-2).");
        Check.Sequence([(inProd.Name, null, 2L)], ofProd.Select(e => (e.Name, e.Container, e.Size)), "The app without them lists the other.");
        Check.Sequence([inDev.Name], FileStorage.Names("dev" + Env.FilesContainer + "01"), "The container in storage has prefix and suffix.");
        Check.Sequence([inShared.Name], (await prod.Files.ListAsync(10, options: new FileListOptions { Container = shared })).Items.Select(e => e.Name), "A container of FileContainers keeps its name, so both list the same files.");
        Check.Equal(inDev, ofDev[0].ToFileRef() with { Sha256 = inDev.Sha256, UploadedAt = inDev.UploadedAt }, "An entry's reference names the same file as the upload's.");
    }
}
