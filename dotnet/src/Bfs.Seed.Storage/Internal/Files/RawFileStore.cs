using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Bfs.Seed.Storage.Internal;

/// <summary><see cref="IRawFiles"/> on one container of <see cref="SentinelStorageOptions.RawFileContainers"/> (F-33 to F-39). Calls the file backend only, never a table.</summary>
internal sealed class RawFileStore(StorageCore core, string container) : IRawFiles
{
    /// <summary>F-36: the most deletes at once.</summary>
    internal const int MaxParallelDeletes = 16;

    /// <summary>The first request of a read; most files fit into it.</summary>
    private const int FirstPart = 4 * 1024 * 1024;

    private const int MaxFailuresKept = 100;

    private static readonly TimeSpan MaxValidity = TimeSpan.FromDays(7);

    public async Task PutAsync(string path, Stream content, string contentType, bool overwrite = true, CancellationToken cancellationToken = default)
    {
        FilePlaces.CheckPath(path, nameof(path));
        ArgumentNullException.ThrowIfNull(content);
        FileStore.CheckContentType(contentType);
        cancellationToken.ThrowIfCancellationRequested();
        if (overwrite)
            await core.FileBackend.ReplaceAsync(container, path, content, contentType, cancellationToken);
        else
            await core.FileBackend.UploadAsync(container, path, content, contentType, cancellationToken);
    }

    public async Task<Stream?> OpenReadAsync(string path, CancellationToken cancellationToken = default)
    {
        FilePlaces.CheckPath(path, nameof(path));
        cancellationToken.ThrowIfCancellationRequested();
        if (await core.FileBackend.ReadPartAsync(container, path, 0, FirstPart, null, cancellationToken) is not { } first)
            return null;

        // F-35: the other parts are of the version of the first one, or the read fails.
        return new FileReadStream(
            async (offset, count, token) => (await core.FileBackend.ReadPartAsync(container, path, offset, count, first.Version, token))?.Content.ToMemory()
                ?? throw FileTracker.NotFound(path),
            first.FileSize, first.Content.ToMemory());
    }

    public async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default)
    {
        FilePlaces.CheckPath(path, nameof(path));
        cancellationToken.ThrowIfCancellationRequested();
        return await core.FileBackend.GetSizeAsync(container, path, cancellationToken) is not null;
    }

    public async Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        FilePlaces.CheckPath(path, nameof(path));
        cancellationToken.ThrowIfCancellationRequested();
        return await core.FileBackend.DeleteAsync(container, path, cancellationToken);
    }

    public async Task<int> DeleteFolderAsync(string folder, CancellationToken cancellationToken = default)
    {
        FilePlaces.CheckPath(folder, nameof(folder));
        if (string.IsNullOrWhiteSpace(folder) || folder.Length >= FilePlaces.MaxNameLength)
            throw new ArgumentException($"A folder has 1 to {FilePlaces.MaxNameLength - 1} characters and is not blank.", nameof(folder));
        cancellationToken.ThrowIfCancellationRequested();

        // The slash makes it a whole folder: "tenant/4/" is no start of "tenant/42/a".
        var prefix = folder + "/";
        var (deleted, failed) = (0, 0);
        var failures = new ConcurrentQueue<Exception>();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDeletes, CancellationToken = cancellationToken };
        string? continuation = null;
        do
        {
            ListedBlobPage page;
            try
            {
                page = await core.FileBackend.ListAsync(container, prefix, FileListing.MaxBackendPage, continuation, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                failures.Enqueue(exception);
                throw new AggregateException($"The files of {container}/{prefix} could not be listed to the end; {deleted} were deleted, {failed} could not be. Call again to delete the rest.", failures);
            }

            await Parallel.ForEachAsync(page.Blobs, parallel, async (blob, token) =>
            {
                try
                {
                    if (await core.FileBackend.DeleteAsync(container, blob.Name, token))
                        Interlocked.Increment(ref deleted);
                }
                catch (Exception exception) when (!token.IsCancellationRequested)
                {
                    if (Interlocked.Increment(ref failed) <= MaxFailuresKept)
                        failures.Enqueue(exception);
                }
            });
            continuation = page.Continuation;
        }
        while (continuation is not null);

        return failed == 0
            ? deleted
            : throw new AggregateException($"{failed} file(s) of {container}/{prefix} could not be deleted; {deleted} were. Call again to delete the rest.", failures);
    }

    public IAsyncEnumerable<FileEntry> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
    {
        var start = FileListing.CheckPrefix(prefix, nameof(prefix));
        cancellationToken.ThrowIfCancellationRequested();
        return ListPagesAsync(start, cancellationToken);
    }

    public Task<Uri> GetReadUrlAsync(string path, ReadUrlOptions options, CancellationToken cancellationToken = default)
    {
        FilePlaces.CheckPath(path, nameof(path));
        ArgumentNullException.ThrowIfNull(options);
        CheckTime(options.MinimumLifetime, nameof(options.MinimumLifetime));
        if (options.StableFor is { } window)
            CheckTime(window, nameof(options.StableFor));
        if (options.MinimumLifetime + (options.StableFor ?? TimeSpan.Zero) > MaxValidity)
            throw new ArgumentOutOfRangeException(nameof(options), options, "MinimumLifetime and StableFor together are longer than 7 days.");
        cancellationToken.ThrowIfCancellationRequested();

        var (windowStart, expiresAt) = Lifetime(core.Now, options);
        return core.FileBackend.CreateFileUrlAsync(container, path, expiresAt, windowStart, cancellationToken);

        static void CheckTime(TimeSpan time, string name)
        {
            if (time <= TimeSpan.Zero || time > MaxValidity)
                throw new ArgumentOutOfRangeException(nameof(options), time, $"{name} must be positive and at most 7 days.");
        }
    }

    /// <summary>
    /// F-37: the window of <paramref name="now"/> (null without <see cref="ReadUrlOptions.StableFor"/>) and the expiry of the link.
    /// Links carry whole seconds: the expiry is rounded up, unless that exceeds the 7 days the service allows.
    /// </summary>
    internal static (DateTimeOffset? WindowStart, DateTimeOffset ExpiresAt) Lifetime(DateTimeOffset now, ReadUrlOptions options)
    {
        var start = options.StableFor is { } window ? new DateTimeOffset(now.UtcTicks - (now.UtcTicks % window.Ticks), TimeSpan.Zero) : now;
        var end = start + (options.StableFor ?? TimeSpan.Zero) + options.MinimumLifetime;
        var expiresAt = end.AddTicks(-(end.UtcTicks % TimeSpan.TicksPerSecond));
        if (expiresAt < end && expiresAt.AddSeconds(1) <= start + MaxValidity)
            expiresAt = expiresAt.AddSeconds(1);
        return (options.StableFor is null ? null : start, expiresAt);
    }

    private async IAsyncEnumerable<FileEntry> ListPagesAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? continuation = null;
        do
        {
            var page = await core.FileBackend.ListAsync(container, prefix, FileListing.MaxPageSize, continuation, cancellationToken);
            foreach (var blob in page.Blobs)
                yield return FileListing.Entry(blob, container);
            continuation = page.Continuation;
        }
        while (continuation is not null);
    }
}
