using System.Security.Cryptography;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-16 to F-19: formats, dimensions and lengths.</summary>
[Trait("Area", "Media")]
public abstract class MediaTests(StorageEnvironment environment) : StorageTest(environment)
{
    public sealed record ImageCase(byte[] Content, string ContentType, int Width, int Height);

    public sealed record VideoCase(byte[] Content, string ContentType, int? Width, int? Height, double? Seconds);

    private static readonly MediaFiles.Video Plain = new();

    internal static readonly Dictionary<string, ImageCase> Images = CreateImages();

    internal static readonly Dictionary<string, VideoCase> Videos = new()
    {
        ["MP4, moov first"] = new(MediaFiles.Mp4(Plain), "video/mp4", 1920, 1080, 41.5),
        ["MP4, moov last"] = new(MediaFiles.Mp4(Plain with { MoovLast = true }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, brand mp42"] = new(MediaFiles.Mp4(Plain with { Brand = "mp42", AudioFirst = false }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, 64-bit box sizes"] = new(MediaFiles.Mp4(Plain with { LargeSizes = true }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, 64-bit box sizes, moov last"] = new(MediaFiles.Mp4(Plain with { LargeSizes = true, MoovLast = true }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, version 1 headers"] = new(MediaFiles.Mp4(Plain with { Version1 = true }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, version 1 headers, over 2^32 units"] = new(MediaFiles.Mp4(Plain with { Version1 = true, Timescale = 1_000_000, Duration = 7_200_250_000 }), "video/mp4", 1920, 1080, 7200.25),
        ["MP4, rotated by 90 degrees"] = new(MediaFiles.Mp4(Plain with { Rotation = 90 }), "video/mp4", 1080, 1920, 41.5),
        ["MP4, rotated by 180 degrees"] = new(MediaFiles.Mp4(Plain with { Rotation = 180 }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, rotated by 270 degrees, version 1"] = new(MediaFiles.Mp4(Plain with { Rotation = 270, Version1 = true }), "video/mp4", 1080, 1920, 41.5),
        ["MP4, two video tracks after audio"] = new(MediaFiles.Mp4(Plain with { SecondVideo = true }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, mdat to the end of the file"] = new(MediaFiles.Mp4(Plain with { LastSizeZero = true }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, moov to the end of the file"] = new(MediaFiles.Mp4(Plain with { LastSizeZero = true, MoovLast = true }), "video/mp4", 1920, 1080, 41.5),
        ["MOV, moov last, rotated"] = new(MediaFiles.Mp4(Plain with { Brand = "qt  ", MoovLast = true, Rotation = 90 }), "video/quicktime", 1080, 1920, 41.5),
        ["MOV, moov first"] = new(MediaFiles.Mp4(Plain with { Brand = "qt  ", Timescale = 30_000, Duration = 30_030 }), "video/quicktime", 1920, 1080, 1.001),
        ["MP4, width and height zero"] = new(MediaFiles.Mp4(Plain with { Width = 0, Height = 0 }), "video/mp4", null, null, 41.5),
        ["MP4, duration zero"] = new(MediaFiles.Mp4(Plain with { Duration = 0 }), "video/mp4", 1920, 1080, null),
        ["MP4, duration of all one bits"] = new(MediaFiles.Mp4(Plain with { Duration = uint.MaxValue }), "video/mp4", 1920, 1080, null),
        ["MP4, version 1 headers, duration of all one bits"] = new(MediaFiles.Mp4(Plain with { Version1 = true, Duration = -1, MoovLast = true }), "video/mp4", 1920, 1080, null),
        ["MP4, tracks with another duration and time scale than the movie, whose duration counts"] = new(MediaFiles.Mp4(Plain with { TrackDuration = 12_000 }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, tracks with another duration, version 1 headers, moov last"] = new(MediaFiles.Mp4(Plain with { TrackDuration = 99_000, Version1 = true, MoovLast = true }), "video/mp4", 1920, 1080, 41.5),
        ["MP4, time scale zero"] = new(MediaFiles.Mp4(Plain with { Timescale = 0 }), "video/mp4", 1920, 1080, null),
        ["MOV, time scale zero, version 1 headers"] = new(MediaFiles.Mp4(Plain with { Brand = "qt  ", Timescale = 0, Version1 = true }), "video/quicktime", 1920, 1080, null),
        ["MOV, duration zero"] = new(MediaFiles.Mp4(Plain with { Brand = "qt  ", Duration = 0 }), "video/quicktime", 1920, 1080, null),
        ["WebM"] = new(MediaFiles.WebM(), "video/webm", null, null, null),
    };

    public static TheoryData<string> ImageNames => [.. Images.Keys];

    public static TheoryData<string> VideoNames => [.. Videos.Keys];

    private IFileStore Files => field ??= Host(_ => { }).Files;

    private static Dictionary<string, ImageCase> CreateImages()
    {
        var images = new Dictionary<string, ImageCase>
        {
            ["PNG"] = new(MediaFiles.Png(640, 480), "image/png", 640, 480),
            ["PNG, large"] = new(MediaFiles.Png(70_000, 3), "image/png", 70_000, 3),
            ["PNG with EXIF orientation 6, which is ignored"] = new(MediaFiles.Png(640, 480, exifOrientation: 6), "image/png", 640, 480),
            ["GIF 89a"] = new(MediaFiles.Gif(300, 1), "image/gif", 300, 1),
            ["GIF 87a"] = new(MediaFiles.Gif(5, 600, "87a"), "image/gif", 5, 600),
            ["WebP, lossy"] = new(MediaFiles.WebPLossy(640, 481), "image/webp", 640, 481),
            ["WebP, lossless"] = new(MediaFiles.WebPLossless(16_383, 257), "image/webp", 16_383, 257),
            ["WebP, extended"] = new(MediaFiles.WebPExtended(70_000, 300), "image/webp", 70_000, 300),
            ["WebP, extended, with EXIF orientation 6, which is ignored"] = new(MediaFiles.WebPExtended(640, 480, exifOrientation: 6), "image/webp", 640, 480),
            ["JPEG, baseline"] = new(MediaFiles.Jpeg(640, 480), "image/jpeg", 640, 480),
            ["JPEG, progressive"] = new(MediaFiles.Jpeg(640, 480, startOfFrame: 0xC2), "image/jpeg", 640, 480),
            ["JPEG, fill bytes before markers"] = new(MediaFiles.Jpeg(640, 480, fillBytes: 3), "image/jpeg", 640, 480),
            ["JPEG, 200 KB of metadata before the frame header"] = new(MediaFiles.Jpeg(640, 480, orientation: 6, metadataSegments: 3), "image/jpeg", 480, 640),
            ["JPEG, 10 MB of metadata before the frame header"] = new(MediaFiles.Jpeg(640, 480, metadataSegments: 160), "image/jpeg", 640, 480),
        };
        for (var orientation = 1; orientation <= 8; orientation++)
        {
            foreach (var littleEndian in new[] { false, true })
            {
                var (width, height) = orientation >= 5 ? (480, 640) : (640, 480);
                images.Add($"JPEG, EXIF orientation {orientation}, {(littleEndian ? "little" : "big")} endian", new(MediaFiles.Jpeg(640, 480, orientation, littleEndian), "image/jpeg", width, height));
            }
        }

        return images;
    }

    [StorageTheory, MemberData(nameof(ImageNames))]
    [Trait("Rule", "F-16")]
    [Trait("Rule", "F-18")]
    public async Task UploadImage_finds_format_and_displayed_size(string name)
    {
        var image = Images[name];

        var file = await Files.UploadImageAsync(new GeneratedStream(image.Content.Length, image.Content), new FileUploadOptions("wrong.txt"));

        Check.Equal((image.ContentType, image.Width, image.Height), (file.ContentType, file.Width, file.Height), $"{name}: content type, width and height as displayed.");
        Check.Equal((image.Content.LongLength, "wrong.txt", Convert.ToHexStringLower(SHA256.HashData(image.Content)), Time.GetUtcNow()), (file.Size, file.FileName, file.Sha256, file.UploadedAt), $"{name}: size, file name, SHA-256 and time.");
        Assert.True((await Files.ReadBytesAsync(file)).AsSpan().SequenceEqual(image.Content), $"{name}: the stored content must be that of the source.");
    }

    [StorageTheory, MemberData(nameof(VideoNames))]
    [Trait("Rule", "F-17")]
    [Trait("Rule", "F-18")]
    public async Task UploadVideo_finds_format_displayed_size_and_length(string name)
    {
        var video = Videos[name];

        var file = await Files.UploadVideoAsync(new GeneratedStream(video.Content.Length, video.Content), new FileUploadOptions("a.bin"));

        Check.Equal((video.ContentType, video.Width, video.Height), (file.ContentType, file.Width, file.Height), $"{name}: content type, width and height as displayed.");
        AssertDuration(name, video, file);
        Check.Equal((video.Content.LongLength, "a.bin", Convert.ToHexStringLower(SHA256.HashData(video.Content))), (file.Size, file.FileName, file.Sha256), $"{name}: size, file name and SHA-256.");
        Assert.True((await Files.ReadBytesAsync(file)).AsSpan().SequenceEqual(video.Content), $"{name}: the stored content must be that of the source.");
    }

    [StorageTheory, MemberData(nameof(ImageNames))]
    [Trait("Rule", "F-16")]
    [Trait("Rule", "F-19")]
    public async Task AsImage_changes_only_the_content_type(string name)
    {
        var image = Images[name];
        var file = await Files.UploadAsync(new MemoryStream(image.Content), "application/octet-stream", new FileUploadOptions("a.bin"));
        Time.Advance(TimeSpan.FromMinutes(5));

        var result = await Files.AsImageAsync(file);

        Check.Equal((image.ContentType, image.Width, image.Height), (result.ContentType, result.Width, result.Height), $"{name}: content type, width and height as displayed.");
        Check.Equal((file.Name, file.Size, file.FileName, file.Sha256, file.UploadedAt), (result.Name, result.Size, result.FileName, result.Sha256, result.UploadedAt), $"{name}: the other values of the reference.");
    }

    [StorageTheory, MemberData(nameof(VideoNames))]
    [Trait("Rule", "F-17")]
    [Trait("Rule", "F-19")]
    public async Task AsVideo_changes_only_the_content_type(string name)
    {
        var video = Videos[name];
        var ticket = await Files.CreateUploadAsync("text/plain", TimeSpan.FromMinutes(5), new FileUploadOptions("a.bin"));
        Assert.True((await Env.PutLinkAsync(ticket.Url, ticket.Headers, video.Content)).IsSuccess, "The direct upload must succeed.");
        var file = await Files.CompleteUploadAsync(ticket.UploadId);

        var result = await Files.AsVideoAsync(file);

        Check.Equal((video.ContentType, video.Width, video.Height), (result.ContentType, result.Width, result.Height), $"{name}: content type, width and height as displayed.");
        AssertDuration(name, video, result);
        Check.Equal((file.Name, file.Size, file.FileName, null, file.UploadedAt), (result.Name, result.Size, result.FileName, result.Sha256, result.UploadedAt), $"{name}: the other values of the reference of a direct upload.");
    }

    [StorageFact]
    [Trait("Rule", "F-16")]
    [Trait("Rule", "F-17")]
    public async Task Other_content_is_unsupported_and_only_an_existing_file_is_kept()
    {
        var other = new Dictionary<string, byte[]>
        {
            ["nothing"] = [],
            ["text"] = "Just a text, long enough to hold any header that could be in here."u8.ToArray(),
            ["PDF"] = "%PDF-1.7 and so on, long enough to hold any header that could be there"u8.ToArray(),
            ["SVG"] = "<svg xmlns='http://www.w3.org/2000/svg' width='10' height='10'></svg>"u8.ToArray(),
            ["BMP"] = [(byte)'B', (byte)'M', .. new byte[100]],
            ["WAV, in RIFF like WebP"] = [.. "RIFF"u8, 60, 0, 0, 0, .. "WAVEfmt "u8, .. new byte[60]],
            ["HEIC, in boxes like MP4"] = [.. MediaFiles.Box("ftyp", [.. "heic"u8, 0, 0, 0, 0, .. "mif1heic"u8]), .. MediaFiles.Box("meta", new byte[50])],
            ["zeros"] = new byte[5000],
            ["MP4 with an audio track only"] = MediaFiles.Mp4(Plain with { VideoTrack = false }),
            ["MP4 that does not start with ftyp"] = MediaFiles.Mp4(Plain with { FileType = false }),
            ["MOV that does not start with ftyp, moov last"] = MediaFiles.Mp4(Plain with { Brand = "qt  ", FileType = false, MoovLast = true }),
        };

        foreach (var (name, content) in other.Append(new("a video", MediaFiles.Mp4(Plain))))
        {
            await RejectedAsync(name, content, true);
        }

        foreach (var (name, content) in other.Append(new("an image", MediaFiles.Png(5, 5))).Append(new("Matroska, in EBML like WebM", MediaFiles.WebM("matroska"))))
        {
            await RejectedAsync(name, content, false);
        }

        async Task RejectedAsync(string name, byte[] content, bool image)
        {
            var file = await Files.UploadAsync(new MemoryStream(content), "image/png");
            var what = $"{(image ? "Image" : "Video")} from {name}";
            await Check.ThrowsAsync<UnsupportedMediaException>(() => image ? Files.UploadImageAsync(new MemoryStream(content)) : Files.UploadVideoAsync(new MemoryStream(content)), $"{what}: upload.");
            await Check.ThrowsAsync<UnsupportedMediaException>(() => image ? Files.AsImageAsync(file) : Files.AsVideoAsync(file), $"{what}: existing file.");
            Check.Equal(content.Length, (await Files.ReadBytesAsync(file)).Length, $"{what}: the existing file is kept.");
        }
    }

    public static TheoryData<string> ImagesWithoutSize => new()
    {
        "PNG of width 0", "PNG of height 0", "GIF of width 0", "GIF of height 0", "JPEG of width 0", "JPEG of height 0", "JPEG of width 0 with EXIF orientation 6", "lossy WebP of width 0", "lossy WebP of height 0",
    };

    [StorageTheory, MemberData(nameof(ImagesWithoutSize))]
    [Trait("Rule", "F-16")]
    public async Task An_image_of_width_or_height_zero_is_unsupported(string what)
    {
        var content = what switch
        {
            "PNG of width 0" => MediaFiles.Png(0, 480),
            "PNG of height 0" => MediaFiles.Png(640, 0),
            "GIF of width 0" => MediaFiles.Gif(0, 480),
            "GIF of height 0" => MediaFiles.Gif(640, 0),
            "JPEG of width 0" => MediaFiles.Jpeg(0, 480),
            "JPEG of height 0" => MediaFiles.Jpeg(640, 0),
            "JPEG of width 0 with EXIF orientation 6" => MediaFiles.Jpeg(0, 480, orientation: 6),
            "lossy WebP of width 0" => MediaFiles.WebPLossy(0, 480),
            _ => MediaFiles.WebPLossy(640, 0),
        };
        var file = await Files.UploadAsync(new MemoryStream(content), "application/octet-stream");

        await Check.ThrowsAsync<UnsupportedMediaException>(() => Files.UploadImageAsync(new MemoryStream(content)), $"UploadImageAsync of a {what}: a width or height of zero is unsupported (F-16).");
        await Check.ThrowsAsync<UnsupportedMediaException>(() => Files.AsImageAsync(file), $"AsImageAsync of a {what}.");
        Check.Equal(content.Length, (await Files.ReadBytesAsync(file)).Length, $"{what}: the existing file is kept.");
    }

    internal static void AssertDuration(string name, VideoCase video, VideoRef file)
    {
        Check.Equal(video.Seconds is null, file.Duration is null, $"{name}: whether the length is unknown (expected {video.Seconds?.ToString() ?? "null"} s, actual {file.Duration?.ToString() ?? "null"}).");
        Assert.True(file.Duration is null || Math.Abs(file.Duration.Value.TotalSeconds - video.Seconds!.Value) < 0.001, $"{name}: length. Expected: {video.Seconds} s. Actual: {file.Duration}");
    }
}

public sealed class MediaTests_Fake() : MediaTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class MediaTests_Azurite() : MediaTests(new AzuriteEnvironment());

/// <summary>SPEC F-1, F-18: how media are read, and damaged ones. Needs the fake.</summary>
[Trait("Area", "Media")]
public sealed class MediaRobustnessTests() : FakeStorageTest
{
    private const int Part = 8 * 1024 * 1024;
    private const long Large = 64L * 1024 * 1024;

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "F-1")]
    [Trait("Rule", "F-18")]
    public async Task A_large_video_is_uploaded_in_parts_and_inspected_without_reading_it_all(bool moovLast)
    {
        var host = Host(_ => { });
        var video = new MediaFiles.Video { MoovLast = moovLast, LargeSizes = true };
        var tail = MediaFiles.Mp4Tail(video);
        var head = MediaFiles.Mp4Head(video, Large);
        var source = new GeneratedStream(head.Length + Large + tail.Length, head, tail);
        var furthestAhead = 0L;
        ((FakeFileBackend)host.Connection.Files).PartReceived = received => furthestAhead = Math.Max(furthestAhead, source.BytesRead - received);

        var file = await host.Files.UploadVideoAsync(source);

        Check.Equal(("video/mp4", 1920, 1080, TimeSpan.FromSeconds(41.5), source.Sha256()), (file.ContentType, file.Width, file.Height, file.Duration, file.Sha256), "Content type, size, length and SHA-256 of a video of 64 MiB from a stream that is not seekable.");
        Assert.True(source.LargestRead <= Part, $"The source was asked for {source.LargestRead:N0} bytes at once, a part has at most 8 MiB.");
        Assert.True(furthestAhead <= Part, $"The source was read {furthestAhead:N0} bytes further than the backend had received; at most 8 MiB may be in memory.");

        host.Fake.ClearLog();
        var inspected = await host.Files.AsVideoAsync(file with { ContentType = "text/plain" });
        Check.Equal((1920, 1080, "video/mp4"), (inspected.Width, inspected.Height, inspected.ContentType), "AsVideoAsync.");
        AssertReads(host, Large / 2, "a video of 64 MiB");
    }

    [StorageFact]
    [Trait("Rule", "F-18")]
    public async Task A_large_image_is_inspected_without_reading_it_all()
    {
        var host = Host(_ => { });
        var head = MediaFiles.Png(640, 480);
        var file = await host.Files.UploadAsync(new GeneratedStream(Large, head), "text/plain");
        host.Fake.ClearLog();

        Check.Equal(640, (await host.Files.AsImageAsync(file)).Width, "Width.");

        AssertReads(host, Part, "a PNG of 64 MiB, whose header is at the start");
    }

    private static void AssertReads(TestHost host, long most, string what)
    {
        var reads = host.Fake.Calls.Where(c => c.Kind == CallKind.FileRead).ToArray();
        Assert.True(reads.Sum(c => c.Bytes) <= most, $"Inspecting {what} must read only the parts it needs, but read {reads.Sum(c => c.Bytes):N0} bytes. Calls:\n{host.Fake.Log}");
        Assert.True(reads.All(c => c.Count <= Part), $"A part has at most 8 MiB. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "F-2")]
    [Trait("Rule", "F-18")]
    public async Task MaxBytes_and_errors_of_the_source_also_hold_for_media()
    {
        var host = Host(_ => { });
        var error = new InvalidDataException("mine");
        byte[] png = MediaFiles.Png(5, 5), mp4 = MediaFiles.Mp4Head(new(), Large);

        await Check.ThrowsAsync<FileTooLargeException>(() => host.Files.UploadImageAsync(new GeneratedStream(Large, png), new FileUploadOptions(MaxBytes: 1_000_000)), "An image over MaxBytes.");
        await Check.ThrowsAsync<FileTooLargeException>(() => host.Files.UploadVideoAsync(new GeneratedStream(Large + mp4.Length, mp4), new FileUploadOptions(MaxBytes: 20_000_000)), "A video over MaxBytes.");
        Assert.Same(error, await Check.ThrowsAsync<InvalidDataException>(() => host.Files.UploadVideoAsync(new GeneratedStream(Large + mp4.Length, mp4, failure: (20_000_000, error))), "The source throws."));

        Check.Sequence([], FileStorage.Names(Env.FilesContainer), "Files left after the failed uploads.");
    }

    [StorageTheory]
    [InlineData("PNG", 24)]
    [InlineData("GIF 89a", 10)]
    [InlineData("WebP, lossy", 30)]
    [InlineData("WebP, lossless", 25)]
    [InlineData("WebP, extended", 30)]
    [InlineData("JPEG, baseline", 0)]
    [InlineData("JPEG, EXIF orientation 6, big endian", 0)]
    [Trait("Rule", "F-18")]
    public async Task An_image_cut_off_in_its_header_is_unsupported(string name, int header)
    {
        var content = MediaTests.Images[name].Content;

        // In a JPEG the header reaches to the width in the last frame header; the one in the EXIF thumbnail is not it.
        header = header == 0 ? content.AsSpan().LastIndexOf([(byte)0xFF, (byte)0xC0]) + 9 : header;
        for (var length = 0; length < header; length++)
        {
            await AssertUnsupportedAsync($"{name}, cut off after {length} of {header} header bytes", content[..length], image: true);
        }
    }

    [StorageTheory]
    [InlineData("MP4, moov first")]
    [InlineData("MP4, 64-bit box sizes, moov last")]
    [InlineData("MP4, version 1 headers")]
    [Trait("Rule", "F-18")]
    public async Task A_video_cut_off_before_its_first_video_track_is_known_is_unsupported(string name)
    {
        var content = MediaTests.Videos[name].Content;

        // The handler type "vide" is the last a reader needs: it follows the duration of the movie and the dimensions of the track.
        // What comes after it a reader need not look at (F-18), so files cut off later are no case here.
        var last = MediaFiles.FindBox(content, "vide") + 7;
        for (var length = 0; length < last; length += length < 60 ? 1 : 7)
        {
            await AssertUnsupportedAsync($"{name}, cut off after {length} bytes, before the handler type of its first video track ends at byte {last + 1}", content[..length], image: false);
        }

        await AssertUnsupportedAsync($"{name}, cut off after {last} bytes, one byte before the handler type of its first video track ends", content[..last], image: false);
    }

    [StorageFact]
    [Trait("Rule", "F-18")]
    public async Task Broken_sizes_are_unsupported()
    {
        var mp4 = MediaFiles.Mp4(new());
        var last = MediaFiles.Mp4(new() { MoovLast = true });
        var videoOnly = MediaFiles.Mp4(new() { AudioFirst = false });
        foreach (var size in new uint[] { 2, 3, 7 })
        {
            foreach (var type in new[] { "ftyp", "free", "moov", "mvhd" })
            {
                await AssertUnsupportedAsync($"MP4 whose {type} box has the size {size}, less than its own header", MediaFiles.WithBoxSize(mp4, type, size), image: false);
            }

            // In the only track, so that a reader cannot pass over the damage as that of a track it does not need.
            foreach (var type in new[] { "trak", "tkhd", "mdia" })
            {
                await AssertUnsupportedAsync($"MP4 with a video track only, whose {type} box has the size {size}, less than its own header", MediaFiles.WithBoxSize(videoOnly, type, size), image: false);
            }
        }

        foreach (var size in new uint[] { int.MaxValue, uint.MaxValue, 0x8000_0000 })
        {
            await AssertUnsupportedAsync($"MP4 whose free box before moov has the size {size}, so moov is not found", MediaFiles.WithBoxSize(mp4, "free", size), image: false);
            await AssertUnsupportedAsync($"MP4 whose mdat box before moov has the size {size}, so moov is not found", MediaFiles.WithBoxSize(last, "mdat", size), image: false);
        }

        await AssertUnsupportedAsync("MP4 whose free box reaches to the end of the file (size 0), so moov is not found", MediaFiles.WithBoxSize(mp4, "free", 0), image: false);
        await AssertUnsupportedAsync("MP4 without moov", mp4[..MediaFiles.FindBox(mp4, "moov")], image: false);

        byte[] large = MediaFiles.Mp4(new() { LargeSizes = true, MoovLast = true });
        foreach (var size in new long[] { 0, 1, 15, long.MaxValue, -1, long.MinValue, long.MaxValue - 100 })
        {
            byte[] copy = [.. large];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(copy.AsSpan(MediaFiles.FindBox(copy, "mdat") + 8), size);
            await AssertUnsupportedAsync($"MP4 whose mdat box before moov has the 64-bit size {size}", copy, image: false);
        }

        var jpeg = MediaFiles.Jpeg(640, 480);
        foreach (var size in new byte[] { 0, 1 })
        {
            byte[] copy = [.. jpeg];
            (copy[4], copy[5]) = (0, size);
            await AssertUnsupportedAsync($"JPEG whose first segment has the length {size}, less than the length field", copy, image: true);
        }
    }

    private async Task AssertUnsupportedAsync(string what, byte[] content, bool image)
    {
        var host = Host(_ => { });
        var before = FileStorage.Names(Env.FilesContainer).Count;

        await Check.ThrowsAsync<UnsupportedMediaException>(() => (image ? (Task)host.Files.UploadImageAsync(new MemoryStream(content)) : host.Files.UploadVideoAsync(new MemoryStream(content))).WaitAsync(TimeSpan.FromSeconds(20)), $"{what}: upload.");
        Check.Equal(before, FileStorage.Names(Env.FilesContainer).Count, $"{what}: number of files, as nothing may be kept.");
        var file = await host.Files.UploadAsync(new MemoryStream(content), "text/plain");
        await Check.ThrowsAsync<UnsupportedMediaException>(() => (image ? (Task)host.Files.AsImageAsync(file) : host.Files.AsVideoAsync(file)).WaitAsync(TimeSpan.FromSeconds(20)), $"{what}: existing file.");
        Assert.True(await host.Files.DeleteAsync(file), $"{what}: the existing file is kept.");
    }

    [StorageTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [Trait("Rule", "F-18")]
    public async Task Random_damage_gives_a_result_or_UnsupportedMediaException(int seed)
    {
        var random = new Random(seed);
        var samples = MediaTests.Images.Where(i => i.Value.Content.Length < 1_000_000).Select(i => (Name: i.Key, i.Value.Content, Image: true))
            .Concat(MediaTests.Videos.Select(v => (Name: v.Key, v.Value.Content, Image: false)));
        foreach (var (name, content, image) in samples)
        {
            var host = Host(_ => { });
            for (var round = 0; round < (content.Length > 10_000 ? 5 : 60); round++)
            {
                var (damaged, how) = Damage(random, content);
                var what = $"Seed {seed}, {name}, round {round}: {how}";
                var file = await host.Files.UploadAsync(new MemoryStream(damaged), "text/plain");
                host.Fake.ClearLog();

                FileRef? result = null;
                var exception = await Check.Capture(async () => result = await (image ? As(host.Files.AsImageAsync(file)) : As(host.Files.AsVideoAsync(file))).WaitAsync(TimeSpan.FromSeconds(20)));

                Assert.True(exception is null or UnsupportedMediaException, $"{what}. Only a result or an UnsupportedMediaException is allowed (a TimeoutException means an endless loop), but was: {exception}");
                Assert.True(result switch { ImageRef i => i is { Width: > 0, Height: > 0 }, VideoRef v => v is { Width: null or > 0, Height: null or > 0 } && (v.Duration is null || v.Duration > TimeSpan.Zero), _ => true }, $"{what}. A size or length that is zero or negative: an image of width or height zero is unsupported (F-16), and for a video zero means unknown, which is null (F-17). Result: {result}");
                Assert.True(host.Fake.Calls.All(c => c.Count <= Part), $"{what}. More than 8 MiB requested at once. Calls:\n{host.Fake.Log}");
            }
        }

        static async Task<FileRef> As<T>(Task<T> task) where T : FileRef => await task;
    }

    private static (byte[] Content, string How) Damage(Random random, byte[] original)
    {
        byte[] content = [.. original];
        var position = random.Next(content.Length);
        switch (random.Next(6))
        {
            case 0:
                content[position] = (byte)random.Next(256);
                return (content, $"byte {position} set to {content[position]}");
            case 1:
                var bit = random.Next(8);
                content[position] ^= (byte)(1 << bit);
                return (content, $"bit {bit} of byte {position} flipped");
            case 2 when content.Length >= 4:
                position = random.Next(content.Length - 3);
                var value = new[] { 0u, 1u, 7u, 8u, 0x7FFF_FFFFu, 0x8000_0000u, 0xFFFF_FFFFu, 0xFFFF_FFF8u }[random.Next(8)];
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(content.AsSpan(position), value);
                return (content, $"4 bytes at {position} set to {value:X8}");
            case 3:
                return (content[..position], $"cut off after {position} bytes");
            case 4:
                var count = Math.Min(random.Next(1, 40), content.Length - position);
                return ([.. content[..position], .. content[(position + count)..]], $"{count} bytes at {position} removed");
            default:
                for (var i = 0; i < 10; i++)
                {
                    content[random.Next(content.Length)] = (byte)random.Next(256);
                }

                return (content, "10 random bytes changed");
        }
    }
}
