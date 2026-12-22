using Azure;
using Azure.Storage.Sas;
using Bfs.Seed.Storage;
using Bfs.Seed.Storage.Internal;

namespace Bfs.Seed.Storage;

/// <summary>A blob in a listing of <see cref="IFileBackend.ListAsync"/>.</summary>
/// <param name="Name">The blob name.</param>
/// <param name="Size">Size in bytes.</param>
/// <param name="ContentType">Its media type; null when it has none.</param>
/// <param name="LastModified">When it was written last.</param>
public sealed record ListedBlob(string Name, long Size, string? ContentType, DateTimeOffset LastModified);

/// <summary>One page of a listing. Like a page of rows it may be short or empty although a continuation follows (SPEC B-4).</summary>
/// <param name="Blobs">The blobs, ascending by name.</param>
/// <param name="Continuation">For the next page; null at the end.</param>
public sealed record ListedBlobPage(IReadOnlyList<ListedBlob> Blobs, string? Continuation);

/// <summary>A part of a blob, from <see cref="IFileBackend.ReadPartAsync"/>.</summary>
/// <param name="Content">The bytes; fewer than asked for only at the end of the blob, none behind it.</param>
/// <param name="FileSize">Size of the whole blob in bytes.</param>
/// <param name="Version">Changes with every write of the blob.</param>
public sealed record BlobPart(BinaryData Content, long FileSize, ETag Version);

/// <summary>The port for file content, next to <see cref="IStorageBackend"/>. Registered by AddSentinelStorage unless one is registered already.</summary>
public interface IFileBackend
{
    /// <summary>Creates a blob from a stream of unknown length, in parts. Returns its size. If it throws, no blob remains.</summary>
    /// <exception cref="IOException">the blob exists</exception>
    Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default);

    /// <summary>Size of a blob in bytes; null when it does not exist.</summary>
    Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default);

    /// <summary>Reads up to <paramref name="count"/> bytes from <paramref name="offset"/>: fewer only at the end, none behind it. Null when the blob does not exist.</summary>
    Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default);

    /// <summary>Deletes a blob; false when it did not exist.</summary>
    Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default);

    /// <summary>A signed link for reading; responses carry the given content type and content disposition.</summary>
    Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default);

    /// <summary>A signed link that can create the blob but neither read nor overwrite it.</summary>
    Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of the blobs of a container whose names start with <paramref name="prefix"/> (all for ""), ascending by name: at most
    /// <paramref name="maxBlobs"/> (1 to 5,000), possibly fewer or none although a continuation follows. A blob that exists from
    /// the first page to the last is in exactly one of them. Only blobs whose content is complete are listed.
    /// </summary>
    /// <param name="container">The container.</param>
    /// <param name="prefix">Start of the names, compared ordinally; "" for all.</param>
    /// <param name="maxBlobs">The most blobs to return.</param>
    /// <param name="continuation">The continuation of the page before, with the same container and prefix; null: from the start.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="NotSupportedException">this backend cannot list (the default)</exception>
    Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot list blobs.");

    /// <summary>
    /// For <see cref="IStorageHealth"/>: completes if the container exists and its blobs can be read, and with
    /// <paramref name="write"/> also written. Creates no container and changes no blob. Throws what the service answers
    /// otherwise: a <see cref="Azure.RequestFailedException"/> with status 404 if the container does not exist, 401 or 403 if the
    /// identity may not. See SPEC H-3.
    /// </summary>
    /// <exception cref="NotSupportedException">this backend cannot check (the default)</exception>
    Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot probe containers.");

    /// <summary>
    /// Creates a blob or replaces the one of that name, content and content type at once: readers see the old blob or the new
    /// one. If it throws, the old blob is unchanged, or the new one is in place because only the answer was lost; it deletes
    /// neither. Reads a stream of unknown length in parts and returns its size. See SPEC F-35.
    /// </summary>
    /// <exception cref="IOException">another writer replaced the blob while the parts were sent, so that they are gone</exception>
    /// <exception cref="NotSupportedException">this backend cannot replace blobs (the default)</exception>
    Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot replace blobs.");

    /// <summary>
    /// Reads up to <paramref name="count"/> bytes (at least 1) from <paramref name="offset"/> with the size and version of the
    /// blob; null when it does not exist.
    /// </summary>
    /// <param name="container">The container.</param>
    /// <param name="name">The blob name.</param>
    /// <param name="offset">Where to start.</param>
    /// <param name="count">The most bytes to return.</param>
    /// <param name="version">Only this version, from an earlier part; null: the current one.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="IOException">the blob has another version by now</exception>
    /// <exception cref="NotSupportedException">this backend cannot read versions (the default)</exception>
    Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, ETag? version, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot read versions of blobs.");

    /// <summary>
    /// A signed link for reading whose responses carry the blob's own content type. Sends no request per link. The same
    /// arguments with a <paramref name="windowStart"/> give the same link, as far as the backend signs with the same key (SPEC F-38).
    /// </summary>
    /// <param name="container">The container.</param>
    /// <param name="name">The blob name.</param>
    /// <param name="expiresAt">When the link expires, in whole seconds; at most 7 days after now and after <paramref name="windowStart"/>.</param>
    /// <param name="windowStart">Start of the window in which the link must stay the same; null: it need not.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="NotSupportedException">this backend cannot create such links (the default)</exception>
    Task<Uri> CreateFileUrlAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot create links with the content type of the blob.");
}

/// <summary>
/// <see cref="IFileBackend"/> on the storage account behind <see cref="SeedStorageClients"/>. Links are signed with a user
/// delegation key of the app's identity (role Storage Blob Delegator), locally with the key of the connection string.
/// </summary>
public sealed class AzureFileBackend : IFileBackend
{
    private readonly BlobFiles files;
    private readonly BlobLinks links;
    private readonly SeedStorageClients clients;

    /// <summary>Creates the backend.</summary>
    public AzureFileBackend(SeedStorageClients clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        this.clients = clients;
        files = new BlobFiles(clients);
        links = new BlobLinks(clients);
    }

    /// <inheritdoc />
    public Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default) =>
        files.UploadAsync(container, name, content, contentType, cancellationToken);

    /// <inheritdoc />
    public Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default) =>
        files.GetSizeAsync(container, name, cancellationToken);

    /// <inheritdoc />
    public Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default) =>
        files.ReadRangeAsync(container, name, offset, count, cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default) =>
        files.DeleteAsync(container, name, cancellationToken);

    /// <inheritdoc />
    public Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default) =>
        links.CreateAsync(container, name, BlobSasPermissions.Read, expiresAt, contentType, contentDisposition, cancellationToken);

    /// <inheritdoc />
    public Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        links.CreateAsync(container, name, BlobSasPermissions.Create, expiresAt, null, null, cancellationToken);

    /// <inheritdoc />
    public Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken = default) =>
        files.ListAsync(container, prefix, maxBlobs, continuation, cancellationToken);

    /// <inheritdoc />
    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        Probes.ContainerAsync(clients, container, write, cancellationToken);

    /// <inheritdoc />
    public Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default) =>
        files.ReplaceAsync(container, name, content, contentType, cancellationToken);

    /// <inheritdoc />
    public Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, ETag? version, CancellationToken cancellationToken = default) =>
        files.ReadPartAsync(container, name, offset, count, version, cancellationToken);

    /// <inheritdoc />
    public Task<Uri> CreateFileUrlAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken = default) =>
        links.CreateForFileAsync(container, name, expiresAt, windowStart, cancellationToken);
}
