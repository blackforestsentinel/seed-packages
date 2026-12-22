using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Serialization;

namespace Bfs.Seed.Storage;

/// <summary>
/// Reference to a file of any kind and size: text, binary data, images, videos. A record stores the reference;
/// the content is only loaded through <see cref="IFileStore"/>. A file belongs to at most one record and is deleted
/// with it (SPEC section F). Do not accept references from clients: whoever has one can read the file.
/// </summary>
[JsonDerivedType(typeof(FileRef), "file")]
[JsonDerivedType(typeof(ImageRef), "image")]
[JsonDerivedType(typeof(VideoRef), "video")]
public record FileRef
{
    /// <summary>
    /// Unique, unguessable name; also the blob name in <see cref="SentinelStorageOptions.FilesContainer"/>, or in <see cref="Container"/>.
    /// With <see cref="FileUploadOptions.Folder"/> it is <c>{folder}/{random}</c>; for an adopted blob it is the blob's name.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The blob container, one of <see cref="SentinelStorageOptions.FileContainers"/>; null: <see cref="SentinelStorageOptions.FilesContainer"/>.
    /// Container and <see cref="Name"/> together identify the file (SPEC F-20).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Container { get; init; }

    /// <summary>Size in bytes.</summary>
    public required long Size { get; init; }

    /// <summary>Media type, e.g. text/csv.</summary>
    public required string ContentType { get; init; }

    /// <summary>Original file name, if given.</summary>
    public string? FileName { get; init; }

    /// <summary>SHA-256 of the content in lower-case hex; null for files a client uploaded directly.</summary>
    public string? Sha256 { get; init; }

    /// <summary>When the upload completed.</summary>
    public required DateTimeOffset UploadedAt { get; init; }
}

/// <summary>Optional details of an upload.</summary>
/// <param name="FileName">Original file name, kept in the reference and used for downloads.</param>
/// <param name="MaxBytes">Larger content is rejected with <see cref="FileTooLargeException"/>.</param>
public sealed record FileUploadOptions(string? FileName = null, long? MaxBytes = null)
{
    /// <summary>
    /// A folder for the blob, e.g. <c>tenant/42/images</c>: the name becomes <c>{Folder}/{random}</c>, so that other tools can list
    /// or delete blobs by prefix. Segments are separated by '/'; no empty segment, no "." or "..", no '\' and no control characters
    /// (SPEC F-21). Null: no folder.
    /// </summary>
    public string? Folder { get; init; }

    /// <summary>The blob container, declared in <see cref="SentinelStorageOptions.FileContainers"/>; null: <see cref="SentinelStorageOptions.FilesContainer"/>.</summary>
    public string? Container { get; init; }
}

/// <summary>Details of a blob that <see cref="IFileStore.AdoptAsync"/> takes over.</summary>
/// <param name="FileName">Original file name, kept in the reference and used for downloads.</param>
public sealed record FileAdoptOptions(string? FileName = null)
{
    /// <summary>The blob container, declared in <see cref="SentinelStorageOptions.FileContainers"/>; null: <see cref="SentinelStorageOptions.FilesContainer"/>.</summary>
    public string? Container { get; init; }

    /// <summary>
    /// True (default): once a record has the file, the record owns the blob, which is deleted when the record drops it (F-9).
    /// False: when the record drops it, only the tracking ends and the blob stays (SPEC F-24).
    /// </summary>
    public bool DeleteWithRecord { get; init; } = true;
}

/// <summary>What <see cref="IFileStore.ListAsync"/> lists.</summary>
public sealed record FileListOptions
{
    /// <summary>
    /// Only files whose names start with this, compared ordinally; e.g. a folder with its slash, <c>tenant/42/</c>
    /// (<see cref="FileUploadOptions.Folder"/>). Null or empty: all files of the container.
    /// </summary>
    public string? Prefix { get; init; }

    /// <summary>The blob container, declared in <see cref="SentinelStorageOptions.FileContainers"/>; null: <see cref="SentinelStorageOptions.FilesContainer"/>.</summary>
    public string? Container { get; init; }

    /// <summary>
    /// True: only the files the library tracks, which are those a record has or can take: uploads, direct uploads and adopted
    /// blobs. Blobs that other code wrote and nobody adopted are left out. False (default): every blob. The library still reads
    /// every blob under the prefix and in addition the tracking rows of each page, so the listing costs about twice as many
    /// requests, and more per file where few blobs are tracked (SPEC F-30 to F-32). A cursor continues only a listing with
    /// the same value.
    /// </summary>
    public bool OnlyTracked { get; init; }
}

/// <summary>
/// A file as <see cref="IFileStore.ListAsync"/> found it in its container: what the blob says about itself. The listing does not
/// tell whether a record has the file (SPEC F-27).
/// </summary>
public sealed record FileEntry
{
    /// <summary>The blob name, as in <see cref="FileRef.Name"/>.</summary>
    public required string Name { get; init; }

    /// <summary>
    /// The container as in <see cref="FileRef.Container"/>: null for <see cref="SentinelStorageOptions.FilesContainer"/>. For a file of
    /// <see cref="IRawFiles.ListAsync"/> its raw container, which every other method of <see cref="IFileStore"/> refuses (SPEC F-34).
    /// </summary>
    public string? Container { get; init; }

    /// <summary>Size in bytes.</summary>
    public required long Size { get; init; }

    /// <summary>
    /// Media type of the blob; <c>application/octet-stream</c> when it has none. For a file the library uploaded it is that of the
    /// upload; an adopted blob keeps its own, whatever <see cref="IFileStore.AdoptAsync"/> was given.
    /// </summary>
    public required string ContentType { get; init; }

    /// <summary>When the blob was written last.</summary>
    public required DateTimeOffset LastModified { get; init; }

    /// <summary>
    /// A reference to the file for reading it (<see cref="IFileStore.OpenReadAsync"/>, <see cref="IFileStore.GetReadUrlAsync"/>,
    /// <see cref="IFileStore.ExistsAsync"/>), with <see cref="LastModified"/> as <see cref="FileRef.UploadedAt"/> and no SHA-256.
    /// To give the file to a record, use the reference of its upload or <see cref="IFileStore.AdoptAsync"/>.
    /// For a file of <see cref="IRawFiles.ListAsync"/> use its <see cref="Name"/> as the path instead: <see cref="IFileStore"/> refuses the reference.
    /// </summary>
    /// <param name="fileName">Original file name for downloads, if known.</param>
    public FileRef ToFileRef(string? fileName = null) =>
        new() { Name = Name, Container = Container, Size = Size, ContentType = ContentType, FileName = fileName, UploadedAt = LastModified };
}

/// <summary>One page of files; <paramref name="Cursor"/> is null on the last one.</summary>
public sealed record FilePage(IReadOnlyList<FileEntry> Items, string? Cursor);

/// <summary>Lets a client upload one file directly to Blob Storage, with one PUT of at most 5,000 MiB.</summary>
/// <param name="UploadId">Pass to <see cref="IFileStore.CompleteUploadAsync"/>. Safe to hand to the client.</param>
/// <param name="Url">Target of the PUT; can create the file once but not read or overwrite it.</param>
/// <param name="Headers">Headers the PUT must carry.</param>
/// <param name="ExpiresAt">The URL works until then.</param>
public sealed record UploadTicket(string UploadId, Uri Url, IReadOnlyDictionary<string, string> Headers, DateTimeOffset ExpiresAt);

/// <summary>Reads and writes files. Thread-safe singleton.</summary>
public interface IFileStore
{
    /// <summary>Uploads a stream from its current position without holding it in memory. The stream stays open and need not be seekable.</summary>
    /// <exception cref="FileTooLargeException">more than MaxBytes; nothing is kept</exception>
    Task<FileRef> UploadAsync(Stream content, string contentType, FileUploadOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Opens a file for reading: seekable, loaded in parts as it is read.</summary>
    /// <exception cref="FileNotFoundException">the file does not exist</exception>
    Task<Stream> OpenReadAsync(FileRef file, CancellationToken cancellationToken = default);

    /// <summary>A link that can read this one file until it expires. At most 7 days.</summary>
    /// <param name="file">The file.</param>
    /// <param name="validFor">Lifetime of the link.</param>
    /// <param name="asDownload">True: browsers save it under its file name instead of showing it.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<Uri> GetReadUrlAsync(FileRef file, TimeSpan validFor, bool asDownload = false, CancellationToken cancellationToken = default);

    /// <summary>Prepares a direct upload by a client. At most 7 days.</summary>
    Task<UploadTicket> CreateUploadAsync(string contentType, TimeSpan validFor, FileUploadOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Turns a finished direct upload into a reference. Can be repeated while the file belongs to no record.</summary>
    /// <exception cref="FileNotFoundException">unknown upload, or nothing was uploaded</exception>
    /// <exception cref="FileTooLargeException">more than MaxBytes; the file is deleted</exception>
    Task<FileRef> CompleteUploadAsync(string uploadId, CancellationToken cancellationToken = default);

    /// <summary>Deletes a file that belongs to no record; false when it did not exist.</summary>
    /// <exception cref="FileInUseException">a record has the file</exception>
    Task<bool> DeleteAsync(FileRef file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes files that belong to no record and are older than <see cref="SentinelStorageOptions.FileGracePeriod"/>.
    /// Call it from a timer trigger, e.g. daily. Returns the number of files deleted.
    /// </summary>
    Task<int> CleanupAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes over an existing blob, e.g. one an app wrote before it used the library, so that a record can have it as a file (SPEC
    /// F-22 to F-25). Until a record has it, it belongs to no record; if none takes it within
    /// <see cref="SentinelStorageOptions.FileGracePeriod"/>, the cleanup gives it back: the tracking ends and the blob stays.
    /// Repeating the call returns an equal reference while the file belongs to no record.
    /// </summary>
    /// <param name="name">The blob name in the container.</param>
    /// <param name="contentType">Media type the reference and read links carry, e.g. image/jpeg.</param>
    /// <param name="options">Container, file name and what happens when a record drops the file.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="FileNotFoundException">the blob does not exist</exception>
    /// <exception cref="FileInUseException">a record has the file already</exception>
    /// <exception cref="InvalidOperationException">the blob is a file the library uploaded itself; use its reference</exception>
    Task<FileRef> AdoptAsync(string name, string contentType, FileAdoptOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot adopt blobs.");

    /// <summary>
    /// One page of the files of a container, ascending by name; with <see cref="FileListOptions.Prefix"/> those of a folder or any
    /// other prefix. Lists every blob of the container, whether a record has it or not, also blobs the library never saw
    /// (SPEC F-26 to F-29); with <see cref="FileListOptions.OnlyTracked"/> only the files the library tracks (SPEC F-30 to F-32).
    /// Pass <see cref="FilePage.Cursor"/> to get the next page; null means the end.
    /// </summary>
    /// <param name="size">The most files to return, 1 to 1,000. A page has fewer only at the end.</param>
    /// <param name="cursor">The cursor of the page before, for the same container, prefix and <see cref="FileListOptions.OnlyTracked"/>; null: from the start.</param>
    /// <param name="options">Prefix, container and whether only tracked files are listed; null: all files of <see cref="SentinelStorageOptions.FilesContainer"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="ArgumentException">the container is not declared, the prefix is no part of a blob name, or the cursor is not one of this listing</exception>
    Task<FilePage> ListAsync(int size, string? cursor = null, FileListOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot list files.");

    /// <summary>Whether the content of a file exists, e.g. before a read link is handed out (<see cref="GetReadUrlAsync"/> does not check).</summary>
    async Task<bool> ExistsAsync(FileRef file, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var stream = await OpenReadAsync(file, cancellationToken);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// The files of a container of <see cref="SentinelStorageOptions.RawFileContainers"/> by path, without tracking: for apps that
    /// choose names themselves, overwrite files or keep plain names in their data (SPEC F-33 to F-39).
    /// </summary>
    /// <param name="container">The container as declared.</param>
    /// <exception cref="ArgumentException">the container is not declared in RawFileContainers</exception>
    IRawFiles Raw(string container) => throw new NotSupportedException($"{GetType().Name} has no raw files.");
}

/// <summary>Shortcuts for text and small files.</summary>
public static class FileStoreExtensions
{
    /// <summary>Uploads text as UTF-8 without BOM; the charset is added to the content type.</summary>
    public static Task<FileRef> UploadTextAsync(this IFileStore files, string text, string contentType = "text/plain", FileUploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(contentType);
        if (!MediaTypeHeaderValue.TryParse(contentType, out var mediaType) || mediaType.MediaType is null)
            throw new ArgumentException($"'{contentType}' is no content type such as text/plain.", nameof(contentType));
        mediaType.CharSet = "utf-8";
        return files.UploadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), mediaType.ToString(), options, cancellationToken);
    }

    /// <summary>
    /// All files of a container, or those under <see cref="FileListOptions.Prefix"/>, ascending by name: <see cref="IFileStore.ListAsync"/>
    /// page by page, loaded as the stream is read (SPEC F-28).
    /// </summary>
    /// <param name="files">The file store.</param>
    /// <param name="options">Prefix and container; null: all files of <see cref="SentinelStorageOptions.FilesContainer"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async IAsyncEnumerable<FileEntry> ListAllAsync(
        this IFileStore files, FileListOptions? options = null, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        string? cursor = null;
        do
        {
            var page = await files.ListAsync(1000, cursor, options, cancellationToken);
            foreach (var entry in page.Items)
                yield return entry;
            cursor = page.Cursor;
        }
        while (cursor is not null);
    }

    /// <summary>Reads a whole file as UTF-8 text, without a BOM if there is one.</summary>
    public static async Task<string> ReadTextAsync(this IFileStore files, FileRef file, CancellationToken cancellationToken = default)
    {
        var bytes = await files.ReadBytesAsync(file, cancellationToken);
        var content = bytes.AsSpan();
        return Encoding.UTF8.GetString(content.StartsWith(Encoding.UTF8.Preamble) ? content[Encoding.UTF8.Preamble.Length..] : content);
    }

    /// <summary>Reads a whole file into memory.</summary>
    public static async Task<byte[]> ReadBytesAsync(this IFileStore files, FileRef file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        await using var stream = await files.OpenReadAsync(file, cancellationToken);
        var content = new byte[stream.Length];
        await stream.ReadExactlyAsync(content, cancellationToken);
        return content;
    }
}

/// <summary>The file is larger than allowed.</summary>
public sealed class FileTooLargeException(long maxBytes) : Exception($"The file is larger than {maxBytes} bytes.")
{
    /// <summary>The limit.</summary>
    public long MaxBytes { get; } = maxBytes;
}

/// <summary>The file belongs to another record, or is to be deleted although a record has it.</summary>
public sealed class FileInUseException(string name) : Exception($"File {name} belongs to a record.")
{
    /// <summary>Name of the file.</summary>
    public string Name { get; } = name;
}
