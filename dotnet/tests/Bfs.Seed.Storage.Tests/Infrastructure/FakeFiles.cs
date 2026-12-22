using System.Globalization;
using System.Text.RegularExpressions;
using System.Web;
using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// The files of one in-memory storage account, and the service behind its signed links. Larger contents go to
/// temporary files, so that tests with large files do not hold them in memory either.
/// </summary>
public sealed partial class FakeFiles : IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<(string Container, string Name), FakeFile> files = [];

    private long versions;

    /// <summary>The clock for the time a file was written.</summary>
    public TimeProvider Time { get; set; } = TimeProvider.System;

    /// <summary>Names of all files in a container.</summary>
    public IReadOnlyList<string> Names(string container)
    {
        lock (gate)
        {
            return [.. files.Keys.Where(k => k.Container == container).Select(k => k.Name).Order(StringComparer.Ordinal)];
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var file in files.Values)
            {
                file.Dispose();
            }

            files.Clear();
        }
    }

    internal bool Exists(string container, string name)
    {
        lock (gate)
        {
            return files.ContainsKey((container, name));
        }
    }

    /// <summary>Adds a file unless there is one of that name.</summary>
    internal bool TryAdd(string container, string name, FakeFile file)
    {
        lock (gate)
        {
            Stamp(file);
            return files.TryAdd((container, name), file);
        }
    }

    /// <summary>Puts a file in place of the one of that name, if there is one.</summary>
    internal void Put(string container, string name, FakeFile file)
    {
        lock (gate)
        {
            Stamp(file);
            files.Remove((container, name), out var old);
            files.Add((container, name), file);
            old?.Dispose();
        }
    }

    internal BlobPart? ReadPart(string container, string name, long offset, int count, ETag? version)
    {
        lock (gate)
        {
            if (!files.TryGetValue((container, name), out var file))
            {
                return null;
            }

            return version is null || version == file.Version
                ? new BlobPart(new BinaryData(file.Read(offset, count)), file.Length, file.Version)
                : throw new IOException($"{container}/{name} has another version.");
        }
    }

    private void Stamp(FakeFile file)
    {
        file.LastModified = Time.GetUtcNow();
        file.Version = new ETag($"\"v{++versions}\"");
    }

    /// <summary>
    /// One page of a listing in ordinal name order. Like the service: at most 5,000 per page, and the continuation names
    /// the next blob, so that a listing goes on from there even if that blob is gone. Pages are cut as <paramref name="paging"/> says.
    /// </summary>
    internal ListedBlobPage List(string container, string prefix, int maxBlobs, string? continuation, FakePaging paging)
    {
        if (!ContainerName().IsMatch(container) || prefix is null || prefix.Length > 1024 || prefix.Any(char.IsControl))
        {
            throw new BackendRejectedException($"a listing of '{container}' with the prefix '{prefix}'");
        }

        if (maxBlobs is < 1 or > 5000)
        {
            throw new BackendRejectedException($"maxBlobs is {maxBlobs}, allowed are 1 to 5000");
        }

        var listing = $"{container}\n{prefix}";
        var (afterEmptyPage, end, from) = (false, false, "");
        if (continuation is not null)
        {
            var parts = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(continuation)).Split('\n', 5);
            if (parts.Length != 5 || $"{parts[0]}\n{parts[1]}" != listing)
            {
                throw new BackendRejectedException("a continuation of another listing");
            }

            (afterEmptyPage, end, from) = (parts[2] == "1", parts[3] == "1", parts[4]);
        }

        string Continuation(bool empty, bool atEnd, string next) =>
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{listing}\n{(empty ? 1 : 0)}\n{(atEnd ? 1 : 0)}\n{next}"));

        lock (gate)
        {
            // Every second page is empty, the first one included.
            if (paging.EmptyPages && !afterEmptyPage)
            {
                return end ? new ListedBlobPage([], null) : new ListedBlobPage([], Continuation(true, false, from));
            }

            var size = Math.Min(maxBlobs, paging.MaxPageSize);
            var blobs = new List<ListedBlob>();
            foreach (var (key, file) in files.Where(f => f.Key.Container == container).OrderBy(f => f.Key.Name, StringComparer.Ordinal))
            {
                if (string.CompareOrdinal(key.Name, from) < 0 || !key.Name.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                if (blobs.Count == size)
                {
                    return new ListedBlobPage(blobs, Continuation(false, false, key.Name));
                }

                blobs.Add(new ListedBlob(key.Name, file.Length, file.ContentType, file.LastModified));
            }

            return new ListedBlobPage(blobs, paging.EmptyPages ? Continuation(false, true, "") : null);
        }
    }

    internal long? Size(string container, string name)
    {
        lock (gate)
        {
            return files.TryGetValue((container, name), out var file) ? file.Length : null;
        }
    }

    internal byte[]? Read(string container, string name, long offset, int count)
    {
        lock (gate)
        {
            return files.TryGetValue((container, name), out var file) ? file.Read(offset, count) : null;
        }
    }

    internal bool Delete(string container, string name)
    {
        lock (gate)
        {
            if (!files.Remove((container, name), out var file))
            {
                return false;
            }

            file.Dispose();
            return true;
        }
    }

    internal static Uri Link(string permission, string container, string name, DateTimeOffset expiresAt, string? contentType = null, string? contentDisposition = null)
    {
        var query = $"sp={permission}&se={expiresAt.UtcTicks}";
        query += contentType is null ? "" : $"&rsct={Uri.EscapeDataString(contentType)}";
        query += contentDisposition is null ? "" : $"&rscd={Uri.EscapeDataString(contentDisposition)}";
        return new Uri($"https://files.invalid/{container}/{Uri.EscapeDataString(name)}?{query}");
    }

    internal LinkResponse Get(Uri link, DateTimeOffset now)
    {
        var (permission, container, name, expired, query) = Parse(link, now);
        if (expired || permission != "r")
        {
            return new(403, []);
        }

        lock (gate)
        {
            return files.TryGetValue((container, name), out var file)
                ? new(200, file.Read(0, checked((int)file.Length)), query["rsct"] ?? file.ContentType, query["rscd"])
                : new(404, []);
        }
    }

    internal async Task<LinkResponse> PutAsync(Uri link, IReadOnlyDictionary<string, string> headers, byte[] content, DateTimeOffset now)
    {
        var (permission, container, name, expired, _) = Parse(link, now);
        var header = headers.ToDictionary(StringComparer.OrdinalIgnoreCase);
        if (expired || permission != "c")
        {
            return new(403, []);
        }

        if (header.GetValueOrDefault("x-ms-blob-type") != "BlockBlob")
        {
            return new(400, []);
        }

        var file = new FakeFile(header.GetValueOrDefault("x-ms-blob-content-type") ?? header.GetValueOrDefault("Content-Type") ?? "application/octet-stream");
        await file.AppendAsync(content);
        if (TryAdd(container, name, file))
        {
            return new(201, []);
        }

        file.Dispose();
        return new(403, []);
    }

    internal static void Validate(string container, string name)
    {
        if (!ContainerName().IsMatch(container) || name.Length is 0 or > 1024 || name.Any(char.IsControl))
        {
            throw new BackendRejectedException($"the file '{container}/{name}'");
        }
    }

    private static (string? Permission, string Container, string Name, bool Expired, System.Collections.Specialized.NameValueCollection Query) Parse(Uri link, DateTimeOffset now)
    {
        var path = link.AbsolutePath.TrimStart('/').Split('/', 2);
        var query = HttpUtility.ParseQueryString(link.Query);
        return (query["sp"], path[0], Uri.UnescapeDataString(path[1]), now.UtcTicks >= long.Parse(query["se"]!, CultureInfo.InvariantCulture), query);
    }

    [GeneratedRegex("^[a-z0-9](?:-?[a-z0-9]){2,62}$")]
    private static partial Regex ContainerName();
}

/// <summary>Content and type of one file.</summary>
internal sealed class FakeFile(string contentType) : IDisposable
{
    private const int MaxInMemory = 1024 * 1024;
    private Stream content = new MemoryStream();

    public string ContentType { get; } = contentType;

    public DateTimeOffset LastModified { get; set; }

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
        {
            return [];
        }

        var part = new byte[Math.Min(count, content.Length - offset)];
        content.Position = offset;
        content.ReadExactly(part);
        return part;
    }

    public void Dispose() => content.Dispose();
}

/// <summary>The connection of one app instance to <see cref="FakeFiles"/>. Shares log and faults with its <see cref="FakeBackend"/>.</summary>
public sealed class FakeFileBackend(FakeFiles files, FakeConnection connection, FakePaging? paging = null) : IFileBackend
{
    /// <summary>How listings are cut into pages.</summary>
    public FakePaging Paging { get; set; } = paging ?? FakePaging.Full;

    /// <summary>Size of the parts this fake reads from the source, well below the limit of the spec.</summary>
    private const int PartSize = 1024 * 1024;

    /// <summary>Called with the number of bytes received so far after each part of an upload.</summary>
    public Action<long>? PartReceived { get; set; }

    public Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        var call = new BackendCall { Kind = CallKind.FileUpload, Target = container, Name = name };
        return connection.RunAsync(call, async () =>
        {
            FakeFiles.Validate(container, name);
            if (string.IsNullOrWhiteSpace(contentType))
            {
                throw new BackendRejectedException("an upload without a content type");
            }

            if (files.Exists(container, name))
            {
                throw new IOException($"{container}/{name} exists.");
            }

            var file = await ReceiveAsync(content, contentType, cancellationToken);
            call.Bytes = file.Length;
            if (!files.TryAdd(container, name, file))
            {
                file.Dispose();
                throw new IOException($"{container}/{name} exists.");
            }

            return call.Bytes;
        }, cancellationToken);
    }

    public Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        var call = new BackendCall { Kind = CallKind.FileReplace, Target = container, Name = name };
        return connection.RunAsync(call, async () =>
        {
            FakeFiles.Validate(container, name);
            if (string.IsNullOrWhiteSpace(contentType))
            {
                throw new BackendRejectedException("an upload without a content type");
            }

            var file = await ReceiveAsync(content, contentType, cancellationToken);
            call.Bytes = file.Length;
            files.Put(container, name, file);
            return call.Bytes;
        }, cancellationToken);
    }

    public Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, ETag? version, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.FileReadPart, Target = container, Name = name, Offset = offset, Count = count }, () =>
        {
            if (offset < 0 || count <= 0)
            {
                throw new BackendRejectedException($"a read of {count} bytes at {offset}");
            }

            return files.ReadPart(container, name, offset, count, version);
        }, cancellationToken);

    public Task<Uri> CreateFileUrlAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.FileUrl, Target = container, Name = name }, () => FakeFiles.Link("r", container, name, expiresAt), cancellationToken);

    private async Task<FakeFile> ReceiveAsync(Stream content, string contentType, CancellationToken cancellationToken)
    {
        var file = new FakeFile(contentType);
        try
        {
            var buffer = new byte[PartSize];
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await file.AppendAsync(buffer.AsMemory(0, read));
                PartReceived?.Invoke(file.Length);
            }

            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.FileSize, Target = container, Name = name }, () => files.Size(container, name), cancellationToken);

    public Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default)
    {
        var call = new BackendCall { Kind = CallKind.FileRead, Target = container, Name = name, Offset = offset, Count = count };
        return RunAsync(call, () =>
        {
            if (offset < 0 || count <= 0)
            {
                throw new BackendRejectedException($"a read of {count} bytes at {offset}");
            }

            var part = files.Read(container, name, offset, count);
            call.Bytes = part?.Length ?? 0;
            return part is null ? null : new BinaryData(part);
        }, cancellationToken);
    }

    public Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.FileDelete, Target = container, Name = name }, () => files.Delete(container, name), cancellationToken);

    public Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.FileReadUrl, Target = container, Name = name }, () =>
        {
            // Both become response headers.
            if (contentType.Concat(contentDisposition ?? "").Any(c => c is < ' ' or > '~'))
            {
                throw new BackendRejectedException($"a response header with line breaks, control or non-ASCII characters: {contentType} / {contentDisposition}");
            }

            return FakeFiles.Link("r", container, name, expiresAt, contentType, contentDisposition);
        }, cancellationToken);

    public Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.FileUploadUrl, Target = container, Name = name }, () => FakeFiles.Link("c", container, name, expiresAt), cancellationToken);

    public Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken = default)
    {
        var call = new BackendCall { Kind = CallKind.FileList, Target = container, Name = prefix, MaxRows = maxBlobs };
        return connection.RunAsync(call, () =>
        {
            var page = files.List(container, prefix, maxBlobs, continuation, Paging);
            call.RowsReturned = page.Blobs.Count;
            return Task.FromResult(page);
        }, cancellationToken);
    }

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        connection.RunAsync(new BackendCall { Kind = CallKind.Probe, Target = container, Resource = StorageResourceKind.Container, Writes = write }, () => Task.FromResult(true), cancellationToken);

    private Task<TResult> RunAsync<TResult>(BackendCall call, Func<TResult> body, CancellationToken cancellationToken)
    {
        FakeFiles.Validate(call.Target, call.Name!);
        return connection.RunAsync(call, () => Task.FromResult(body()), cancellationToken);
    }
}
