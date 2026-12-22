using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Azure;

namespace Bfs.Seed.Storage.Testing;

/// <summary>
/// <see cref="IBackupSource"/> on an <see cref="InMemoryStorage"/>, so that backups and restores of an app can be tested
/// without Azure (BACKUP-DESIGN BK-65). Registered by <see cref="SentinelStorageTestingExtensions.AddSentinelStorageInMemory"/>.
/// A restore writes the blobs of the overflow container as long values and all others as files; the version of a blob is
/// the digest of its content.
/// </summary>
/// <param name="storage">The account.</param>
/// <param name="manifest">Tells which container holds long values; null: none.</param>
public sealed class InMemoryBackupSource(InMemoryStorage storage, IStorageManifest? manifest = null) : IBackupSource
{
    private readonly InMemoryStorage storage = storage ?? throw new ArgumentNullException(nameof(storage));
    private readonly Lazy<HashSet<string>> overflow = new(() => new(
        manifest?.Describe().Resources.Where(r => r.Kind == StorageResourceKind.Container && r.Uses.Any(u => u.Purpose == StoragePurpose.Overflow)).Select(r => r.Name) ?? [],
        StringComparer.Ordinal));

    /// <inheritdoc />
    public Task<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>?>(storage.TableNames);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>?> ListContainersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>?>(
        [.. LongValues().Select(b => b.Container).Concat(storage.Files.Containers).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)]);

    /// <inheritdoc />
    public async IAsyncEnumerable<BlobEntry> ListBlobsAsync(string container, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var names = LongValues().Where(b => b.Container == container).Select(b => b.Name).Concat(storage.FileNames(container)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        foreach (var name in names)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Read(container, name) is { } blob)
                yield return new BlobEntry(name, Version(blob.Content), blob.Content.Length, blob.ContentType);
        }
    }

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default) =>
        Task.FromResult<Stream?>(Read(container, name) is { } blob && Version(blob.Content) == etag ? new MemoryStream(blob.Content, writable: false) : null);

    /// <inheritdoc />
    public Task<BlobCopySource?> GetCopySourceAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default) =>
        Task.FromResult<BlobCopySource?>(null);

    /// <inheritdoc />
    public async Task WriteBlobAsync(string container, BlobEntry entry, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(content);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        if (overflow.Value.Contains(container))
        {
            storage.Tables.WriteBlob(container, entry.Name, new BinaryData(buffer.ToArray()));
            return;
        }

        TableData.ValidateBlob(container, entry.Name);
        var file = new StoredFile(entry.ContentType ?? "application/octet-stream");
        await file.AppendAsync(buffer.ToArray());
        storage.Files.Delete(container, entry.Name);
        if (!storage.Files.TryAdd(container, entry.Name, file))
        {
            file.Dispose();
            throw new IOException($"{container}/{entry.Name} was written by someone else at the same time.");
        }
    }

    private static ETag Version(byte[] content) => new($"\"{Convert.ToHexStringLower(SHA256.HashData(content))[..16]}\"");

    private IEnumerable<(string Container, string Name)> LongValues() => storage.BlobNames.Select(b =>
    {
        var at = b.IndexOf('/', StringComparison.Ordinal);
        return (b[..at], b[(at + 1)..]);
    });

    private (byte[] Content, string? ContentType)? Read(string container, string name)
    {
        if (storage.Files.Size(container, name) is { } size && storage.Files.Read(container, name, 0, checked((int)Math.Max(size, 1))) is { } file)
            return (file, storage.Files.ContentType(container, name));
        return storage.Tables.ReadBlob(container, name) is { } value ? (value.ToArray(), null) : null;
    }
}
