using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>What <see cref="IFileBackend"/> promises, for the fake and for <see cref="AzureFileBackend"/> on Azurite.</summary>
[Trait("Area", "Files")]
public abstract class FileBackendConformanceTests(StorageEnvironment environment) : StorageTest(environment)
{
    private string Container => Env.FilesContainer;

    private static MemoryStream Text(string text) => new(Encoding.UTF8.GetBytes(text));

    [StorageFact]
    [Trait("Rule", "F-1")]
    public async Task Upload_creates_a_blob_and_ranges_read_it()
    {
        Check.Equal(10, await RawFiles.UploadAsync(Container, "a", Text("0123456789"), "text/plain"), "UploadAsync returns the size.");

        Check.Equal(10, await RawFiles.GetSizeAsync(Container, "a"), "GetSizeAsync.");
        Check.Equal("0123456789", await ReadAsync("a", 0, 100), "A range longer than the blob gives what there is.");
        Check.Equal("345", await ReadAsync("a", 3, 3), "A range in the middle.");
        Check.Equal("89", await ReadAsync("a", 8, 5), "A range over the end gives fewer bytes.");
        Check.Equal("", await ReadAsync("a", 10, 5), "A range at the end is empty, not null.");
        Check.Equal("", await ReadAsync("a", 500, 5), "A range behind the end is empty, not null.");
    }

    [StorageFact]
    [Trait("Rule", "F-1")]
    public async Task Missing_and_empty_blobs_differ()
    {
        Check.Equal(0, await RawFiles.UploadAsync(Container, "empty", Text(""), "text/plain"), "Size of an empty blob.");

        Check.Equal(0, await RawFiles.GetSizeAsync(Container, "empty"), "GetSizeAsync of an empty blob.");
        Check.Equal("", await ReadAsync("empty", 0, 5), "A range of an empty blob is empty, not null.");
        Check.Equal(null, await RawFiles.GetSizeAsync(Container, "missing"), "GetSizeAsync of a missing blob.");
        Check.Null(await RawFiles.ReadRangeAsync(Container, "missing", 0, 5), "A range of a missing blob.");
        Check.Equal(false, await RawFiles.DeleteAsync(Container, "missing"), "Deleting a missing blob.");
        Check.Equal(true, await RawFiles.DeleteAsync(Container, "empty"), "Deleting an existing blob.");
        Check.Equal(null, await RawFiles.GetSizeAsync(Container, "empty"), "The blob is gone.");
    }

    [StorageTheory]
    [InlineData(10)]
    [InlineData(20 * 1024 * 1024)]
    [Trait("Rule", "F-1")]
    public async Task Upload_does_not_replace_a_blob(int size)
    {
        await RawFiles.UploadAsync(Container, "a", Text("first"), "text/plain");

        await Check.ThrowsAsync<IOException>(() => RawFiles.UploadAsync(Container, "a", new GeneratedStream(size), "text/plain"), $"The blob exists; the second upload has {size} bytes.");

        Check.Equal("first", await ReadAsync("a", 0, 100), "The first blob is unchanged.");
    }

    [StorageTheory]
    [InlineData(5)]
    [InlineData(20 * 1024 * 1024)]
    [Trait("Rule", "F-1")]
    public async Task If_the_source_throws_the_exception_passes_and_no_blob_remains(int position)
    {
        var error = new InvalidDataException("source broken");

        var exception = await Check.ThrowsAsync<InvalidDataException>(() => RawFiles.UploadAsync(Container, "a", new GeneratedStream(64 * 1024 * 1024, failure: (position, error)), "text/plain"), $"The source throws after {position} bytes.");

        Assert.Same(error, exception);
        Check.Equal(null, await RawFiles.GetSizeAsync(Container, "a"), "Size of the blob, which must not exist.");
        Check.Null(await RawFiles.ReadRangeAsync(Container, "a", 0, 10), "A range of the blob, which must not exist.");
    }

    [StorageFact]
    [Trait("Rule", "F-1")]
    public async Task A_large_stream_without_length_is_read_in_parts()
    {
        const long size = (40L * 1024 * 1024) + 17;
        var source = new GeneratedStream(size);

        Check.Equal(size, await RawFiles.UploadAsync(Container, "a", source, "application/octet-stream"), "Size returned.");

        Assert.True(source.LargestRead <= 8 * 1024 * 1024, $"A part has at most 8 MiB, but {source.LargestRead:N0} bytes were requested at once.");
        Assert.True(source.CanRead, "The source must stay open.");
        foreach (var offset in new long[] { 0, (8 * 1024 * 1024) - 50, size - 100 })
        {
            var expected = new byte[100];
            source.Fill(expected, offset);
            Check.Sequence(expected, (await RawFiles.ReadRangeAsync(Container, "a", offset, 100))!.ToArray(), $"100 bytes at {offset:N0}.");
        }
    }

    [StorageFact]
    [Trait("Rule", "F-5")]
    public async Task A_read_link_reads_one_blob_with_the_given_headers_until_it_expires()
    {
        await RawFiles.UploadAsync(Container, "dir/a ü", Text("content"), "application/octet-stream");
        await RawFiles.UploadAsync(Container, "secret", Text("secret"), "text/plain");
        const string disposition = "attachment; filename=\"a.csv\"; filename*=UTF-8''%C3%A4%20%22.csv";
        var expiresAt = Time.GetUtcNow().AddHours(1);

        var link = await RawFiles.CreateReadUrlAsync(Container, "dir/a ü", expiresAt, "text/csv; charset=utf-8", disposition);
        var response = await Env.GetLinkAsync(link);

        Check.Equal((200, "content"), (response.Status, Encoding.UTF8.GetString(response.Body)), "Status and body of the GET.");
        Check.Equal(("text/csv; charset=utf-8", disposition), (response.ContentType, response.ContentDisposition), "Content type and disposition of the response are those of the link.");
        var plain = await Env.GetLinkAsync(await RawFiles.CreateReadUrlAsync(Container, "secret", expiresAt, "image/png", null));
        Check.Equal(("image/png", null), (plain.ContentType, plain.ContentDisposition), "Without a disposition there is none.");
        var other = new UriBuilder(link) { Path = link.AbsolutePath.Replace("dir/a%20%C3%BC", "secret", StringComparison.OrdinalIgnoreCase).Replace("dir%2Fa%20%C3%BC", "secret", StringComparison.OrdinalIgnoreCase) }.Uri;
        Assert.NotEqual(link.AbsolutePath, other.AbsolutePath);
        if (Env is not FakeEnvironment)
        {
            Assert.False((await Env.GetLinkAsync(other)).IsSuccess, "The link is signed for one blob; with the name of another it must not work.");
        }

        Assert.False((await Env.PutLinkAsync(link, BlockBlob("text/plain"), [1])).IsSuccess, "The read link must not write.");
        Check.Equal(404, (await Env.GetLinkAsync(await RawFiles.CreateReadUrlAsync(Container, "missing", expiresAt, "text/plain", null))).Status, "A link for a missing blob can be created; using it gives 404.");
        Check.Equal(403, (await Env.GetLinkAsync(await RawFiles.CreateReadUrlAsync(Container, "secret", Time.GetUtcNow().AddMinutes(-1), "text/plain", null))).Status, "A link that expired a minute ago.");
    }

    [StorageFact]
    [Trait("Rule", "F-6")]
    public async Task An_upload_link_creates_the_blob_once_and_can_do_nothing_else()
    {
        await RawFiles.UploadAsync(Container, "existing", Text("existing"), "text/plain");
        var expiresAt = Time.GetUtcNow().AddHours(1);
        var link = await RawFiles.CreateUploadUrlAsync(Container, "a", expiresAt);

        var put = await Env.PutLinkAsync(link, BlockBlob("text/csv"), [1, 2, 3]);
        Assert.True(put.IsSuccess, $"The PUT must succeed, its status was {put.Status}: {Encoding.UTF8.GetString(put.Body)}");
        Check.Equal(3, await RawFiles.GetSizeAsync(Container, "a"), "Size of the blob.");

        Assert.False((await Env.GetLinkAsync(link)).IsSuccess, "The upload link must not read.");
        Assert.False((await Env.PutLinkAsync(link, BlockBlob("text/csv"), [9])).IsSuccess, "The upload link must not overwrite its own blob.");
        Assert.False((await Env.PutLinkAsync(await RawFiles.CreateUploadUrlAsync(Container, "existing", expiresAt), BlockBlob("text/csv"), [9])).IsSuccess, "An upload link for an existing blob must not overwrite it.");
        Assert.False((await Env.PutLinkAsync(await RawFiles.CreateUploadUrlAsync(Container, "late", Time.GetUtcNow().AddMinutes(-1)), BlockBlob("text/csv"), [9])).IsSuccess, "An expired upload link must not work.");
        Check.Equal((3, 8, null), (await RawFiles.GetSizeAsync(Container, "a"), await RawFiles.GetSizeAsync(Container, "existing"), await RawFiles.GetSizeAsync(Container, "late")), "Sizes of the blobs a, existing and late afterwards.");
    }

    [StorageFact]
    [Trait("Rule", "F-29")]
    public async Task A_listing_returns_the_blobs_under_a_prefix_in_name_order_page_by_page()
    {
        foreach (var name in new[] { "b/2", "a/1", "b/1", "c", "b/3", "B/0" })
            await RawFiles.UploadAsync(Container, name, Text(name + "!"), name == "c" ? "application/json" : "text/plain");

        var all = await ListAsync("", 5000);
        var some = await ListAsync("b/", 2);

        Check.Sequence(["B/0", "a/1", "b/1", "b/2", "b/3", "c"], all.Select(b => b.Name), "All blobs, in ordinal name order.");
        Check.Sequence([4L, 4L, 4L, 4L, 4L, 2L], all.Select(b => b.Size), "Sizes.");
        Check.Sequence(["text/plain", "text/plain", "text/plain", "text/plain", "text/plain", "application/json"], all.Select(b => b.ContentType), "Content types.");
        Assert.All(all, b => Assert.True(b.LastModified > DateTimeOffset.UnixEpoch, $"{b.Name} has no time."));
        Check.Sequence(["b/1", "b/2", "b/3"], some.Select(b => b.Name), "A prefix, in pages of at most 2.");
        Check.Sequence([], await ListAsync("x", 10), "A prefix without blobs.");
    }

    [StorageFact]
    [Trait("Rule", "F-29")]
    public async Task A_listing_never_returns_more_than_asked_and_ends_with_a_null_continuation()
    {
        foreach (var name in new[] { "1", "2", "3", "4", "5" })
            await RawFiles.UploadAsync(Container, name, Text(name), "text/plain");

        var names = new List<string>();
        string? continuation = null;
        var calls = 0;
        do
        {
            var page = await RawFiles.ListAsync(Container, "", 2, continuation);
            Assert.True(page.Blobs.Count <= 2, $"A page of {page.Blobs.Count} blobs, asked for 2.");
            names.AddRange(page.Blobs.Select(b => b.Name));
            continuation = page.Continuation;
            Assert.True(++calls < 50, "The listing does not end.");
        }
        while (continuation is not null);

        Check.Sequence(["1", "2", "3", "4", "5"], names, "Every blob once.");
    }

    private async Task<List<ListedBlob>> ListAsync(string prefix, int maxBlobs)
    {
        var blobs = new List<ListedBlob>();
        string? continuation = null;
        do
        {
            var page = await RawFiles.ListAsync(Container, prefix, maxBlobs, continuation);
            blobs.AddRange(page.Blobs);
            continuation = page.Continuation;
        }
        while (continuation is not null);
        return blobs;
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task A_cancelled_token_cancels_every_call_and_no_blob_remains()
    {
        var cancelled = new CancellationToken(true);

        await Check.ThrowsAsync<OperationCanceledException>(() => RawFiles.UploadAsync(Container, "a", Text("x"), "text/plain", cancelled), "UploadAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => RawFiles.GetSizeAsync(Container, "a", cancelled), "GetSizeAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => RawFiles.ReadRangeAsync(Container, "a", 0, 1, cancelled), "ReadRangeAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => RawFiles.DeleteAsync(Container, "a", cancelled), "DeleteAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => RawFiles.ListAsync(Container, "", 10, null, cancelled), "ListAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => RawFiles.ReplaceAsync(Container, "a", Text("x"), "text/plain", cancelled), "ReplaceAsync");
        await Check.ThrowsAsync<OperationCanceledException>(() => RawFiles.ReadPartAsync(Container, "a", 0, 1, null, cancelled), "ReadPartAsync");
        Check.Equal(null, await RawFiles.GetSizeAsync(Container, "a"), "Size of the blob of the cancelled upload.");
    }

    [StorageTheory]
    [InlineData(3)]
    [InlineData(20 * 1024 * 1024)]
    [Trait("Rule", "F-35")]
    public async Task ReplaceAsync_creates_a_blob_or_replaces_content_and_content_type(int size)
    {
        Check.Equal(5, await RawFiles.ReplaceAsync(Container, "a", Text("first"), "text/plain"), "A new blob.");
        var first = Check.NotNull(await RawFiles.ReadPartAsync(Container, "a", 0, 100, null), "The first version.");
        var content = new GeneratedStream(size);

        Check.Equal(size, await RawFiles.ReplaceAsync(Container, "a", content, "image/png"), "ReplaceAsync returns the size.");

        var blob = Assert.Single((await RawFiles.ListAsync(Container, "", 10, null)).Blobs);
        Check.Equal(((long)size, "image/png"), (blob.Size, blob.ContentType), "Size and content type of the new version.");
        var second = Check.NotNull(await RawFiles.ReadPartAsync(Container, "a", 0, 100, null), "The second version.");
        var expected = new byte[Math.Min(size, 100)];
        content.Fill(expected, 0);
        Check.Sequence(expected, second.Content.ToArray(), "Its content.");
        Assert.NotEqual(first.Version, second.Version);
    }

    [StorageTheory]
    [InlineData(5)]
    [InlineData(20 * 1024 * 1024)]
    [Trait("Rule", "F-35")]
    public async Task If_the_source_of_ReplaceAsync_throws_the_old_blob_stays(int position)
    {
        await RawFiles.ReplaceAsync(Container, "a", Text("first"), "text/plain");
        var error = new InvalidDataException("source broke");

        Assert.Same(error, await Check.Capture(() => RawFiles.ReplaceAsync(Container, "a", new GeneratedStream(30 * 1024 * 1024, failure: (position, error)), "image/png")));

        Check.Equal("first", await ReadAsync("a", 0, 100), "The old content.");
    }

    [StorageFact]
    [Trait("Rule", "F-35")]
    public async Task ReadPartAsync_gives_parts_of_one_version()
    {
        await RawFiles.ReplaceAsync(Container, "a", Text("0123456789"), "text/plain");
        await RawFiles.ReplaceAsync(Container, "empty", Text(""), "text/plain");

        var first = Check.NotNull(await RawFiles.ReadPartAsync(Container, "a", 0, 4, null), "The first part.");
        Check.Equal(("0123", 10L), (first.Content.ToString(), first.FileSize), "A part tells the size of the blob.");
        var last = Check.NotNull(await RawFiles.ReadPartAsync(Container, "a", 8, 5, first.Version), "The last part.");
        Check.Equal(("89", 10L, first.Version), (last.Content.ToString(), last.FileSize, last.Version), "Fewer bytes at the end.");
        var behind = Check.NotNull(await RawFiles.ReadPartAsync(Container, "a", 10, 5, first.Version), "Behind the end.");
        Check.Equal(("", 10L, first.Version), (behind.Content.ToString(), behind.FileSize, behind.Version), "Empty, not null.");
        var empty = Check.NotNull(await RawFiles.ReadPartAsync(Container, "empty", 0, 5, null), "An empty blob.");
        Check.Equal(("", 0L), (empty.Content.ToString(), empty.FileSize), "Empty, not null.");
        Check.Null(await RawFiles.ReadPartAsync(Container, "missing", 0, 5, null), "A missing blob.");

        await RawFiles.ReplaceAsync(Container, "a", Text("abcdefghij"), "text/plain");
        await Check.ThrowsAsync<IOException>(() => RawFiles.ReadPartAsync(Container, "a", 4, 4, first.Version), "Another version.");
        await Check.ThrowsAsync<IOException>(() => RawFiles.ReadPartAsync(Container, "a", 10, 4, first.Version), "Another version, behind the end.");
        await RawFiles.DeleteAsync(Container, "a");
        Check.Null(await RawFiles.ReadPartAsync(Container, "a", 4, 4, first.Version), "Deleted.");
    }

    [StorageFact]
    [Trait("Rule", "F-37")]
    public async Task CreateFileUrlAsync_gives_a_link_with_the_headers_of_the_blob_until_it_expires()
    {
        await RawFiles.ReplaceAsync(Container, "a", Text("x"), "image/png");
        var now = Env.Time.GetUtcNow();
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerSecond));

        var link = await RawFiles.CreateFileUrlAsync(Container, "a", now.AddHours(1), now.AddHours(-1));
        var response = await Env.GetLinkAsync(link);

        Check.Equal((200, "image/png", null), (response.Status, response.ContentType, response.ContentDisposition), "The response.");
        Check.Equal(link, await RawFiles.CreateFileUrlAsync(Container, "a", now.AddHours(1), now.AddHours(-1)), "The same arguments give the same link.");
        Check.Equal(403, (await Env.GetLinkAsync(await RawFiles.CreateFileUrlAsync(Container, "a", now.AddMinutes(-5), null))).Status, "An expired link.");
    }

    private static Dictionary<string, string> BlockBlob(string contentType) => new() { ["x-ms-blob-type"] = "BlockBlob", ["x-ms-blob-content-type"] = contentType };

    private async Task<string?> ReadAsync(string name, long offset, int count) => (await RawFiles.ReadRangeAsync(Container, name, offset, count))?.ToString();
}

public sealed class FileBackendConformanceTests_Fake() : FileBackendConformanceTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class FileBackendConformanceTests_Azurite() : FileBackendConformanceTests(new AzuriteEnvironment());
