using Bfs.Seed.Storage.Internal;

namespace Bfs.Seed.Storage;

/// <summary>An image: a file with its size in pixels.</summary>
public sealed record ImageRef : FileRef
{
    /// <summary>Width as displayed, i.e. with the EXIF orientation applied.</summary>
    public required int Width { get; init; }

    /// <summary>Height as displayed.</summary>
    public required int Height { get; init; }
}

/// <summary>A video: a file with its dimensions and length, as far as the format tells.</summary>
public sealed record VideoRef : FileRef
{
    /// <summary>Width as displayed, i.e. with the rotation applied; null when unknown.</summary>
    public int? Width { get; init; }

    /// <summary>Height as displayed; null when unknown.</summary>
    public int? Height { get; init; }

    /// <summary>Length; null when unknown.</summary>
    public TimeSpan? Duration { get; init; }
}

/// <summary>Images and videos on top of <see cref="IFileStore"/>. The content decides the format, not a claimed content type.</summary>
public static class MediaExtensions
{
    /// <summary>Uploads a PNG, JPEG, GIF or WebP image.</summary>
    /// <exception cref="UnsupportedMediaException">the content is none of these; nothing is kept</exception>
    public static Task<ImageRef> UploadImageAsync(this IFileStore files, Stream content, FileUploadOptions? options = null, CancellationToken cancellationToken = default) =>
        MediaUpload.UploadAsync(files, content, ImageInspector.Sniff, AsImageAsync, options, cancellationToken);

    /// <summary>Uploads an MP4, MOV or WebM video.</summary>
    /// <exception cref="UnsupportedMediaException">the content is none of these; nothing is kept</exception>
    public static Task<VideoRef> UploadVideoAsync(this IFileStore files, Stream content, FileUploadOptions? options = null, CancellationToken cancellationToken = default) =>
        MediaUpload.UploadAsync(files, content, VideoInspector.Sniff, AsVideoAsync, options, cancellationToken);

    /// <summary>Inspects an existing file, e.g. after a direct upload. The file is kept even if it is not an image.</summary>
    /// <exception cref="UnsupportedMediaException">the content is not a supported image</exception>
    public static async Task<ImageRef> AsImageAsync(this IFileStore files, FileRef file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        await using var stream = await files.OpenReadAsync(file, cancellationToken);
        var image = await ImageInspector.InspectAsync(new MediaReader(stream, cancellationToken));
        return new ImageRef
        {
            Name = file.Name,
            Container = file.Container,
            Size = file.Size,
            ContentType = image.ContentType,
            FileName = file.FileName,
            Sha256 = file.Sha256,
            UploadedAt = file.UploadedAt,
            Width = image.Width,
            Height = image.Height,
        };
    }

    /// <summary>Inspects an existing file, e.g. after a direct upload. The file is kept even if it is not a video.</summary>
    /// <exception cref="UnsupportedMediaException">the content is not a supported video</exception>
    public static async Task<VideoRef> AsVideoAsync(this IFileStore files, FileRef file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(files);
        await using var stream = await files.OpenReadAsync(file, cancellationToken);
        var video = await VideoInspector.InspectAsync(new MediaReader(stream, cancellationToken));
        return new VideoRef
        {
            Name = file.Name,
            Container = file.Container,
            Size = file.Size,
            ContentType = video.ContentType,
            FileName = file.FileName,
            Sha256 = file.Sha256,
            UploadedAt = file.UploadedAt,
            Width = video.Width,
            Height = video.Height,
            Duration = video.Duration,
        };
    }
}

/// <summary>The content is not an image or video of a supported format, or is damaged.</summary>
public sealed class UnsupportedMediaException(string message) : Exception(message);
