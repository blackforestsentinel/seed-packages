using System.Runtime.CompilerServices;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A source that passes everything on, with a kind for some blobs and hooks around listing and reading.</summary>
public sealed class HookedBackupSource(IBackupSource inner) : IBackupSource
{
    /// <summary>Kinds by blob name, for a source that knows block blobs only.</summary>
    public Dictionary<string, BlobKind> Kinds { get; } = new(StringComparer.Ordinal);

    /// <summary>Runs before a listed blob is opened.</summary>
    public Func<BlobEntry, Task>? BeforeRead { get; set; }

    public List<BlobEntry> Written { get; } = [];

    public Task<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default) => inner.ListTablesAsync(cancellationToken);

    public Task<IReadOnlyList<string>?> ListContainersAsync(CancellationToken cancellationToken = default) => inner.ListContainersAsync(cancellationToken);

    public async IAsyncEnumerable<BlobEntry> ListBlobsAsync(string container, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var entry in inner.ListBlobsAsync(container, cancellationToken))
            yield return Kinds.TryGetValue(entry.Name, out var kind) ? entry with { Kind = kind } : entry;
    }

    public Task<Stream?> OpenReadAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default) =>
        inner.OpenReadAsync(container, name, etag, cancellationToken);

    public async Task<Stream?> OpenReadAsync(string container, BlobEntry entry, CancellationToken cancellationToken = default)
    {
        if (BeforeRead is { } hook)
            await hook(entry);
        return await inner.OpenReadAsync(container, entry, cancellationToken);
    }

    public Task<BlobCopySource?> GetCopySourceAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default) =>
        inner.GetCopySourceAsync(container, name, etag, cancellationToken);

    public Task WriteBlobAsync(string container, BlobEntry entry, Stream content, CancellationToken cancellationToken = default)
    {
        lock (Written)
            Written.Add(entry);
        return inner.WriteBlobAsync(container, entry, content, cancellationToken);
    }
}

/// <summary>BK-68, BK-69 on the fakes: what a run and a restore do with the kinds a source reports.</summary>
[Trait("Area", "Backups")]
public sealed class BackupBlobKindTests : BackupTestBase
{
    private readonly HookedBackupSource source;

    public BackupBlobKindTests()
        : base(new FakeEnvironment())
    {
        FakeSource.FileContainers.Add(Container);
        Source = source = new HookedBackupSource(Source);
    }

    private string Container => Env.FilesContainer + "-raw";

    private TestHost App() => BackupHost(stores: s => s.AddStore<Document>(Table, Document.Declare), storage: o => o.RawFileContainers = [Container]);

    private async Task<TestHost> ArrangeAsync(params string[] names)
    {
        var app = App();
        foreach (var name in names)
            await app.Files.Raw(Container).PutAsync(name, new MemoryStream(Encoding.UTF8.GetBytes("content of " + name)), "text/plain");
        await Env.SettleAsync();
        return app;
    }

    [Fact]
    [Trait("Rule", "BK-69")]
    public async Task Page_blobs_are_left_out_with_one_warning_that_names_container_and_number()
    {
        Env.TrackFlow();
        var app = await ArrangeAsync("a", "disk1", "disk2");
        (source.Kinds["disk1"], source.Kinds["disk2"]) = (BlobKind.Page, BlobKind.Page);

        var result = await Backups(app).RunAsync().WithinAsync("The backup.");

        var warning = Assert.Single(result.Warnings);
        Check.Equal((BackupWarningCode.BlobsLeftOut, Container), (warning.Code, warning.Subject), "The warning.");
        Assert.Contains("2 blob(s)", warning.Message, StringComparison.Ordinal);
        Check.Equal(BackupStatus.SucceededWithWarnings, result.Status, "The status.");
        Check.Equal(SnapshotConsistency.Consistent, result.Snapshot!.Consistency, "What is left out does not make the snapshot fuzzy.");
        Check.Equal(1L, result.Snapshot.Items.Single(i => i.Name == Container).Count, "The other blob is captured.");
        Assert.Contains(result.Snapshot.Warnings, w => w.StartsWith("BlobsLeftOut", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Rule", "BK-69")]
    public async Task A_run_that_ends_incomplete_warns_too()
    {
        Env.TrackFlow();
        var app = await ArrangeAsync("a", "disk");
        source.Kinds["disk"] = BlobKind.Page;

        var result = await Backups(app).RunAsync(new BackupRunOptions { TimeBudget = TimeSpan.Zero }).WithinAsync("The backup.");

        Check.Equal(BackupStatus.Incomplete, result.Status, "The status.");
        Check.Sequence([BackupWarningCode.BlobsLeftOut], result.Warnings.Select(w => w.Code), "The warnings.");
    }

    [Fact]
    [Trait("Rule", "BK-68")]
    public async Task A_snapshot_records_append_blobs_and_only_then_has_the_newer_format()
    {
        Env.TrackFlow();
        var app = await ArrangeAsync("a", "log");
        var plain = (await BackUpAsync(app)).Snapshot!;
        source.Kinds["log"] = BlobKind.Append;
        Time.Advance(TimeSpan.FromHours(1));
        var marked = (await BackUpAsync(app)).Snapshot!;

        Assert.Contains("\"format\":1", Encoding.UTF8.GetString(Repository.Content(Manifest(plain.Id))!), StringComparison.Ordinal);
        Assert.Contains("\"format\":2", Encoding.UTF8.GetString(Repository.Content(Manifest(marked.Id))!), StringComparison.Ordinal);
        Check.Equal(2, (await Backups(app).ListAsync()).Count, "Both snapshots can be read.");
        foreach (var (snapshot, kind) in new[] { (plain, BlobKind.Block), (marked, BlobKind.Append) })
        {
            await WipeAsync();
            await WipeAccountAsync(name => name == Container);
            source.Written.Clear();
            await Backups(App()).RestoreAsync(snapshot.Id);
            Check.Sequence(
                [("a", BlobKind.Block), ("log", kind)], source.Written.OrderBy(e => e.Name, StringComparer.Ordinal).Select(e => (e.Name, e.Kind)), "The kinds that are restored.");
        }
    }
}

/// <summary>BK-68, BK-69 with the append and page blobs of Azurite.</summary>
[Trait("Area", "Backups")]
[Trait("Backend", "Azurite")]
public sealed class BackupBlobKindAzureTests : BackupTestBase, IAsyncDisposable
{
    private readonly HookedBackupSource source;

    public BackupBlobKindAzureTests()
        : base(new AzuriteEnvironment()) => Source = source = new HookedBackupSource(Source);

    private string Name => Env.FilesContainer + "-logs";

    private BlobContainerClient Container => ((AzuriteEnvironment)Env).Clients.Blobs.GetBlobContainerClient(Name);

    private TestHost App() => BackupHost(o => o.IncludeContainer(Name), s => s.AddStore<Document>(Table, Document.Declare));

    private static async Task AppendAsync(AppendBlobClient blob, byte[] content)
    {
        foreach (var part in content.Chunk(4 * 1024 * 1024))
            await blob.AppendBlockAsync(new MemoryStream(part));
    }

    private static byte[] Bytes(int count, int seed)
    {
        var bytes = new byte[count];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static async Task<byte[]> ContentAsync(BlobBaseClient blob) => (await blob.DownloadContentAsync()).Value.Content.ToArray();

    private async Task<BackupResult> RunAsync()
    {
        var result = await Backups(App()).RunAsync();
        Check.Equal(SnapshotConsistency.Consistent, result.Snapshot!.Consistency, "The snapshot.");
        return result;
    }

    private async Task RestoreAsync(BackupResult result)
    {
        source.BeforeRead = null;
        await WipeAsync();
        await foreach (var blob in Container.GetBlobsAsync())
            await Container.DeleteBlobAsync(blob.Name);
        await Backups(App()).RestoreAsync(result.Snapshot!.Id);
    }

    [StorageFact]
    [Trait("Rule", "BK-68")]
    public async Task Append_blobs_come_back_as_append_blobs_and_can_be_appended_to()
    {
        Env.TrackFlow();
        await Container.CreateAsync();
        var (log, empty) = (Container.GetAppendBlobClient("logs/app 1.txt"), Container.GetAppendBlobClient("empty"));
        var content = Bytes(9 * 1024 * 1024 + 17, 1);
        await log.CreateAsync(new AppendBlobCreateOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = "text/plain", CacheControl = "no-store" }, Metadata = new Dictionary<string, string> { ["app"] = "demo" },
        });
        await AppendAsync(log, content);
        await empty.CreateAsync();
        await Container.UploadBlobAsync("block", new BinaryData("block"));

        var result = await RunAsync();
        Check.Equal(0, result.Warnings.Count(w => w.Subject == Name), "Nothing is left out.");
        await RestoreAsync(result);

        var properties = (await log.GetPropertiesAsync()).Value;
        Check.Equal((BlobType.Append, "text/plain", "no-store", "demo"), (properties.BlobType, properties.ContentType, properties.CacheControl, properties.Metadata["app"]), "The log.");
        Assert.Equal(content, await ContentAsync(log));
        Check.Equal((BlobType.Append, 0L), ((await empty.GetPropertiesAsync()).Value.BlobType, (await empty.GetPropertiesAsync()).Value.ContentLength), "The empty log.");
        Check.Equal(BlobType.Block, (await Container.GetBlobClient("block").GetPropertiesAsync()).Value.BlobType, "The block blob.");
        await AppendAsync(log, [1, 2, 3]);
        await AppendAsync(empty, [4]);
        Assert.Equal([.. content, 1, 2, 3], await ContentAsync(log));
    }

    [StorageFact]
    [Trait("Rule", "BK-68")]
    public async Task A_log_that_grows_before_every_copy_is_captured_as_it_was_listed()
    {
        Env.TrackFlow();
        await Container.CreateAsync();
        var (log, empty) = (Container.GetAppendBlobClient("log"), Container.GetAppendBlobClient("empty"));
        await log.CreateAsync();
        await AppendAsync(log, "start"u8.ToArray());
        await empty.CreateAsync();
        var states = new Dictionary<string, byte[]>();
        source.BeforeRead = async entry =>
        {
            var blob = Container.GetAppendBlobClient(entry.Name);
            states[entry.Name] = (await ContentAsync(blob))[..(int)entry.Size];
            await AppendAsync(blob, "+more"u8.ToArray());
        };

        var result = await RunAsync();
        Check.Equal(0, result.Warnings.Count(w => w.Subject?.StartsWith(Name, StringComparison.Ordinal) ?? false), "Growing is no reason for a warning.");
        await RestoreAsync(result);

        // The copy before the capture found "start"; the log grew then, and the capture lists it anew.
        Check.Equal("start+more", Encoding.UTF8.GetString(states["log"]), "The state of the last listing.");
        Assert.Equal(states["log"], await ContentAsync(log));
        Assert.Equal(states["empty"], await ContentAsync(empty));
        Check.Equal(BlobType.Append, (await log.GetPropertiesAsync()).Value.BlobType, "The kind.");
    }

    [StorageFact]
    [Trait("Rule", "BK-68")]
    public async Task A_log_that_became_shorter_or_another_kind_before_the_copy_is_listed_again()
    {
        Env.TrackFlow();
        await Container.CreateAsync();
        var (log, other) = (Container.GetAppendBlobClient("log"), Container.GetAppendBlobClient("other"));
        foreach (var blob in new[] { log, other })
        {
            await blob.CreateAsync();
            await AppendAsync(blob, "a long first content"u8.ToArray());
        }

        var reads = 0;
        source.BeforeRead = async entry =>
        {
            // Not before the copy ahead of the capture, but before the one in it: that needs a new version first.
            if (++reads <= 2)
            {
                await AppendAsync(Container.GetAppendBlobClient(entry.Name), "+"u8.ToArray());
            }
            else if (reads <= 4)
            {
                await Container.DeleteBlobAsync(entry.Name);
                if (entry.Name == "log")
                {
                    await log.CreateAsync();
                    await AppendAsync(log, "new"u8.ToArray());
                }
                else
                {
                    await Container.UploadBlobAsync(entry.Name, new BinaryData("a block blob, longer than the log was"));
                }
            }
        };

        await RestoreAsync(await RunAsync());

        Check.Equal("new", Encoding.UTF8.GetString(await ContentAsync(log)), "The new log.");
        Check.Equal("a block blob, longer than the log was", Encoding.UTF8.GetString(await ContentAsync(other)), "The blob of the other kind.");
        Check.Equal(BlobType.Block, (await other.GetPropertiesAsync()).Value.BlobType, "Its kind.");
    }

    [StorageFact]
    [Trait("Rule", "BK-68")]
    public async Task Reads_the_service_refuses_because_the_log_is_written_to_are_repeated()
    {
        await Container.CreateAsync();
        var log = Container.GetAppendBlobClient("log");
        await log.CreateAsync();
        var content = Bytes(9 * 1024 * 1024 + 17, 2);
        await AppendAsync(log, content);
        var reads = new List<string>();
        var options = new BlobClientOptions();
        options.AddPolicy(new RefuseEverySecondRead(reads), HttpPipelinePosition.PerCall);
        var clients = ((AzuriteEnvironment)Env).Clients;
        var refusing = new AzureBackupSource(new SeedStorageClients(clients.Tables, new BlobServiceClient(AzuriteEnvironment.ConnectionString, options), clients.Queues));
        var entry = await refusing.ListBlobsAsync(Name).SingleAsync();

        await using var stream = Check.NotNull(await refusing.OpenReadAsync(Name, entry), "The log is there.");
        using var copy = new MemoryStream();
        var buffer = new byte[1024 * 1024];
        while (await stream.ReadAsync(buffer) is var read and > 0)
        {
            copy.Write(buffer, 0, read);
            await AppendAsync(log, [1]);
        }

        Assert.Equal(content, copy.ToArray());
        Check.Equal(6, reads.Count, "Three pieces, each refused once.");

        // Gone in the middle: the caller must not take the rest for the whole.
        await using var cut = Check.NotNull(await refusing.OpenReadAsync(Name, entry), "The log is still there.");
        await log.DeleteAsync();
        await Assert.ThrowsAsync<IOException>(() => cut.CopyToAsync(Stream.Null));
    }

    private sealed class RefuseEverySecondRead(List<string> reads) : HttpPipelinePolicy
    {
        public override void Process(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline) => throw new NotSupportedException();

        public override async ValueTask ProcessAsync(HttpMessage message, ReadOnlyMemory<HttpPipelinePolicy> pipeline)
        {
            if (message.Request.Method == RequestMethod.Get && message.Request.Headers.TryGetValue("x-ms-range", out var range))
            {
                reads.Add(range);
                if (reads.Count % 2 == 1)
                    throw new RequestFailedException(409, "The blob has been modified while being read.", "BlobModifiedWhileReading", null);
            }

            await ProcessNextAsync(message, pipeline);
        }
    }

    [StorageFact]
    [Trait("Rule", "BK-69")]
    public async Task Page_blobs_are_reported()
    {
        Env.TrackFlow();
        await Container.CreateAsync();
        await Container.GetPageBlobClient("disk").CreateAsync(512);
        await Container.UploadBlobAsync("block", new BinaryData("block"));

        var result = await RunAsync();

        var warning = Assert.Single(result.Warnings, w => w.Code == BackupWarningCode.BlobsLeftOut);
        Check.Equal(Name, warning.Subject, "The container.");
        Assert.Contains("1 blob(s)", warning.Message, StringComparison.Ordinal);
        Check.Equal(1L, result.Snapshot!.Items.Single(i => i.Name == Name).Count, "The block blob is captured.");
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await Container.DeleteIfExistsAsync();
        await DisposeAsync();
    }
}
