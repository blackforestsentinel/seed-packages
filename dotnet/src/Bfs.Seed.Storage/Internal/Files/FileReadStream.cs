namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// A file as a seekable stream. Loads parts when they are read: small ones after a seek, so that looking at a header costs
/// little, and larger ones while the reading goes on.
/// </summary>
/// <param name="load">Loads bytes from an offset.</param>
/// <param name="length">Size of the file.</param>
/// <param name="first">The start of the file if it is loaded already.</param>
internal sealed class FileReadStream(Func<long, int, CancellationToken, Task<ReadOnlyMemory<byte>>> load, long length, ReadOnlyMemory<byte> first = default) : Stream
{
    private const int SmallestPart = 64 * 1024;
    private const int LargestPart = 4 * 1024 * 1024;

    private ReadOnlyMemory<byte> part = first;
    private long partStart;
    private int nextPartSize = SmallestPart;
    private long position;
    private bool isDisposed;

    public override bool CanRead => !isDisposed;

    public override bool CanSeek => !isDisposed;

    public override bool CanWrite => false;

    public override long Length => length;

    public override long Position
    {
        get => position;
        set
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            position = value;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(isDisposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (buffer.Length == 0 || position >= length)
            return 0;

        var offset = position - partStart;
        if (offset < 0 || offset >= part.Length)
        {
            await LoadAsync(cancellationToken);
            offset = 0;
            if (part.Length == 0)
                return 0;
        }

        var count = Math.Min(buffer.Length, part.Length - (int)offset);
        part.Slice((int)offset, count).CopyTo(buffer);
        position += count;
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => position + offset,
            SeekOrigin.End => length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin)),
        };
        if (target < 0)
            throw new IOException("A stream cannot be positioned before its beginning.");
        return Position = target;
    }

    public override void Flush()
    {
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        isDisposed = true;
        part = default;
        base.Dispose(disposing);
    }

    private async Task LoadAsync(CancellationToken cancellationToken)
    {
        var isSequential = part.Length > 0 && position == partStart + part.Length;
        nextPartSize = isSequential ? Math.Min(nextPartSize * 4, LargestPart) : SmallestPart;
        var count = (int)Math.Min(nextPartSize, length - position);
        part = await load(position, count, cancellationToken);
        partStart = position;
    }
}
