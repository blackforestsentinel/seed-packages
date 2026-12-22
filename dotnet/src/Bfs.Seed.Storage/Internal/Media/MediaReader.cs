using System.Buffers.Binary;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Reads headers from a seekable stream. A file that ends too early is an <see cref="UnsupportedMediaException"/>.</summary>
internal sealed class MediaReader(Stream stream, CancellationToken cancellationToken)
{
    public long Length => stream.Length;

    public long Position
    {
        get => stream.Position;
        set => stream.Position = value;
    }

    public async Task<byte[]> ReadAsync(int count)
    {
        var buffer = new byte[count];
        return await stream.ReadAtLeastAsync(buffer, count, throwOnEndOfStream: false, cancellationToken) == count
            ? buffer
            : throw new UnsupportedMediaException("The file ends within its headers.");
    }

    public async Task<byte> ReadByteAsync() => (await ReadAsync(1))[0];

    public async Task<ushort> ReadUInt16Async() => BinaryPrimitives.ReadUInt16BigEndian(await ReadAsync(2));
}
