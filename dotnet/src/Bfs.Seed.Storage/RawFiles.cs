namespace Bfs.Seed.Storage;

/// <summary>
/// The files of one container by path, without tracking (SPEC F-33 to F-39): the app chooses the names, may overwrite them, and
/// is alone responsible for deleting them. No record owns such a file and <see cref="IFileStore.CleanupAsync"/> never touches
/// it. From <see cref="IFileStore.Raw"/>; the container is declared in <see cref="SentinelStorageOptions.RawFileContainers"/>.
/// A path has 1 to 1,024 characters and segments separated by '/': no empty segment, no "." or "..", no '\', no control
/// characters (<see cref="ArgumentException"/>).
/// </summary>
public interface IRawFiles
{
    /// <summary>
    /// Writes a file from the current position of the stream, which stays open and need not be seekable. Readers see the old file
    /// or the new one, each with its content type, never a mixture. If the call throws, an existing file is still whole: the old
    /// one, or the new one if only the answer was lost.
    /// </summary>
    /// <param name="path">The path in the container; also the blob name.</param>
    /// <param name="content">The content.</param>
    /// <param name="contentType">Media type, e.g. image/png; links answer with it.</param>
    /// <param name="overwrite">False: an existing file stays and the call throws.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="IOException">the file exists and <paramref name="overwrite"/> is false, or another writer replaced it while a large content was sent</exception>
    Task PutAsync(string path, Stream content, string contentType, bool overwrite = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a file for reading: seekable, loaded in parts as it is read; null when it does not exist. The stream shows one
    /// version of the file: if the file is replaced or deleted before everything was loaded, reading throws an <see cref="IOException"/>.
    /// </summary>
    Task<Stream?> OpenReadAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Whether the file exists.</summary>
    Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>Deletes a file with its snapshots; false when it did not exist.</summary>
    Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every file below a folder, with their snapshots, and returns how many: <c>tenant/4</c> deletes <c>tenant/4/a.png</c>
    /// and <c>tenant/4/b/c.png</c>, but neither <c>tenant/42/a.png</c> nor a file named <c>tenant/4</c>. A file that cannot be
    /// deleted does not stop the others; calling again deletes what is left. Files written meanwhile may stay.
    /// </summary>
    /// <param name="folder">A path without '/' at its end. Never the whole container: "" and "/" are refused.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="ArgumentException">the folder is empty or no path</exception>
    /// <exception cref="AggregateException">some files could not be deleted, or the listing failed; the inner exceptions say why</exception>
    Task<int> DeleteFolderAsync(string folder, CancellationToken cancellationToken = default);

    /// <summary>
    /// The files whose paths start with <paramref name="prefix"/>, ascending by name, loaded page by page as the stream is read.
    /// The prefix is compared character by character, so end a folder with '/'. Null or empty: all files of the container.
    /// </summary>
    IAsyncEnumerable<FileEntry> ListAsync(string? prefix = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// A link that can read this one file until it expires and answers with the file's own content type. It is signed here,
    /// without asking whether the file exists. With <see cref="ReadUrlOptions.StableFor"/> the same path gives the same link
    /// within a window, so that browsers can cache the file.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">a time is not positive, or both together are longer than 7 days</exception>
    Task<Uri> GetReadUrlAsync(string path, ReadUrlOptions options, CancellationToken cancellationToken = default);
}

/// <summary>How long a link of <see cref="IRawFiles.GetReadUrlAsync"/> lives. Both times together are at most 7 days.</summary>
/// <param name="MinimumLifetime">Every link works at least this long from the call on.</param>
/// <param name="StableFor">
/// The length of the windows in which the same path gives the same link; e.g. one day: windows begin at midnight UTC. The link
/// expires <paramref name="MinimumLifetime"/> after the end of its window. Null: every call can give another link. Links are the
/// same on all instances of an app that signs with an account key. With a managed identity that holds within one instance until
/// it restarts; another instance signs with a key of its own (SPEC F-38). An overwritten file keeps its link, so a browser may
/// show the old content for as long as it caches it.
/// </param>
public sealed record ReadUrlOptions(TimeSpan MinimumLifetime, TimeSpan? StableFor = null);
