using System.Buffers.Binary;

namespace Bfs.Seed.Storage.Internal;

internal sealed record VideoInfo(string ContentType, int? Width = null, int? Height = null, TimeSpan? Duration = null);

/// <summary>Reads size and duration of MP4 and MOV videos from their boxes and recognizes WebM (F-17).</summary>
internal static class VideoInspector
{
    private const string Mp4 = "video/mp4";
    private const string QuickTime = "video/quicktime";
    private const string WebM = "video/webm";

    /// <summary>Damaged files could otherwise consist of millions of tiny boxes.</summary>
    private const int MaxBoxes = 100_000;

    private static readonly byte[] EbmlSignature = [0x1A, 0x45, 0xDF, 0xA3];

    public static string? Sniff(ReadOnlyMemory<byte> start)
    {
        var bytes = start.Span;
        if (bytes.StartsWith(EbmlSignature))
            return WebM;
        if (bytes.Length < 12 || !bytes[4..].StartsWith("ftyp"u8))
            return null;
        var brand = BinaryPrimitives.ReadUInt32BigEndian(bytes) == 1 ? 16 : 8;
        return bytes.Length < brand + 4 ? null : ContentTypeOf(bytes[brand..]);
    }

    public static async Task<VideoInfo> InspectAsync(MediaReader reader)
    {
        var start = await reader.ReadAsync((int)Math.Min(4, reader.Length));
        reader.Position = 0;
        if (start.AsSpan().SequenceEqual(EbmlSignature))
            return await ReadWebMAsync(reader);

        var boxes = new BoxReader(reader);
        var fileType = await boxes.NextAsync(reader.Length, isNested: false);
        if (fileType is not { Type: "ftyp" } || fileType.End - fileType.Content < 4)
            throw new UnsupportedMediaException("The content is no MP4, MOV or WebM video.");
        var contentType = ContentTypeOf(await reader.ReadAsync(4));

        reader.Position = fileType.End;
        while (await boxes.NextAsync(reader.Length, isNested: false) is { } box)
        {
            if (box.Type == "moov")
                return await ReadMovieAsync(boxes, box, contentType);
            reader.Position = box.End;
        }

        throw new UnsupportedMediaException("The video has no moov box.");
    }

    private static string ContentTypeOf(ReadOnlySpan<byte> brand) => brand.StartsWith("qt  "u8) ? QuickTime : Mp4;

    private static async Task<VideoInfo> ReadMovieAsync(BoxReader boxes, Box movie, string contentType)
    {
        TimeSpan? duration = null;
        var hasHeader = false;
        (int? Width, int? Height)? size = null;
        while ((!hasHeader || size is null) && await boxes.NextAsync(movie.End) is { } box)
        {
            if (box.Type == "mvhd" && !hasHeader)
            {
                duration = await ReadDurationAsync(boxes.Reader, box);
                hasHeader = true;
            }
            else if (box.Type == "trak" && size is null)
            {
                size = await ReadVideoTrackAsync(boxes, box);
            }

            boxes.Reader.Position = box.End;
        }

        if (size is null)
            throw new UnsupportedMediaException("The file has no video track.");
        if (!hasHeader)
            throw new UnsupportedMediaException("The video has no movie header.");
        return new VideoInfo(contentType, size.Value.Width, size.Value.Height, duration);
    }

    private static async Task<TimeSpan?> ReadDurationAsync(MediaReader reader, Box box)
    {
        var isLong = await ReadVersionAsync(reader, box) == 1;
        Require(box, isLong ? 32 : 20);
        var times = await reader.ReadAsync(isLong ? 28 : 16);
        var scale = BinaryPrimitives.ReadUInt32BigEndian(times.AsSpan(isLong ? 16 : 8));
        var duration = isLong ? BinaryPrimitives.ReadUInt64BigEndian(times.AsSpan(20)) : BinaryPrimitives.ReadUInt32BigEndian(times.AsSpan(12));
        if (scale == 0 || duration == 0 || duration == (isLong ? ulong.MaxValue : uint.MaxValue))
            return null;

        var ticks = ((UInt128)duration * TimeSpan.TicksPerSecond + scale / 2) / scale;
        return ticks <= (UInt128)TimeSpan.MaxValue.Ticks ? TimeSpan.FromTicks((long)ticks) : null;
    }

    /// <summary>Null if the track is none of video.</summary>
    private static async Task<(int? Width, int? Height)?> ReadVideoTrackAsync(BoxReader boxes, Box track)
    {
        (int? Width, int? Height)? size = null;
        bool? isVideo = null;
        while ((size is null || isVideo is null) && await boxes.NextAsync(track.End) is { } box)
        {
            if (box.Type == "tkhd")
                size = await ReadTrackSizeAsync(boxes.Reader, box);
            else if (box.Type == "mdia")
                isVideo = await IsVideoAsync(boxes, box);
            if (isVideo == false)
                return null;
            boxes.Reader.Position = box.End;
        }

        if (isVideo != true)
            return null;
        return size ?? throw new UnsupportedMediaException("The video track has no header.");
    }

    private static async Task<bool?> IsVideoAsync(BoxReader boxes, Box media)
    {
        while (await boxes.NextAsync(media.End) is { } box)
        {
            if (box.Type == "hdlr")
            {
                Require(box, 12);
                var handler = await boxes.Reader.ReadAsync(12);
                return handler.AsSpan(8).SequenceEqual("vide"u8);
            }

            boxes.Reader.Position = box.End;
        }

        return null;
    }

    private static async Task<(int? Width, int? Height)> ReadTrackSizeAsync(MediaReader reader, Box box)
    {
        var isLong = await ReadVersionAsync(reader, box) == 1;
        var matrix = isLong ? 48 : 36;
        Require(box, 4 + matrix + 44);
        var content = await reader.ReadAsync(matrix + 44);
        int Number(int offset) => BinaryPrimitives.ReadInt32BigEndian(content.AsSpan(offset));

        // The matrix is a b u, c d v, x y w. A quarter turn has only b and c.
        var isTurned = Number(matrix) == 0 && Number(matrix + 16) == 0 && Number(matrix + 4) != 0 && Number(matrix + 12) != 0;
        var width = Pixels(matrix + 36);
        var height = Pixels(matrix + 40);
        return isTurned ? (height, width) : (width, height);

        // 16.16 fixed point
        int? Pixels(int offset) => BinaryPrimitives.ReadUInt32BigEndian(content.AsSpan(offset)) >> 16 is > 0 and var pixels ? (int)pixels : null;
    }

    private static async Task<byte> ReadVersionAsync(MediaReader reader, Box box)
    {
        Require(box, 4);
        return (await reader.ReadAsync(4))[0] is var version and <= 1 ? version : throw new UnsupportedMediaException($"The {box.Type} box has an unknown version.");
    }

    private static void Require(Box box, int length)
    {
        if (box.End - box.Content < length)
            throw new UnsupportedMediaException($"The {box.Type} box is too short.");
    }

    private static async Task<VideoInfo> ReadWebMAsync(MediaReader reader)
    {
        const ulong DocType = 0x4282;
        reader.Position = EbmlSignature.Length;
        var length = await ReadNumberAsync(reader, keepsMarker: false);
        var end = length > (ulong)(reader.Length - reader.Position) ? reader.Length : reader.Position + (long)length;
        for (var i = 0; i < MaxBoxes && reader.Position < end; i++)
        {
            var id = await ReadNumberAsync(reader, keepsMarker: true);
            var size = await ReadNumberAsync(reader, keepsMarker: false);
            if (size > (ulong)(reader.Length - reader.Position))
                break;
            if (id == DocType)
            {
                // The text may be filled up with zeros.
                if (size <= 64 && (await reader.ReadAsync((int)size)).AsSpan().TrimEnd((byte)0).SequenceEqual("webm"u8))
                    return new VideoInfo(WebM);
                break;
            }

            reader.Position += (long)size;
        }

        throw new UnsupportedMediaException("The file is no WebM video.");
    }

    /// <summary>A number of variable length: the leading zero bits of the first byte tell how many bytes follow.</summary>
    private static async Task<ulong> ReadNumberAsync(MediaReader reader, bool keepsMarker)
    {
        var first = await reader.ReadByteAsync();
        if (first == 0)
            throw new UnsupportedMediaException("The WebM header is damaged.");
        var following = System.Numerics.BitOperations.LeadingZeroCount((uint)first) - 24;
        ulong number = keepsMarker ? first : first & (0x7Fu >> following);
        foreach (var next in await reader.ReadAsync(following))
            number = number << 8 | next;
        return number;
    }

    private sealed record Box(string Type, long Content, long End);

    private sealed class BoxReader(MediaReader reader)
    {
        private int count;

        public MediaReader Reader => reader;

        /// <summary>Reads the header at the current position, leaving the position at the content; null at <paramref name="end"/>.</summary>
        /// <param name="end">End of the surrounding box or the file.</param>
        /// <param name="isNested">A box must not be longer than the one around it; only a file can be cut off.</param>
        public async Task<Box?> NextAsync(long end, bool isNested = true)
        {
            var start = reader.Position;
            if (end - start < 8)
                return null;
            if (++count > MaxBoxes)
                throw new UnsupportedMediaException("The video has too many boxes.");

            var header = await reader.ReadAsync(8);
            ulong size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size == 1)
                size = BinaryPrimitives.ReadUInt64BigEndian(await reader.ReadAsync(8));
            else if (size == 0)
                size = (ulong)(end - start);

            var content = reader.Position;
            if (size < (ulong)(content - start) || size > long.MaxValue || (long)size > long.MaxValue - start || isNested && (long)size > end - start)
                throw new UnsupportedMediaException("The video has a damaged box.");
            return new Box(System.Text.Encoding.Latin1.GetString(header, 4, 4), content, start + (long)size);
        }
    }
}
