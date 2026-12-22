using System.Text;
using Bfs.Seed.Storage.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>BK-65: backups on the in-memory account of the Testing package (SPEC T-1), so that an app can test its backup and restore without Azure.</summary>
[Trait("Area", "Backups")]
public sealed class BackupInMemoryTests : IDisposable
{
    private readonly List<ServiceProvider> providers = [];
    private readonly List<InMemoryStorage> storages = [];

    public void Dispose()
    {
        providers.ForEach(p => p.Dispose());
        storages.ForEach(s => s.Dispose());
    }

    private InMemoryStorage NewStorage()
    {
        var storage = new InMemoryStorage();
        storages.Add(storage);
        return storage;
    }

    /// <summary>An app with records, long texts, files, a further container and a sequence.</summary>
    private ServiceProvider App(InMemoryStorage storage, IBackupRepository repository, string order = "storage, memory, backups", string prefix = "")
    {
        var services = new ServiceCollection();
        foreach (var step in order.Split(", "))
        {
            switch (step)
            {
                case "storage":
                    services.AddSentinelStorage(o =>
                    {
                        o.NamePrefix = prefix;
                        o.NameScope = NameScope.All;
                        o.FileContainers = ["legacy-files"];
                    }).AddStore<Note>("notes", Note.Declare).AddStore<Document>("documents", Document.Declare);
                    break;
                case "memory":
                    services.AddSentinelStorageInMemory(storage);
                    break;
                default:
                    services.AddSingleton(repository);
                    services.AddBackups(o =>
                    {
                        o.SourceId = "memory";
                        o.RepositoryRetryDelay = TimeSpan.Zero;
                    });
                    break;
            }
        }

        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        providers.Add(provider);
        return provider;
    }

    private static async Task FillAsync(IServiceProvider app)
    {
        var files = app.GetRequiredService<IFileStore>();
        var main = await files.UploadTextAsync("in the files container");
        var legacy = await files.UploadTextAsync("in the further container", "text/markdown", new FileUploadOptions { Container = "legacy-files" });
        await app.GetRequiredService<IStore<Note>>().AddAsync(new Note("f", "1", Newsroom.Long("long", 40_000), 3));
        await app.GetRequiredService<IStore<Document>>().AddAsync(new Document("f", "d") { Title = "t", Main = main, Attachments = [legacy] });
        await app.GetRequiredService<ISequences>().NextAsync("invoice");
        await app.GetRequiredService<ICounters>().AddAsync(new CounterKey("visits", "acme"), 4);
    }

    private static async Task<string> DescribeAsync(IServiceProvider app)
    {
        var files = app.GetRequiredService<IFileStore>();
        var note = (await app.GetRequiredService<IStore<Note>>().In("f").GetAsync("1"))?.Value;
        var document = (await app.GetRequiredService<IStore<Document>>().In("f").GetAsync("d"))?.Value;
        return string.Join(
            " | ",
            note?.Text?.Length, note?.Count, document?.Title,
            document?.Main is { } main ? await files.ReadTextAsync(main) : null,
            document?.Attachments is [var legacy] ? $"{legacy.Container}: {await files.ReadTextAsync(legacy)}" : null,
            await app.GetRequiredService<ISequences>().GetAsync("invoice"),
            await app.GetRequiredService<ICounters>().GetAsync(new CounterKey("visits", "acme")));
    }

    [Theory]
    [InlineData("storage, memory, backups", "")]
    [InlineData("memory, storage, backups", "")]
    [InlineData("storage, memory, backups", "test")]
    [Trait("Rule", "BK-65")]
    [Trait("Rule", "T-1")]
    public async Task A_backup_of_an_in_memory_account_is_restored_into_another_one(string order, string prefix)
    {
        var repository = new FakeBackupRepository(TimeProvider.System);
        var source = NewStorage();
        var app = App(source, repository, order, prefix);
        await FillAsync(app);
        var expected = await DescribeAsync(app);
        Check.Equal("40000 | 3 | t | in the files container | legacy-files: in the further container | 1 | 4", expected, "The app before the backup.");

        var result = await app.GetRequiredService<IBackups>().RunAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Check.Sequence([], result.Warnings.Select(w => $"{w.Code} {w.Subject}: {w.Message}"), "BK-65: a backup of an in-memory account has nothing to warn about; every table and container of it is listed.");
        Check.Equal((BackupStatus.Succeeded, SnapshotConsistency.Consistent, 3L), (result.Status, result.Snapshot!.Consistency, result.Snapshot.Blobs), "A consistent snapshot with the long text and both files.");
        Check.Sequence(
            new[] { "documents", "notes" }.Select(t => prefix + t), result.Snapshot.Items.Where(i => i.Role == "Store").Select(i => i.StorageName).Order(StringComparer.Ordinal),
            "BK-58: the tables under their names in the account.");

        // Another account, as after a disaster: the same repository, nothing else.
        var target = NewStorage();
        var restoredApp = App(target, repository, order, prefix);
        var restored = await restoredApp.GetRequiredService<IBackups>().RestoreAsync(result.Snapshot.Id, cancellationToken: TestContext.Current.CancellationToken);

        Check.Sequence([], restored.Warnings.Select(w => w.Message), "Warnings of the restore.");
        Check.Sequence([], restored.Integrity.Errors, "BK-38 on the in-memory account.");
        Check.Equal((result.Snapshot.Rows, 3L), (restored.RowsRestored, restored.BlobsRestored), "Rows and blobs restored.");
        Check.Equal(expected, await DescribeAsync(restoredApp), "BK-65: the app reads its records, its long text and its files from the restored account.");
        Check.Sequence(
            source.TableNames.Where(t => !t.Contains("sentinelbackups", StringComparison.Ordinal)), target.TableNames.Where(t => !t.Contains("sentinelbackups", StringComparison.Ordinal)),
            "The restored account has the tables of the first.");
        Check.Sequence(source.FileNames("legacy-files"), target.FileNames("legacy-files"), "BK-62: the file of the further container.");
        Check.Sequence(source.BlobNames, target.BlobNames, "The long text is a long value again, not a file.");
    }

    [Fact]
    [Trait("Rule", "BK-65")]
    public async Task AddBackups_before_the_in_memory_account_is_refused_with_a_message_that_tells_the_order()
    {
        var storage = NewStorage();
        var app = App(storage, new FakeBackupRepository(TimeProvider.System), "storage, backups, memory");

        var exception = Assert.Throws<InvalidOperationException>(() => app.GetRequiredService<IBackups>());

        Check.Contains("Call AddBackups() last", exception.Message, "BK-65: the message tells what to do");
        Check.Contains("AddSentinelStorageInMemory()", exception.Message, "and names the call that came too late");
        await app.GetRequiredService<IStore<Note>>().AddAsync(new Note("f", "1"));
        Check.Sequence(["notes"], storage.TableNames, "The app itself works on the in-memory account; nothing was read or written for backups.");
    }

    [Fact]
    [Trait("Rule", "BK-65")]
    public async Task The_in_memory_source_lists_reads_and_writes_long_values_and_files()
    {
        var storage = NewStorage();
        var app = App(storage, new FakeBackupRepository(TimeProvider.System));
        await FillAsync(app);
        var source = Assert.IsType<InMemoryBackupSource>(app.GetRequiredService<IBackupSource>());

        Check.Sequence(storage.TableNames, (await source.ListTablesAsync(TestContext.Current.CancellationToken))!, "The tables of the account.");
        Check.Sequence(["legacy-files", "sentinel-files", "sentinel-overflow"], (await source.ListContainersAsync(TestContext.Current.CancellationToken))!, "The containers that hold something.");
        var file = Assert.Single(await source.ListBlobsAsync("legacy-files", TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        Check.Equal(("text/markdown; charset=utf-8", 24L), (file.ContentType, file.Size), "A file with its content type and size.");
        await using (var content = Check.NotNull(await source.OpenReadAsync("legacy-files", file.Name, file.ETag, TestContext.Current.CancellationToken), "The file in its version."))
        {
            Check.Equal("in the further container", await new StreamReader(content).ReadToEndAsync(TestContext.Current.CancellationToken), "Its content.");
        }

        Check.Null(await source.OpenReadAsync("legacy-files", file.Name, new Azure.ETag("\"other\""), TestContext.Current.CancellationToken), "Another version is not there.");
        Check.Null(await source.OpenReadAsync("legacy-files", "missing", file.ETag, TestContext.Current.CancellationToken), "A missing blob.");
        Assert.Empty(await source.ListBlobsAsync("no-such-container", TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        Check.Null(await source.GetCopySourceAsync("legacy-files", file.Name, file.ETag, TestContext.Current.CancellationToken), "Blobs of memory are streamed.");

        await source.WriteBlobAsync("legacy-files", file with { ContentType = "text/plain" }, new MemoryStream(Encoding.UTF8.GetBytes("replaced")), TestContext.Current.CancellationToken);
        var replaced = Assert.Single(await source.ListBlobsAsync("legacy-files", TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        Check.Equal(("text/plain", 8L, true), (replaced.ContentType, replaced.Size, replaced.ETag != file.ETag), "WriteBlobAsync replaces a file, and its version changes with its content.");
        await source.WriteBlobAsync("sentinel-overflow", new BlobEntry("value", default, 1), new MemoryStream([7]), TestContext.Current.CancellationToken);
        Assert.Contains("sentinel-overflow/value", storage.BlobNames);
        Assert.Empty(storage.FileNames("sentinel-overflow"));
    }
}
