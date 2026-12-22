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
    private const long AppendBlobReadBytes = 4 * 1024 * 1024;
    private const int AppendBlobReadAttempts = 10;
    private const int RestoredAppendBlocks = 10_000;
    private const long MinAppendBlockBytes = 4 * 1024 * 1024;
    private const long MaxAppendBlockBytes = 100 * 1024 * 1024;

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
                yield return new BlobEntry(
                    blob.Name, properties.ETag ?? default, properties.ContentLength ?? 0, properties.ContentType, NullIfEmpty(properties.ContentEncoding),
                    NullIfEmpty(properties.ContentDisposition), NullIfEmpty(properties.CacheControl),
                    blob.Metadata is { Count: > 0 } ? new Dictionary<string, string>(blob.Metadata) : null)
                {
                    Kind = properties.BlobType switch
                    {
                        BlobType.Append => BlobKind.Append,
                        BlobType.Page => BlobKind.Page,
                        _ => BlobKind.Block,
                    },
                    CreatedAt = properties.CreatedOn,
                };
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
    public async Task<Stream?> OpenReadAsync(string container, BlobEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Kind != BlobKind.Append)
            return await OpenReadAsync(container, entry.Name, entry.ETag, cancellationToken);

        // BK-68: whatever is appended meanwhile, the bytes up to the listed size stay as they are.
        var blob = clients.Blobs.GetBlobContainerClient(container).GetBlobClient(entry.Name);
        try
        {
            if (entry.Size == 0)
            {
                // An empty range cannot be asked for.
                var now = (await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value;
                return IsSameAppendBlob(entry, now.ETag, now.BlobType, now.CreatedOn) ? new MemoryStream([], writable: false) : null;
            }

        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }

        return await ReadAppendedAsync(blob, entry, 0, cancellationToken) is { } start ? new AppendBlobStream(blob, entry, start) : null;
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
        ArgumentNullException.ThrowIfNull(content);
        var target = await clients.GetContainerAsync(container, cancellationToken);
        var headers = new BlobHttpHeaders
        {
            ContentType = entry.ContentType,
            ContentEncoding = entry.ContentEncoding,
            ContentDisposition = entry.ContentDisposition,
            CacheControl = entry.CacheControl,
        };
        var metadata = entry.Metadata is null ? null : new Dictionary<string, string>(entry.Metadata);
        switch (entry.Kind)
        {
            case BlobKind.Block:
                await target.GetBlobClient(entry.Name).UploadAsync(content, new BlobUploadOptions { HttpHeaders = headers, Metadata = metadata }, cancellationToken);
                break;
            case BlobKind.Append:
                var blob = target.GetAppendBlobClient(entry.Name);

                // Replaces what an interrupted restore left, so its content starts over.
                await blob.CreateAsync(new AppendBlobCreateOptions { HttpHeaders = headers, Metadata = metadata }, cancellationToken);
                await AppendAsync(blob, content, entry.Size, cancellationToken);
                break;
            default:
                throw new NotSupportedException($"{container}/{entry.Name}: a blob of kind {entry.Kind} cannot be restored.");
        }
    }

    /// <summary>Appends the content in blocks. Each names the position it belongs to, so that a request the SDK repeats adds nothing twice.</summary>
    private static async Task AppendAsync(AppendBlobClient blob, Stream content, long size, CancellationToken cancellationToken)
    {
        // An append blob has at most 50,000 blocks, and the app needs most of them to go on appending.
        var buffer = new byte[Math.Clamp(size / RestoredAppendBlocks + 1, MinAppendBlockBytes, MaxAppendBlockBytes)];
        var position = 0L;
        while (await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken) is var read and > 0)
        {
            try
            {
                using var block = new MemoryStream(buffer, 0, read, writable: false);
                await blob.AppendBlockAsync(block, new AppendBlobAppendBlockOptions { Conditions = new AppendBlobRequestConditions { IfAppendPositionEqual = position } }, cancellationToken);
            }
            catch (RequestFailedException exception) when (exception.Status == 412)
            {
                // The answer of the first request may have been lost: then the block is there.
                if ((await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value.ContentLength != position + read)
                    throw;
            }

            position += read;
        }
    }

    /// <summary>
    /// The next bytes of an append blob up to its listed size; null when it is no longer the blob that was listed. The service can
    /// break off a read of a blob that is written to, and the SDK resumes only the version it began with; so the reads are
    /// short, and one that failed for that reason is repeated.
    /// </summary>
    private static async Task<byte[]?> ReadAppendedAsync(BlobClient blob, BlobEntry entry, long position, CancellationToken cancellationToken)
    {
        var length = Math.Min(AppendBlobReadBytes, entry.Size - position);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var found = (await blob.DownloadContentAsync(new BlobDownloadOptions { Range = new HttpRange(position, length) }, cancellationToken)).Value;
                return IsSameAppendBlob(entry, found.Details.ETag, found.Details.BlobType, found.Details.CreatedOn) && found.Content.ToMemory().Length == length
                    ? found.Content.ToArray()
                    : null;
            }
            catch (RequestFailedException exception) when (exception.Status is 404 or 416)
            {
                // Gone, or created again and shorter than it was.
                return null;
            }
            catch (RequestFailedException exception) when (exception.Status is 409 or 412 && attempt < AppendBlobReadAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100 * attempt), cancellationToken);
            }
        }
    }

    /// <summary>The listed state of an append blob, read piece by piece, however long the reader takes between two of them.</summary>
    private sealed class AppendBlobStream(BlobClient blob, BlobEntry entry, byte[] start) : Stream
    {
        private byte[] piece = start;
        private int used;
        private long position = start.Length;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (used == piece.Length && position < entry.Size)
            {
                piece = await ReadAppendedAsync(blob, entry, position, cancellationToken)
                    ?? throw new IOException($"The append blob {entry.Name} was replaced or deleted while it was read.");
                (position, used) = (position + piece.Length, 0);
            }

            var count = Math.Min(buffer.Length, piece.Length - used);
            piece.AsMemory(used, count).CopyTo(buffer);
            used += count;
            return count;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static bool IsSameAppendBlob(BlobEntry entry, ETag etag, BlobType type, DateTimeOffset createdOn) =>
        etag == entry.ETag || (type == BlobType.Append && (entry.CreatedAt is not { } created || createdOn == default || createdOn == created));

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;
}
