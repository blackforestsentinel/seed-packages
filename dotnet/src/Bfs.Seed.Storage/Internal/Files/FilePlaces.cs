namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// A file: its container (null for <see cref="SentinelStorageOptions.FilesContainer"/>) and blob name (F-20). <see cref="Key"/> is
/// the PartitionKey of its tracking row: the encoded name, behind "(container)" for other containers. Encoded names never contain
/// '(', so files of different containers never share a row, and the files of the default container keep the rows they always had.
/// </summary>
internal readonly record struct FileId(string? Container, string Name)
{
    public string Key => Container is null ? KeyText.Encode(Name) : $"({Container}){KeyText.Encode(Name)}";
}

/// <summary>Where files are: containers, folders and names (F-20, F-21).</summary>
internal sealed class FilePlaces(StorageCore core)
{
    /// <summary>Azure allows blob names of up to 1,024 characters.</summary>
    public const int MaxNameLength = 1024;

    private const int RandomLength = 32;

    private volatile bool containersChecked;

    private string Default => core.Options.FilesContainer;

    /// <summary>The file a reference names; its container must be declared.</summary>
    /// <exception cref="ArgumentException">the container is not declared</exception>
    public FileId Of(FileRef file)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(file.Name, nameof(file));
        return new FileId(Resolve(file.Container, nameof(file)), file.Name);
    }

    /// <summary>The file a reference names, whatever its container; for files a record had already.</summary>
    public FileId Unchecked(FileRef file) => new(Normalize(file.Container), file.Name);

    /// <summary>The blob container of a file.</summary>
    public string ContainerOf(string? container) => container ?? Default;

    /// <summary>Null for the default container, otherwise a declared one.</summary>
    /// <exception cref="ArgumentException">the container is not declared</exception>
    public string? Resolve(string? container, string parameter)
    {
        CheckDeclarations();
        var normalized = Normalize(container);
        if (IsRaw(normalized))
            throw new ArgumentException($"The container '{container}' is declared in SentinelStorageOptions.RawFileContainers; its files are only reachable through IFileStore.Raw.", parameter);
        if (normalized is not null && !core.Options.FileContainers.Contains(normalized, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"The container '{container}' is not declared in SentinelStorageOptions.FileContainers; files can only be in FilesContainer and those.", parameter);
        }

        return normalized;
    }

    /// <summary>F-34: whether files in this container (null: the default one) are raw, so that nothing tracked may touch them.</summary>
    public bool IsRaw(string? container) => container is not null && core.Names.IsRaw(container);

    /// <summary>F-33: a container declared as raw.</summary>
    /// <exception cref="ArgumentException">the container is not declared in RawFileContainers</exception>
    public string ResolveRaw(string container, string parameter)
    {
        ArgumentNullException.ThrowIfNull(container, parameter);
        return core.Options.RawFileContainers.Contains(container, StringComparer.Ordinal)
            ? container
            : throw new ArgumentException($"The container '{container}' is not declared in SentinelStorageOptions.RawFileContainers.", parameter);
    }

    /// <summary>F-33: the path of a raw file or folder. Refuses only what is dangerous or no blob name.</summary>
    /// <exception cref="ArgumentException">it is no path</exception>
    public static void CheckPath(string path, string parameter)
    {
        ArgumentNullException.ThrowIfNull(path, parameter);
        if (path.Length is 0 or > MaxNameLength)
            throw new ArgumentException($"A path has 1 to {MaxNameLength} characters.", parameter);
        if (path.Any(c => char.IsControl(c) || c == '\\') || !RecordDraft.IsWellFormed(path))
            throw new ArgumentException("A path must not contain '\\', control characters or halves of surrogate pairs.", parameter);
        if (path.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new ArgumentException($"The path '{path}' has an empty, \".\" or \"..\" segment, or starts or ends with '/'.", parameter);
    }

    /// <summary>A new name, in the folder if one is given (F-3, F-21).</summary>
    /// <exception cref="ArgumentException">the folder is not valid or the name would be too long</exception>
    public FileId NewFile(string? container, string? folder, string parameter)
    {
        var random = Guid.NewGuid().ToString("N");
        if (folder is null)
            return new FileId(container, random);

        CheckFolder(folder, parameter);
        var file = new FileId(container, $"{folder}/{random}");
        if (file.Name.Length > MaxNameLength || file.Key.Length > KeyText.MaxLength)
            throw new ArgumentException($"The folder is too long: the blob name and its tracking key may have at most {MaxNameLength} characters.", parameter);
        return file;
    }

    /// <summary>F-22: names of blobs that can be adopted.</summary>
    /// <exception cref="ArgumentException">the name is empty, too long, or cannot be tracked</exception>
    public static void CheckName(FileId file, string parameter)
    {
        if (file.Name.Length is 0 or > MaxNameLength || file.Name.Any(char.IsControl))
            throw new ArgumentException($"A blob name has 1 to {MaxNameLength} characters and no control characters.", parameter);
        if (file.Key.Length > KeyText.MaxLength)
            throw new ArgumentException($"The blob name cannot be tracked: its key has {file.Key.Length} characters after encoding; {KeyText.MaxLength} are allowed.", parameter);
    }

    /// <summary>True for keys that <see cref="FileId.Key"/> can produce; anything else names no file.</summary>
    public static bool IsKey(string key) =>
        key.Length is > 0 and <= KeyText.MaxLength && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or ':' or '_' or '{' or '(' or ')' or '-');

    /// <summary>Azure container names: 3 to 63 lower-case letters, digits and single hyphens, starting and ending with a letter or digit.</summary>
    public static bool IsContainerName(string? name) =>
        name is { Length: >= 3 and <= 63 }
        && name.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')
        && name[0] != '-' && name[^1] != '-' && !name.Contains("--", StringComparison.Ordinal);

    private string? Normalize(string? container) => container is null || container == Default ? null : container;

    private static void CheckFolder(string folder, string parameter)
    {
        if (folder.Length == 0 || folder.Length > MaxNameLength - RandomLength - 1)
            throw new ArgumentException($"A folder has 1 to {MaxNameLength - RandomLength - 1} characters.", parameter);
        if (folder.Any(c => char.IsControl(c) || c == '\\'))
            throw new ArgumentException("A folder must not contain '\\' or control characters.", parameter);
        if (folder.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".." || string.IsNullOrWhiteSpace(segment)))
            throw new ArgumentException($"The folder '{folder}' has an empty, blank, \".\" or \"..\" segment, or starts or ends with '/'.", parameter);
    }

    /// <summary>F-20: the declared containers are checked at the first use, like other options.</summary>
    private void CheckDeclarations()
    {
        if (containersChecked)
            return;
        foreach (var name in core.Options.FileContainers ?? throw new InvalidOperationException("SentinelStorageOptions.FileContainers is null."))
        {
            if (!IsContainerName(name))
                throw new InvalidOperationException($"SentinelStorageOptions.FileContainers contains '{name}', which is no container name: 3 to 63 lower-case letters, digits and single hyphens.");
            if (name == core.Options.OverflowContainer)
                throw new InvalidOperationException($"SentinelStorageOptions.FileContainers contains the OverflowContainer '{name}', which belongs to the library.");
        }

        containersChecked = true;
    }
}
