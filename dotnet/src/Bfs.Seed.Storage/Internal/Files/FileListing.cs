using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Prefixes and cursors of <see cref="IFileStore.ListAsync"/> (F-26, F-28).</summary>
internal static class FileListing
{
    public const int MaxPageSize = 1000;

    public const string DefaultContentType = "application/octet-stream";

    /// <summary>The most blobs the port returns per page (F-29).</summary>
    public const int MaxBackendPage = 5000;

    private const string Version = "f1";

    /// <summary>Cursors of a listing with <see cref="FileListOptions.OnlyTracked"/> (F-31).</summary>
    private const string TrackedVersion = "f2";

    private const int ChecksumLength = 6;

    /// <summary>"" for null. A prefix is the start of a blob name: at most as long as one, without control characters.</summary>
    /// <exception cref="ArgumentException">it is no start of a blob name</exception>
    public static string CheckPrefix(string? prefix, string parameter)
    {
        prefix ??= "";
        if (prefix.Length > FilePlaces.MaxNameLength || prefix.Any(char.IsControl))
            throw new ArgumentException($"A prefix has at most {FilePlaces.MaxNameLength} characters and no control characters.", parameter);
        return prefix;
    }

    public static FileEntry Entry(ListedBlob blob, string? container) => new()
    {
        Name = blob.Name,
        Container = container,
        Size = blob.Size,
        ContentType = string.IsNullOrEmpty(blob.ContentType) ? DefaultContentType : blob.ContentType,
        LastModified = blob.LastModified,
    };

    /// <summary>A cursor: the continuation of the backend, bound to container and prefix.</summary>
    public static string WriteCursor(string? container, string prefix, string continuation) =>
        Write($"{Version}\n{Scope(container, prefix)}\n{continuation}");

    /// <summary>The continuation in a cursor of this container and prefix.</summary>
    /// <exception cref="ArgumentException">the cursor is malformed or belongs to another listing</exception>
    public static string ReadCursor(string cursor, string? container, string prefix)
    {
        var parts = Read(cursor, Version, 3);
        if (parts is not [_, var scope, { Length: > 0 } continuation])
            throw Malformed();
        CheckScope(scope, container, prefix);
        return continuation;
    }

    /// <summary>
    /// A cursor of a listing with <see cref="FileListOptions.OnlyTracked"/>: the continuation of the backend page to read next
    /// (null: the first), and the name after which the listing goes on when the page before ended within a backend page.
    /// </summary>
    public static string WriteTrackedCursor(string? container, string prefix, string? continuation, string? after) =>
        Write($"{TrackedVersion}\n{Scope(container, prefix)}\n{(after is null ? "" : Base64Url.EncodeToString(Encoding.UTF8.GetBytes(after)))}\n{continuation}");

    /// <summary>Continuation and name in a cursor of <see cref="WriteTrackedCursor"/>.</summary>
    /// <exception cref="ArgumentException">the cursor is malformed or belongs to another listing</exception>
    public static (string? Continuation, string? After) ReadTrackedCursor(string cursor, string? container, string prefix)
    {
        var parts = Read(cursor, TrackedVersion, 4);
        if (parts is not [_, var scope, var after, var continuation] || after.Length + continuation.Length == 0 || !Base64Url.IsValid(after))
            throw Malformed();
        CheckScope(scope, container, prefix);
        return (continuation.Length == 0 ? null : continuation, after.Length == 0 ? null : Encoding.UTF8.GetString(Base64Url.DecodeFromChars(after)));
    }

    /// <summary>
    /// How many blobs to ask the backend for when a page with <see cref="FileListOptions.OnlyTracked"/> still needs
    /// <paramref name="remaining"/> files: as many, and more once it has shown that only <paramref name="found"/> of
    /// <paramref name="seen"/> blobs were tracked (F-32).
    /// </summary>
    public static int Ask(int remaining, int seen, int found) =>
        seen == 0 ? remaining : (int)Math.Clamp(((long)remaining * seen + Math.Max(found, 1) - 1) / Math.Max(found, 1), remaining, MaxBackendPage);

    private static string Write(string text)
    {
        var content = Encoding.UTF8.GetBytes(text);
        return Base64Url.EncodeToString([.. SHA256.HashData(content).AsSpan(0, ChecksumLength), .. content]);
    }

    /// <summary>The parts of a cursor of the given version.</summary>
    private static string[] Read(string cursor, string version, int count)
    {
        var bytes = new byte[Base64Url.GetMaxDecodedLength(cursor.Length)];
        if (cursor.Length == 0 || !Base64Url.IsValid(cursor) || !Base64Url.TryDecodeFromChars(cursor, bytes, out var length) || length <= ChecksumLength)
            throw Malformed();
        var content = bytes.AsSpan(ChecksumLength, length - ChecksumLength);
        if (!SHA256.HashData(content).AsSpan(0, ChecksumLength).SequenceEqual(bytes.AsSpan(0, ChecksumLength)))
            throw Malformed();

        var text = Encoding.UTF8.GetString(content);
        var other = version == Version ? TrackedVersion : Version;
        if (text.StartsWith(other + "\n", StringComparison.Ordinal))
            throw new ArgumentException("The cursor belongs to a listing with another value of FileListOptions.OnlyTracked.", nameof(cursor));
        var parts = text.Split('\n', count);
        return parts.Length == count && parts[0] == version ? parts : throw Malformed();
    }

    private static void CheckScope(string scope, string? container, string prefix)
    {
        if (scope != Scope(container, prefix))
            throw new ArgumentException("The cursor belongs to a listing of another container or prefix.", "cursor");
    }

    private static ArgumentException Malformed() => new("The cursor is malformed.", "cursor");

    private static string Scope(string? container, string prefix) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{container}\n{prefix}")).AsSpan(0, 8));
}
