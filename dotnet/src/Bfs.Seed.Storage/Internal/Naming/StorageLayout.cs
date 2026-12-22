using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The tables, containers and queues of a configuration and their names in the storage account (section S). Built from
/// the options and the registries alone. A declared name is one from the options, a store or a job queue; names nobody
/// declared are never changed.
/// </summary>
internal sealed class StorageLayout
{
    private readonly Dictionary<string, string> tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> containers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> queues = new(StringComparer.Ordinal);
    private readonly Dictionary<(StorageResourceKind Kind, string Name), List<StorageUse>> uses = [];
    private readonly HashSet<string> rawContainers = new(StringComparer.Ordinal);

    private StorageLayout(SentinelStorageOptions options, bool? hasMigrations)
    {
        Prefix = options.NamePrefix ?? "";
        Suffix = options.NameSuffix ?? "";
        if (Prefix.Length > 0 && (!char.IsAsciiLetterLower(Prefix[0]) || !Prefix.All(IsLowerOrDigit)))
            throw new StoreConfigurationException($"NamePrefix '{Prefix}' is not valid: lower-case letters and digits, starting with a letter, so that it fits tables, containers and queues.");
        if (!Suffix.All(IsLowerOrDigit))
            throw new StoreConfigurationException($"NameSuffix '{Suffix}' is not valid: lower-case letters and digits, so that it fits tables, containers and queues.");
        if (!Enum.IsDefined(options.NameScope))
            throw new StoreConfigurationException($"NameScope {options.NameScope} is not defined.");
        HasMigrations = hasMigrations;
        AppliesToAll = options.NameScope == NameScope.All;
    }

    public string Prefix { get; }

    public string Suffix { get; }

    /// <summary>True if prefix and suffix also apply to the tables of stores and to queues (<see cref="NameScope.All"/>).</summary>
    public bool AppliesToAll { get; }

    private bool? HasMigrations { get; }

    /// <summary>True if no name changes, so that nothing needs to be wrapped.</summary>
    public bool IsIdentity => Prefix.Length == 0 && Suffix.Length == 0;

    public StorageManifest Manifest => new([.. uses
        .OrderBy(u => u.Key.Kind).ThenBy(u => u.Key.Name, StringComparer.OrdinalIgnoreCase).ThenBy(u => u.Key.Name, StringComparer.Ordinal)
        .Select(u => new StorageResource(u.Key.Kind, u.Key.Name, u.Value))]);

    /// <param name="options">The settings.</param>
    /// <param name="stores">The registered stores.</param>
    /// <param name="jobs">The declared job queues.</param>
    /// <param name="hasMigrations">Whether migrations are registered; null if that is not known.</param>
    /// <exception cref="StoreConfigurationException">a name is invalid, or two different declared names end up as one table</exception>
    public static StorageLayout Create(SentinelStorageOptions options, StoreRegistry stores, JobRegistry jobs, bool? hasMigrations = null)
    {
        var layout = new StorageLayout(options, hasMigrations);
        var all = options.NameScope == NameScope.All;
        var models = stores.All;
        var hasFiles = models.Any(m => m.FileProperties.Count > 0);
        var hasQueues = jobs.Declared.Count > 0;

        foreach (var model in models.OrderBy(m => m.Table, StringComparer.OrdinalIgnoreCase).ThenBy(m => m.Kind, StringComparer.Ordinal).ThenBy(m => m.Type.FullName, StringComparer.Ordinal))
        {
            var description = $"Records of {model.Type.Name}" + (model.Kind is null ? "" : $" (kind {model.Kind})") + (model.Scope.IsAll ? "" : $", {model.Scope}");
            layout.Add(StorageResourceKind.Table, model.Table, all, new StorageUse(StoragePurpose.Records, model.Table, description + ".", false, model.Type));
        }

        layout.AddLibraryTable(options.MigrationsTable, nameof(options.MigrationsTable), StoragePurpose.Migrations, "History and lock of the migrations.", hasMigrations != true);
        layout.AddLibraryTable(options.FilesTable, nameof(options.FilesTable), StoragePurpose.FileTracking, "Tracks files on their way into or out of a record.", !hasFiles);
        layout.AddLibraryTable(options.LocksTable, nameof(options.LocksTable), StoragePurpose.Locks, "Locks and the marks of RunOnceAsync.", true);
        layout.AddLibraryTable(options.CountersTable, nameof(options.CountersTable), StoragePurpose.Counters, "Counters and limits.", true);
        layout.AddLibraryTable(options.FailedJobsTable, nameof(options.FailedJobsTable), StoragePurpose.FailedJobs, "Jobs that failed for good.", !hasQueues);
        layout.AddLibraryContainer(options.OverflowContainer, nameof(options.OverflowContainer), StoragePurpose.Overflow, "Values too large for a column.", !models.Any(m => m.CanOverflow));
        layout.AddLibraryContainer(options.FilesContainer, nameof(options.FilesContainer), StoragePurpose.Files, "Content of files.", !hasFiles);
        layout.AddRawContainers(options, all);

        foreach (var queue in jobs.Declared.GroupBy(j => j.Queue, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            foreach (var job in queue.OrderBy(j => j.Kind, StringComparer.Ordinal))
                layout.Add(StorageResourceKind.Queue, queue.Key, all, new StorageUse(StoragePurpose.Jobs, queue.Key, $"Jobs of kind {job.Kind} ({job.Type.Name}).", false, job.Type));
        }

        return layout;
    }

    public static StorageLayout Create(IServiceProvider services) => Create(
        services.GetRequiredService<IOptions<SentinelStorageOptions>>().Value,
        services.GetRequiredService<StoreRegistry>(),
        services.GetRequiredService<JobRegistry>(),
        services.GetService<IServiceProviderIsService>()?.IsService(typeof(IMigration)));

    /// <summary>The name of a table in the storage account.</summary>
    public string Table(string declared) => tables.GetValueOrDefault(declared, declared);

    /// <summary>The name of a container in the storage account.</summary>
    public string Container(string declared) => containers.GetValueOrDefault(declared, declared);

    /// <summary>F-34: whether a container, by the name the app uses, is one of <see cref="SentinelStorageOptions.RawFileContainers"/> in the storage account.</summary>
    public bool IsRaw(string declared) => rawContainers.Contains(Container(declared));

    /// <summary>The name of a queue in the storage account.</summary>
    public string Queue(string declared) => queues.GetValueOrDefault(declared, declared);

    /// <summary>The name in the storage account of a table of the library that no option of <see cref="SentinelStorageOptions"/> declares, such as the state table of backups.</summary>
    /// <exception cref="StoreConfigurationException">the name is not a table name</exception>
    public string LibraryTable(string declared, string option)
    {
        var name = Prefix + declared + Suffix;
        if (declared is null || !IsTableName(name))
            throw new StoreConfigurationException($"The table name '{name}' ({option} '{declared}' with NamePrefix '{Prefix}' and NameSuffix '{Suffix}') is not valid: 3 to 63 letters and digits, starting with a letter.");
        return name;
    }

    public IStorageBackend Wrap(IStorageBackend backend) => IsIdentity ? backend : new NamedStorageBackend(backend, this);

    public IFileBackend Wrap(IFileBackend backend) => IsIdentity ? backend : new NamedFileBackend(backend, this);

    public IQueueBackend Wrap(IQueueBackend backend) => IsIdentity ? backend : new NamedQueueBackend(backend, this);

    /// <summary>
    /// F-34, S-6: the raw containers belong to the app like the tables of its stores, so they are renamed with them. None of
    /// them may be a container of tracked files or long values, neither as declared nor in the storage account.
    /// </summary>
    private void AddRawContainers(SentinelStorageOptions options, bool rename)
    {
        if (options.RawFileContainers is null)
            throw new StoreConfigurationException("SentinelStorageOptions.RawFileContainers is null.");
        if (options.RawFileContainers.Count == 0)
            return;

        // The storage names of the others as they are without the raw containers.
        var others = new (string Option, string Declared)[] { (nameof(options.OverflowContainer), options.OverflowContainer), (nameof(options.FilesContainer), options.FilesContainer) }
            .Concat((options.FileContainers ?? []).Where(c => c is not null).Select(c => (Option: nameof(options.FileContainers), Declared: c)))
            .Select(o => (o.Option, o.Declared, Name: Container(o.Declared))).ToList();
        foreach (var declared in options.RawFileContainers)
        {
            var name = declared is null ? "" : rename ? Prefix + declared + Suffix : declared;
            if (others.Find(o => o.Declared == declared || o.Name == name) is { Declared: not null } other)
            {
                throw new StoreConfigurationException(
                    $"The container '{declared}' of RawFileContainers ('{name}' in storage) is also {other.Option} '{other.Declared}' ('{other.Name}' in storage). A container is either raw or tracked, so that neither side deletes files of the other.");
            }

            Add(StorageResourceKind.Container, declared!, rename, new StorageUse(StoragePurpose.RawFiles, declared!, "Files the app names itself, not tracked.", false), nameof(options.RawFileContainers));
            rawContainers.Add(name);
        }
    }

    private void AddLibraryTable(string declared, string option, StoragePurpose purpose, string description, bool onDemand) =>
        Add(StorageResourceKind.Table, declared, true, new StorageUse(purpose, declared, description, onDemand), option);

    private void AddLibraryContainer(string declared, string option, StoragePurpose purpose, string description, bool onDemand) =>
        Add(StorageResourceKind.Container, declared, true, new StorageUse(purpose, declared, description, onDemand), option);

    private void Add(StorageResourceKind kind, string declared, bool rename, StorageUse use, string? option = null)
    {
        var source = option is null ? $"'{declared}'" : $"{option} '{declared}'";
        if (declared is null)
            throw new StoreConfigurationException($"{option} is null.");
        var name = rename ? Prefix + declared + Suffix : declared;
        var known = kind switch { StorageResourceKind.Table => tables, StorageResourceKind.Container => containers, _ => queues };
        var comparison = kind == StorageResourceKind.Table ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (known.TryGetValue(declared, out var existing) && !string.Equals(existing, name, comparison))
        {
            // A store in a table of the library: with NameScope.Library one declared name would mean two tables.
            throw new StoreConfigurationException(
                $"The {Word(kind)} {source} is used by a store and by the library, and NamePrefix or NameSuffix apply only to the library (NameScope.Library); give the store another table or use NameScope.All.");
        }

        var isValid = kind == StorageResourceKind.Table ? IsTableName(name) : JobRegistry.IsQueueName(name);
        if (!isValid)
        {
            var rule = kind == StorageResourceKind.Table
                ? "3 to 63 letters and digits, starting with a letter"
                : "3 to 63 lower-case letters, digits and single hyphens, starting and ending with a letter or digit";
            throw new StoreConfigurationException(name == declared
                ? $"The {Word(kind)} name {source} is not valid: {rule}."
                : $"The {Word(kind)} name '{name}' ({source} with NamePrefix '{Prefix}' and NameSuffix '{Suffix}', {name.Length} characters) is not valid: {rule}.");
        }

        known.TryAdd(declared, name);
        var key = (kind, kind == StorageResourceKind.Table ? CanonicalTable(name) : name);
        if (!uses.TryGetValue(key, out var list))
            uses.Add(key, list = []);
        if (list.FirstOrDefault(u => !string.Equals(u.DeclaredName, declared, comparison)) is { } other)
            throw new StoreConfigurationException($"'{other.DeclaredName}' and {source} are the same {Word(kind)} '{name}' once NamePrefix '{Prefix}' and NameSuffix '{Suffix}' are applied; rename one of them.");
        if (!list.Contains(use))
            list.Add(use);
    }

    /// <summary>Table names are case-insensitive; the manifest shows the first spelling.</summary>
    private string CanonicalTable(string name) =>
        uses.Keys.FirstOrDefault(k => k.Kind == StorageResourceKind.Table && StoreRegistry.IsSameTable(k.Name, name)).Name ?? name;

    private static string Word(StorageResourceKind kind) => kind switch
    {
        StorageResourceKind.Table => "table",
        StorageResourceKind.Container => "container",
        _ => "queue",
    };

    private static bool IsLowerOrDigit(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);

    private static bool IsTableName(string name) =>
        name.Length is >= 3 and <= 63 && char.IsAsciiLetter(name[0]) && name.All(char.IsAsciiLetterOrDigit);
}

/// <summary><see cref="IStorageManifest"/> from the registration; the layout is built once.</summary>
internal sealed class StorageManifestService(IServiceProvider services) : IStorageManifest
{
    private readonly Lazy<StorageLayout> layout = new(() => StorageLayout.Create(services));

    public StorageManifest Describe() => layout.Value.Manifest;
}

/// <summary>Passes every call on under the names of the storage account (S-2).</summary>
internal sealed class NamedStorageBackend(IStorageBackend inner, StorageLayout names) : IStorageBackend
{
    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
        inner.GetRowAsync(names.Table(table), partitionKey, rowKey, cancellationToken);

    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        inner.QueryRowsAsync(names.Table(table), filter, maxRows, continuation, cancellationToken);

    public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        inner.GetColumnsAsync(names.Table(table), partitionKey, rowKey, columns, cancellationToken);

    public Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        inner.QueryColumnsAsync(names.Table(table), filter, columns, maxRows, continuation, cancellationToken);

    public Task<IReadOnlyList<Azure.ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default) =>
        inner.ExecuteAsync(names.Table(table), operations, cancellationToken);

    public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
        inner.WriteBlobAsync(names.Container(container), name, content, cancellationToken);

    public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        inner.ReadBlobAsync(names.Container(container), name, cancellationToken);

    public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        inner.DeleteBlobAsync(names.Container(container), name, cancellationToken);

    public Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) =>
        inner.ProbeTableAsync(names.Table(table), write, cancellationToken);

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        inner.ProbeContainerAsync(names.Container(container), write, cancellationToken);
}

/// <summary>Passes every call on under the names of the storage account (S-2).</summary>
internal sealed class NamedFileBackend(IFileBackend inner, StorageLayout names) : IFileBackend
{
    public Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default) =>
        inner.UploadAsync(names.Container(container), name, content, contentType, cancellationToken);

    public Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default) =>
        inner.GetSizeAsync(names.Container(container), name, cancellationToken);

    public Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default) =>
        inner.ReadRangeAsync(names.Container(container), name, offset, count, cancellationToken);

    public Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default) =>
        inner.DeleteAsync(names.Container(container), name, cancellationToken);

    public Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default) =>
        inner.CreateReadUrlAsync(names.Container(container), name, expiresAt, contentType, contentDisposition, cancellationToken);

    public Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        inner.CreateUploadUrlAsync(names.Container(container), name, expiresAt, cancellationToken);

    public Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default) =>
        inner.ReplaceAsync(names.Container(container), name, content, contentType, cancellationToken);

    public Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, Azure.ETag? version, CancellationToken cancellationToken = default) =>
        inner.ReadPartAsync(names.Container(container), name, offset, count, version, cancellationToken);

    public Task<Uri> CreateFileUrlAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken = default) =>
        inner.CreateFileUrlAsync(names.Container(container), name, expiresAt, windowStart, cancellationToken);

    public Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken = default) =>
        inner.ListAsync(names.Container(container), prefix, maxBlobs, continuation, cancellationToken);

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        inner.ProbeContainerAsync(names.Container(container), write, cancellationToken);
}

/// <summary>Passes every send on under the name of the queue in the storage account (S-2).</summary>
internal sealed class NamedQueueBackend(IQueueBackend inner, StorageLayout names) : IQueueBackend
{
    public Task<string> SendAsync(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive, CancellationToken cancellationToken = default) =>
        inner.SendAsync(names.Queue(queue), message, delay, timeToLive, cancellationToken);

    public Task ProbeQueueAsync(string queue, CancellationToken cancellationToken = default) => inner.ProbeQueueAsync(names.Queue(queue), cancellationToken);
}
