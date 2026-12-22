using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Azure;

namespace Bfs.Seed.Storage.Testing;

/// <summary>What a client gets for a signed link of <see cref="InMemoryStorage"/>.</summary>
/// <param name="Status">HTTP status: 200 or 201 on success, 403 for an expired, wrong or misused link, 404 for a missing file, 400 for a bad upload.</param>
/// <param name="Body">The content for a read.</param>
/// <param name="ContentType">Content-Type of a read.</param>
/// <param name="ContentDisposition">Content-Disposition of a read, if the link sets one.</param>
public sealed record LinkResponse(int Status, byte[] Body, string? ContentType = null, string? ContentDisposition = null)
{
    /// <summary>A status of 2xx.</summary>
    public bool IsSuccess => Status is >= 200 and < 300;
}

/// <summary>The files of an in-memory account and the service behind its signed links. Large contents go to temporary files.</summary>
internal sealed class FileData(TimeProvider clock) : IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string Container, string Name), StoredFile> files = [];

    private long versions;

    /// <summary>Signs the links of this account: a link changed in any part (another blob, a later expiry) is refused like one of Azure.</summary>
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public IReadOnlyList<string> Names(string container)
    {
        lock (gate)
            return [.. files.Keys.Where(k => k.Container == container).Select(k => k.Name).Order(StringComparer.Ordinal)];
    }

    public IReadOnlyList<string> Containers
    {
        get
        {
            lock (gate)
                return [.. files.Keys.Select(k => k.Container).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }
    }

    public string? ContentType(string container, string name)
    {
        lock (gate)
            return files.TryGetValue((container, name), out var file) ? file.ContentType : null;
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var file in files.Values)
                file.Dispose();
            files.Clear();
        }
    }

    public bool Exists(string container, string name)
    {
        lock (gate)
            return files.ContainsKey((container, name));
    }

    public bool TryAdd(string container, string name, StoredFile file)
    {
        lock (gate)
        {
            Stamp(file);
            return files.TryAdd((container, name), file);
        }
    }

    /// <summary>Puts the file in place at once, whether there is one of that name or not (SPEC F-35).</summary>
    public void Put(string container, string name, StoredFile file)
    {
        lock (gate)
        {
            Stamp(file);
            files.Remove((container, name), out var old);
            files.Add((container, name), file);
            old?.Dispose();
        }
    }

    /// <summary>A part of one version of a file; null when there is none.</summary>
    /// <exception cref="IOException">the file has another version</exception>
    public BlobPart? ReadPart(string container, string name, long offset, int count, ETag? version)
    {
        lock (gate)
        {
            if (!files.TryGetValue((container, name), out var file))
                return null;
            return version is null || version == file.Version
                ? new BlobPart(new BinaryData(file.Read(offset, count)), file.Length, file.Version)
                : throw new IOException($"{container}/{name} was replaced while it was read.");
        }
    }

    private void Stamp(StoredFile file)
    {
        file.LastModified = clock.GetUtcNow();
        file.Version = new ETag($"\"file-{++versions}\"");
    }

    /// <summary>
    /// One page of a listing in ordinal name order. Like the service: at most 5,000 per page, and the continuation names
    /// the next blob, so that a listing goes on from there even if that blob is gone. Pages are cut as <paramref name="paging"/> says.
    /// </summary>
    public ListedBlobPage List(string container, string prefix, int maxBlobs, string? continuation, InMemoryPaging paging)
    {
        if (maxBlobs is < 1 or > 5000)
            throw TableData.Rejected($"maxBlobs is {maxBlobs}, allowed are 1 to 5000");

        var listing = $"{container}\n{prefix}";
        var (afterEmptyPage, end, from) = (false, false, "");
        if (continuation is not null)
        {
            var parts = ContinuationParts(continuation);
            if (parts is not { Length: 5 } || $"{parts[0]}\n{parts[1]}" != listing)
                throw TableData.Rejected("a continuation of another listing");
            (afterEmptyPage, end, from) = (parts[2] == "1", parts[3] == "1", parts[4]);
        }

        string Continuation(bool empty, bool atEnd, string next) =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{listing}\n{(empty ? 1 : 0)}\n{(atEnd ? 1 : 0)}\n{next}"));

        lock (gate)
        {
            // Every second page is empty, the first one included.
            if (paging.EmptyPages && !afterEmptyPage)
                return end ? new ListedBlobPage([], null) : new ListedBlobPage([], Continuation(true, false, from));

            var size = Math.Min(maxBlobs, paging.MaxPageSize);
            var blobs = new List<ListedBlob>();
            foreach (var (key, file) in files.Where(f => f.Key.Container == container).OrderBy(f => f.Key.Name, StringComparer.Ordinal))
            {
                if (string.CompareOrdinal(key.Name, from) < 0 || !key.Name.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                if (blobs.Count == size)
                    return new ListedBlobPage(blobs, Continuation(false, false, key.Name));
                blobs.Add(new ListedBlob(key.Name, file.Length, file.ContentType, file.LastModified));
            }

            return new ListedBlobPage(blobs, paging.EmptyPages ? Continuation(false, true, "") : null);
        }
    }

    private static string[]? ContinuationParts(string continuation)
    {
        var bytes = new byte[continuation.Length];
        return Convert.TryFromBase64String(continuation, bytes, out var length) ? Encoding.UTF8.GetString(bytes, 0, length).Split('\n', 5) : null;
    }

    public long? Size(string container, string name)
    {
        lock (gate)
            return files.TryGetValue((container, name), out var file) ? file.Length : null;
    }

    public byte[]? Read(string container, string name, long offset, int count)
    {
        lock (gate)
            return files.TryGetValue((container, name), out var file) ? file.Read(offset, count) : null;
    }

    public bool Delete(string container, string name)
    {
        lock (gate)
        {
            if (!files.Remove((container, name), out var file))
                return false;
            file.Dispose();
            return true;
        }
    }

    public Uri Link(string permission, string container, string name, DateTimeOffset expiresAt, string? contentType = null, string? contentDisposition = null)
    {
        var query = $"sp={permission}&se={expiresAt.UtcTicks}";
        query += contentType is null ? "" : $"&rsct={Uri.EscapeDataString(contentType)}";
        query += contentDisposition is null ? "" : $"&rscd={Uri.EscapeDataString(contentDisposition)}";
        query += $"&sig={Sign(permission, container, name, expiresAt.UtcTicks.ToString(CultureInfo.InvariantCulture), contentType, contentDisposition)}";
        return new Uri($"https://files.invalid/{container}/{Uri.EscapeDataString(name)}?{query}");
    }

    public LinkResponse Get(Uri link, DateTimeOffset now)
    {
        if (Parse(link, now) is not { } parsed)
            return new(403, []);
        var (permission, container, name, expired, query) = parsed;
        if (expired || permission != "r")
            return new(403, []);
        lock (gate)
        {
            return files.TryGetValue((container, name), out var file)
                ? new(200, file.Read(0, checked((int)file.Length)), query["rsct"] ?? file.ContentType, query["rscd"])
                : new(404, []);
        }
    }

    public async Task<LinkResponse> PutAsync(Uri link, IReadOnlyDictionary<string, string> headers, byte[] content, DateTimeOffset now)
    {
        if (Parse(link, now) is not { } parsed)
            return new(403, []);
        var (permission, container, name, expired, _) = parsed;
        var header = headers.ToDictionary(StringComparer.OrdinalIgnoreCase);
        if (expired || permission != "c")
            return new(403, []);
        if (header.GetValueOrDefault("x-ms-blob-type") != "BlockBlob")
            return new(400, []);

        var file = new StoredFile(header.GetValueOrDefault("x-ms-blob-content-type") ?? header.GetValueOrDefault("Content-Type") ?? "application/octet-stream");
        await file.AppendAsync(content);
        if (TryAdd(container, name, file))
            return new(201, []);
        file.Dispose();
        return new(403, []);
    }

    private (string? Permission, string Container, string Name, bool Expired, System.Collections.Specialized.NameValueCollection Query)? Parse(Uri link, DateTimeOffset now)
    {
        var path = link.AbsolutePath.TrimStart('/').Split('/', 2);
        var query = HttpUtility.ParseQueryString(link.Query);
        if (link.Host != "files.invalid" || path.Length != 2 || !long.TryParse(query["se"], NumberStyles.None, CultureInfo.InvariantCulture, out var expires))
            return null;
        var (container, name) = (path[0], Uri.UnescapeDataString(path[1]));
        var signature = Sign(query["sp"] ?? "", container, name, query["se"]!, query["rsct"], query["rscd"]);
        if (query["sig"] is not { } given || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(signature)))
            return null;
        return (query["sp"], container, name, now.UtcTicks >= expires, query);
    }

    private string Sign(string permission, string container, string name, string expires, string? contentType, string? contentDisposition)
    {
        var text = string.Join('\n', permission, container, name, expires, contentType ?? "\0", contentDisposition ?? "\0");
        return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));
    }
}

/// <summary>Content and type of one file.</summary>
internal sealed class StoredFile(string contentType) : IDisposable
{
    private const int MaxInMemory = 1024 * 1024;
    private Stream content = new MemoryStream();

    public string ContentType { get; } = contentType;

    public DateTimeOffset LastModified { get; set; }

    /// <summary>Changes with every write under the name.</summary>
    public ETag Version { get; set; }

    public long Length => content.Length;

    public async Task AppendAsync(ReadOnlyMemory<byte> part)
    {
        if (content is MemoryStream && content.Length + part.Length > MaxInMemory)
        {
            var path = Path.Combine(Path.GetTempPath(), $"sentinel-{Guid.NewGuid():N}.tmp");
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
            content.Position = 0;
            await content.CopyToAsync(file);
            await content.DisposeAsync();
            content = file;
        }

        content.Position = content.Length;
        await content.WriteAsync(part);
    }

    public byte[] Read(long offset, int count)
    {
        if (offset >= content.Length)
            return [];
        var part = new byte[Math.Min(count, content.Length - offset)];
        content.Position = offset;
        content.ReadExactly(part);
        return part;
    }

    public void Dispose() => content.Dispose();
}
