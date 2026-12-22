using System.Buffers.Binary;
using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Minimal images and videos, built by hand. The headers follow the formats (PNG, JPEG/EXIF, GIF, WebP,
/// ISO 14496-12, EBML); the picture data in them is filler.
/// </summary>
public static class MediaFiles
{
    private static byte[] Filler(int length) => [.. Enumerable.Range(0, length).Select(i => (byte)((i * 37) + 11))];

    private static byte[] Ascii(string text) => Encoding.Latin1.GetBytes(text);

    private static byte[] Be16(int value) => [(byte)(value >> 8), (byte)value];

    private static byte[] Be32(long value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] Be64(long value) => [.. Be32(value >> 32), .. Be32(value)];

    private static byte[] Le(long value, int bytes) => [.. Enumerable.Range(0, bytes).Select(i => (byte)(value >> (8 * i)))];

    // PNG

    /// <param name="width">Width.</param>
    /// <param name="height">Height.</param>
    /// <param name="exifOrientation">EXIF orientation in an eXIf chunk; null: no such chunk.</param>
    public static byte[] Png(int width, int height, int? exifOrientation = null) =>
    [
        0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10,
        .. Chunk("IHDR", [.. Be32(width), .. Be32(height), 8, 6, 0, 0, 0]),
        .. exifOrientation is { } orientation ? Chunk("eXIf", Exif(orientation, littleEndian: false)[6..]) : [],
        .. Chunk("tEXt", Ascii("Comment\0test")),
        .. Chunk("IDAT", Filler(50)),
        .. Chunk("IEND", []),
    ];

    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] body = [.. Ascii(type), .. data];
        var crc = uint.MaxValue;
        foreach (var b in body)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
            {
                crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
            }
        }

        return [.. Be32(data.Length), .. body, .. Be32(~crc)];
    }

    // JPEG

    /// <param name="width">Stored width.</param>
    /// <param name="height">Stored height.</param>
    /// <param name="orientation">EXIF orientation 1 to 8; null: no EXIF segment.</param>
    /// <param name="littleEndian">Byte order of the EXIF data.</param>
    /// <param name="metadataSegments">Full segments of 65,535 bytes between EXIF and the frame header, like a large ICC or MPF block.</param>
    /// <param name="startOfFrame">Marker of the frame header, 0xC0 baseline or 0xC2 progressive.</param>
    /// <param name="fillBytes">Optional 0xFF bytes before each marker.</param>
    public static byte[] Jpeg(int width, int height, int? orientation = null, bool littleEndian = false, int metadataSegments = 0, byte startOfFrame = 0xC0, int fillBytes = 0)
    {
        var file = new MemoryStream();
        file.Write([0xFF, 0xD8]);
        Segment(0xE0, [.. Ascii("JFIF\0"), 1, 1, 0, 0, 1, 0, 1, 0, 0]);
        if (orientation is { } o)
        {
            Segment(0xE1, Exif(o, littleEndian));
        }

        for (var i = 0; i < metadataSegments; i++)
        {
            // Contains what looks like a frame header of 9 x 9, so it must be skipped by its length.
            Segment(0xE2, [.. Ascii("ICC_PROFILE\0"), 0xFF, 0xC0, 0, 11, 8, 0, 9, 0, 9, 1, 1, 0x11, 0, .. Filler(65_533 - 25)]);
        }

        Segment(0xDB, [0, .. Enumerable.Repeat((byte)1, 64)]);
        Segment(startOfFrame, [8, .. Be16(height), .. Be16(width), 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1]);
        Segment(0xDA, [3, 1, 0, 2, 0x11, 3, 0x11, 0, 63, 0]);
        file.Write([1, 2, 3, 0xFF, 0, 4, 5, 0xFF, 0xD9]);
        return file.ToArray();

        void Segment(byte marker, byte[] data)
        {
            file.Write([.. Enumerable.Repeat((byte)0xFF, fillBytes), 0xFF, marker, .. Be16(data.Length + 2), .. data]);
        }
    }

    /// <summary>EXIF data with other tags around the orientation, and a thumbnail that has a frame header of its own.</summary>
    private static byte[] Exif(int orientation, bool littleEndian)
    {
        byte[] N(int value, int bytes) => littleEndian ? Le(value, bytes) : [.. Le(value, bytes).Reverse()];
        byte[] Entry(int tag, int type, int value) => [.. N(tag, 2), .. N(type, 2), .. N(1, 4), .. type == 3 ? [.. N(value, 2), 0, 0] : N(value, 4)];
        return
        [
            .. Ascii("Exif\0\0"), .. Ascii(littleEndian ? "II" : "MM"), .. N(42, 2), .. N(8, 4),
            .. N(3, 2), .. Entry(0x0100, 4, 11), .. Entry(0x0112, 3, orientation), .. Entry(0x0213, 3, 1), .. N(0, 4),
            0xFF, 0xD8, 0xFF, 0xC0, 0, 11, 8, 0, 120, 0, 160, 1, 1, 0x11, 0, 0xFF, 0xD9,
        ];
    }

    // GIF and WebP

    public static byte[] Gif(int width, int height, string version = "89a") => [.. Ascii("GIF" + version), .. Le(width, 2), .. Le(height, 2), 0, 0, 0, 0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 0x44, 1, 0, 0x3B];

    public static byte[] WebPLossy(int width, int height) => Riff("VP8 ", [0x30, 1, 0, 0x9D, 1, 0x2A, .. Le(width | (1 << 14), 2), .. Le(height | (2 << 14), 2), .. Filler(20)]);

    public static byte[] WebPLossless(int width, int height) => Riff("VP8L", [0x2F, .. Le((width - 1) + ((height - 1L) << 14) + (1L << 28), 4), .. Filler(19)]);

    /// <summary>The canvas size counts, not that of the first frame in it.</summary>
    /// <param name="width">Width of the canvas.</param>
    /// <param name="height">Height of the canvas.</param>
    /// <param name="exifOrientation">EXIF orientation in an EXIF chunk; null: no such chunk.</param>
    public static byte[] WebPExtended(int width, int height, int? exifOrientation = null)
    {
        byte[] exif = exifOrientation is { } orientation ? Exif(orientation, littleEndian: true)[6..] : [];
        return Riff(
            "VP8X",
            [(byte)(exif.Length > 0 ? 0x18 : 0x10), 0, 0, 0, .. Le(width - 1, 3), .. Le(height - 1, 3)],
            [.. Ascii("VP8 "), .. Le(10, 4), 0x30, 1, 0, 0x9D, 1, 0x2A, .. Le(5, 2), .. Le(5, 2), .. exif.Length > 0 ? [.. Ascii("EXIF"), .. Le(exif.Length, 4), .. exif, .. new byte[exif.Length % 2]] : Array.Empty<byte>()]);
    }

    private static byte[] Riff(string chunk, byte[] data, byte[]? more = null)
    {
        byte[] body = [.. Ascii("WEBP"), .. Ascii(chunk), .. Le(data.Length, 4), .. data, .. more ?? []];
        return [.. Ascii("RIFF"), .. Le(body.Length, 4), .. body];
    }

    // MP4 and MOV

    public sealed record Video
    {
        public int Width { get; init; } = 1920;

        public int Height { get; init; } = 1080;

        /// <summary>0, 90, 180 or 270.</summary>
        public int Rotation { get; init; }

        public string Brand { get; init; } = "isom";

        /// <summary>Units per second of the movie header.</summary>
        public int Timescale { get; init; } = 600;

        public long Duration { get; init; } = 600 * 83 / 2;

        /// <summary>64-bit times and durations in all headers.</summary>
        public bool Version1 { get; init; }

        /// <summary>64-bit sizes of moov and mdat.</summary>
        public bool LargeSizes { get; init; }

        public bool MoovLast { get; init; }

        /// <summary>Another, smaller video track after the first.</summary>
        public bool SecondVideo { get; init; }

        /// <summary>An audio track before the video track.</summary>
        public bool AudioFirst { get; init; } = true;

        /// <summary>The last box says 0, i.e. "to the end of the file".</summary>
        public bool LastSizeZero { get; init; }

        /// <summary>False: only the audio track.</summary>
        public bool VideoTrack { get; init; } = true;

        /// <summary>False: the file starts with the box after ftyp.</summary>
        public bool FileType { get; init; } = true;

        /// <summary>Duration in the headers of the tracks (tkhd, elst, mdhd), if it is to differ from that of the movie (mvhd); mdhd then also has another time scale.</summary>
        public long? TrackDuration { get; init; }
    }

    public static byte[] Mp4(Video video) => [.. Mp4Head(video, 40), .. Filler(40), .. Mp4Tail(video)];

    /// <summary>All of a video before the content of mdat, so that tests can generate that.</summary>
    public static byte[] Mp4Head(Video video, long mdat) =>
    [
        .. video.FileType ? Box("ftyp", [.. Ascii(video.Brand), .. Be32(512), .. Ascii(video.Brand), .. Ascii(video.Brand == "qt  " ? "" : "mp42")]) : [],
        .. Box("free", Filler(20)),
        .. video.MoovLast ? [] : Moov(video),
        .. Header("mdat", mdat, video.LargeSizes, video.LastSizeZero && !video.MoovLast),
    ];

    /// <summary>All of a video after the content of mdat.</summary>
    public static byte[] Mp4Tail(Video video) => video.MoovLast ? Moov(video) : [];

    private static byte[] Moov(Video v)
    {
        byte[] times = [.. Number(v, 3_900_000_000), .. Number(v, 3_900_000_001)];
        byte[] matrix = v.Rotation switch
        {
            90 => Matrix(0, 1, -1, 0),
            180 => Matrix(-1, 0, 0, -1),
            270 => Matrix(0, -1, 1, 0),
            _ => Matrix(1, 0, 0, 1),
        };
        byte[] mvhd = Box("mvhd", [.. Version(v, 0), .. times, .. Be32(v.Timescale), .. Number(v, v.Duration), .. Be32(0x10000), 1, 0, .. new byte[10], .. Matrix(1, 0, 0, 1), .. new byte[24], .. Be32(4)]);
        byte[] content =
        [
            .. mvhd,
            .. v.AudioFirst ? Track(1, "soun", 0, 0, Matrix(1, 0, 0, 1)) : [],
            .. v.VideoTrack ? Track(2, "vide", v.Width, v.Height, matrix) : [],
            .. v.SecondVideo ? Track(3, "vide", 64, 48, Matrix(1, 0, 0, 1)) : [],
            .. Box("udta", Filler(12)),
        ];
        return [.. Header("moov", content.Length, v.LargeSizes, v.LastSizeZero && v.MoovLast), .. content];

        byte[] Track(int id, string handler, int width, int height, byte[] trackMatrix) => Box("trak",
        [
            .. Box("tkhd", [.. Version(v, 7), .. times, .. Be32(id), .. Be32(0), .. Number(v, v.TrackDuration ?? v.Duration), .. new byte[8], .. Be16(0), .. Be16(0), .. Be16(handler == "soun" ? 0x100 : 0), .. Be16(0), .. trackMatrix, .. Be32((long)width << 16), .. Be32((long)height << 16)]),
            .. Box("edts", Box("elst", [.. Be32(0), .. Be32(1), .. Be32(v.TrackDuration ?? v.Duration), .. Be32(0), .. Be32(0x10000)])),
            .. Box("mdia",
            [
                .. Box("mdhd", [.. Version(v, 0), .. times, .. Be32(v.TrackDuration is null ? v.Timescale : 48_000), .. Number(v, v.TrackDuration ?? v.Duration), 0x55, 0xC4, 0, 0]),
                .. Box("hdlr", [.. Be32(0), .. v.Brand == "qt  " ? Ascii("mhlr") : Be32(0), .. Ascii(handler), .. new byte[12], .. Ascii("handler\0")]),
                .. Box("minf", handler == "soun"
                    ? Box("smhd", new byte[8])
                    : [.. Box("vmhd", [0, 0, 0, 1, .. new byte[8]]), .. Box("stbl", Box("stsd", [.. Be32(0), .. Be32(1), .. Box("avc1", [.. new byte[6], 0, 1, .. new byte[16], .. Be16(width), .. Be16(height), 0, 72, 0, 0, 0, 72, 0, 0, .. new byte[4], 0, 1, .. new byte[32], 0, 24, 0xFF, 0xFF])]))]),
            ]),
        ]);
    }

    private static byte[] Version(Video v, byte flags) => [(byte)(v.Version1 ? 1 : 0), 0, 0, flags];

    private static byte[] Number(Video v, long value) => v.Version1 ? Be64(value) : Be32(value);

    private static byte[] Matrix(int a, int b, int c, int d) => [.. Be32(a * 0x10000L), .. Be32(b * 0x10000L), .. Be32(0), .. Be32(c * 0x10000L), .. Be32(d * 0x10000L), .. Be32(0), .. Be32(0), .. Be32(0), .. Be32(0x40000000)];

    public static byte[] Box(string type, byte[] content) => [.. Header(type, content.Length, large: false, zero: false), .. content];

    private static byte[] Header(string type, long content, bool large, bool zero) =>
        zero ? [.. Be32(0), .. Ascii(type)]
        : large ? [.. Be32(1), .. Ascii(type), .. Be64(content + 16)]
        : [.. Be32(content + 8), .. Ascii(type)];

    /// <summary>Position of the size field of the first box of a type.</summary>
    public static int FindBox(byte[] file, string type) => file.AsSpan().IndexOf(Ascii(type)) - 4;

    /// <summary>A copy with another 32-bit size in the first box of a type.</summary>
    public static byte[] WithBoxSize(byte[] file, string type, uint size)
    {
        byte[] copy = [.. file];
        BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(FindBox(copy, type)), size);
        return copy;
    }

    // WebM

    /// <param name="docType">webm, or matroska for an MKV file.</param>
    public static byte[] WebM(string docType = "webm") =>
    [
        .. Element([0x1A, 0x45, 0xDF, 0xA3],
        [
            .. Element([0x42, 0x86], [1]), .. Element([0x42, 0xF7], [1]), .. Element([0x42, 0xF2], [4]), .. Element([0x42, 0xF3], [8]),
            .. Element([0x42, 0x82], Ascii(docType)), .. Element([0x42, 0x87], [4]), .. Element([0x42, 0x85], [2]),
        ]),
        0x18, 0x53, 0x80, 0x67, 1, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF,
        .. Filler(50),
    ];

    private static byte[] Element(byte[] id, byte[] data) => [.. id, (byte)(0x80 | data.Length), .. data];
}
