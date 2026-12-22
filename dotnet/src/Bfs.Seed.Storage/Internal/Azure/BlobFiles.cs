using System.Buffers;
using System.Globalization;
using System.Text;
using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Bfs.Seed.Storage;

namespace Bfs.Seed.Storage.Internal;

/// <summary>File content in block blobs.</summary>
internal sealed class BlobFiles(SeedStorageClients clients)
{
    /// <summary>A blob has at most 50,000 parts, so this allows files of about 390 GiB.</summary>
    private const int PartSize = 8 * 1024 * 1024;

    /// <summary>Tells our own blob from an existing one if the SDK repeats a request whose answer got lost.</summary>
    private const string UploadMark = "upload";

    /// <summary>The service returns at most 5,000 blobs per request.</summary>
    private const int MaxListed = 5000;

    private static readonly BlobRequestConditions MustNotExist = new() { IfNoneMatch = ETag.All };

    public async Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlockBlobClient(name);
        var mark = Guid.NewGuid().ToString("N");
        try
        {
            return await SendAsync(blob, content, contentType, mark, MustNotExist, cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status is 409 or 412)
        {
            if (await FindOwnAsync(blob, mark) is { } existing)
                return existing.Size;
            throw new IOException($"Blob {name} exists in {container}.", exception);
        }
        catch
        {
            await Quietly.RunAsync(async () =>
            {
                // F-35: only this version; another writer may put a file under the name meanwhile.
                if (await FindOwnAsync(blob, mark) is { } own)
                    await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, new BlobRequestConditions { IfMatch = own.Version }, CancellationToken.None);
            });
            throw;
        }
    }

    /// <summary>
    /// Creates or replaces a blob (F-35). Unlike after <see cref="UploadAsync"/> nothing is cleaned up: the blob under the name is
    /// the old one or, after a lost answer, the new one, and deleting either would lose the file.
    /// </summary>
    public async Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);
        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlockBlobClient(name);
        var mark = Guid.NewGuid().ToString("N");
        try
        {
            return await SendAsync(blob, content, contentType, mark, null, cancellationToken);
        }
        catch (Exception exception) when (exception is RequestFailedException or AggregateException && !cancellationToken.IsCancellationRequested)
        {
            // The write took effect if the blob has our mark: only its answer was lost, or that of a repeated request.
            (long Size, ETag Version)? written = null;
            await Quietly.RunAsync(async () => written = await FindOwnAsync(blob, mark));
            if (written is { } own)
                return own.Size;

            // Every write of a blob discards the parts that others have sent for it.
            if (exception is RequestFailedException { Status: 400 } rejected && rejected.ErrorCode == BlobErrorCode.InvalidBlockList)
                throw new IOException($"Another writer replaced blob {name} in {container} at the same time.", exception);
            throw;
        }
    }

    /// <summary>Sends the content, small ones with one request, others in parts that the last request puts together. That request also sets the content type.</summary>
    private static async Task<long> SendAsync(
        BlockBlobClient blob, Stream content, string contentType, string mark, BlobRequestConditions? conditions, CancellationToken cancellationToken)
    {
        var headers = new BlobHttpHeaders { ContentType = contentType };
        var metadata = new Dictionary<string, string> { [UploadMark] = mark };
        var buffer = ArrayPool<byte>.Shared.Rent(PartSize);
        try
        {
            var count = await ReadPartAsync(content, buffer, cancellationToken);
            if (count < PartSize)
            {
                using var part = new MemoryStream(buffer, 0, count, writable: false);
                await blob.UploadAsync(part, new BlobUploadOptions { HttpHeaders = headers, Metadata = metadata, Conditions = conditions }, cancellationToken);
                return count;
            }

            var size = 0L;
            var parts = new List<string>();
            while (count > 0)
            {
                var id = Convert.ToBase64String(Encoding.ASCII.GetBytes(mark + parts.Count.ToString("D6", CultureInfo.InvariantCulture)));
                using (var part = new MemoryStream(buffer, 0, count, writable: false))
                    await blob.StageBlockAsync(id, part, cancellationToken: cancellationToken);
                parts.Add(id);
                size += count;
                count = count < PartSize ? 0 : await ReadPartAsync(content, buffer, cancellationToken);
            }

            await blob.CommitBlockListAsync(
                parts, new CommitBlockListOptions { HttpHeaders = headers, Metadata = metadata, Conditions = conditions }, cancellationToken);
            return size;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken)
    {
        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlobClient(name);
        try
        {
            return (await blob.GetPropertiesAsync(cancellationToken: cancellationToken)).Value.ContentLength;
        }
        catch (RequestFailedException exception) when (IsMissing(exception))
        {
            return null;
        }
    }

    public async Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count == 0)
            return await GetSizeAsync(container, name, cancellationToken) is null ? null : BinaryData.Empty;

        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlobClient(name);
        try
        {
            return (await blob.DownloadContentAsync(new BlobDownloadOptions { Range = new HttpRange(offset, count) }, cancellationToken)).Value.Content;
        }
        catch (RequestFailedException exception) when (exception.Status == 416)
        {
            return BinaryData.Empty;
        }
        catch (RequestFailedException exception) when (IsMissing(exception))
        {
            return null;
        }
    }

    public async Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, ETag? version, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlobClient(name);
        var conditions = version is { } wanted ? new BlobRequestConditions { IfMatch = wanted } : null;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                try
                {
                    var options = new BlobDownloadOptions { Range = new HttpRange(offset, count), Conditions = conditions };
                    var result = (await blob.DownloadContentAsync(options, cancellationToken)).Value;
                    // "bytes 0-3/10"; Azurite answers a range behind the end with an impossible one.
                    var range = result.Details.ContentRange ?? "";
                    var size = long.TryParse(range.AsSpan(range.LastIndexOf('/') + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var whole) ? whole : result.Details.ContentLength;
                    return new BlobPart(result.Content, size, result.Details.ETag);
                }
                catch (RequestFailedException exception) when (exception.Status == 416)
                {
                    // Nothing at the offset, e.g. an empty blob.
                    var properties = (await blob.GetPropertiesAsync(conditions, cancellationToken)).Value;
                    if (properties.ContentLength <= offset)
                        return new BlobPart(BinaryData.Empty, properties.ContentLength, properties.ETag);

                    // Replaced by a longer one between the two requests.
                    if (attempt == 5)
                        throw new IOException($"Blob {name} in {container} keeps changing.", exception);
                }
            }
            catch (RequestFailedException exception) when (exception.Status == 412)
            {
                // A missing blob fails the condition as well.
                if (await GetSizeAsync(container, name, cancellationToken) is null)
                    return null;
                throw new IOException($"Blob {name} in {container} was replaced while it was read.", exception);
            }
            catch (RequestFailedException exception) when (IsMissing(exception))
            {
                return null;
            }
        }
    }

    public async Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken)
    {
        var blob = (await clients.GetContainerAsync(container, cancellationToken)).GetBlobClient(name);
        return await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken);
    }

    public async Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBlobs, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxBlobs, MaxListed);
        var blobs = (await clients.GetContainerAsync(container, cancellationToken))
            .GetBlobsAsync(BlobTraits.None, BlobStates.None, prefix.Length == 0 ? null : prefix, cancellationToken);

        // One request: the first page from the continuation on.
        await foreach (var page in blobs.AsPages(continuation, maxBlobs).WithCancellation(cancellationToken))
        {
            var listed = page.Values
                .Where(b => !b.Deleted)
                .Select(b => new ListedBlob(b.Name, b.Properties.ContentLength ?? 0, NullIfEmpty(b.Properties.ContentType), b.Properties.LastModified ?? default))
                .ToList();
            return new ListedBlobPage(listed, NullIfEmpty(page.ContinuationToken));
        }

        return new ListedBlobPage([], null);
    }

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private static bool IsMissing(RequestFailedException exception) => exception.Status == 404 && exception.ErrorCode != BlobErrorCode.ContainerNotFound;

    private static async Task<(long Size, ETag Version)?> FindOwnAsync(BlockBlobClient blob, string mark)
    {
        try
        {
            var properties = (await blob.GetPropertiesAsync(cancellationToken: CancellationToken.None)).Value;
            return properties.Metadata.TryGetValue(UploadMark, out var found) && found == mark ? (properties.ContentLength, properties.ETag) : null;
        }
        catch (RequestFailedException exception) when (exception.Status == 404)
        {
            return null;
        }
    }

    private static async Task<int> ReadPartAsync(Stream content, byte[] buffer, CancellationToken cancellationToken) =>
        await content.ReadAtLeastAsync(buffer.AsMemory(0, PartSize), PartSize, throwOnEndOfStream: false, cancellationToken);
}
