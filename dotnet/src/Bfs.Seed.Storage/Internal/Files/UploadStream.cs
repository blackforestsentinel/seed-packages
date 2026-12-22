using System.Security.Cryptography;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Passes a source on while it counts, hashes and limits the bytes. Leaves the source open.</summary>
/// <param name="source">The content.</param>
/// <param name="maxBytes">Limit; null: none.</param>
/// <param name="beforeRead">Called before each asynchronous read.</param>
internal sealed class UploadStream(Stream source, long? maxBytes, Func<CancellationToken, Task> beforeRead) : Stream
{
    private readonly IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private Exception? failure;

    public long BytesRead { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => BytesRead;
        set => throw new NotSupportedException();
    }

    /// <summary>In lower-case hex; ends the calculation.</summary>
    public string GetSha256() => Convert.ToHexStringLower(hash.GetHashAndReset());

    /// <summary>Throws what the source threw, also if the backend has wrapped it.</summary>
    public void ThrowIfFailed()
    {
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await beforeRead(cancellationToken);
        try
        {
            buffer = buffer[..Limit(buffer.Length)];
            var count = await source.ReadAsync(buffer, cancellationToken);
            return Process(buffer.Span, count);
        }
        catch (Exception exception)
        {
            failure ??= exception;
            throw;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(Span<byte> buffer)
    {
        try
        {
            buffer = buffer[..Limit(buffer.Length)];
            return Process(buffer, source.Read(buffer));
        }
        catch (Exception exception)
        {
            failure ??= exception;
            throw;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            hash.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>One byte more than allowed is enough to know that the source is too long.</summary>
    private int Limit(int count) => maxBytes is { } max && max - BytesRead < count ? (int)(max - BytesRead) + 1 : count;

    private int Process(ReadOnlySpan<byte> buffer, int count)
    {
        BytesRead += count;
        if (BytesRead > maxBytes)
            throw new FileTooLargeException(maxBytes.Value);
        hash.AppendData(buffer[..count]);
        return count;
    }
}
