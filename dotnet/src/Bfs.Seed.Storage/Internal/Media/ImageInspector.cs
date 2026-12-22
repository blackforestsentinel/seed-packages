using System.Buffers.Binary;

namespace Bfs.Seed.Storage.Internal;

internal sealed record ImageInfo(string ContentType, int Width, int Height);

/// <summary>Reads the size of PNG, JPEG, GIF and WebP images from their headers (F-16).</summary>
internal static class ImageInspector
{
    private const string Png = "image/png";
    private const string Jpeg = "image/jpeg";
    private const string Gif = "image/gif";
    private const string WebP = "image/webp";

    private const int SignatureLength = 12;

    /// <summary>The content type by the signature; null if it is none of the formats.</summary>
    public static string? Sniff(ReadOnlyMemory<byte> start)
    {
        var bytes = start.Span;
        return bytes.StartsWith<byte>([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]) ? Png
            : bytes.StartsWith<byte>([0xFF, 0xD8, 0xFF]) ? Jpeg
            : bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8) ? Gif
            : bytes.Length >= SignatureLength && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8) ? WebP
            : null;
    }

    public static async Task<ImageInfo> InspectAsync(MediaReader reader)
    {
        var start = await reader.ReadAsync((int)Math.Min(SignatureLength, reader.Length));
        var contentType = Sniff(start);
        var (width, height) = contentType switch
        {
            Png => await ReadPngAsync(reader),
            Jpeg => await ReadJpegAsync(reader),
            Gif => await ReadGifAsync(reader),
            WebP => await ReadWebPAsync(reader),
            _ => throw new UnsupportedMediaException("The content is no PNG, JPEG, GIF or WebP image."),
        };
        return width > 0 && height > 0 ? new ImageInfo(contentType, width, height) : throw new UnsupportedMediaException("The image has no valid size.");
    }

    private static async Task<(int Width, int Height)> ReadPngAsync(MediaReader reader)
    {
        reader.Position = 8;
        var header = await reader.ReadAsync(16);
        if (BinaryPrimitives.ReadUInt32BigEndian(header) != 13 || !header.AsSpan(4).StartsWith("IHDR"u8))
            throw new UnsupportedMediaException("The PNG image does not start with its header.");

        // Above 2^31 the numbers turn negative, which counts as no valid size.
        return (BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(8)), BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(12)));
    }

    private static async Task<(int Width, int Height)> ReadGifAsync(MediaReader reader)
    {
        reader.Position = 6;
        var size = await reader.ReadAsync(4);
        return (BinaryPrimitives.ReadUInt16LittleEndian(size), BinaryPrimitives.ReadUInt16LittleEndian(size.AsSpan(2)));
    }

    private static async Task<(int Width, int Height)> ReadWebPAsync(MediaReader reader)
    {
        reader.Position = 12;
        var format = await reader.ReadAsync(4);
        reader.Position = 20;
        if (format.AsSpan().SequenceEqual("VP8 "u8))
        {
            var frame = await reader.ReadAsync(10);
            var isKeyFrame = (frame[0] & 1) == 0;
            if (!isKeyFrame || frame[3] != 0x9D || frame[4] != 0x01 || frame[5] != 0x2A)
                throw new UnsupportedMediaException("The WebP image does not start with a key frame.");
            return (BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(6)) & 0x3FFF, BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(8)) & 0x3FFF);
        }

        if (format.AsSpan().SequenceEqual("VP8L"u8))
        {
            var header = await reader.ReadAsync(5);
            if (header[0] != 0x2F)
                throw new UnsupportedMediaException("The lossless WebP image has no valid header.");
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(1));
            return ((int)(bits & 0x3FFF) + 1, (int)(bits >> 14 & 0x3FFF) + 1);
        }

        if (format.AsSpan().SequenceEqual("VP8X"u8))
        {
            var header = await reader.ReadAsync(10);
            return (ReadUInt24(header.AsSpan(4)) + 1, ReadUInt24(header.AsSpan(7)) + 1);
        }

        throw new UnsupportedMediaException("The WebP image has an unknown format.");
    }

    private static async Task<(int Width, int Height)> ReadJpegAsync(MediaReader reader)
    {
        var isRotated = false;
        var hasExif = false;
        reader.Position = 2;
        while (true)
        {
            if (await reader.ReadByteAsync() != 0xFF)
                throw new UnsupportedMediaException("The JPEG image has a damaged segment.");
            byte marker;
            do
                marker = await reader.ReadByteAsync();
            while (marker == 0xFF);

            if (marker is 0x01 or >= 0xD0 and <= 0xD7)
                continue;
            if (marker is 0x00 or 0xD8 or 0xD9 or 0xDA)
                throw new UnsupportedMediaException("The JPEG image has no frame header.");

            var start = reader.Position;
            var length = await reader.ReadUInt16Async();
            if (length < 2)
                throw new UnsupportedMediaException("The JPEG image has a damaged segment.");

            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                if (length < 7)
                    throw new UnsupportedMediaException("The JPEG image has a damaged frame header.");
                var frame = await reader.ReadAsync(5);
                var height = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(1));
                var width = BinaryPrimitives.ReadUInt16BigEndian(frame.AsSpan(3));
                return isRotated ? (height, width) : (width, height);
            }

            if (marker == 0xE1 && !hasExif)
            {
                var segment = await reader.ReadAsync(length - 2);
                if (segment.AsSpan().StartsWith("Exif\0\0"u8))
                {
                    hasExif = true;
                    isRotated = ReadOrientation(segment.AsSpan(6)) is >= 5 and <= 8;
                }
            }

            reader.Position = start + length;
        }
    }

    /// <summary>Damaged EXIF data does not make an image unreadable; it then has no orientation.</summary>
    private static int ReadOrientation(ReadOnlySpan<byte> tiff)
    {
        const int OrientationTag = 0x0112;
        const int EntryLength = 12;
        if (tiff.Length < 8)
            return 1;
        var isLittleEndian = tiff.StartsWith("II"u8);
        if (!isLittleEndian && !tiff.StartsWith("MM"u8))
            return 1;

        long directory = isLittleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(tiff[4..]) : BinaryPrimitives.ReadUInt32BigEndian(tiff[4..]);
        if (directory + 2 > tiff.Length)
            return 1;
        var count = Short(tiff, (int)directory, isLittleEndian);
        for (var i = 0; i < count; i++)
        {
            var entry = directory + 2 + i * EntryLength;
            if (entry + EntryLength > tiff.Length)
                return 1;
            if (Short(tiff, (int)entry, isLittleEndian) == OrientationTag)
                return Short(tiff, (int)entry + 8, isLittleEndian);
        }

        return 1;

        static int Short(ReadOnlySpan<byte> data, int offset, bool isLittleEndian) =>
            isLittleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]) : BinaryPrimitives.ReadUInt16BigEndian(data[offset..]);
    }

    private static int ReadUInt24(ReadOnlySpan<byte> bytes) => bytes[0] | bytes[1] << 8 | bytes[2] << 16;
}
