using System.Security.Cryptography;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Content of any length, produced while it is read: not seekable, returns fewer bytes than asked for, and records
/// how it is read. Optional bytes at the start and at the end, and an exception at a position.
/// </summary>
public sealed class GeneratedStream(long length, byte[]? head = null, byte[]? tail = null, (long Position, Exception Error)? failure = null) : Stream
{
    private readonly byte[] head = head ?? [];
    private readonly byte[] tail = tail ?? [];

    /// <summary>The largest buffer somebody asked this stream to fill.</summary>
    public int LargestRead { get; private set; }

    /// <summary>How far it was read.</summary>
    public long BytesRead { get; private set; }

    public bool IsDisposed { get; private set; }

    public override bool CanRead => !IsDisposed;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException("This stream is not seekable and does not know its length.");

    public override long Position
    {
        get => throw new NotSupportedException("This stream is not seekable.");
        set => throw new NotSupportedException("This stream is not seekable.");
    }

    /// <summary>The content from a position on.</summary>
    public void Fill(Span<byte> buffer, long position)
    {
        for (var i = 0; i < buffer.Length; i++, position++)
        {
            buffer[i] = position < head.Length ? head[position]
                : position >= length - tail.Length ? tail[position - (length - tail.Length)]
                : (byte)((position * 31) ^ (position >> 11) ^ (position >> 23));
        }
    }

    public string Sha256()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        for (long position = 0; position < length; position += buffer.Length)
        {
            var part = buffer.AsSpan(0, (int)Math.Min(buffer.Length, length - position));
            Fill(part, position);
            hash.AppendData(part);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        LargestRead = Math.Max(LargestRead, buffer.Length);
        if (failure is { } f && BytesRead >= f.Position)
        {
            throw f.Error;
        }

        var end = failure is { } g ? Math.Min(length, g.Position) : length;
        var count = (int)Math.Min(Math.Min(buffer.Length, 100_003), end - BytesRead);
        Fill(buffer[..count], BytesRead);
        BytesRead += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Read(buffer.Span));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException("This stream is not seekable.");

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        IsDisposed = true;
        base.Dispose(disposing);
    }
}
