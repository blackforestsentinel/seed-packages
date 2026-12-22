using System.Runtime.CompilerServices;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Bfs.Seed.Storage;
using Bfs.Seed.Storage.Internal;

namespace Bfs.Seed.Storage;

/// <summary>
/// A repository in a blob container, which should belong to another storage account than the data. Objects are written
/// create-only. Blobs of the source are copied by the service itself where it can read them (BK-16); otherwise the library
/// streams them. The container must exist; the library creates no infrastructure.
/// </summary>
public sealed class AzureBlobBackupRepository : IBackupRepository, IBackupBlobCopier
{
    private static readonly BlobRequestConditions MustNotExist = new() { IfNoneMatch = ETag.All };

    private readonly BlobContainerClient container;
    private readonly string prefix;

    /// <summary>Creates the repository.</summary>
    /// <param name="container">The container, with the credential that may write, list and delete in it.</param>
    /// <param name="prefix">Folder within the container; empty: its root.</param>
    public AzureBlobBackupRepository(BlobContainerClient container, string prefix = "")
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(prefix);
        this.container = container;
        this.prefix = prefix.Length == 0 || prefix.EndsWith('/') ? prefix : prefix + "/";
    }

    /// <summary>Access tier of new objects; null: the default of the account. Cool suits backups: cheap to keep, readable at once.</summary>
    public AccessTier? AccessTier { get; set; } = Azure.Storage.Blobs.Models.AccessTier.Cool;

    /// <inheritdoc />
    public async Task WriteAsync(string name, Stream content, CancellationToken cancellationToken = default)
    {
        try
        {
            await container.GetBlobClient(prefix + name).UploadAsync(content, new BlobUploadOptions { Conditions = MustNotExist, AccessTier = AccessTier }, cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == 409 && exception.ErrorCode == BlobErrorCode.BlobAlreadyExists)
        {
            throw new IOException($"The object {name} exists.", exception);
        }
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(string name, CancellationToken cancellationToken = default)
    {
        try
        {
            return (await container.GetBlobClient(prefix + name).DownloadStreamingAsync(cancellationToken: cancellationToken)).Value.Content;
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        await foreach (var blob in container.GetBlobsAsync(BlobTraits.None, BlobStates.None, this.prefix + prefix, cancellationToken))
            yield return new BackupObject(blob.Name[this.prefix.Length..], blob.Properties.ContentLength ?? 0, blob.Properties.LastModified);
    }

    /// <inheritdoc />
    public async Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default) =>
        await container.GetBlobClient(prefix + name).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken);

    /// <inheritdoc />
    public async Task<bool> TryCopyAsync(string name, BlobCopySource source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var options = new BlobSyncUploadFromUriOptions
        {
            DestinationConditions = MustNotExist,
            SourceConditions = new BlobRequestConditions { IfMatch = source.ETag },
            AccessTier = AccessTier,
            CopySourceBlobProperties = false,
        };
        try
        {
            await container.GetBlockBlobClient(prefix + name).SyncUploadFromUriAsync(source.Uri, options, cancellationToken);
            return true;
        }
        catch (RequestFailedException exception) when (exception.Status == 409 && exception.ErrorCode == BlobErrorCode.BlobAlreadyExists)
        {
            throw new IOException($"The object {name} exists.", exception);
        }
        catch (RequestFailedException)
        {
            // Not supported, not authorized, too large for one request, or the source changed: the caller streams, and that decides.
            return false;
        }
    }
}

/// <summary><see cref="IBackupSource"/> on the storage account behind <see cref="SeedStorageClients"/>.</summary>
public sealed class AzureBackupSource : IBackupSource
{
    private static readonly TimeSpan CopyLinkLifetime = TimeSpan.FromHours(1);

    private readonly SeedStorageClients clients;
    private readonly BlobLinks links;

    /// <summary>Creates the source.</summary>
    public AzureBackupSource(SeedStorageClients clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        this.clients = clients;
        links = new BlobLinks(clients);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default)
    {
        var names = new List<string>();
        await foreach (var table in clients.Tables.QueryAsync(cancellationToken: cancellationToken))
            names.Add(table.Name);
        return names;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>?> ListContainersAsync(CancellationToken cancellationToken = default)
    {
        var names = new List<string>();
        await foreach (var container in clients.Blobs.GetBlobContainersAsync(cancellationToken: cancellationToken))
            names.Add(container.Name);
        return names;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BlobEntry> ListBlobsAsync(string container, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var blobs = clients.Blobs.GetBlobContainerClient(container)
            .GetBlobsAsync(BlobTraits.Metadata, BlobStates.None, null, cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using (blobs)
        {
            while (true)
            {
                try
                {
                    if (!await blobs.MoveNextAsync())
                        yield break;
                }
                catch (RequestFailedException exception) when (exception.Status == 404)
                {
                    yield break;
                }

                var (blob, properties) = (blobs.Current, blobs.Current.Properties);
                if (properties.BlobType is null or BlobType.Block)
                {
                    yield return new BlobEntry(
                        blob.Name, properties.ETag ?? default, properties.ContentLength ?? 0, properties.ContentType, NullIfEmpty(properties.ContentEncoding),
                        NullIfEmpty(properties.ContentDisposition), NullIfEmpty(properties.CacheControl),
                        blob.Metadata is { Count: > 0 } ? new Dictionary<string, string>(blob.Metadata) : null);
                }
            }
        }
    }

    /// <inheritdoc />
    public async Task<Stream?> OpenReadAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default)
    {
        var blob = clients.Blobs.GetBlobContainerClient(container).GetBlobClient(name);
        try
        {
            var options = new BlobDownloadOptions { Conditions = new BlobRequestConditions { IfMatch = etag } };
            return (await blob.DownloadStreamingAsync(options, cancellationToken)).Value.Content;
        }
        catch (RequestFailedException exception) when (exception.Status is 404 or 412)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<BlobCopySource?> GetCopySourceAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default)
    {
        try
        {
            // The service checks the expiry with its own clock, so this is real time.
            var link = await links.CreateAsync(container, name, BlobSasPermissions.Read, DateTimeOffset.UtcNow + CopyLinkLifetime, null, null, cancellationToken);
            return new BlobCopySource(link, etag);
        }
        catch (RequestFailedException)
        {
            // No right to sign links: the content is streamed instead.
            return null;
        }
    }

    /// <inheritdoc />
    public async Task WriteBlobAsync(string container, BlobEntry entry, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlobClient(entry.Name);
        var options = new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders
            {
                ContentType = entry.ContentType,
                ContentEncoding = entry.ContentEncoding,
                ContentDisposition = entry.ContentDisposition,
                CacheControl = entry.CacheControl,
            },
            Metadata = entry.Metadata is null ? null : new Dictionary<string, string>(entry.Metadata),
        };
        await blob.UploadAsync(content, options, cancellationToken);
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;
}
