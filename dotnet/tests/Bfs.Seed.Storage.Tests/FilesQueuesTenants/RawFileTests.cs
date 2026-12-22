using System.Text;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Bfs.Seed.Storage.Internal;
using Bfs.Seed.Storage.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>Base of the tests of raw files: an app with a raw, a further tracked and the default container.</summary>
public abstract class RawFileTestBase(StorageEnvironment environment) : StorageTest(environment), IAsyncDisposable
{
    protected const string Picture = "image/png";

    /// <summary>Declared in <see cref="SentinelStorageOptions.RawFileContainers"/>.</summary>
    protected string Container => Env.FilesContainer + "-raw";

    /// <summary>Declared in <see cref="SentinelStorageOptions.FileContainers"/>.</summary>
    protected string Tracked => Env.FilesContainer + "-legacy";

    protected TestHost App => field ??= NewApp();

    protected IRawFiles Pictures => App.Files.Raw(Container);

    protected TestHost NewApp() => Host<Document>(Document.Declare, o =>
    {
        o.RawFileContainers = [Container];
        o.FileContainers = [Tracked];
    });

    protected static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    protected async Task PutAsync(params string[] paths)
    {
        foreach (var path in paths)
            await Pictures.PutAsync(path, Text(path), "text/plain");
    }

    protected static async Task<string?> ReadAsync(IRawFiles files, string path)
    {
        await using var stream = await files.OpenReadAsync(path);
        return stream is null ? null : await new StreamReader(stream).ReadToEndAsync();
    }

    protected async Task<List<string>> PathsAsync(string? prefix = null) => [.. (await Pictures.ListAsync(prefix).ToListAsync()).Select(e => e.Name)];

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (Env is AzuriteEnvironment azurite)
        {
            foreach (var container in new[] { Container, Tracked })
                await azurite.Clients.Blobs.GetBlobContainerClient(container).DeleteIfExistsAsync();
        }

        await DisposeAsync();
    }
}

/// <summary>SPEC F-33 to F-39: files by path, without tracking.</summary>
[Trait("Area", "Files")]
public abstract class RawFileTests(StorageEnvironment environment) : RawFileTestBase(environment)
{
    private static readonly ReadUrlOptions Daily = new(TimeSpan.FromHours(1), TimeSpan.FromDays(1));

    // F-33

    [StorageFact]
    [Trait("Rule", "F-33")]
    public async Task A_file_is_written_read_listed_and_deleted_by_its_path_and_never_tracked()
    {
        await Pictures.PutAsync("export-1/project.json", Text("{}"), "application/json");

        Check.Equal("{}", await ReadAsync(Pictures, "export-1/project.json"), "The content.");
        Check.Equal(true, await Pictures.ExistsAsync("export-1/project.json"), "ExistsAsync.");
        var entry = Assert.Single(await Pictures.ListAsync().ToListAsync());
        Check.Equal(("export-1/project.json", Container, 2L, "application/json"), (entry.Name, entry.Container, entry.Size, entry.ContentType), "The entry names the raw container.");
        Check.Sequence([], await RawRowsAsync(Env.FilesTable), "No tracking row.");
        Check.Equal(true, await Pictures.DeleteAsync("export-1/project.json"), "DeleteAsync of an existing file.");
        Check.Equal(false, await Pictures.DeleteAsync("export-1/project.json"), "DeleteAsync of a missing file.");
        Check.Equal(false, await Pictures.ExistsAsync("export-1/project.json"), "ExistsAsync of a missing file.");
        Check.Null(await Pictures.OpenReadAsync("export-1/project.json"), "OpenReadAsync of a missing file.");
        Check.Sequence([], await RawRowsAsync(Env.FilesTable), "Still no tracking row.");
    }

    [StorageTheory]
    [InlineData("a")]
    [InlineData("3f2b7c/project.json")]
    [InlineData("Tenant 4/Ärger & Söhne (1).png")]
    [InlineData("a/b/c/d/e.f.g")]
    [InlineData("...")]
    [InlineData("50%25#x?y=1+2.png")]
    [Trait("Rule", "F-33")]
    public async Task Any_harmless_name_is_a_path(string path)
    {
        await Pictures.PutAsync(path, Text("x"), Picture);

        Check.Equal("x", await ReadAsync(Pictures, path), "The content.");
        Check.Sequence([path], await PathsAsync(), "The listed name.");
        var response = await Env.GetLinkAsync(await Pictures.GetReadUrlAsync(path, Daily));
        Check.Equal((200, "x"), (response.Status, Encoding.UTF8.GetString(response.Body)), "The link.");
        Check.Equal(true, await Pictures.DeleteAsync(path), "DeleteAsync.");
    }

    [StorageTheory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("/a")]
    [InlineData("a/")]
    [InlineData("a//b")]
    [InlineData(".")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("a\\b")]
    [InlineData("a\nb")]
    [InlineData("a\u007fb")]
    [Trait("Rule", "F-33")]
    public async Task A_dangerous_path_is_refused_by_every_method(string path)
    {
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.PutAsync(path, Text("x"), Picture), "PutAsync");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.OpenReadAsync(path), "OpenReadAsync");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.ExistsAsync(path), "ExistsAsync");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.DeleteAsync(path), "DeleteAsync");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.DeleteFolderAsync(path), "DeleteFolderAsync");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.GetReadUrlAsync(path, Daily), "GetReadUrlAsync");
    }

    [StorageFact]
    [Trait("Rule", "F-33")]
    public async Task Null_too_long_names_and_undeclared_containers_are_refused()
    {
        await Check.ThrowsAsync<ArgumentNullException>(() => Pictures.PutAsync(null!, Text("x"), Picture), "No path.");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.PutAsync(new string('a', 1025), Text("x"), Picture), "1,025 characters.");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.PutAsync("a", Text("x"), "no type"), "No content type.");
        Check.Throws<ArgumentException>(() => App.Files.Raw("undeclared"), "A container that is not declared.");
        Check.Throws<ArgumentException>(() => App.Files.Raw(Tracked), "A tracked container.");
        Check.Throws<ArgumentException>(() => App.Files.Raw(Env.FilesContainer), "The default container.");
        Check.Throws<ArgumentNullException>(() => App.Files.Raw(null!), "No container.");
    }

    // F-34

    [StorageFact]
    [Trait("Rule", "F-34")]
    public async Task Tracked_operations_refuse_a_raw_container()
    {
        await PutAsync("a.txt");
        var reference = Assert.Single(await Pictures.ListAsync().ToListAsync()).ToFileRef();
        var files = App.Files;

        await Check.ThrowsAsync<ArgumentException>(() => files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Container = Container }), "UploadAsync");
        await Check.ThrowsAsync<ArgumentException>(() => files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1), new FileUploadOptions { Container = Container }), "CreateUploadAsync");
        await Check.ThrowsAsync<ArgumentException>(() => files.AdoptAsync("a.txt", "text/plain", new FileAdoptOptions { Container = Container }), "AdoptAsync");
        await Check.ThrowsAsync<ArgumentException>(() => files.ListAsync(10, options: new FileListOptions { Container = Container }), "ListAsync");
        await Check.ThrowsAsync<ArgumentException>(() => files.OpenReadAsync(reference), "OpenReadAsync");
        await Check.ThrowsAsync<ArgumentException>(() => files.ExistsAsync(reference), "ExistsAsync");
        await Check.ThrowsAsync<ArgumentException>(() => files.GetReadUrlAsync(reference, TimeSpan.FromHours(1)), "GetReadUrlAsync");
        await Check.ThrowsAsync<ArgumentException>(() => files.DeleteAsync(reference), "DeleteAsync");
        await Check.ThrowsAsync<ArgumentException>(() => App.Store<Document>().AddAsync(new Document("f", "1") { Main = reference }), "A record that names the file.");

        Check.Equal("a.txt", await ReadAsync(Pictures, "a.txt"), "The file is untouched.");
        Check.Sequence([], await RawRowsAsync(Env.FilesTable), "Nothing was tracked.");
    }

    [StorageFact]
    [Trait("Rule", "F-34")]
    [Trait("Rule", "F-11")]
    public async Task What_was_tracked_in_a_container_that_is_raw_now_is_never_deleted_by_the_library()
    {
        var before = Host<Document>(Document.Declare, o => o.FileContainers = [Container]);
        var upload = new FileUploadOptions { Container = Container };
        var unused = await before.Files.UploadAsync(Text("unused"), "text/plain", upload);
        var used = await before.Files.UploadAsync(Text("used"), "text/plain", upload);
        var dropped = await before.Files.UploadAsync(Text("dropped"), "text/plain", upload);
        await before.Store<Document>().AddAsync(new Document("f", "1") { Main = used });
        await before.Store<Document>().AddAsync(new Document("f", "2") { Main = dropped });

        await App.Store<Document>().In("f").DeleteAsync("2");
        Time.Advance(TimeSpan.FromDays(3));
        Check.Equal(0, await App.Files.CleanupAsync(), "CleanupAsync deletes nothing.");

        Check.Sequence(new[] { unused.Name, used.Name, dropped.Name }.Order(StringComparer.Ordinal), await PathsAsync(), "Every file is still there.");
    }

    // F-35

    [StorageTheory]
    [InlineData(10)]
    [InlineData(20 * 1024 * 1024)]
    [Trait("Rule", "F-35")]
    public async Task A_file_is_replaced_with_content_and_content_type(int size)
    {
        await Pictures.PutAsync("a", Text("old"), "text/plain");
        var content = new GeneratedStream(size);

        await Pictures.PutAsync("a", content, Picture);

        await using var stream = Check.NotNull(await Pictures.OpenReadAsync("a"), "The file.");
        Check.Equal(size, stream.Length, "Size.");
        Check.Equal(content.Sha256(), Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream)), "Content.");
        Check.Equal(Picture, Assert.Single(await Pictures.ListAsync().ToListAsync()).ContentType, "Content type.");
        Check.Equal(false, content.IsDisposed, "The stream stays open.");
    }

    [StorageTheory]
    [InlineData(10)]
    [InlineData(20 * 1024 * 1024)]
    [Trait("Rule", "F-35")]
    public async Task Without_overwrite_an_existing_file_stays(int size)
    {
        await Pictures.PutAsync("a", Text("old"), "text/plain", overwrite: false);

        await Check.ThrowsAsync<IOException>(() => Pictures.PutAsync("a", new GeneratedStream(size), Picture, overwrite: false), "The file exists.");

        Check.Equal("old", await ReadAsync(Pictures, "a"), "The old file.");
        Check.Equal("text/plain; charset=utf-8".Split(';')[0], Assert.Single(await Pictures.ListAsync().ToListAsync()).ContentType.Split(';')[0], "Its content type.");
    }

    [StorageTheory]
    [InlineData(5)]
    [InlineData(20 * 1024 * 1024)]
    [Trait("Rule", "F-35")]
    public async Task A_failed_overwrite_leaves_the_old_file(int position)
    {
        await PutAsync("a");
        var error = new InvalidDataException("source broke");

        var thrown = await Check.Capture(() => Pictures.PutAsync("a", new GeneratedStream(30 * 1024 * 1024, failure: (position, error)), Picture));

        Assert.Same(error, thrown);
        Check.Equal("a", await ReadAsync(Pictures, "a"), "The old file.");
    }

    [StorageFact]
    [Trait("Rule", "F-35")]
    public async Task A_reader_never_gets_parts_of_two_versions()
    {
        const int size = 12 * 1024 * 1024;
        await Pictures.PutAsync("a", new GeneratedStream(size), Picture);
        await using var stream = Check.NotNull(await Pictures.OpenReadAsync("a"), "The file.");
        await stream.ReadExactlyAsync(new byte[1000]);

        await Pictures.PutAsync("a", new GeneratedStream(size, head: [9, 9, 9]), Picture);

        await Check.ThrowsAsync<IOException>(() => stream.CopyToAsync(Stream.Null), "The rest is of another version.");
        await using var again = Check.NotNull(await Pictures.OpenReadAsync("a"), "The new version.");
        await again.CopyToAsync(Stream.Null);
        await Pictures.DeleteAsync("a");
        again.Position = size / 2;
        await Check.ThrowsAsync<IOException>(() => again.CopyToAsync(Stream.Null), "The file was deleted.");
    }

    [StorageFact]
    [Trait("Rule", "F-35")]
    public async Task An_empty_file_exists()
    {
        await Pictures.PutAsync("a", Text(""), Picture);

        Check.Equal("", await ReadAsync(Pictures, "a"), "An empty file is no missing one.");
        Check.Equal(true, await Pictures.ExistsAsync("a"), "ExistsAsync.");
    }

    // F-36

    [StorageFact]
    [Trait("Rule", "F-36")]
    public async Task DeleteFolderAsync_deletes_whole_folders_only()
    {
        await PutAsync("tenant/4", "tenant/4/a", "tenant/4/b/c", "tenant/4/b/d", "tenant/42/a", "tenant/4.txt", "tenant/4 /a", "other/tenant/4/a");

        Check.Equal(3, await Pictures.DeleteFolderAsync("tenant/4"), "Files below the folder.");

        Check.Sequence(["other/tenant/4/a", "tenant/4", "tenant/4 /a", "tenant/4.txt", "tenant/42/a"], await PathsAsync(), "What is left.");
        Check.Equal(0, await Pictures.DeleteFolderAsync("tenant/4"), "Again.");
        await Check.ThrowsAsync<ArgumentException>(() => Pictures.DeleteFolderAsync(" "), "A blank folder.");
        await Check.ThrowsAsync<ArgumentNullException>(() => Pictures.DeleteFolderAsync(null!), "No folder.");
    }

    [StorageFact]
    [Trait("Rule", "F-36")]
    public async Task ListAsync_gives_the_files_of_a_prefix_by_name()
    {
        await PutAsync("b/2", "b/1", "a", "b1", "c/1", "b/3", "b/4");

        Check.Sequence(["b/1", "b/2", "b/3", "b/4"], await PathsAsync("b/"), "A folder.");
        Check.Sequence(["b/1", "b/2", "b/3", "b/4", "b1"], await PathsAsync("b"), "A prefix is no folder.");
        Check.Equal(7, (await PathsAsync()).Count, "All.");
        Check.Sequence([], await PathsAsync("x"), "None.");
    }

    // F-37

    [StorageFact]
    [Trait("Rule", "F-37")]
    public async Task A_link_answers_with_the_content_type_of_the_file_also_after_it_was_replaced()
    {
        await Pictures.PutAsync("a.png", Text("one"), Picture);
        var link = await Pictures.GetReadUrlAsync("a.png", Daily);
        var first = await Env.GetLinkAsync(link);
        await Pictures.PutAsync("a.png", Text("two"), "image/webp");
        var second = await Env.GetLinkAsync(link);

        Check.Equal((200, "one", Picture, null), (first.Status, Encoding.UTF8.GetString(first.Body), first.ContentType, first.ContentDisposition), "The first version.");
        Check.Equal((200, "two", "image/webp"), (second.Status, Encoding.UTF8.GetString(second.Body), second.ContentType), "The second version.");
        Check.Equal(404, (await Env.GetLinkAsync(await Pictures.GetReadUrlAsync("missing", Daily))).Status, "A link to a missing file is made without asking.");
    }

    [StorageFact]
    [Trait("Rule", "F-37")]
    public async Task Links_are_the_same_within_a_window_and_on_all_instances()
    {
        var midnight = new DateTimeOffset(Time.GetUtcNow().UtcDateTime.Date.AddDays(1), TimeSpan.Zero);
        Time.Advance(midnight - Time.GetUtcNow());
        var first = await Pictures.GetReadUrlAsync("a", Daily);
        var other = await Pictures.GetReadUrlAsync("b", Daily);
        Time.Advance(TimeSpan.FromDays(1) - TimeSpan.FromTicks(1));
        var last = await Pictures.GetReadUrlAsync("a", Daily);
        var elsewhere = await NewApp().Files.Raw(Container).GetReadUrlAsync("a", Daily);
        Time.Advance(TimeSpan.FromTicks(1));
        var next = await Pictures.GetReadUrlAsync("a", Daily);

        Check.Equal(first, last, "The last moment of the window.");
        Check.Equal(first, elsewhere, "Another instance.");
        Assert.NotEqual(first, next);
        Assert.NotEqual(first, other);
    }

    [StorageTheory]
    [InlineData(0, 1)]
    [InlineData(-1, 1)]
    [InlineData(1, 0)]
    [InlineData(1, -1)]
    [InlineData(1, 168)]
    [InlineData(169, null)]
    [InlineData(100_000_000, 100_000_000)]
    [Trait("Rule", "F-37")]
    public async Task Times_that_no_link_can_have_are_refused(int hours, int? stableHours)
    {
        var options = new ReadUrlOptions(TimeSpan.FromHours(hours), stableHours is { } stable ? TimeSpan.FromHours(stable) : null);

        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Pictures.GetReadUrlAsync("a", options), $"{options}");
        Assert.NotNull(await Pictures.GetReadUrlAsync("a", new ReadUrlOptions(TimeSpan.FromDays(1), TimeSpan.FromDays(6))));
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    [Trait("Rule", "F-33")]
    public async Task Cancelled_calls_do_nothing()
    {
        await PutAsync("d/a");
        var cancelled = new CancellationToken(true);

        await Check.ThrowsAsync<OperationCanceledException>(() => Pictures.PutAsync("d/a", Text("x"), Picture, cancellationToken: cancelled), "PutAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Pictures.OpenReadAsync("d/a", cancelled), "OpenReadAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Pictures.DeleteAsync("d/a", cancelled), "DeleteAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => Pictures.DeleteFolderAsync("d", cancelled), "DeleteFolderAsync");

        Check.Equal("d/a", await ReadAsync(Pictures, "d/a"), "The file.");
    }
}

public sealed class RawFileTests_Fake() : RawFileTests(new FakeEnvironment());

public sealed class RawFileTests_FakeWithShortPages() : RawFileTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

/// <summary>On Azurite (SENTINEL_STORAGE_AZURITE=true).</summary>
[Trait("Backend", "Azurite")]
public sealed class RawFileTests_Azurite() : RawFileTests(new AzuriteEnvironment());

/// <summary>SPEC T-2: on the in-memory account of Bfs.Seed.Storage.Testing.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class RawFileTests_InMemory() : RawFileTests(new InMemoryEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class RawFileTests_InMemoryWithShortPages() : RawFileTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));

/// <summary>SPEC F-34 to F-37: failures, names and costs. Needs the fake.</summary>
[Trait("Area", "Files")]
public sealed class RawFileFakeTests() : RawFileTestBase(new FakeEnvironment())
{
    [StorageFact]
    [Trait("Rule", "F-36")]
    public async Task One_failure_does_not_stop_the_others_and_a_second_call_finishes()
    {
        await PutAsync([.. Enumerable.Range(0, 40).Select(i => $"t/{i:D2}")]);
        App.Fake.FailBefore(c => c.Kind == CallKind.FileDelete && c.Name is "t/03" or "t/20", new InvalidOperationException("busy"), times: 2);
        App.Fake.FailAfter(c => c.Kind == CallKind.FileDelete && c.Name == "t/30", new InvalidOperationException("answer lost"));

        var exception = await Check.ThrowsAsync<AggregateException>(() => Pictures.DeleteFolderAsync("t"), "Three deletes failed.");

        Check.Equal(3, exception.InnerExceptions.Count, "Every failure is reported.");
        Check.Contains("37 were", exception.Message, "And how far it came.");
        Check.Sequence(["t/03", "t/20"], await PathsAsync(), "All others are deleted.");
        Check.Equal(2, await Pictures.DeleteFolderAsync("t"), "The second call deletes the rest.");
        Check.Sequence([], await PathsAsync(), "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "F-36")]
    public async Task Deletes_run_in_parallel_up_to_the_bound()
    {
        await PutAsync([.. Enumerable.Range(0, 60).Select(i => $"t/{i:D2}")]);
        var (running, most) = (0, 0);
        var gate = new Lock();
        App.Fake.RunBefore(c => c.Kind == CallKind.FileDelete, async () =>
        {
            lock (gate)
                most = Math.Max(most, ++running);
            await Task.Delay(20);
            lock (gate)
                running--;
        }, times: 1000);

        Check.Equal(60, await Pictures.DeleteFolderAsync("t"), "All are deleted.");

        Assert.InRange(most, 2, RawFileStore.MaxParallelDeletes);
    }

    [StorageFact]
    [Trait("Rule", "F-37")]
    [Trait("Rule", "F-33")]
    public async Task Links_and_small_reads_cost_no_more_than_needed()
    {
        await PutAsync("a");
        App.Fake.ClearLog();

        await ReadAsync(Pictures, "a");

        Check.Sequence([CallKind.FileReadPart], App.Fake.Calls.Select(c => c.Kind), "One request for a small file.");
        Check.Equal((Container, "a"), (App.Fake.Calls[0].Target, App.Fake.Calls[0].Name), "Of this file.");
    }

    [StorageFact]
    [Trait("Rule", "F-34")]
    [Trait("Rule", "S-1")]
    public async Task Raw_containers_are_renamed_only_with_all_names_of_the_app()
    {
        TestHost Named(NameScope scope) => Host<Document>(Document.Declare, o =>
        {
            (o.NamePrefix, o.NameScope) = ("dev", scope);
            o.RawFileContainers = [Container];
        });
        await Named(NameScope.All).Files.Raw(Container).PutAsync("all", Text("x"), Picture);
        await Named(NameScope.Library).Files.Raw(Container).PutAsync("library", Text("x"), Picture);

        Check.Sequence(["all"], ((FakeEnvironment)Env).Files.Names("dev" + Container), "NameScope.All.");
        Check.Sequence(["library"], ((FakeEnvironment)Env).Files.Names(Container), "NameScope.Library.");
        Check.Equal(Container, Assert.Single(await Named(NameScope.All).Files.Raw(Container).ListAsync().ToListAsync()).Container, "Entries name the container as declared.");
    }

    [Fact]
    [Trait("Rule", "F-37")]
    public void Every_link_lives_at_least_its_minimum_in_whole_seconds_and_at_most_7_days()
    {
        var random = new Random(7);
        for (var i = 0; i < 20_000; i++)
        {
            var now = Start.AddTicks(random.NextInt64(TimeSpan.TicksPerDay * 400));
            var minimum = TimeSpan.FromTicks(random.NextInt64(1, TimeSpan.TicksPerDay * 3));
            var window = TimeSpan.FromTicks(random.NextInt64(1, TimeSpan.TicksPerDay * 4));
            var (start, expiresAt) = RawFileStore.Lifetime(now, new ReadUrlOptions(minimum, window));
            Assert.True(start <= now && now < start + window, $"{now:O} is in the window from {start:O}.");
            Assert.True(expiresAt >= now + minimum && expiresAt < start + window + minimum + TimeSpan.FromSeconds(1), $"{expiresAt:O} for {now:O}, {minimum}, {window}.");
            Check.Equal(0L, expiresAt.UtcTicks % TimeSpan.TicksPerSecond, "Whole seconds.");
        }

        var most = RawFileStore.Lifetime(Start.AddTicks(1), new ReadUrlOptions(TimeSpan.FromDays(7)));
        Check.Equal((null, Start.AddDays(7)), (most.WindowStart, most.ExpiresAt), "7 days are not exceeded for the sake of a fraction of a second.");
    }

    [StorageFact]
    [Trait("Rule", "F-33")]
    public void A_file_store_of_somebody_else_has_no_raw_files()
    {
        Check.Contains("has no raw files", Check.Throws<NotSupportedException>(() => ((IFileStore)new ForeignStore()).Raw("x"), "The default.").Message, "Its message.");
    }

    private sealed class ForeignStore : IFileStore
    {
        public Task<FileRef> UploadAsync(Stream content, string contentType, FileUploadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Stream> OpenReadAsync(FileRef file, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> ExistsAsync(FileRef file, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Uri> GetReadUrlAsync(FileRef file, TimeSpan validFor, bool asDownload = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<UploadTicket> CreateUploadAsync(string contentType, TimeSpan validFor, FileUploadOptions? options = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<FileRef> CompleteUploadAsync(string uploadId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> DeleteAsync(FileRef file, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<int> CleanupAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}

/// <summary>SPEC F-35 to F-38 in <see cref="AzureFileBackend"/>: lost answers, other writers, snapshots and links. On Azurite, with a hook in the requests.</summary>
[Trait("Area", "Files")]
[Trait("Backend", "Azurite")]
public sealed class RawFileAzureTests() : RawFileTestBase(new AzuriteEnvironment())
{
    private BlobContainerClient Blobs => ((AzuriteEnvironment)Env).Clients.Blobs.GetBlobContainerClient(Container);

    /// <summary>A backend that sends every request through <paramref name="hook"/> and never repeats one.</summary>
    private AzureFileBackend Backend(Func<HttpMessage, bool, Task> hook)
    {
        var clients = ((AzuriteEnvironment)Env).Clients;
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = 0;
        options.AddPolicy(new Hook(hook), HttpPipelinePosition.PerRetry);
        return new AzureFileBackend(new SeedStorageClients(clients.Tables, new BlobServiceClient(AzuriteEnvironment.ConnectionString, options), clients.Queues));
    }

    /// <summary>The request that puts a blob in place: Put Blob or Put Block List.</summary>
    private static bool IsWrite(HttpMessage message) =>
        message.Request.Method == RequestMethod.Put && !message.Request.Uri.Query.Contains("comp=block&", StringComparison.Ordinal) && !message.Request.Uri.Query.EndsWith("comp=block", StringComparison.Ordinal);

    [StorageTheory]
    [InlineData(10, true)]
    [InlineData(20 * 1024 * 1024, true)]
    [InlineData(10, false)]
    [InlineData(20 * 1024 * 1024, false)]
    [Trait("Rule", "F-35")]
    [Trait("Rule", "B-8")]
    public async Task A_lost_answer_loses_neither_the_old_nor_the_new_file(int size, bool tookEffect)
    {
        await PutAsync("a");
        var lost = new Azure.RequestFailedException(0, "connection lost");
        var backend = Backend((message, sent) => sent == tookEffect && IsWrite(message) ? Task.FromException(lost) : Task.CompletedTask);

        var exception = await Check.Capture(() => backend.ReplaceAsync(Container, "a", new GeneratedStream(size), Picture));

        var blob = (await Blobs.GetBlobClient("a").GetPropertiesAsync()).Value;
        if (tookEffect)
        {
            Check.Null(exception, "The backend finds its own content.");
            Check.Equal(((long)size, Picture), (blob.ContentLength, blob.ContentType), "The new file.");
        }
        else
        {
            Assert.Same(lost, exception);
            Check.Equal((1L, "text/plain"), (blob.ContentLength, blob.ContentType), "The old file.");
        }
    }

    [StorageFact]
    [Trait("Rule", "F-35")]
    public async Task Cleaning_up_a_failed_new_file_does_not_delete_what_another_writer_has_put_there()
    {
        await PutAsync("other");
        var backend = Backend(async (message, sent) =>
        {
            if (sent && IsWrite(message))
                throw new Azure.RequestFailedException(0, "answer lost");
            if (!sent && message.Request.Method == RequestMethod.Delete)
                await Pictures.PutAsync("a", Text("theirs"), "text/plain");
        });

        await Check.ThrowsAsync<Azure.RequestFailedException>(() => backend.UploadAsync(Container, "a", Text("mine"), "text/plain"), "The answer was lost.");

        Check.Equal("theirs", await ReadAsync(Pictures, "a"), "The file of the other writer.");
    }

    [StorageFact]
    [Trait("Rule", "F-35")]
    public async Task A_large_write_that_another_writer_interrupts_leaves_a_whole_file()
    {
        await PutAsync("a");
        var backend = Backend(async (message, sent) =>
        {
            if (!sent && message.Request.Uri.Query.Contains("comp=blocklist", StringComparison.Ordinal))
            {
                await Pictures.PutAsync("a", Text("theirs"), "text/plain");
                // Azurite keeps the parts that the service discards with the write of the other, so its answer is given here.
                throw new Azure.RequestFailedException(400, "The specified block list is invalid.", "InvalidBlockList", null);
            }
        });

        await Check.ThrowsAsync<IOException>(() => backend.ReplaceAsync(Container, "a", new GeneratedStream(20 * 1024 * 1024), Picture), "The parts are gone.");

        Check.Equal("theirs", await ReadAsync(Pictures, "a"), "The file of the other writer.");
    }

    [StorageFact]
    [Trait("Rule", "F-36")]
    public async Task Blobs_are_deleted_with_their_snapshots()
    {
        await PutAsync("t/a", "t/b");
        await Blobs.GetBlockBlobClient("t/a").CreateSnapshotAsync();

        Check.Equal(2, await Pictures.DeleteFolderAsync("t"), "Both files; snapshots do not count.");

        Check.Equal(0, await Blobs.GetBlobsAsync(new GetBlobsOptions { States = BlobStates.Snapshots }).CountAsync(), "No snapshot is left.");
    }

    [StorageFact]
    [Trait("Rule", "F-35")]
    public async Task Files_of_the_app_from_before_are_overwritten_whatever_their_metadata()
    {
        await ((AzuriteEnvironment)Env).Clients.GetContainerAsync(Container);
        await Blobs.GetBlobClient("a").UploadAsync(new BinaryData("before"), overwrite: true);
        await Pictures.PutAsync("a", Text("after"), Picture);

        Check.Equal("after", await ReadAsync(Pictures, "a"), "The new content.");
    }

    [StorageFact]
    [Trait("Rule", "F-37")]
    public async Task Creating_links_sends_no_request_and_leaves_the_content_type_to_the_blob()
    {
        var requests = 0;
        var backend = Backend((_, sent) =>
        {
            requests += sent ? 0 : 1;
            return Task.CompletedTask;
        });
        var expiresAt = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(2), TimeSpan.Zero);

        var links = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => backend.CreateFileUrlAsync(Container, $"a/{i % 2}", expiresAt, expiresAt.AddDays(-1))));

        Check.Equal((0, 2), (requests, links.Distinct().Count()), "No request, and one link per name.");
        Assert.DoesNotContain("rsct=", links[0].Query);
        Assert.DoesNotContain("rscd=", links[0].Query);
        Assert.Contains("sp=r&", links[0].Query + "&");
    }

    private sealed class Hook(Func<HttpMessage, bool, Task> hook) : HttpPipelinePolicy
    {
        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) => throw new NotSupportedException();

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            await hook(message, false);
            await ProcessNextAsync(message, pipeline);
            await hook(message, true);
        }
    }
}

/// <summary>SPEC F-38: the keys that sign links to raw files with a managed identity. The service is a delegate, for Azurite has no such keys here.</summary>
[Trait("Area", "Files")]
public sealed class DelegationKeysTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly List<(DateTimeOffset Start, DateTimeOffset Expiry)> fetched = [];
    private readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider time = new(Now);
    private Exception? failure;

    private DelegationKeys Keys() => new(async (start, expiry, token) =>
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        if (failure is { } error)
            throw error;
        fetched.Add((start, expiry));
        return BlobsModelFactory.UserDelegationKey("oid", "tid", start, expiry, "b", "2025-01-05", $"key-{fetched.Count}");
    }, time);

    [Fact]
    [Trait("Rule", "F-38")]
    public async Task A_window_keeps_its_key_while_other_links_need_other_keys()
    {
        var keys = Keys();
        var token = TestContext.Current.CancellationToken;
        var (window, expiresAt) = (Now.AddHours(-12), Now.AddHours(13));

        var first = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => keys.GetAsync(window, expiresAt, token)));
        await keys.GetAsync(null, Now.AddHours(1), token);
        await keys.GetAsync(null, Now.AddDays(6), token);
        await keys.GetAsync(window.AddDays(1), expiresAt.AddDays(1), token);
        var again = await keys.GetAsync(window, expiresAt, token);

        Assert.All(first, k => Assert.Same(first[0], k));
        Assert.Same(first[0], again);
        Check.Equal(3, fetched.Count, "One key for the window, however many ask at once, one for the next window, and one for links without a window.");
    }

    [Fact]
    [Trait("Rule", "F-38")]
    public async Task The_number_of_keys_is_bounded_and_the_ones_in_use_stay()
    {
        var keys = Keys();
        var token = TestContext.Current.CancellationToken;
        var used = await keys.GetAsync(Now, Now.AddDays(1), token);
        for (var i = 1; i <= DelegationKeys.MaxWindows * 2; i++)
        {
            await keys.GetAsync(Now.AddHours(-i), Now.AddDays(1), token);
            Assert.Same(used, await keys.GetAsync(Now, Now.AddDays(1), token));
        }

        var count = fetched.Count;
        await keys.GetAsync(Now.AddHours(-1), Now.AddDays(1), token);
        Check.Equal(count + 1, fetched.Count, "The key that was not used for longest was given up.");
    }

    [Fact]
    [Trait("Rule", "F-38")]
    public async Task A_failure_is_not_kept()
    {
        var keys = Keys();
        var token = TestContext.Current.CancellationToken;
        failure = new InvalidOperationException("no answer");
        await Check.ThrowsAsync<InvalidOperationException>(() => keys.GetAsync(Now, Now.AddDays(1), token), "The service does not answer.");
        failure = null;

        Assert.NotNull(await keys.GetAsync(Now, Now.AddDays(1), token));
    }

    [Fact]
    [Trait("Rule", "F-38")]
    public void Keys_are_within_what_the_service_allows_at_any_time_of_the_window()
    {
        var random = new Random(3);
        var week = TimeSpan.FromDays(7);
        for (var i = 0; i < 20_000; i++)
        {
            var window = TimeSpan.FromTicks(random.NextInt64(1, week.Ticks));
            var minimum = i % 10 == 0 ? week - window : TimeSpan.FromTicks(random.NextInt64(1, (week - window).Ticks + 1));
            if (minimum <= TimeSpan.Zero)
                continue;
            var now = Now.AddTicks(random.NextInt64(week.Ticks * 50));
            var (from, expiresAt) = RawFileStore.Lifetime(now, new ReadUrlOptions(minimum, window));

            var (start, expiry) = DelegationKeys.Interval(from!.Value, expiresAt);

            var what = $"now {now:O}, window {window}, minimum {minimum}: key {start:O} to {expiry:O}, link until {expiresAt:O}";
            Assert.True(start <= now && now - start <= week, $"The key is valid already and starts within 7 days: {what}");
            Assert.True(expiry >= expiresAt && expiry - now <= week && expiry - start <= week, $"It covers the link and ends within 7 days: {what}");
            Check.Equal((start, expiry), DelegationKeys.Interval(from.Value, expiresAt), "The same for every instance.");
        }
    }
}
