using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Bfs.Seed.Storage;

/// <summary>
/// A repository in folders of a file server, through <see cref="IBackupFileSystem"/>: the part that SFTP, FTPS and a local
/// folder have in common. It creates the folders of an object before writing it and lists folders below a prefix one by one.
/// </summary>
public sealed class FileSystemBackupRepository : IBackupRepository
{
    private readonly IBackupFileSystem files;
    private readonly ConcurrentDictionary<string, bool> folders = new(StringComparer.Ordinal);

    /// <summary>Creates the repository in the root of <paramref name="files"/>.</summary>
    public FileSystemBackupRepository(IBackupFileSystem files)
    {
        ArgumentNullException.ThrowIfNull(files);
        this.files = files;
    }

    /// <inheritdoc />
    public async Task WriteAsync(string name, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var parts = Split(name);
        for (var depth = 1; depth < parts.Length; depth++)
        {
            var folder = string.Join('/', parts.Take(depth));
            if (folders.ContainsKey(folder))
                continue;
            await files.CreateFolderAsync(folder, cancellationToken);
            folders[folder] = true;
        }

        try
        {
            await files.WriteAsync(name, content, cancellationToken);
        }
        catch
        {
            // Somebody may have removed a folder we remember.
            folders.Clear();
            throw;
        }
    }

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string name, CancellationToken cancellationToken = default)
    {
        Split(name);
        return files.OpenReadAsync(name, cancellationToken);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        if (prefix.Length > 0 && !prefix.EndsWith('/'))
            throw new ArgumentException("A prefix is empty or ends with /.", nameof(prefix));

        var pending = new Stack<string>();
        pending.Push(prefix.TrimEnd('/'));
        while (pending.TryPop(out var folder))
        {
            foreach (var entry in await files.ListAsync(folder, cancellationToken))
            {
                var path = folder.Length == 0 ? entry.Name : $"{folder}/{entry.Name}";
                if (entry.IsFolder)
                    pending.Push(path);
                else
                    yield return new BackupObject(path, entry.Size, entry.LastModified);
            }
        }
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        Split(name);
        return files.DeleteAsync(name, cancellationToken);
    }

    private static string[] Split(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        var parts = name.Split('/');
        if (parts.Any(p => p.Length == 0 || p is "." or ".." || p.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyz0123456789.-_")))
            throw new ArgumentException($"'{name}' is not a name of a repository object.", nameof(name));
        return parts;
    }
}

/// <summary><see cref="IBackupFileSystem"/> in a folder of this machine or a mounted share: for drills, tests and development.</summary>
public sealed class LocalBackupFileSystem : IBackupFileSystem
{
    private readonly string root;

    /// <summary>Uses <paramref name="rootFolder"/>, which is created when missing.</summary>
    public LocalBackupFileSystem(string rootFolder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootFolder);
        root = Path.GetFullPath(rootFolder);
        Directory.CreateDirectory(root);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<BackupFileEntry>> ListAsync(string folder, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var directory = new DirectoryInfo(Resolve(folder));
        IReadOnlyList<BackupFileEntry> entries = !directory.Exists
            ? []
            : [.. directory.EnumerateFileSystemInfos().Select(i => new BackupFileEntry(
                i.Name, i is DirectoryInfo, (i as FileInfo)?.Length ?? 0, new DateTimeOffset(i.LastWriteTimeUtc, TimeSpan.Zero)))];
        return Task.FromResult(entries);
    }

    /// <inheritdoc />
    public Task<Stream?> OpenReadAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult<Stream?>(new FileStream(Resolve(path), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous));
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Task.FromResult<Stream?>(null);
        }
    }

    /// <inheritdoc />
    public async Task WriteAsync(string path, Stream content, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        await using var file = new FileStream(Resolve(path), FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
        await content.CopyToAsync(file, cancellationToken);
    }

    /// <inheritdoc />
    public Task CreateFolderAsync(string folder, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Resolve(folder));
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var file = Resolve(path);
        if (!File.Exists(file))
            return Task.FromResult(false);
        File.Delete(file);
        return Task.FromResult(true);
    }

    private string Resolve(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
        return full == root || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? full
            : throw new ArgumentException($"'{path}' leaves the folder of the repository.", nameof(path));
    }
}
