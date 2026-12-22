using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Files in folders and further containers (F-20 to F-25). Declares <see cref="Named"/> as a further container and removes it
/// from Azurite afterwards, which <see cref="StorageEnvironment"/> does not know about.
/// </summary>
public abstract class FileTestBase(StorageEnvironment environment) : StorageTest(environment), IAsyncDisposable
{
    protected static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    /// <summary>A further container, declared in <see cref="SentinelStorageOptions.FileContainers"/> of <see cref="App"/>.</summary>
    protected string Named => Env.FilesContainer + "-legacy";

    /// <summary>A second further container.</summary>
    protected string Other => Env.FilesContainer + "-other";

    /// <summary>An app with documents in <see cref="StorageTest.Table"/> and both further containers declared.</summary>
    protected TestHost App => field ??= NewApp();

    protected IFileStore Files => App.Files;

    protected IStore<Document> Docs => App.Store<Document>();

    protected TestHost NewApp() => Host<Document>(Document.Declare, o => o.FileContainers = [Named, Other]);

    /// <summary>Writes a blob past the library, as an app from before it did.</summary>
    protected async Task<string> PutBlobAsync(string container, string name, string content, string contentType = "text/plain")
    {
        await RawFiles.UploadAsync(container, name, new MemoryStream(Encoding.UTF8.GetBytes(content)), contentType);
        return name;
    }

    protected async Task<bool> BlobExistsAsync(string container, string name) => await RawFiles.GetSizeAsync(container, name) is not null;

    /// <summary>The tracking rows of all files, read past the library.</summary>
    protected Task<IReadOnlyList<TableRow>> TrackingRowsAsync() => RawRowsAsync(Env.FilesTable);

    protected static Stream Text(string content) => new MemoryStream(Encoding.UTF8.GetBytes(content));

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (Env is AzuriteEnvironment azurite)
        {
            foreach (var container in new[] { Named, Other })
            {
                await azurite.Clients.Blobs.GetBlobContainerClient(container).DeleteIfExistsAsync();
            }
        }

        await DisposeAsync();
    }
}
