using System.Text;
using Bfs.Seed.Storage.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>BK-67: raw containers (SPEC F-33) in backups and restores. Their files have no tracking rows and can be replaced and deleted at any time.</summary>
[Trait("Area", "Backups")]
[Trait("Rule", "BK-67")]
public sealed class BackupRawFileTests() : BackupTestBase(new FakeEnvironment())
{
    private string Container => Env.FilesContainer + "-raw";

    private TestHost App(Action<BackupOptions>? configure = null)
    {
        FakeSource.FileContainers.Add(Container);
        return BackupHost(configure, s => s.AddStore<Document>(Table, Document.Declare), o => o.RawFileContainers = [Container]);
    }

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public async Task Raw_files_come_back_with_name_content_and_content_type()
    {
        Env.TrackFlow();
        var app = App();
        var raw = app.Files.Raw(Container);
        await raw.PutAsync("export-1/project.json", Text("{}"), "application/json");
        await raw.PutAsync("a b/ä.png", Text("old"), "text/plain");
        await raw.PutAsync("a b/ä.png", Text("picture"), "image/png");
        await raw.PutAsync("empty", Text(""), "image/png");
        await app.Store<Document>().AddAsync(new Document("f", "1") { Title = "export-1" });
        await Env.SettleAsync();

        var snapshot = (await BackUpAsync(app)).Snapshot!;
        var item = snapshot.Items.Single(i => i.Name == Container);
        Check.Equal((true, "Raw", 3L, SnapshotConsistency.Consistent), (item.IsContainer, item.Role, item.Count, snapshot.Consistency), "The container in the snapshot.");
        var blobs = await BlobsOfAsync(Container);
        await WipeAsync();
        await WipeAccountAsync(name => name == Container);

        var restored = await Backups(App()).RestoreAsync(snapshot.Id);

        Check.Sequence([], restored.Warnings.Select(w => w.Message), "Warnings of the restore.");
        Check.Sequence([], restored.Integrity.Errors, "Integrity.");
        Check.Sequence(blobs, await BlobsOfAsync(Container), "Names, content and content types.");
        Check.Equal(3, blobs.Count, "All three.");
        Check.Sequence([], await RawRowsAsync(Env.FilesTable), "Nothing is tracked after the restore.");
    }

    [Fact]
    public async Task Files_that_are_replaced_and_deleted_while_they_are_copied_are_captured_as_they_are_then()
    {
        Env.TrackFlow();
        var app = App();
        var raw = app.Files.Raw(Container);
        foreach (var name in new[] { "a", "b", "c" })
            await raw.PutAsync(name, Text("old " + name), "text/plain");
        await Env.SettleAsync();
        var (changes, final) = (0, false);

        // The locks are read after the last pass, just before the containers (BK-4). What was copied before is copied again if it changed.
        app.Fake.RunAfter(c => c.Kind == CallKind.Query && c.Target == Env.LocksTable, async () =>
        {
            final = true;
            await raw.PutAsync("a", Text("newer"), "image/png");
            await raw.PutAsync("b", Text("newer"), "image/png");
        });
        FakeSource.BeforeRead = (container, name) =>
        {
            // Before every read of a the file changes once more, three times; b goes.
            if (final && container == Container && name == "a" && changes < 3)
                raw.PutAsync("a", Text($"new {++changes}"), "image/png").GetAwaiter().GetResult();
            if (final && container == Container && name == "b")
                raw.DeleteAsync("b").GetAwaiter().GetResult();
        };

        var snapshot = (await BackUpAsync(app)).Snapshot!;
        FakeSource.BeforeRead = null;
        var blobs = await BlobsOfAsync(Container);
        await WipeAsync();
        await WipeAccountAsync(name => name == Container);
        await Backups(App()).RestoreAsync(snapshot.Id);

        Check.Equal(3, changes, "The file changed while it was copied.");
        Check.Sequence(blobs, await BlobsOfAsync(Container), "The last version of a, no b, and c.");
        Check.Equal(2, blobs.Count, "Two files.");
    }

    [Fact]
    public async Task A_file_that_never_stays_the_same_is_reported()
    {
        Env.TrackFlow();
        var app = App();
        var raw = app.Files.Raw(Container);
        await raw.PutAsync("a", Text("old"), "text/plain");
        await raw.PutAsync("c", Text("quiet"), "text/plain");
        await Env.SettleAsync();
        var changes = 0;
        FakeSource.BeforeRead = (container, name) =>
        {
            if (container == Container && name == "a")
                raw.PutAsync("a", Text($"new {++changes}"), "text/plain").GetAwaiter().GetResult();
        };

        var result = await Backups(app).RunAsync().WithinAsync("The backup gives up on the file.");

        Check.Sequence([$"{Container}/a"], result.Warnings.Where(w => w.Code == BackupWarningCode.BlobChanged).Select(w => w.Subject), "The warning names the file.");
        Check.Equal(SnapshotConsistency.Fuzzy, result.Snapshot!.Consistency, "A file is missing in the snapshot.");
        Check.Equal(1L, result.Snapshot!.Items.Single(i => i.Name == Container).Count, "The other file is captured.");
    }

    [Fact]
    public async Task A_second_backup_captures_an_overwritten_file_again_and_both_snapshots_restore()
    {
        Env.TrackFlow();
        var app = App();
        var raw = app.Files.Raw(Container);
        await raw.PutAsync("a", Text("one"), "text/plain");
        await Env.SettleAsync();
        var first = (await BackUpAsync(app)).Snapshot!;
        var one = await BlobsOfAsync(Container);
        await raw.PutAsync("a", Text("two"), "image/png");
        await Env.SettleAsync();
        Time.Advance(TimeSpan.FromHours(1));
        var second = (await BackUpAsync(app)).Snapshot!;
        var two = await BlobsOfAsync(Container);

        foreach (var (snapshot, expected) in new[] { (first, one), (second, two) })
        {
            await WipeAsync();
            await WipeAccountAsync(name => name == Container);
            await Backups(App()).RestoreAsync(snapshot.Id);
            Check.Sequence(expected, await BlobsOfAsync(Container), "The version of the snapshot.");
        }
    }

    [Fact]
    [Trait("Rule", "BK-49")]
    public async Task The_write_stop_holds_writes_of_raw_files_until_they_are_captured()
    {
        void Stop(BackupOptions options)
        {
            options.Quiesce.Mode = BackupQuiesceMode.Always;
            options.Quiesce.Notice = TimeSpan.FromSeconds(30);
            options.Quiesce.MaxDuration = TimeSpan.FromMinutes(5);
        }

        Env.TrackFlow();
        var (app, writer) = (App(Stop), App(Stop));
        await writer.Files.Raw(Container).PutAsync("a", Text("old"), "text/plain");
        await writer.Files.Raw(Container).PutAsync("b", Text("old"), "text/plain");
        await Env.SettleAsync();
        Task? put = null, delete = null;
        var waited = false;
        app.Fake.RunAfter(c => c.Kind == CallKind.Query && c.Target == Table, async () =>
        {
            if (await Raw.GetRowAsync(StateTable, "backup", "gate") is not { } row || Time.GetUtcNow() < (DateTimeOffset)row.Columns["From"])
                return;
            put ??= writer.Files.Raw(Container).PutAsync("a", Text("new"), "text/plain");
            delete ??= writer.Files.Raw(Container).DeleteAsync("b");
            await Task.Delay(50);
            waited = !put.IsCompleted && !delete.IsCompleted;
        }, times: 100);

        var run = Backups(app).RunAsync();
        await Env.AdvanceUntilAsync(run, TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(1), mustComplete: true);
        var result = await run;

        Assert.True(waited, "The writes wait while the tables are read.");
        Check.Equal(2L, result.Snapshot!.Items.Single(i => i.Name == Container).Count, "The snapshot has the state of the stop.");
        await Env.AdvanceUntilAsync(Task.WhenAll(put!, delete!), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(1), mustComplete: true);
        Check.Sequence(["a"], await writer.Files.Raw(Container).ListAsync().Select(e => e.Name).ToListAsync(), "Both took effect.");
    }

    [Fact]
    [Trait("Rule", "BK-65")]
    public async Task Raw_files_of_an_in_memory_account_are_backed_up_and_restored_also_with_a_name_prefix()
    {
        using var source = new InMemoryStorage();
        using var target = new InMemoryStorage();
        var repository = new FakeBackupRepository(TimeProvider.System);
        ServiceProvider InMemory(InMemoryStorage storage)
        {
            var services = new ServiceCollection();
            services.AddSentinelStorage(o => (o.NamePrefix, o.NameScope, o.RawFileContainers) = ("dev", NameScope.All, ["pictures"]));
            services.AddSentinelStorageInMemory(storage);
            services.AddSingleton<IBackupRepository>(repository);
            services.AddBackups(o => (o.SourceId, o.RepositoryRetryDelay) = ("memory", TimeSpan.Zero));
            return services.BuildServiceProvider();
        }

        await using var app = InMemory(source);
        await using var restored = InMemory(target);
        await app.GetRequiredService<IFileStore>().Raw("pictures").PutAsync("t/a.png", Text("x"), "image/png");

        var result = await app.GetRequiredService<IBackups>().RunAsync().WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        await restored.GetRequiredService<IBackups>().RestoreAsync(result.Snapshot!.Id, cancellationToken: TestContext.Current.CancellationToken);

        Check.Equal(0, result.Warnings.Count(w => w.Subject == "pictures"), "Only the empty containers of the library are missing.");
        Check.Sequence(["t/a.png"], target.FileNames("devpictures"), "The container has the name of the account.");
        var entry = Assert.Single(await restored.GetRequiredService<IFileStore>().Raw("pictures").ListAsync(cancellationToken: TestContext.Current.CancellationToken).ToListAsync(TestContext.Current.CancellationToken));
        Check.Equal(("t/a.png", 1L, "image/png"), (entry.Name, entry.Size, entry.ContentType), "The file.");
    }
}

/// <summary>BK-67 on Azurite: the listing, the copies and the headers of the real service.</summary>
[Trait("Area", "Backups")]
[Trait("Rule", "BK-67")]
[Trait("Backend", "Azurite")]
public sealed class BackupRawFileAzureTests() : BackupTestBase(new AzuriteEnvironment()), IAsyncDisposable
{
    private string Container => Env.FilesContainer + "-raw";

    [StorageFact]
    public async Task Raw_files_come_back_with_name_content_and_content_type()
    {
        Env.TrackFlow();
        TestHost App() => BackupHost(stores: s => s.AddStore<Document>(Table, Document.Declare), storage: o => o.RawFileContainers = [Container]);
        var app = App();
        var raw = app.Files.Raw(Container);
        await raw.PutAsync("export-1/project.json", new GeneratedStream(9 * 1024 * 1024), "application/json");
        await raw.PutAsync("a b/ä.png", new MemoryStream([1]), "text/plain");
        await raw.PutAsync("a b/ä.png", new MemoryStream([1, 2]), "image/png");
        await app.Store<Document>().AddAsync(new Document("f", "1"));
        await Env.SettleAsync();

        var result = await Backups(app).RunAsync();
        var blobs = await BlobsOfAsync(Container);
        await WipeAsync();
        Check.Equal(1, await raw.DeleteFolderAsync("export-1") + await raw.DeleteFolderAsync("a b") - 1, "Both files are deleted.");
        await Backups(App()).RestoreAsync(result.Snapshot!.Id);

        Check.Equal(2, blobs.Count, "Two files were captured.");
        Check.Sequence(blobs, await BlobsOfAsync(Container), "Names, content and content types.");
    }

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        await ((AzuriteEnvironment)Env).Clients.Blobs.GetBlobContainerClient(Container).DeleteIfExistsAsync();
        await DisposeAsync();
    }
}
