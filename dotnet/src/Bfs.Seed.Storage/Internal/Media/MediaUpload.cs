namespace Bfs.Seed.Storage.Internal;

internal static class MediaUpload
{
    /// <summary>Enough for every signature.</summary>
    private const int SniffLength = 32;

    /// <summary>
    /// Uploads a source that can be read only once: the first bytes tell the content type, the rest is inspected in the
    /// stored file, where the headers can be found without reading everything.
    /// </summary>
    public static async Task<TRef> UploadAsync<TRef>(
        IFileStore files, Stream content, Func<ReadOnlyMemory<byte>, string?> sniff, Func<IFileStore, FileRef, CancellationToken, Task<TRef>> inspect,
        FileUploadOptions? options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(content);
        var start = new byte[SniffLength];
        var count = await content.ReadAtLeastAsync(start, SniffLength, throwOnEndOfStream: false, cancellationToken);
        var contentType = sniff(start.AsMemory(0, count)) ?? throw new UnsupportedMediaException("The content has none of the supported formats.");

        var file = await files.UploadAsync(new PrefixedStream(start.AsMemory(0, count), content), contentType, options, cancellationToken);
        try
        {
            return await inspect(files, file, cancellationToken);
        }
        catch
        {
            await Quietly.RunAsync(() => files.DeleteAsync(file, CancellationToken.None));
            throw;
        }
    }

    /// <summary>The bytes read already, followed by the rest of the source. Leaves the source open.</summary>
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            prefix.Length > 0 ? TakePrefix(buffer.Span) : await rest.ReadAsync(buffer, cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(Span<byte> buffer) => prefix.Length > 0 ? TakePrefix(buffer) : rest.Read(buffer);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int TakePrefix(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, prefix.Length);
            prefix.Span[..count].CopyTo(buffer);
            prefix = prefix[count..];
            return count;
        }
    }
}
