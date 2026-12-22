using System.Buffers.Binary;
using System.Text;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class MediaTests
{
    private readonly Env env = new(Setup.Users);

    private static byte[] Join(params object[] parts)
    {
        var all = new MemoryStream();
        foreach (var part in parts)
        {
            all.Write(part switch
            {
                byte[] bytes => bytes,
                string text => Encoding.Latin1.GetBytes(text),
                byte b => [b],
                _ => throw new ArgumentException(),
            });
        }

        return all.ToArray();
    }

    private static byte[] B16(int v) => [(byte)(v >> 8), (byte)v];
    private static byte[] B32(long v) { var b = new byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, (uint)v); return b; }
    private static byte[] B64(ulong v) { var b = new byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, v); return b; }
    private static byte[] L16(int v) => [(byte)v, (byte)(v >> 8)];
    private static byte[] Box(string type, params object[] content) { var c = Join(content); return Join(B32(c.Length + 8), type, c); }
    private static byte[] Box64(string type, params object[] content) { var c = Join(content); return Join(B32(1), type, B64((ulong)c.Length + 16), c); }

    private static byte[] Png(int w, int h) => Join("\u0089PNG\r\n\u001a\n", B32(13), "IHDR", B32(w), B32(h), new byte[5], B32(0));
    private static byte[] Gif(int w, int h) => Join("GIF89a", L16(w), L16(h), new byte[3]);

    private static byte[] Exif(int orientation, bool little) => little
        ? Join("Exif\0\0II", L16(42), new byte[] { 8, 0, 0, 0 }, L16(1), L16(0x112), L16(3), new byte[] { 1, 0, 0, 0 }, L16(orientation), L16(0), new byte[4])
        : Join("Exif\0\0MM", B16(42), B32(8), B16(1), B16(0x112), B16(3), B32(1), B16(orientation), B16(0), new byte[4]);

    private static byte[] Segment(byte marker, byte[] content) => Join((byte)0xFF, marker, B16(content.Length + 2), content);
    private static byte[] Jpeg(int w, int h, byte[]? exif = null, int padding = 0, byte frame = 0xC0) => Join(new byte[] { 0xFF, 0xD8 }, Segment(0xE0, new byte[14]),
        exif is null ? [] : Segment(0xE1, exif), Join([.. Enumerable.Range(0, padding).Select(_ => (object)Segment(0xE2, new byte[65_533]))]), new byte[] { 0xFF, 0xFF },
        Segment(frame, Join((byte)8, B16(h), B16(w), (byte)3, new byte[9])), Segment(0xDA, new byte[10]));

    private static byte[] WebP(string format, byte[] data) => Join("RIFF", new byte[4], "WEBP", format, new byte[4], data);
    private static byte[] Lossless(int w, int h) { var b = new byte[5]; b[0] = 0x2F; BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(1), (uint)(w - 1 | h - 1 << 14)); return b; }

    private static byte[] Mvhd(uint scale, ulong duration, int version = 0) => version == 0
        ? Box("mvhd", new byte[12], B32(scale), B32((long)duration), new byte[80])
        : Box("mvhd", (byte)1, new byte[3 + 16], B32(scale), B64(duration), new byte[80]);

    private static byte[] Tkhd(int w, int h, int rotation = 0, int version = 0)
    {
        var (a, b) = rotation switch { 0 => (0x10000, 0), 90 => (0, 0x10000), 180 => (-0x10000, 0), _ => (0, -0x10000) };
        return Box("tkhd", (byte)version, new byte[3 + (version == 0 ? 20 : 32) + 16], B32(a), B32(b), B32(0), B32(-b), B32(a), B32(0), B32(0), B32(0), B32(0x40000000), B32((long)w << 16), B32((long)h << 16));
    }

    private static byte[] Trak(string handler, byte[] tkhd) => Box("trak", tkhd, Box("mdia", Box("mdhd", new byte[24]), Box("hdlr", new byte[8], handler, new byte[12])));
    private static byte[] Ftyp(string brand = "isom") => Box("ftyp", brand, B32(0), "isom");

    private async Task<ImageRef> Image(byte[] content) => await env.Files.UploadImageAsync(new MemoryStream(content));
    private async Task<VideoRef> Video(byte[] content) => await env.Files.UploadVideoAsync(new MemoryStream(content));

    public static readonly Dictionary<string, (byte[] Content, string Type, int Width, int Height)> Images = new()
    {
        ["png"] = (Png(300, 20), "image/png", 300, 20),
        ["gif"] = (Gif(300, 20), "image/gif", 300, 20),
        ["jpeg"] = (Jpeg(300, 20), "image/jpeg", 300, 20),
        ["jpeg progressive"] = (Jpeg(300, 20, frame: 0xC2), "image/jpeg", 300, 20),
        ["jpeg 6"] = (Jpeg(300, 20, Exif(6, false)), "image/jpeg", 20, 300),
        ["jpeg 8"] = (Jpeg(300, 20, Exif(8, true)), "image/jpeg", 20, 300),
        ["jpeg 3"] = (Jpeg(300, 20, Exif(3, true)), "image/jpeg", 300, 20),
        ["jpeg xmp"] = (Jpeg(300, 20, Encoding.ASCII.GetBytes("http://ns.adobe.com/xap/1.0/\0")), "image/jpeg", 300, 20),
        ["jpeg big"] = (Jpeg(300, 20, Exif(5, true), padding: 20), "image/jpeg", 20, 300),
        ["webp lossy"] = (WebP("VP8 ", Join(new byte[] { 0x10, 0, 0, 0x9D, 1, 0x2A }, L16(300), L16(20))), "image/webp", 300, 20),
        ["webp lossless"] = (WebP("VP8L", Lossless(300, 20)), "image/webp", 300, 20),
        ["webp extended"] = (WebP("VP8X", Join(new byte[4], L16(299), (byte)0, L16(19), (byte)0)), "image/webp", 300, 20),
    };

    public static readonly Dictionary<string, (byte[] Content, string Type, int? Width, int? Height, double? Seconds)> Videos = new()
    {
        ["mp4"] = (Join(Ftyp(), Box("moov", Mvhd(1000, 2500), Trak("soun", Tkhd(0, 0)), Trak("vide", Tkhd(640, 480)), Trak("vide", Tkhd(1, 1))), Box("mdat", new byte[100])), "video/mp4", 640, 480, 2.5),
        ["mov"] = (Join(Ftyp("qt  "), Box64("mdat", new byte[1000]), Box("moov", Trak("vide", Tkhd(640, 480, 90)), Mvhd(1000, 2500, 1))), "video/quicktime", 480, 640, 2.5),
        ["270"] = (Join(Ftyp(), Box("moov", Mvhd(1000, 2500), Trak("vide", Tkhd(640, 480, 270, 1)))), "video/mp4", 480, 640, 2.5),
        ["180"] = (Join(Ftyp(), Box("moov", Mvhd(600, 600), Trak("vide", Tkhd(640, 480, 180)))), "video/mp4", 640, 480, 1),
        ["open end"] = (Join(Ftyp(), Box("free"), B32(0), "moov", Mvhd(1000, 2500), Trak("vide", Tkhd(640, 480))), "video/mp4", 640, 480, 2.5),
        ["unknown"] = (Join(Ftyp(), Box("moov", Mvhd(0, 2500), Trak("vide", Tkhd(0, 0)))), "video/mp4", null, null, null),
        ["zero"] = (Join(Ftyp(), Box("moov", Mvhd(1000, 0), Trak("vide", Tkhd(640, 0)))), "video/mp4", 640, null, null),
        ["ones"] = (Join(Ftyp(), Box("moov", Mvhd(1000, uint.MaxValue), Trak("vide", Tkhd(640, 480)))), "video/mp4", 640, 480, null),
        ["ones 64"] = (Join(Ftyp(), Box("moov", Mvhd(1000, ulong.MaxValue, 1), Trak("vide", Tkhd(640, 480)))), "video/mp4", 640, 480, null),
        ["webm"] = (Join(new byte[] { 0x1A, 0x45, 0xDF, 0xA3, 0x8B, 0x42, 0x86, 0x81, 1, 0x42, 0x82, 0x84 }, "webm", new byte[50]), "video/webm", null, null, null),
    };

    [Fact]
    public async Task Sizes()
    {
        foreach (var (name, (content, type, width, height)) in Images)
        {
            var image = await Image(content);
            Assert.True((type, width, height, (long)content.Length) == (image.ContentType, image.Width, image.Height, image.Size), name + image);
            Assert.NotNull(image.Sha256);
        }

        foreach (var (name, (content, type, width, height, seconds)) in Videos)
        {
            var video = await Video(content);
            Assert.True((type, width, height, seconds) == (video.ContentType, video.Width, video.Height, video.Duration?.TotalSeconds), name + video);
        }
    }

    [Fact]
    public async Task As_image_keeps_the_rest()
    {
        var file = await env.Files.UploadAsync(new MemoryStream(Png(1, 2)), "text/plain", new FileUploadOptions("x.txt"));
        var image = await env.Files.AsImageAsync(file);
        Assert.Equal((file.Name, "image/png", "x.txt", file.Sha256, file.UploadedAt, file.Size), (image.Name, image.ContentType, image.FileName, image.Sha256, image.UploadedAt, image.Size));
        await Assert.ThrowsAsync<UnsupportedMediaException>(() => env.Files.AsVideoAsync(file));
        Assert.Contains(file.Name, env.Blobs.Names);
    }

    [Fact]
    public async Task Damage_is_always_the_same_exception()
    {
        var random = new Random(3);
        var contents = Images.Where(i => i.Key != "jpeg big").Select(i => (Image: true, i.Value.Content)).Concat(Videos.Select(v => (false, v.Value.Content)));
        foreach (var (isImage, content) in contents)
        {
            var variants = Enumerable.Range(0, content.Length).Select(n => content[..n]).Concat(Enumerable.Range(0, 1500).Select(_ =>
            {
                var copy = content.ToArray();
                for (var i = random.Next(1, 4); i > 0; i--)
                    copy[random.Next(copy.Length)] = (byte)random.Next(256);
                return copy;
            }));
            foreach (var variant in variants)
            {
                try
                {
                    if (isImage)
                        await Image(variant);
                    else
                        await Video(variant);
                }
                catch (UnsupportedMediaException)
                {
                }
            }
        }

        foreach (var bad in new[] { [], "hello world, this is text"u8.ToArray(), Png(0, 5), Gif(5, 0), Jpeg(0, 5), Join(Ftyp(), Box("moov", Mvhd(1, 1), Trak("soun", Tkhd(1, 1)))), Join(Box("free"), Ftyp(), Box("moov")), Join(Ftyp(), Box("mdat")) })
        {
            await Assert.ThrowsAsync<UnsupportedMediaException>(() => Image(bad));
            await Assert.ThrowsAsync<UnsupportedMediaException>(() => Video(bad));
        }
    }

    [Fact]
    public async Task Reads_only_what_it_needs()
    {
        var video = Join(Ftyp(), Box("mdat", new byte[20_000_000]), Box("moov", Mvhd(1000, 2500), Trak("vide", Tkhd(640, 480))));
        var read = env.Blobs.BytesRead;
        Assert.Equal(640, (await Video(video)).Width);
        Assert.InRange(env.Blobs.BytesRead - read, 1, 200_000);
        read = env.Blobs.BytesRead;
        await Image(Images["jpeg big"].Content);
        Assert.InRange(env.Blobs.BytesRead - read, 1, 1_400_000);
        Assert.InRange(env.Blobs.LargestPart, 1, 8 * 1024 * 1024);
        env.Faults.Reset();
        await Assert.ThrowsAsync<UnsupportedMediaException>(() => Image(new byte[100]));
        Assert.Empty(env.Faults.Calls);
    }

    [Fact]
    public async Task Failed_inspection_removes_the_file()
    {
        await Assert.ThrowsAsync<UnsupportedMediaException>(() => Image(Png(0, 5)));
        Assert.Empty(env.Blobs.Names);
        Assert.Empty(env.Tables.Rows("sentinelfiles"));
        await Assert.ThrowsAsync<FileTooLargeException>(() => env.Files.UploadImageAsync(new MemoryStream(Png(1, 5)), new FileUploadOptions(MaxBytes: 5)));
        Assert.Empty(env.Blobs.Names);
    }
}
