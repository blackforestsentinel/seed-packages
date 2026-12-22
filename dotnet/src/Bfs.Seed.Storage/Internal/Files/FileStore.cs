using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

internal sealed class FileStore(StorageCore core) : IFileStore
{
    private static readonly TimeSpan MaxValidity = TimeSpan.FromDays(7);

    private FilePlaces Places => core.FilePlaces;

    public async Task<FileRef> UploadAsync(Stream content, string contentType, FileUploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        CheckContentType(contentType);
        CheckMaxBytes(options);
        var file = NewFile(options);
        cancellationToken.ThrowIfCancellationRequested();

        // The row comes first, so that the cleanup knows about the blob whatever happens.
        var name = file.Name;
        var container = Places.ContainerOf(file.Container);
        var row = new FileRow { Name = name, Container = file.Container, State = FileState.Free }.WithSince(core.Now);
        await using var source = new UploadStream(content, options?.MaxBytes, KeepRowYoungAsync);
        try
        {
            row = await core.FileRows.TryWriteAsync(row, cancellationToken) ?? throw new IOException($"The file name {name} is taken.");
            await core.FileBackend.UploadAsync(container, name, source, contentType, cancellationToken);
            await FinishUploadAsync(row, cancellationToken);
        }
        catch
        {
            await Quietly.RunAsync(async () =>
            {
                await core.FileBackend.DeleteAsync(container, name, CancellationToken.None);
                if (await core.FileRows.GetAsync(file, CancellationToken.None) is { } left)
                    await core.FileRows.TryDeleteAsync(left, CancellationToken.None);
            });
            source.ThrowIfFailed();
            throw;
        }

        return new FileRef
        {
            Name = name,
            Container = file.Container,
            Size = source.BytesRead,
            ContentType = contentType,
            FileName = WellFormed(options?.FileName),
            Sha256 = source.GetSha256(),
            UploadedAt = core.Now,
        };

        // The cleanup must not take an upload that runs for long for an abandoned one.
        async Task KeepRowYoungAsync(CancellationToken token)
        {
            if (core.Now - row.Since > core.Options.FileGracePeriod / 4 && await core.FileRows.TryWriteAsync(row.WithSince(core.Now), token) is { } renewed)
                row = renewed;
        }
    }

    public async Task<Stream> OpenReadAsync(FileRef file, CancellationToken cancellationToken = default)
    {
        var container = Places.ContainerOf(Places.Of(file).Container);
        cancellationToken.ThrowIfCancellationRequested();
        var size = await core.FileBackend.GetSizeAsync(container, file.Name, cancellationToken) ?? throw FileTracker.NotFound(file.Name);
        return new FileReadStream(
            async (offset, count, token) => (await core.FileBackend.ReadRangeAsync(container, file.Name, offset, count, token) ?? throw FileTracker.NotFound(file.Name)).ToMemory(),
            size);
    }

    public async Task<bool> ExistsAsync(FileRef file, CancellationToken cancellationToken = default)
    {
        var container = Places.ContainerOf(Places.Of(file).Container);
        cancellationToken.ThrowIfCancellationRequested();
        return await core.FileBackend.GetSizeAsync(container, file.Name, cancellationToken) is not null;
    }

    public async Task<FilePage> ListAsync(int size, string? cursor = null, FileListOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, FileListing.MaxPageSize);
        var declared = Places.Resolve(options?.Container, nameof(options));
        var prefix = FileListing.CheckPrefix(options?.Prefix, nameof(options));
        if (options?.OnlyTracked == true)
            return await ListTrackedAsync(size, cursor, declared, prefix, cancellationToken);
        var continuation = cursor is null ? null : FileListing.ReadCursor(cursor, declared, prefix);
        cancellationToken.ThrowIfCancellationRequested();

        // F-28: pages of the backend may be short or empty, those of the library are not.
        var container = Places.ContainerOf(declared);
        var items = new List<FileEntry>();
        do
        {
            var page = await core.FileBackend.ListAsync(container, prefix, size - items.Count, continuation, cancellationToken);
            foreach (var blob in page.Blobs)
                items.Add(FileListing.Entry(blob, declared));

            continuation = page.Continuation;
        }
        while (continuation is not null && items.Count < size);

        return new FilePage(items, continuation is null ? null : FileListing.WriteCursor(declared, prefix, continuation));
    }

    /// <summary>
    /// F-30 to F-32: the listing of the blobs, without those that have no tracking row. The entries need what only the blob
    /// knows (size, content type, time), so the blobs lead and the tracking rows of each backend page are read in one range.
    /// </summary>
    private async Task<FilePage> ListTrackedAsync(int size, string? cursor, string? declared, string prefix, CancellationToken cancellationToken)
    {
        var (continuation, after) = cursor is null ? (null, null) : FileListing.ReadTrackedCursor(cursor, declared, prefix);
        cancellationToken.ThrowIfCancellationRequested();

        var container = Places.ContainerOf(declared);
        var items = new List<FileEntry>();
        var seen = 0;
        while (true)
        {
            var page = await core.FileBackend.ListAsync(container, prefix, FileListing.Ask(size - items.Count, seen, items.Count), continuation, cancellationToken);
            seen += page.Blobs.Count;

            // The page before ended within a backend page: its blobs come again, up to the last one it returned.
            var blobs = new List<(ListedBlob Blob, string Key)>();
            foreach (var blob in page.Blobs)
            {
                if (after is not null && string.CompareOrdinal(blob.Name, after) <= 0)
                    continue;
                var key = new FileId(declared, blob.Name).Key;
                if (key.Length <= KeyText.MaxLength)
                    blobs.Add((blob, key));
            }

            if (blobs.Count > 0)
            {
                var keys = blobs.Select(b => b.Key);
                var tracked = await core.FileRows.TrackedKeysAsync(keys.Min(StringComparer.Ordinal)!, keys.Max(StringComparer.Ordinal)!, cancellationToken);
                foreach (var (blob, key) in blobs)
                {
                    if (!tracked.Contains(key))
                        continue;
                    if (items.Count == size)
                        return new FilePage(items, FileListing.WriteTrackedCursor(declared, prefix, continuation, items[^1].Name));
                    items.Add(FileListing.Entry(blob, declared));
                }
            }

            continuation = page.Continuation;
            if (continuation is null)
                return new FilePage(items, null);
            if (items.Count == size)
                return new FilePage(items, FileListing.WriteTrackedCursor(declared, prefix, continuation, null));
        }
    }

    public IRawFiles Raw(string container) => new RawFileStore(core, Places.ResolveRaw(container, nameof(container)));

    public Task<Uri> GetReadUrlAsync(FileRef file, TimeSpan validFor, bool asDownload = false, CancellationToken cancellationToken = default)
    {
        var container = Places.ContainerOf(Places.Of(file).Container);
        CheckValidity(validFor);
        cancellationToken.ThrowIfCancellationRequested();
        return core.FileBackend.CreateReadUrlAsync(
            container, file.Name, core.Now + validFor, file.ContentType, asDownload ? ContentDisposition.Attachment(file.FileName) : null, cancellationToken);
    }

    public async Task<UploadTicket> CreateUploadAsync(
        string contentType, TimeSpan validFor, FileUploadOptions? options = null, CancellationToken cancellationToken = default)
    {
        CheckContentType(contentType);
        CheckValidity(validFor);
        CheckMaxBytes(options);
        if (options?.FileName is { Length: > RowSize.MaxTextLength })
            throw new ArgumentException($"The file name is longer than {RowSize.MaxTextLength} characters.", nameof(options));
        var file = NewFile(options);
        cancellationToken.ThrowIfCancellationRequested();

        var expiresAt = core.Now + validFor;
        var row = new FileRow
        {
            Name = file.Name,
            Container = file.Container,
            State = FileState.Free,
            Ticket = new FileTicket(contentType, WellFormed(options?.FileName), options?.MaxBytes, expiresAt),
        }.WithSince(core.Now);
        if (await core.FileRows.TryWriteAsync(row, cancellationToken) is null)
            throw new IOException($"The file name {file.Name} is taken.");

        var url = await core.FileBackend.CreateUploadUrlAsync(Places.ContainerOf(file.Container), file.Name, expiresAt, cancellationToken);
        var headers = new Dictionary<string, string>
        {
            ["x-ms-blob-type"] = "BlockBlob",
            ["x-ms-blob-content-type"] = contentType,
        };

        // The id is the key of the tracking row; for files without folder and container it is the name, as it always was.
        return new UploadTicket(file.Key, url, headers, expiresAt);
    }

    public async Task<FileRef> CompleteUploadAsync(string uploadId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uploadId);
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            var row = await core.FileRows.GetByKeyAsync(uploadId, cancellationToken);
            if (row is not { State: FileState.Free, Ticket: { } ticket } || Places.IsRaw(row.Container) || core.Now - row.Since >= core.Options.FileGracePeriod)
                throw FileTracker.NotFound(uploadId);
            var size = await core.FileBackend.GetSizeAsync(Places.ContainerOf(row.Container), row.Name, cancellationToken)
                ?? throw FileTracker.NotFound(uploadId);
            if (ticket.UploadedAt is null)
            {
                if (size > ticket.MaxBytes)
                {
                    await core.FileTracker.DeleteAsync(row, core.Now, cancellationToken);
                    throw new FileTooLargeException(ticket.MaxBytes.Value);
                }

                // Remembered, so that a repeated call returns the same reference.
                ticket = ticket with { Size = size, UploadedAt = core.Now };
                if (await core.FileRows.TryWriteAsync(row with { Ticket = ticket }, cancellationToken) is null)
                    continue;
            }

            return new FileRef
            {
                Name = row.Name,
                Container = row.Container,
                Size = ticket.Size ?? size,
                ContentType = ticket.ContentType,
                FileName = ticket.FileName,
                UploadedAt = ticket.UploadedAt.Value,
            };
        }
    }

    public async Task<bool> DeleteAsync(FileRef file, CancellationToken cancellationToken = default)
    {
        var id = Places.Of(file);
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            var row = await core.FileRows.GetAsync(id, cancellationToken);
            if (row is null or { State: FileState.Deleted })
                return false;
            if (row.Owner is not null && await core.FileTracker.BelongsToOwnerAsync(row, cancellationToken))
                throw new FileInUseException(file.Name);
            if (await core.FileTracker.DeleteAsync(row, core.Now, cancellationToken) is { } existed)
                return existed;
        }
    }

    public async Task<int> CleanupAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = core.Now;
        if (now - Utc.Minimum <= core.Options.FileGracePeriod)
            return 0;

        var deleted = 0;
        await foreach (var row in core.FileRows.OlderThanAsync(now - core.Options.FileGracePeriod, cancellationToken))
        {
            // F-34: a container that is raw by now; what was tracked in it before is not the library's to delete.
            if (Places.IsRaw(row.Container))
                continue;
            if (row.Owner is not null)
            {
                // Only the record knows whether the write that claimed the file took effect.
                bool? hasFile;
                try
                {
                    hasFile = await core.FileTracker.OwnerHasAsync(row, cancellationToken);
                }
                catch (Exception exception) when (exception is JsonException or UnreadableRecordException)
                {
                    // An unreadable record keeps its files and must not stop the cleanup of all others.
                    continue;
                }

                if (hasFile == true)
                    await core.FileRows.TryWriteAsync(FileTracker.Attached(row), cancellationToken);
                if (hasFile != false)
                    continue;
            }

            // F-24: an adopted blob that no record has (or had and should keep it) is given back, not deleted; a delete that has
            // begun is finished.
            var result = row.Adoption is null || row.State is FileState.Deleting or FileState.Deleted
                ? await core.FileTracker.DeleteAsync(row, row.Since!.Value, cancellationToken)
                : await core.FileTracker.DropAsync(row, cancellationToken);
            if (result == true)
                deleted++;
        }

        return deleted;
    }

    public async Task<FileRef> AdoptAsync(string name, string contentType, FileAdoptOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        CheckContentType(contentType);
        if (options?.FileName is { Length: > RowSize.MaxTextLength })
            throw new ArgumentException($"The file name is longer than {RowSize.MaxTextLength} characters.", nameof(options));
        var file = new FileId(Places.Resolve(options?.Container, nameof(options)), name);
        FilePlaces.CheckName(file, nameof(name));
        var wanted = new FileAdoption(contentType, WellFormed(options?.FileName), 0, default, options?.DeleteWithRecord ?? true);
        cancellationToken.ThrowIfCancellationRequested();

        var container = Places.ContainerOf(file.Container);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var row = await core.FileRows.GetAsync(file, cancellationToken);
            if (row is null)
            {
                var size = await core.FileBackend.GetSizeAsync(container, name, cancellationToken) ?? throw FileTracker.NotFound(name);
                var adopted = new FileRow { Name = name, Container = file.Container, State = FileState.Free, Adoption = wanted with { Size = size, AdoptedAt = core.Now } };
                if (await core.FileRows.TryWriteAsync(adopted.WithSince(core.Now), cancellationToken) is { } inserted)
                    return Reference(inserted);
                continue;
            }

            if (row.State is FileState.Deleting or FileState.Deleted)
                throw FileTracker.NotFound(name);
            if (row.Owner is not null && await core.FileTracker.BelongsToOwnerAsync(row, cancellationToken))
                throw new FileInUseException(name);
            if (row.Adoption is not { } adoption)
                throw new InvalidOperationException($"The library uploaded the file {name} itself; use its reference instead of adopting it.");
            if (adoption.ContentType != wanted.ContentType || adoption.FileName != wanted.FileName || adoption.DeleteWithRecord != wanted.DeleteWithRecord)
                throw new InvalidOperationException($"The blob {name} has been adopted with another content type, file name or DeleteWithRecord.");
            if (await core.FileBackend.GetSizeAsync(container, name, cancellationToken) is null)
                throw FileTracker.NotFound(name);

            // The same adoption again, e.g. after a lost answer: the grace period starts anew.
            var renewed = row with { State = FileState.Free, Owner = null, ClaimedAt = null, Token = null, Since = core.Now, Adoption = adoption with { Owned = false } };
            if (await core.FileRows.TryWriteAsync(renewed, cancellationToken) is { } written)
                return Reference(written);
        }

        throw new FileInUseException(name);
    }

    /// <summary>The age of the file starts now (F-12).</summary>
    private async Task FinishUploadAsync(FileRow row, CancellationToken cancellationToken)
    {
        var finished = row.WithSince(core.Now);
        while (await core.FileRows.TryWriteAsync(finished, cancellationToken) is null)
        {
            // If the upload was silent for longer than the grace period, the cleanup may have removed the row.
            var existing = await core.FileRows.GetAsync(row.Id, cancellationToken);
            if (existing is { State: not FileState.Free })
                throw new IOException($"The upload of {row.Name} took longer than the grace period and was cleaned up.");
            finished = finished with { ETag = existing?.ETag ?? default };
        }

        if (finished.ETag != row.ETag && await core.FileBackend.GetSizeAsync(Places.ContainerOf(row.Container), row.Name, cancellationToken) is null)
            throw new IOException($"The upload of {row.Name} took longer than the grace period and was cleaned up.");
    }

    private static FileRef Reference(FileRow row) => new()
    {
        Name = row.Name,
        Container = row.Container,
        Size = row.Adoption!.Size,
        ContentType = row.Adoption.ContentType,
        FileName = row.Adoption.FileName,
        UploadedAt = row.Adoption.AdoptedAt,
    };

    private FileId NewFile(FileUploadOptions? options) =>
        Places.NewFile(Places.Resolve(options?.Container, nameof(options)), options?.Folder, nameof(options));

    internal static void CheckContentType(string contentType)
    {
        ArgumentNullException.ThrowIfNull(contentType);
        if (contentType.Any(c => c is < ' ' or > '~') || !MediaTypeHeaderValue.TryParse(contentType, out var parsed) || parsed.MediaType is null)
            throw new ArgumentException($"'{contentType}' is no content type such as text/plain.", nameof(contentType));
    }

    private static void CheckValidity(TimeSpan validFor)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(validFor, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(validFor, MaxValidity);
    }

    private static void CheckMaxBytes(FileUploadOptions? options)
    {
        if (options?.MaxBytes < 0)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxBytes, "MaxBytes is negative.");
    }

    /// <summary>Replaces halves of surrogate pairs, which are no characters and cannot be stored.</summary>
    private static string? WellFormed(string? text) =>
        text is null || RecordDraft.IsWellFormed(text) ? text : Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
}
