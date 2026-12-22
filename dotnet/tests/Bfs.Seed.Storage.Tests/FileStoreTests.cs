using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-2 to F-6, F-12, F-15: files without records.</summary>
[Trait("Area", "Files")]
public abstract class FileStoreTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    private IFileStore Files => field ??= Host(_ => { }).Files;

    // F-2, F-3

    [StorageFact]
    [Trait("Rule", "F-2")]
    public async Task Upload_returns_what_was_stored()
    {
        var content = Encoding.UTF8.GetBytes("a;b\n1;ü\n");

        var file = await Files.UploadAsync(new MemoryStream(content), "text/csv; charset=utf-8", new FileUploadOptions("Liste.csv"));

        Check.Equal((8L + 1, "text/csv; charset=utf-8", "Liste.csv"), (file.Size, file.ContentType, file.FileName), "Size, content type and file name.");
        Check.Equal(Convert.ToHexStringLower(SHA256.HashData(content)), file.Sha256, "SHA-256 in lower-case hex.");
        Check.Equal(Time.GetUtcNow(), file.UploadedAt, "UploadedAt comes from TimeProvider.");
        Check.Sequence(content, await Files.ReadBytesAsync(file), "ReadBytesAsync.");
    }

    [StorageFact]
    [Trait("Rule", "F-2")]
    public async Task An_empty_file_is_valid()
    {
        var file = await Files.UploadAsync(Stream.Null, "application/octet-stream");

        Check.Equal((0L, "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", null), (file.Size, file.Sha256, file.FileName), "Size, SHA-256 and file name of an empty file.");
        Check.Equal(0, (await Files.ReadBytesAsync(file)).Length, "ReadBytesAsync.");
        await using var stream = await Files.OpenReadAsync(file);
        Check.Equal((0L, 0), (stream.Length, await stream.ReadAsync(new byte[10])), "Length and first read of the stream.");
    }

    [StorageFact]
    [Trait("Rule", "F-2")]
    public async Task Upload_starts_at_the_current_position_and_leaves_the_stream_open()
    {
        var source = new MemoryStream(Encoding.ASCII.GetBytes("skip content")) { Position = 5 };

        var file = await Files.UploadAsync(source, "text/plain");

        Check.Equal("content", await Files.ReadTextAsync(file), "Content from position 5 on.");
        Assert.True(source.CanRead, "The stream must stay open.");
    }

    [StorageTheory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("text")]
    [InlineData("/plain")]
    [InlineData("text/")]
    [InlineData("text plain")]
    [InlineData("text/plain\r\nX-Evil: 1")]
    [Trait("Rule", "F-2")]
    public async Task Invalid_content_types_are_rejected(string contentType)
    {
        await Check.ThrowsAsync<ArgumentException>(() => Files.UploadAsync(new MemoryStream([1]), contentType), $"UploadAsync with the content type '{contentType}'.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.CreateUploadAsync(contentType, TimeSpan.FromHours(1)), $"CreateUploadAsync with the content type '{contentType}'.");
    }

    [StorageTheory]
    [InlineData("application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData("application/ld+json")]
    [InlineData("text/plain; charset=utf-8")]
    [InlineData("multipart/mixed; boundary=\"a b\"; x=1")]
    [Trait("Rule", "F-2")]
    public async Task Valid_content_types_are_kept(string contentType) =>
        Check.Equal(contentType, (await Files.UploadAsync(new MemoryStream([1]), contentType)).ContentType, "ContentType of the reference.");

    [StorageFact]
    [Trait("Rule", "F-2")]
    public async Task MaxBytes_is_the_largest_size_allowed()
    {
        var file = await Files.UploadAsync(new GeneratedStream(1000), "text/plain", new FileUploadOptions(MaxBytes: 1000));
        Check.Equal(1000, file.Size, "1,000 bytes with MaxBytes 1,000.");

        var exception = await Check.ThrowsAsync<FileTooLargeException>(() => Files.UploadAsync(new GeneratedStream(1001), "text/plain", new FileUploadOptions(MaxBytes: 1000)), "1,001 bytes with MaxBytes 1,000.");

        Check.Equal(1000, exception.MaxBytes, "MaxBytes of the exception.");
    }

    [StorageFact]
    [Trait("Rule", "F-3")]
    public async Task Every_upload_has_a_new_name_that_tells_nothing()
    {
        string[] fileNames = ["geheim.txt", "geheim.txt", "../../etc/passwd", "a/b\\c:d*?.txt", "ü😀\"'\r\n.txt", new string('x', 2000), " "];
        var files = new List<FileRef>();
        foreach (var fileName in fileNames)
        {
            files.Add(await Files.UploadAsync(new MemoryStream([1]), "text/plain", new FileUploadOptions(fileName)));
        }

        Check.Sequence(fileNames, files.Select(f => f.FileName), "File names are kept as given.");
        Check.Equal(files.Count, files.Select(f => f.Name).Distinct().Count(), "Names are unique, also for equal content and file name.");
        Assert.All(files, f => Assert.False(f.Name.Contains("geheim", StringComparison.OrdinalIgnoreCase) || f.Name.Contains("passwd", StringComparison.Ordinal), $"The name is derived from the file name: {f.Name}"));
        Assert.All(files, f => Assert.True(f.Name.Length >= 20, $"A name must be unguessable, {f.Name} is too short for that."));
        foreach (var file in files)
        {
            Check.Equal(1, (await Files.ReadBytesAsync(file)).Length, $"Reading the file with the name {file.FileName}.");
        }
    }

    [StorageFact]
    [Trait("Rule", "F-2")]
    public async Task Text_is_stored_as_UTF8_without_BOM_and_read_without_one()
    {
        var file = await Files.UploadTextAsync("Grüße 😀");

        Check.Sequence(new UTF8Encoding(false).GetBytes("Grüße 😀"), await Files.ReadBytesAsync(file), "Bytes of the file: UTF-8 without BOM.");
        Check.Equal("Grüße 😀", await Files.ReadTextAsync(file), "ReadTextAsync.");
        var type = MediaTypeHeaderValue.Parse(file.ContentType);
        Check.Equal(("text/plain", "utf-8"), (type.MediaType, type.CharSet?.Trim('"').ToLowerInvariant()), $"Content type with the charset: {file.ContentType}");
        Check.Equal("text/csv", MediaTypeHeaderValue.Parse((await Files.UploadTextAsync("a;b", "text/csv", new FileUploadOptions("a.csv"))).ContentType).MediaType, "Content type given by the caller.");
        var withBom = await Files.UploadAsync(new MemoryStream([0xEF, 0xBB, 0xBF, (byte)'a']), "text/plain");
        Check.Equal("a", await Files.ReadTextAsync(withBom), "ReadTextAsync of a file with a BOM.");
        Check.Equal("", await Files.ReadTextAsync(await Files.UploadTextAsync("")), "An empty text.");
    }

    // F-4

    [StorageFact]
    [Trait("Rule", "F-4")]
    public async Task The_stream_reads_and_seeks_but_does_not_write()
    {
        var source = new GeneratedStream(100_000);
        var file = await Files.UploadAsync(source, "application/octet-stream");
        await using var stream = await Files.OpenReadAsync(file);

        Check.Equal((true, true, false, 100_000L, 0L), (stream.CanRead, stream.CanSeek, stream.CanWrite, stream.Length, stream.Position), "CanRead, CanSeek, CanWrite, Length and Position.");
        await ExpectAsync(0, 10, "from the start");
        stream.Position = 50_000;
        await ExpectAsync(50_000, 1000, "after setting Position");
        Check.Equal(51_500, stream.Seek(500, SeekOrigin.Current), "Seek from the current position.");
        await ExpectAsync(51_500, 10, "after Seek from the current position");
        stream.Seek(-20, SeekOrigin.End);
        await ExpectAsync(99_980, 20, "the last 20 bytes");
        Check.Equal(0, await stream.ReadAsync(new byte[10]), "A read at the end.");
        Check.Equal(200_000, stream.Seek(200_000, SeekOrigin.Begin), "Seek behind the end is allowed.");
        Check.Equal(0, await stream.ReadAsync(new byte[10]), "A read behind the end.");
        stream.Position = 10;
        var synchronous = new byte[10];
        stream.ReadExactly(synchronous);
        var expected = new byte[10];
        source.Fill(expected, 10);
        Check.Sequence(expected, synchronous, "A synchronous read at 10.");
        Check.Throws<NotSupportedException>(() => stream.Write([1]), "Write.");
        Check.Throws<NotSupportedException>(() => stream.SetLength(1), "SetLength.");

        async Task ExpectAsync(long position, int count, string what)
        {
            var (want, got) = (new byte[count], new byte[count]);
            source.Fill(want, position);
            await stream.ReadExactlyAsync(got);
            Check.Sequence(want, got, $"Read of {count} bytes {what}.");
            Check.Equal(position + count, stream.Position, $"Position after the read {what}.");
        }
    }

    [StorageFact]
    [Trait("Rule", "F-4")]
    public async Task A_missing_file_throws_when_it_is_opened()
    {
        var file = await Files.UploadTextAsync("x");
        Check.Equal(true, await Files.DeleteAsync(file), "DeleteAsync of a file that belongs to no record.");

        await Check.ThrowsAsync<FileNotFoundException>(() => Files.OpenReadAsync(file), "OpenReadAsync of a deleted file.");
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.ReadBytesAsync(file), "ReadBytesAsync of a deleted file.");
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.ReadTextAsync(file), "ReadTextAsync of a deleted file.");
        Check.Equal(false, await Files.DeleteAsync(file), "DeleteAsync of a missing file.");
    }

    // F-5

    [StorageFact]
    [Trait("Rule", "F-5")]
    public async Task Lifetimes_must_be_positive_and_at_most_7_days()
    {
        var file = await Files.UploadTextAsync("x");
        foreach (var validFor in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromDays(7) + TimeSpan.FromSeconds(1), TimeSpan.MaxValue })
        {
            await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.GetReadUrlAsync(file, validFor), $"GetReadUrlAsync for {validFor}.");
            await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.CreateUploadAsync("text/plain", validFor), $"CreateUploadAsync for {validFor}.");
        }

        Assert.True((await Env.GetLinkAsync(await Files.GetReadUrlAsync(file, TimeSpan.FromDays(7)))).IsSuccess, "Seven days are allowed.");
        Check.Equal(Time.GetUtcNow().AddDays(7), (await Files.CreateUploadAsync("text/plain", TimeSpan.FromDays(7))).ExpiresAt, "ExpiresAt of a ticket for seven days.");
    }

    [StorageFact]
    [Trait("Rule", "F-5")]
    public async Task A_read_link_shows_the_file_until_it_expires()
    {
        var file = await Files.UploadTextAsync("hällo", "text/html");

        var response = await Env.GetLinkAsync(await Files.GetReadUrlAsync(file, TimeSpan.FromMinutes(10)));

        Check.Equal((200, "hällo", file.ContentType), (response.Status, Encoding.UTF8.GetString(response.Body), response.ContentType), "Status, body and content type.");
        Assert.True(response.ContentDisposition?.StartsWith("attachment", StringComparison.OrdinalIgnoreCase) != true, $"Without asDownload browsers must show the file, not save it: {response.ContentDisposition}");
        var changed = await Env.GetLinkAsync(await Files.GetReadUrlAsync(file with { ContentType = "image/png" }, TimeSpan.FromMinutes(10)));
        Check.Equal("image/png", changed.ContentType, "The link answers with the content type of the reference.");

        // The service checks the expiry with its own clock, so this part needs the fake; an expired link on Azurite is in the conformance suite.
        if (Env is FakeEnvironment)
        {
            var link = await Files.GetReadUrlAsync(file, TimeSpan.FromMinutes(10));
            Time.Advance(TimeSpan.FromMinutes(9));
            Check.Equal(200, (await Env.GetLinkAsync(link)).Status, "After 9 of 10 minutes.");
            Time.Advance(TimeSpan.FromMinutes(2));
            Check.Equal(403, (await Env.GetLinkAsync(link)).Status, "After 11 of 10 minutes.");
        }
    }

    [StorageTheory]
    [InlineData("report.pdf")]
    [InlineData("a \"b\" c.txt")]
    [InlineData("Übersicht 😀 €.csv")]
    [InlineData("a;b=c, d%20e'f.txt")]
    [InlineData("back\\slash.txt")]
    [InlineData("line\r\nX-Evil: 1.txt")]
    [InlineData(null)]
    [Trait("Rule", "F-5")]
    public async Task A_download_link_carries_the_file_name(string? fileName)
    {
        var file = await Files.UploadAsync(new MemoryStream([1]), "text/plain", new FileUploadOptions(fileName));

        var response = await Env.GetLinkAsync(await Files.GetReadUrlAsync(file, TimeSpan.FromMinutes(10), asDownload: true));

        Check.Equal(200, response.Status, "Status of the GET.");
        var header = Check.NotNull(response.ContentDisposition, "The response must have a Content-Disposition.");
        Assert.True(header.All(c => c is >= ' ' and <= '~'), $"A header is ASCII without line breaks: {header}");
        Assert.True(ContentDispositionHeaderValue.TryParse(header, out var parsed), $"The header must be valid: {header}");
        Check.Equal("attachment", parsed!.DispositionType, $"Disposition type of: {header}");
        if (fileName is not null && !fileName.Contains('\n'))
        {
            Check.Equal(fileName, parsed.FileNameStar ?? parsed.FileName?.Trim('"').Replace("\\\"", "\""), $"File name in the header: {header}");
        }
    }

    [StorageFact]
    [Trait("Rule", "F-5")]
    public async Task A_link_is_created_without_checking_the_file()
    {
        var file = await Files.UploadTextAsync("x");
        await Files.DeleteAsync(file);

        Check.Equal(404, (await Env.GetLinkAsync(await Files.GetReadUrlAsync(file, TimeSpan.FromMinutes(1)))).Status, "Creating the link works, using it gives 404.");
    }

    // F-6, F-12

    [StorageFact]
    [Trait("Rule", "F-6")]
    public async Task A_client_uploads_directly_and_the_app_completes_it()
    {
        var ticket = await Files.CreateUploadAsync("text/csv; charset=utf-8", TimeSpan.FromMinutes(10), new FileUploadOptions("Liste ü.csv", MaxBytes: 5));
        Check.Equal(("BlockBlob", "text/csv; charset=utf-8"), (ticket.Headers.GetValueOrDefault("x-ms-blob-type"), ticket.Headers.GetValueOrDefault("x-ms-blob-content-type")), "Headers of the ticket.");
        Check.Equal(Time.GetUtcNow().AddMinutes(10), ticket.ExpiresAt, "ExpiresAt of the ticket.");
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(ticket.UploadId), "Nothing was uploaded yet.");

        var put = await Env.PutLinkAsync(ticket.Url, ticket.Headers, "a;b;c"u8.ToArray());
        Assert.True(put.IsSuccess, $"PUT with the headers of the ticket: {put.Status} {Encoding.UTF8.GetString(put.Body)}");
        var file = await Files.CompleteUploadAsync(ticket.UploadId);

        Check.Equal((5L, "text/csv; charset=utf-8", "Liste ü.csv", null), (file.Size, file.ContentType, file.FileName, file.Sha256), "Size, content type, file name and SHA-256 of the reference.");
        Check.Equal("a;b;c", await Files.ReadTextAsync(file), "Content.");
        Time.Advance(TimeSpan.FromMinutes(1));
        Check.Equal(file, await Files.CompleteUploadAsync(ticket.UploadId), "CompleteUploadAsync a minute later: a repeated call returns an equal reference while the file belongs to no record (F-6).");
        Assert.False((await Env.GetLinkAsync(ticket.Url)).IsSuccess, "The upload link must not read the file.");
        Assert.False((await Env.PutLinkAsync(ticket.Url, ticket.Headers, "evil"u8.ToArray())).IsSuccess, "The upload link must not overwrite the file.");
        Check.Equal("a;b;c", await Files.ReadTextAsync(file), "Content after the attempt to overwrite it.");
    }

    [StorageFact]
    [Trait("Rule", "F-6")]
    public async Task A_direct_upload_over_MaxBytes_is_deleted()
    {
        var ticket = await Files.CreateUploadAsync("text/plain", TimeSpan.FromMinutes(10), new FileUploadOptions(MaxBytes: 5));
        await Env.PutLinkAsync(ticket.Url, ticket.Headers, "123456"u8.ToArray());

        var exception = await Check.ThrowsAsync<FileTooLargeException>(() => Files.CompleteUploadAsync(ticket.UploadId), "6 bytes with MaxBytes 5.");

        Check.Equal(5, exception.MaxBytes, "MaxBytes of the exception.");
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(ticket.UploadId), "The file was deleted.");
    }

    [StorageTheory]
    [InlineData("unknown")]
    [InlineData("../a/b#?ü")]
    [InlineData("~")]
    [Trait("Rule", "F-6")]
    public async Task An_unknown_upload_is_a_FileNotFoundException(string uploadId) =>
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(uploadId), $"CompleteUploadAsync of the unknown upload '{uploadId}'.");

    [StorageFact]
    [Trait("Rule", "F-6")]
    [Trait("Rule", "F-12")]
    public async Task A_direct_upload_can_be_completed_after_its_link_expired_until_the_grace_period_after_that_ends()
    {
        var ticket = await Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(2));
        await Env.PutLinkAsync(ticket.Url, ticket.Headers, [1]);
        Time.Advance(Grace + TimeSpan.FromHours(1));

        Check.Equal(0, await Files.CleanupAsync(), "Files deleted by cleanup. The upload was prepared 25 hours ago, but its link expired 23 hours ago, and the age of a direct upload counts from there (F-12).");
        var file = await Files.CompleteUploadAsync(ticket.UploadId);
        Check.Equal(1, file.Size, "The upload can still be completed, although its link has expired (F-6).");
        Check.Equal(0, await Files.CleanupAsync(), "Files deleted by cleanup right after the upload was completed, 23 hours after its link expired.");
        Check.Equal(file, await Files.CompleteUploadAsync(ticket.UploadId), "A repeated CompleteUploadAsync returns an equal reference (F-6).");
        Time.Advance(TimeSpan.FromHours(2));

        Check.Equal(1, await Files.CleanupAsync(), "Files deleted by cleanup 25 hours after the link expired and two hours after the upload was completed: the file belongs to no record, and the age of a direct upload counts from the expiry of its URL (F-12), which completing it does not change.");
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.OpenReadAsync(file), "The file is gone.");
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(ticket.UploadId), "The upload is gone.");
    }

    [StorageFact]
    [Trait("Rule", "F-12")]
    [Trait("Rule", "F-2")]
    public async Task The_age_of_a_file_counts_from_the_end_of_its_upload()
    {
        var source = new PausingStream("slow content"u8.ToArray(), () => Time.Advance(Grace + TimeSpan.FromHours(1)));

        var file = await Files.UploadAsync(source, "text/plain");

        Check.Equal(Time.GetUtcNow(), file.UploadedAt, "UploadedAt of an upload during which 25 hours passed (the source paused after half of its 12 bytes): when the upload completed.");
        Check.Equal(0, await Files.CleanupAsync(), "Files deleted by cleanup right after an upload that took 25 hours: the age counts from the end of the upload (F-12), not from its start.");
        Time.Advance(Grace - TimeSpan.FromHours(1));
        Check.Equal(0, await Files.CleanupAsync(), "Files deleted by cleanup 23 hours after the end of an upload that took 25 hours.");
        Check.Equal("slow content", await Files.ReadTextAsync(file), "Content of the file.");
        Time.Advance(TimeSpan.FromHours(2));
        Check.Equal(1, await Files.CleanupAsync(), "Files deleted by cleanup 25 hours after the end of the upload: the file belongs to no record.");
    }

    [StorageFact]
    [Trait("Rule", "F-11")]
    public async Task Cleanup_deletes_files_older_than_the_grace_period()
    {
        var old = await Files.UploadTextAsync("old");
        Time.Advance(TimeSpan.FromHours(2));
        var young = await Files.UploadTextAsync("young");
        Time.Advance(Grace - TimeSpan.FromHours(1));

        Check.Equal(1, await Files.CleanupAsync(), "Files deleted: one is an hour older than the grace period, one an hour younger.");

        await Check.ThrowsAsync<FileNotFoundException>(() => Files.OpenReadAsync(old), "The old file.");
        Check.Equal("young", await Files.ReadTextAsync(young), "The young file.");
        Check.Equal(0, await Files.CleanupAsync(), "A second cleanup has nothing to do.");
    }

    [StorageFact]
    [Trait("Rule", "F-11")]
    public async Task FileGracePeriod_can_be_configured()
    {
        var files = Host(_ => { }, o => o.FileGracePeriod = TimeSpan.FromMinutes(5)).Files;
        await files.UploadTextAsync("x");

        Time.Advance(TimeSpan.FromMinutes(4));
        Check.Equal(0, await files.CleanupAsync(), "Files deleted after 4 of 5 minutes.");
        Time.Advance(TimeSpan.FromMinutes(2));
        Check.Equal(1, await files.CleanupAsync(), "Files deleted after 6 of 5 minutes.");
    }

    /// <summary>A source that is not seekable and pauses once, after half of its content: <paramref name="pause"/> runs then.</summary>
    private sealed class PausingStream(byte[] content, Action pause) : Stream
    {
        private int position;
        private bool paused;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var half = content.Length / 2;
            if (position == half && !paused)
            {
                paused = true;
                pause();
            }

            var end = position < half ? half : content.Length;
            var read = Math.Min(count, end - position);
            content.AsSpan(position, read).CopyTo(buffer.AsSpan(offset));
            position += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public sealed class FileStoreTests_Fake() : FileStoreTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class FileStoreTests_Azurite() : FileStoreTests(new AzuriteEnvironment());

/// <summary>SPEC F-1, F-2, F-4: how content is read and what remains after a failure. Needs the fake.</summary>
[Trait("Area", "Files")]
public sealed class FileStreamingTests() : FakeStorageTest
{
    private const int Part = 8 * 1024 * 1024;
    private const long Large = (64L * 1024 * 1024) + 12_345;

    [StorageFact]
    [Trait("Rule", "F-1")]
    [Trait("Rule", "F-2")]
    public async Task A_large_upload_is_passed_on_in_parts()
    {
        var host = Host(_ => { });
        var source = new GeneratedStream(Large);
        var readAtStart = 0L;
        var furthestAhead = 0L;
        host.Fake.RunBefore(c => c.Kind == CallKind.FileUpload, () =>
        {
            readAtStart = source.BytesRead;
            return Task.CompletedTask;
        });
        ((FakeFileBackend)host.Connection.Files).PartReceived = received => furthestAhead = Math.Max(furthestAhead, source.BytesRead - received);

        var file = await host.Files.UploadAsync(source, "video/mp4");

        Check.Equal((Large, source.Sha256()), (file.Size, file.Sha256), "Size and SHA-256 of 64 MiB from a stream that is not seekable.");
        Assert.True(source.LargestRead <= Part, $"The source was asked for {source.LargestRead:N0} bytes at once, a part has at most 8 MiB.");
        Assert.True(readAtStart <= Part, $"{readAtStart:N0} bytes were read before the upload started, so the content was held in memory.");
        Assert.True(furthestAhead <= Part, $"The source was read {furthestAhead:N0} bytes further than the backend had received; at most 8 MiB may be in memory.");
        Assert.True(source.CanRead, "The source must stay open.");
    }

    [StorageFact]
    [Trait("Rule", "F-1")]
    [Trait("Rule", "F-4")]
    public async Task A_large_file_is_read_in_parts_and_only_from_where_it_is_read()
    {
        var host = Host(_ => { });
        var source = new GeneratedStream(Large);
        var file = await host.Files.UploadAsync(source, "video/mp4");
        host.Fake.ClearLog();

        await using var stream = await host.Files.OpenReadAsync(file);
        stream.Seek(-1000, SeekOrigin.End);
        stream.Position = 40_000_000;
        Check.Equal(0, Reads(host).Count(), $"Opening and seeking must load nothing. Calls:\n{host.Fake.Log}");
        await stream.ReadExactlyAsync(new byte[100]);

        Assert.True(Reads(host).All(c => c.Offset is >= 40_000_000 and < 40_000_000 + Part), $"A read at 40,000,000 loads only from there. Calls:\n{host.Fake.Log}");
        stream.Position = 0;
        var buffer = new byte[1_000_000];
        var expected = new byte[buffer.Length];
        for (long position = 0; position < Large; position += buffer.Length)
        {
            var count = (int)Math.Min(buffer.Length, Large - position);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, count));
            source.Fill(expected.AsSpan(0, count), position);
            Assert.True(buffer.AsSpan(0, count).SequenceEqual(expected.AsSpan(0, count)), $"Wrong content between {position:N0} and {position + count:N0}.");
        }

        Assert.True(Reads(host).Max(c => c.Count) <= Part, $"Reads of at most 8 MiB. Largest: {Reads(host).Max(c => c.Count):N0}");
    }

    [StorageTheory]
    [InlineData("MaxBytes")]
    [InlineData("source")]
    [InlineData("backend")]
    [InlineData("cancellation")]
    [Trait("Rule", "F-2")]
    public async Task A_failed_upload_leaves_no_file_and_passes_the_reason_on(string what)
    {
        var host = Host(_ => { });
        var error = new InvalidDataException("mine");
        using var cancellation = new CancellationTokenSource();
        var source = new GeneratedStream(Large, failure: what == "source" ? (20_000_000, error) : null);
        if (what == "backend")
        {
            host.Fake.FailBefore(c => c.Kind == CallKind.FileUpload, error);
        }

        if (what == "cancellation")
        {
            ((FakeFileBackend)host.Connection.Files).PartReceived = received =>
            {
                if (received > 20_000_000)
                {
                    cancellation.Cancel();
                }
            };
        }

        var exception = await Check.ThrowsAsync<Exception>(() => host.Files.UploadAsync(source, "video/mp4", new FileUploadOptions(MaxBytes: what == "MaxBytes" ? 20_000_000 : null), cancellation.Token), $"The upload fails: {what}.");

        Assert.True(what switch { "MaxBytes" => exception is FileTooLargeException, "cancellation" => exception is OperationCanceledException, _ => ReferenceEquals(exception, error) }, $"The exception must be that of the reason ({what}), but was {exception}");
        Check.Sequence([], FileStorage.Names(Env.FilesContainer), "No file may remain.");
        Assert.True(source.BytesRead <= 20_000_000 + Part, $"The source must not be read much beyond the limit of 20,000,000 bytes, but was read to {source.BytesRead:N0}.");
        Time.Advance(TimeSpan.FromDays(2));
        Check.Equal(0, await host.Files.CleanupAsync(), "Cleanup finds no file to delete.");
    }

    [StorageFact]
    [Trait("Rule", "F-11")]
    public async Task A_link_that_outlives_the_grace_period_leaves_no_file_behind_for_good()
    {
        var files = Host(_ => { }).Files;
        var ticket = await files.CreateUploadAsync("text/plain", TimeSpan.FromDays(3));
        Time.Advance(TimeSpan.FromDays(2));
        await files.CleanupAsync();

        // The grace period of a day is over, but the link still works.
        await Env.PutLinkAsync(ticket.Url, ticket.Headers, [1]);
        Time.Advance(TimeSpan.FromDays(10));
        await files.CleanupAsync();

        Check.Sequence([], FileStorage.Names(Env.FilesContainer), "The file uploaded after the first cleanup, but before the link expired, belongs to no record and must be deleted in the end.");
    }

    private static IEnumerable<BackendCall> Reads(TestHost host) => host.Fake.Calls.Where(c => c.Kind == CallKind.FileRead);
}
