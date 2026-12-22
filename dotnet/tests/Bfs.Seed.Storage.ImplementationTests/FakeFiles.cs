namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class FakeFiles(Faults faults) : IFileBackend
{
    private readonly Dictionary<string, (byte[] Content, string Type)> blobs = [];

    public IReadOnlyCollection<string> Names
    {
        get
        {
            lock (blobs)
                return [.. blobs.Keys];
        }
    }

    public int LargestPart { get; private set; }

    public long BytesRead { get; private set; }

    public void Put(string name, byte[] content, string type = "text/plain")
    {
        lock (blobs)
            blobs[name] = (content, type);
    }

    public byte[] Content(string name) => blobs[name].Content;

    public async Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        var all = new MemoryStream();
        await content.CopyToAsync(all, 81920, cancellationToken);
        return await faults.RunAsync("Upload", container, name, null, cancellationToken, () =>
        {
            lock (blobs)
            {
                if (!blobs.TryAdd(name, (all.ToArray(), contentType)))
                    throw new IOException("exists");
            }

            return all.Length;
        });
    }

    public async Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        var all = new MemoryStream();
        await content.CopyToAsync(all, 81920, cancellationToken);
        return await faults.RunAsync("Replace", container, name, null, cancellationToken, () =>
        {
            Put(name, all.ToArray(), contentType);
            return all.Length;
        });
    }

    /// <summary>The version is a digest of the content.</summary>
    public Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, Azure.ETag? version, CancellationToken cancellationToken = default) =>
        faults.RunAsync("Part", container, $"{name}@{offset}+{count}", null, cancellationToken, () =>
        {
            lock (blobs)
            {
                if (!blobs.TryGetValue(name, out var blob))
                    return null;
                var current = new Azure.ETag(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(blob.Content)));
                if (version is not null && version != current)
                    throw new IOException("replaced");
                return new BlobPart(new BinaryData(blob.Content.Skip((int)offset).Take(count).ToArray()), blob.Content.Length, current);
            }
        });

    public Task<Uri> CreateFileUrlAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken = default) =>
        faults.RunAsync("FileUrl", container, name, null, cancellationToken, () => new Uri($"https://fake/{Uri.EscapeDataString(name)}?se={expiresAt.UtcTicks}"));

    public Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default) =>
        faults.RunAsync("Size", container, name, null, cancellationToken, () =>
        {
            lock (blobs)
                return blobs.TryGetValue(name, out var blob) ? blob.Content.Length : (long?)null;
        });

    public Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default) =>
        faults.RunAsync("Range", container, $"{name}@{offset}+{count}", null, cancellationToken, () =>
        {
            lock (blobs)
            {
                LargestPart = Math.Max(LargestPart, count);
                if (!blobs.TryGetValue(name, out var blob))
                    return null;
                var part = blob.Content.Skip((int)offset).Take(count).ToArray();
                BytesRead += part.Length;
                return new BinaryData(part);
            }
        });

    public Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default) =>
        faults.RunAsync("DeleteFile", container, name, null, cancellationToken, () =>
        {
            lock (blobs)
                return blobs.Remove(name);
        });

    public Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default) =>
        faults.RunAsync("ReadUrl", container, name, null, cancellationToken, () =>
            new Uri($"https://fake/{name}?ct={Uri.EscapeDataString(contentType)}&cd={Uri.EscapeDataString(contentDisposition ?? "")}"));

    public Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        faults.RunAsync("UploadUrl", container, name, null, cancellationToken, () => new Uri($"https://fake/{name}"));

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        faults.RunAsync("Probe", container, write ? "container write" : "container read", null, cancellationToken, () => true);

    /// <summary>Like the other calls of this fake, whatever the container. The continuation is the last name of the page before.</summary>
    public Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken = default) =>
        faults.RunAsync("ListFiles", container, prefix, null, cancellationToken, () =>
        {
            lock (blobs)
            {
                var rest = blobs
                    .Where(b => b.Key.StartsWith(prefix, StringComparison.Ordinal) && (continuation is null || string.CompareOrdinal(b.Key, continuation) > 0))
                    .OrderBy(b => b.Key, StringComparer.Ordinal)
                    .Select(b => new ListedBlob(b.Key, b.Value.Content.Length, b.Value.Type, DateTimeOffset.UnixEpoch))
                    .ToList();
                return rest.Count > maxBlobs ? new ListedBlobPage(rest[..maxBlobs], rest[maxBlobs - 1].Name) : new ListedBlobPage(rest, null);
            }
        });
}
