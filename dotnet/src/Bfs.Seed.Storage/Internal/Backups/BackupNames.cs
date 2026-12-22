using System.Runtime.CompilerServices;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// <see cref="IBackupSource"/> under the names of the storage account (BK-58): containers are passed on as
/// <see cref="StorageLayout.Container"/> names them, as <see cref="NamedStorageBackend"/> does for the backend. The lists of
/// the account come back as they are.
/// </summary>
internal sealed class NamedBackupSource(IBackupSource inner, StorageLayout names) : IBackupSource
{
    public Task<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default) => inner.ListTablesAsync(cancellationToken);

    public Task<IReadOnlyList<string>?> ListContainersAsync(CancellationToken cancellationToken = default) => inner.ListContainersAsync(cancellationToken);

    public async IAsyncEnumerable<BlobEntry> ListBlobsAsync(string container, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await foreach (var entry in inner.ListBlobsAsync(names.Container(container), cancellationToken))
            yield return entry;
    }

    public Task<Stream?> OpenReadAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default) =>
        inner.OpenReadAsync(names.Container(container), name, etag, cancellationToken);

    public Task<Stream?> OpenReadAsync(string container, BlobEntry entry, CancellationToken cancellationToken = default) =>
        inner.OpenReadAsync(names.Container(container), entry, cancellationToken);

    public Task<BlobCopySource?> GetCopySourceAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default) =>
        inner.GetCopySourceAsync(names.Container(container), name, etag, cancellationToken);

    public Task WriteBlobAsync(string container, BlobEntry entry, Stream content, CancellationToken cancellationToken = default) =>
        inner.WriteBlobAsync(names.Container(container), entry, content, cancellationToken);
}
