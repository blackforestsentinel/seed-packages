using System.Text;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// What <see cref="IBackupRepository"/> promises (BK-54), and all the library needs from a store of backups. Every
/// repository must pass: the fake the other tests trust, the local folder, Azure Blob Storage, and any provider for
/// SFTP or FTPS that is built on <see cref="IBackupFileSystem"/>.
/// </summary>
[Trait("Area", "Backups")]
[Trait("Rule", "BK-54")]
public abstract class BackupRepositoryConformanceTests : IAsyncLifetime
{
    private IBackupRepository? repository;

    protected IBackupRepository Repository => repository!;

    protected abstract Task<IBackupRepository> CreateAsync();

    protected virtual ValueTask CleanUpAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync() => repository = await CreateAsync();

    public async ValueTask DisposeAsync()
    {
        await CleanUpAsync();
        GC.SuppressFinalize(this);
    }

    [StorageFact]
    public async Task An_object_comes_back_as_it_was_written()
    {
        var content = Enumerable.Range(0, 70_000).Select(i => (byte)(i * 31)).ToArray();
        await WriteAsync("segments/ab/abc.ndjson.gz", content);

        Check.Sequence(content, await ReadAsync("segments/ab/abc.ndjson.gz") ?? [], "Content of an object, read back.");
    }

    [StorageFact]
    public async Task An_empty_object_can_be_written_and_is_listed()
    {
        await WriteAsync("locks/000001-a", []);

        Check.Sequence<byte>([], await ReadAsync("locks/000001-a") ?? [1], "Content of an empty object.");
        Check.Sequence(["locks/000001-a:0"], await ListAsync("locks/"), "An empty object is listed with size 0.");
    }

    [StorageFact]
    public async Task A_large_object_is_streamed()
    {
        var content = new byte[5 * 1024 * 1024 + 17];
        new Random(7).NextBytes(content);
        await WriteAsync("blobs/files/aa/large", content);

        Check.Sequence([$"blobs/files/aa/large:{content.Length}"], await ListAsync("blobs/"), "Size of a large object in the listing.");
        var read = await ReadAsync("blobs/files/aa/large") ?? [];
        Assert.True(content.AsSpan().SequenceEqual(read), "Content of an object of 5 MiB, read back.");
    }

    [StorageFact]
    public async Task Reading_what_does_not_exist_gives_null()
    {
        Check.Null(await Repository.OpenReadAsync("snapshots/x/manifest.json"), "OpenReadAsync of an object that does not exist.");
        await WriteAsync("snapshots/x/other.json", [1]);
        Check.Null(await Repository.OpenReadAsync("snapshots/x/manifest.json"), "OpenReadAsync of an object that does not exist, in a folder that does.");
    }

    [StorageFact]
    public async Task A_listing_gives_all_objects_below_a_prefix_with_their_sizes()
    {
        await WriteAsync("repository.json", new byte[3]);
        await WriteAsync("segments/aa/one.ndjson.gz", new byte[10]);
        await WriteAsync("segments/aa/two.ndjson.gz", new byte[20]);
        await WriteAsync("segments/ab/three.ndjson.gz", new byte[30]);
        await WriteAsync("segments-other/aa/four", new byte[40]);
        await WriteAsync("blobs/c1/aa/five", new byte[50]);

        Check.Sequence(["segments/aa/one.ndjson.gz:10", "segments/aa/two.ndjson.gz:20", "segments/ab/three.ndjson.gz:30"], await ListAsync("segments/"), "A listing gives the objects of all folders below the prefix, and no object of a folder whose name only starts alike.");
        Check.Sequence(["segments/aa/one.ndjson.gz:10", "segments/aa/two.ndjson.gz:20"], await ListAsync("segments/aa/"), "A listing of a folder two levels down.");
        Check.Sequence(
            ["blobs/c1/aa/five:50", "repository.json:3", "segments-other/aa/four:40", "segments/aa/one.ndjson.gz:10", "segments/aa/two.ndjson.gz:20", "segments/ab/three.ndjson.gz:30"],
            await ListAsync(""), "The empty prefix lists everything.");
        Check.Sequence([], await ListAsync("nothing/here/"), "A listing of a folder that does not exist is empty.");
    }

    [StorageFact]
    public async Task A_listing_shows_a_write_and_a_delete_at_once()
    {
        for (var i = 0; i < 5; i++)
        {
            await WriteAsync($"locks/{i:D15}-holder", [1, 2]);
            Check.Equal(i + 1, (await ListAsync("locks/")).Count, "BK-55: the lock relies on a listing that shows every completed write.");
        }

        Assert.True(await Repository.DeleteAsync("locks/000000000000002-holder"), "DeleteAsync of an object that exists returns true.");
        Check.Equal(4, (await ListAsync("locks/")).Count, "A deleted object is not listed.");
        Check.Null(await Repository.OpenReadAsync("locks/000000000000002-holder"), "A deleted object cannot be read.");
    }

    [StorageFact]
    public async Task Deleting_what_does_not_exist_returns_false()
    {
        Assert.False(await Repository.DeleteAsync("segments/aa/missing.ndjson.gz"), "DeleteAsync of an object that does not exist returns false and does not throw.");
        await WriteAsync("segments/aa/there.ndjson.gz", [1]);
        Assert.True(await Repository.DeleteAsync("segments/aa/there.ndjson.gz"), "DeleteAsync of an object that exists.");
        Assert.False(await Repository.DeleteAsync("segments/aa/there.ndjson.gz"), "DeleteAsync, repeated.");
    }

    [StorageFact]
    public async Task A_name_can_be_written_again_after_it_was_deleted()
    {
        await WriteAsync("segments/aa/x.ndjson.gz", [1, 2, 3]);
        await Repository.DeleteAsync("segments/aa/x.ndjson.gz");
        await WriteAsync("segments/aa/x.ndjson.gz", [4, 5]);

        Check.Sequence<byte>([4, 5], await ReadAsync("segments/aa/x.ndjson.gz") ?? [], "BK-17: a partial object is deleted and written again.");
    }

    [StorageFact]
    public async Task A_write_to_a_name_that_exists_is_rejected_or_replaces_the_object_as_a_whole()
    {
        await WriteAsync("segments/aa/x.ndjson.gz", [1, 2, 3]);
        var exception = await Check.Capture(() => WriteAsync("segments/aa/x.ndjson.gz", [4, 5]));

        Assert.True(exception is null or IOException, $"A write to a name that exists may only fail with IOException, it failed with {exception}");
        Check.Sequence<byte>(exception is null ? [4, 5] : [1, 2, 3], await ReadAsync("segments/aa/x.ndjson.gz") ?? [], "The object after a second write to its name: the old one when rejected, the new one otherwise.");
    }

    [StorageFact]
    public async Task The_age_of_an_object_is_told_in_UTC_or_not_at_all()
    {
        await WriteAsync("segments/aa/x.ndjson.gz", [1]);
        var item = await Repository.ListAsync("segments/").FirstAsync();

        Assert.True(item.LastModified is null || item.LastModified.Value.Offset == TimeSpan.Zero, $"LastModified is {item.LastModified:O}, which is not UTC.");
    }

    protected Task WriteAsync(string name, byte[] content) => Repository.WriteAsync(name, new MemoryStream(content));

    protected async Task<byte[]?> ReadAsync(string name)
    {
        await using var stream = await Repository.OpenReadAsync(name);
        if (stream is null)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer.ToArray();
    }

    protected async Task<List<string>> ListAsync(string prefix)
    {
        var items = new List<string>();
        await foreach (var item in Repository.ListAsync(prefix))
        {
            items.Add($"{item.Name}:{item.Size}");
        }

        items.Sort(StringComparer.Ordinal);
        return items;
    }
}

public sealed class BackupRepositoryConformanceTests_Fake : BackupRepositoryConformanceTests
{
    protected override Task<IBackupRepository> CreateAsync() => Task.FromResult<IBackupRepository>(new FakeBackupRepository(new FakeTimeProvider()));
}

/// <summary><see cref="FileSystemBackupRepository"/> on a folder: the code path every file server shares (BK-57).</summary>
public sealed class BackupRepositoryConformanceTests_LocalFolder : BackupRepositoryConformanceTests
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), $"sentinel-backup-{Guid.NewGuid():N}");

    protected override Task<IBackupRepository> CreateAsync() => Task.FromResult<IBackupRepository>(new FileSystemBackupRepository(new LocalBackupFileSystem(folder)));

    protected override ValueTask CleanUpAsync()
    {
        if (Directory.Exists(folder))
        {
            Directory.Delete(folder, recursive: true);
        }

        return ValueTask.CompletedTask;
    }

    [StorageTheory]
    [InlineData("../outside")]
    [InlineData("segments/../../outside")]
    [InlineData("/absolute")]
    [InlineData("Segments/UPPER")]
    [InlineData("segments//double")]
    [InlineData("segments/with space")]
    [InlineData("")]
    public async Task Names_that_could_leave_the_folder_are_refused(string name)
    {
        await Check.ThrowsAsync<ArgumentException>(() => WriteAsync(name, [1]), $"A write to the name '{name}'.");
        await Check.ThrowsAsync<ArgumentException>(() => Repository.OpenReadAsync(name), $"A read of the name '{name}'.");
        await Check.ThrowsAsync<ArgumentException>(() => Repository.DeleteAsync(name), $"A delete of the name '{name}'.");
        Assert.False(Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(), "Nothing was written.");
    }

    [StorageFact]
    public async Task The_file_system_is_told_paths_below_its_root_only()
    {
        var files = new LocalBackupFileSystem(folder);
        await Check.ThrowsAsync<ArgumentException>(() => files.WriteAsync("../x", new MemoryStream([1])), "A path that leaves the root.");
        await Check.ThrowsAsync<ArgumentException>(() => files.ListAsync(".."), "A folder that leaves the root.");
    }
}

[Trait("Backend", "Azurite")]
public sealed class BackupRepositoryConformanceTests_AzureBlob : BackupRepositoryConformanceTests
{
    private BlobContainerClient? container;

    protected override async Task<IBackupRepository> CreateAsync()
    {
        await using var environment = new AzuriteEnvironment();
        container = environment.Clients.Blobs.GetBlobContainerClient($"b{Guid.NewGuid():N}"[..24]);
        await container.CreateIfNotExistsAsync();
        return new AzureBlobBackupRepository(container, "some/prefix");
    }

    protected override async ValueTask CleanUpAsync()
    {
        if (container is not null)
        {
            await container.DeleteIfExistsAsync();
        }
    }
}
