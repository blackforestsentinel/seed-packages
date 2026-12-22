using Azure;

namespace Bfs.Seed.Storage;

/// <summary>
/// The repository: where backups live. A flat store of named immutable objects that any file store can implement: no
/// conditional write, no rename, no copy within the service is needed (BK-54). Names consist of lower-case letters, digits
/// and <c>. - _</c>, in folders separated by <c>/</c>. Implementations must use timeouts on their network calls; the library
/// repeats failed calls (BK-42) and finds out itself whether a write whose answer got lost took effect (BK-43).
/// Implemented by <see cref="AzureBlobBackupRepository"/> and <see cref="FileSystemBackupRepository"/>.
/// </summary>
public interface IBackupRepository
{
    /// <summary>
    /// Creates an object with this content. The library never writes a name that exists; an implementation may reject that with
    /// <see cref="IOException"/> or replace the object. If it throws, the object may exist in part: the library deletes it before it tries again.
    /// </summary>
    Task WriteAsync(string name, Stream content, CancellationToken cancellationToken = default);

    /// <summary>Opens an object for reading from its start; null when it does not exist.</summary>
    Task<Stream?> OpenReadAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// All objects whose names start with <paramref name="prefix"/>, which is empty or ends with <c>/</c>, in any order, also
    /// those in folders below. A listing that follows a completed write shows the object.
    /// </summary>
    IAsyncEnumerable<BackupObject> ListAsync(string prefix, CancellationToken cancellationToken = default);

    /// <summary>Deletes an object; false when it did not exist.</summary>
    Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>An object of a repository.</summary>
/// <param name="Name">Its full name.</param>
/// <param name="Size">Bytes.</param>
/// <param name="LastModified">When it was written, by the clock of the store; null when the store does not tell. Objects of unknown age are never swept.</param>
public sealed record BackupObject(string Name, long Size, DateTimeOffset? LastModified);

/// <summary>
/// For repositories whose service can fetch a blob by itself (BK-16). Optional: without it, and whenever
/// <see cref="TryCopyAsync"/> returns false, the content is streamed through the app.
/// </summary>
public interface IBackupBlobCopier
{
    /// <summary>Creates the object from the blob; false when this repository cannot read that source, and nothing was written.</summary>
    Task<bool> TryCopyAsync(string name, BlobCopySource source, CancellationToken cancellationToken = default);
}

/// <summary>Where a service can read a blob itself.</summary>
/// <param name="Uri">Readable without further authorization for a short time, e.g. with a signed link.</param>
/// <param name="ETag">The version to copy.</param>
public sealed record BlobCopySource(Uri Uri, ETag ETag);

/// <summary>What kind of blob it is.</summary>
public enum BlobKind
{
    /// <summary>A block blob: the ordinary kind.</summary>
    Block,

    /// <summary>An append blob, e.g. a log: bytes are only added at its end.</summary>
    Append,

    /// <summary>A page blob. Not backed up; a run reports how many there are (BK-69).</summary>
    Page,
}

/// <summary>A blob of the storage with what a restore brings back besides its content.</summary>
/// <param name="Name">Name within its container.</param>
/// <param name="ETag">Its version in the source.</param>
/// <param name="Size">Bytes.</param>
/// <param name="ContentType">Content-Type.</param>
/// <param name="ContentEncoding">Content-Encoding.</param>
/// <param name="ContentDisposition">Content-Disposition.</param>
/// <param name="CacheControl">Cache-Control.</param>
/// <param name="Metadata">Metadata.</param>
public sealed record BlobEntry(
    string Name, ETag ETag, long Size, string? ContentType = null, string? ContentEncoding = null, string? ContentDisposition = null, string? CacheControl = null,
    IReadOnlyDictionary<string, string>? Metadata = null)
{
    /// <summary>Its kind; a restore creates the same kind again (BK-68).</summary>
    public BlobKind Kind { get; init; }

    /// <summary>When it was created, if the source tells: an append blob with another time is a new one under an old name. Not kept in a snapshot.</summary>
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>
/// What a backup needs from the storage of the app besides <see cref="IStorageBackend"/>: its blobs as a whole, and the
/// names of what exists. A restore writes through it. Registered by <see cref="BackupExtensions.AddBackups"/> as
/// <see cref="AzureBackupSource"/> unless one is registered already.
/// </summary>
public interface IBackupSource
{
    /// <summary>All tables of the account, for BK-2; null when the source cannot list them.</summary>
    Task<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default);

    /// <summary>All containers of the account; null when the source cannot list them.</summary>
    Task<IReadOnlyList<string>?> ListContainersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The blobs of a container, of every kind and with <see cref="BlobEntry.Kind"/>, so that a run can report those it does not
    /// back up; none when the container does not exist.
    /// </summary>
    IAsyncEnumerable<BlobEntry> ListBlobsAsync(string container, CancellationToken cancellationToken = default);

    /// <summary>Opens the blob in the given version; null when it is gone or has changed.</summary>
    Task<Stream?> OpenReadAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the blob as it was listed; null when that state is gone. An append blob that has grown since is read up to its
    /// listed size (BK-68). By default the version of the listing or nothing.
    /// </summary>
    Task<Stream?> OpenReadAsync(string container, BlobEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return OpenReadAsync(container, entry.Name, entry.ETag, cancellationToken);
    }

    /// <summary>Where a service can read the blob itself; null when it must be streamed.</summary>
    Task<BlobCopySource?> GetCopySourceAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a blob with its properties and of its <see cref="BlobEntry.Kind"/>: the write side of a restore.</summary>
    Task WriteBlobAsync(string container, BlobEntry entry, Stream content, CancellationToken cancellationToken = default);
}

/// <summary>
/// The seam for repositories on file servers: SFTP, FTPS, a network share, a local folder. Whoever implements these five
/// calls for a protocol gets a repository from <see cref="FileSystemBackupRepository"/>. Paths use <c>/</c> and are relative
/// to the root the implementation was given. Nothing here needs to be atomic.
/// </summary>
public interface IBackupFileSystem
{
    /// <summary>The entries of a folder, without <c>.</c> and <c>..</c>; none when the folder does not exist.</summary>
    Task<IReadOnlyList<BackupFileEntry>> ListAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>Opens a file; null when it does not exist.</summary>
    Task<Stream?> OpenReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Creates a file with this content; its folder exists.</summary>
    Task WriteAsync(string path, Stream content, CancellationToken cancellationToken = default);

    /// <summary>Creates a folder whose parent exists; nothing happens when it exists.</summary>
    Task CreateFolderAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>Deletes a file; false when it did not exist.</summary>
    Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default);
}

/// <summary>An entry of a folder.</summary>
/// <param name="Name">Without its folder.</param>
/// <param name="IsFolder">A folder, not a file.</param>
/// <param name="Size">Bytes of a file.</param>
/// <param name="LastModified">Modification time in UTC if the server tells it.</param>
public sealed record BackupFileEntry(string Name, bool IsFolder, long Size, DateTimeOffset? LastModified);
