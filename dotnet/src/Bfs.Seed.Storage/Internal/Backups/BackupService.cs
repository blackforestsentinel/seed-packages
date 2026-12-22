using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A table in the scope of backups (BK-1, BK-4): its declared name, and the one in the storage account (BK-58).</summary>
internal sealed record TableScope(string Name, string Role, bool IsVolatile, string Physical);

/// <summary>A container in the scope of backups.</summary>
internal sealed record ContainerScope(string Name, string Role, string Physical);

/// <summary>A manifest that is in the repository, and what was found instead of one.</summary>
internal sealed record SnapshotSet(List<Manifest> Valid, List<string> Incomplete, List<string> Damaged);

/// <summary><see cref="IBackups"/>. This part: what all operations share, and the ones that only read the repository.</summary>
internal sealed partial class BackupService : IBackups
{
    public const string RoleStore = "Store";
    public const string RoleMigrations = "Migrations";
    public const string RoleFiles = "Files";
    public const string RoleLocks = "Locks";
    public const string RoleCounters = "Counters";
    public const string RoleFailedJobs = "FailedJobs";
    public const string RoleOverflow = "Overflow";
    public const string RoleIncluded = "Included";
    public const string RoleRaw = "Raw";

    private readonly InnerPorts ports;
    private readonly BackupGate gate;
    private readonly StorageLayout names;
    private readonly IStorageBackend backend;
    private readonly string stateTable;
    private readonly IBackupSource source;
    private readonly IBackupRepository? repository;
    private readonly BackupOptions options;
    private readonly IOptions<SentinelStorageOptions> storageOptions;
    private readonly TimeProvider time;
    private readonly StoreRegistry registry;
    private readonly JobRegistry jobs;
    private readonly IServiceProvider services;
    private readonly BackupStateStore state;
    private readonly ILogger logger;

    public BackupService(
        InnerPorts ports, BackupGate gate, IBackupSource source, IOptions<BackupOptions> options, IOptions<SentinelStorageOptions> storageOptions,
        TimeProvider time, StoreRegistry registry, JobRegistry jobs, IServiceProvider services)
    {
        this.ports = ports;
        this.gate = gate;
        this.options = options.Value;
        this.storageOptions = storageOptions;
        this.time = time;
        this.registry = registry;
        this.jobs = jobs;
        this.services = services;
        repository = services.GetService<IBackupRepository>();

        // BK-58: the code below uses declared names; these two turn them into the names of the storage account, as the stores do.
        names = StorageLayout.Create(storageOptions.Value, registry, jobs);
        backend = names.Wrap(ports.Backend);
        this.source = names.IsIdentity ? source : new NamedBackupSource(source, names);
        stateTable = BackupStateStore.TableOf(names, this.options);
        state = new BackupStateStore(ports.Backend, stateTable);
        logger = services.GetService<ILoggerFactory>()?.CreateLogger("Bfs.Seed.Storage.Backups") ?? NullLogger.Instance;
    }

    /// <summary>Takes declared names (SPEC S-2).</summary>
    private IStorageBackend Backend => backend;

    /// <summary>
    /// BK-65: backups must work on the storage the app uses. A backend registered after AddBackups() replaces the write
    /// stop, and backups would still read the backend from before. Checked before either is created.
    /// </summary>
    public static BackupService Create(IServiceProvider services)
    {
        if (services.GetService<IStorageBackend>() is not GatedStorageBackend || services.GetService<IFileBackend>() is not GatedFileBackend)
        {
            throw new InvalidOperationException(
                "IStorageBackend or IFileBackend was registered again after AddBackups(), so backups would not read the storage the app uses. "
                + "Call AddBackups() last: after AddSentinelStorage() and after AddSentinelStorageInMemory() or any other registration of the backends.");
        }

        return ActivatorUtilities.CreateInstance<BackupService>(services);
    }

    private SentinelStorageOptions Storage => storageOptions.Value;

    private DateTimeOffset Now => time.GetUtcNow().ToUniversalTime();

    public async Task<IReadOnlyList<SnapshotInfo>> ListAsync(CancellationToken cancellationToken = default)
    {
        var access = Open();
        await CheckRepositoryAsync(access, create: false, cancellationToken);
        return [.. (await LoadSnapshotsAsync(access, cancellationToken)).Valid.Select(m => m.ToInfo())];
    }

    public async Task<SnapshotInfo?> GetAsync(string snapshotId, CancellationToken cancellationToken = default)
    {
        var access = Open();
        await CheckRepositoryAsync(access, create: false, cancellationToken);
        return (await FindManifestAsync(access, snapshotId, cancellationToken))?.ToInfo();
    }

    public Task<BackupState> GetStateAsync(CancellationToken cancellationToken = default) => state.ReadAsync(cancellationToken);

    public async Task<VerifyResult> VerifyAsync(string snapshotId, VerifyDepth depth = VerifyDepth.Listing, CancellationToken cancellationToken = default)
    {
        var access = Open();
        await CheckRepositoryAsync(access, create: false, cancellationToken);
        var problems = new List<string>();
        if (await FindManifestAsync(access, snapshotId, cancellationToken) is not { } manifest)
            return new VerifyResult(snapshotId, depth, false, 0, [$"Snapshot {snapshotId} does not exist or its manifest is not complete."]);

        var listings = new Dictionary<string, List<(BlobEntry Entry, string ObjectName)>>(StringComparer.Ordinal);
        Dictionary<string, long> expected;
        try
        {
            expected = await ObjectsOfAsync(access, manifest, listings, cancellationToken);
        }
        catch (Exception exception) when (exception is BackupRepositoryException or InvalidDataException)
        {
            return new VerifyResult(snapshotId, depth, false, 0, [exception.Message]);
        }

        var present = await IndexAsync(access, cancellationToken);
        foreach (var (name, size) in expected.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!present.TryGetValue(name, out var found))
                problems.Add($"{name} is missing.");
            else if (found != size)
                problems.Add($"{name} has {found} bytes instead of {size}.");
            else if (depth == VerifyDepth.Content)
                await VerifyContentAsync(access, name, size, problems, cancellationToken);
        }

        if (problems.Count > 0)
            logger.LogError("Backup snapshot {SnapshotId} cannot be restored: {Problems} problem(s), first: {First}", snapshotId, problems.Count, problems[0]);
        return new VerifyResult(snapshotId, depth, problems.Count == 0, expected.Count, problems);
    }

    private static async Task VerifyContentAsync(RepositoryAccess access, string name, long size, List<string> problems, CancellationToken cancellationToken)
    {
        if (name.StartsWith(Layout.Segments, StringComparison.Ordinal))
        {
            try
            {
                var content = await access.ReadAsync(name, cancellationToken) ?? throw new InvalidDataException($"{name} is missing.");
                SegmentCodec.ReadLines(content, Path.GetFileName(name).Split('.')[0]);
            }
            catch (InvalidDataException exception)
            {
                problems.Add($"{name}: {exception.Message}");
            }

            return;
        }

        await using var stream = await access.OpenAsync(name, cancellationToken);
        var length = 0L;
        var buffer = new byte[81920];
        for (int read; stream is not null && (read = await stream.ReadAsync(buffer, cancellationToken)) > 0;)
            length += read;
        if (length != size)
            problems.Add($"{name} holds {length} bytes instead of {size}.");
    }

    private RepositoryAccess Open() => new(
        repository ?? throw new InvalidOperationException("No IBackupRepository is registered. Register one, e.g. with AddLocalBackupRepository or AddAzureBlobBackupRepository."),
        options, time);

    /// <summary>BK-20: the repository belongs to one source, and its format must be known.</summary>
    private async Task CheckRepositoryAsync(RepositoryAccess access, bool create, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.SourceId))
            throw new InvalidOperationException("BackupOptions.SourceId is not set. It names the storage a repository belongs to, e.g. \"myapp-prod\".");

        if (await access.ReadAsync(Layout.RepositoryFile, cancellationToken) is not { } content)
        {
            if (create)
            {
                var info = new RepositoryInfo(Layout.FormatVersion, Guid.NewGuid().ToString("N"), options.SourceId, Now);
                await access.WriteAsync(Layout.RepositoryFile, Encoding.UTF8.GetBytes(BackupStateStore.ToJson(info)), cancellationToken);
            }

            return;
        }

        var found = BackupStateStore.FromJson<RepositoryInfo>(Encoding.UTF8.GetString(content))
            ?? throw new BackupRepositoryException($"{Layout.RepositoryFile} of the repository cannot be read. If it was cut off by a failed first run, delete it.");
        if (found.Format > Layout.FormatVersion)
            throw new BackupRepositoryException($"The repository has format {found.Format}; this version of the library knows up to {Layout.FormatVersion}.");
        if (!string.Equals(found.SourceId, options.SourceId, StringComparison.Ordinal))
            throw new BackupRepositoryException($"The repository belongs to source '{found.SourceId}', not to '{options.SourceId}'. Nothing was read or written.");
    }

    /// <summary>All manifests, newest first. A manifest that is not complete is not a snapshot (BK-18).</summary>
    private static async Task<SnapshotSet> LoadSnapshotsAsync(RepositoryAccess access, CancellationToken cancellationToken)
    {
        var set = new SnapshotSet([], [], []);
        var names = (await access.ListAsync(Layout.Snapshots, cancellationToken)).Select(o => o.Name)
            .Where(n => n.EndsWith(Layout.ManifestFile, StringComparison.Ordinal)).OrderDescending(StringComparer.Ordinal);
        foreach (var name in names)
        {
            var id = name[Layout.Snapshots.Length..^Layout.ManifestFile.Length];
            var (found, manifest) = await access.ReadAsync(name, cancellationToken) is { } content ? ManifestFile.Read(content) : (ManifestState.Incomplete, null);
            if (found == ManifestState.Valid && manifest!.SnapshotId == id && manifest.Format <= Layout.FormatWithAppendBlobs)
                set.Valid.Add(manifest);
            else if (found == ManifestState.Incomplete)
                set.Incomplete.Add(id);
            else
                set.Damaged.Add(id);
        }

        return set;
    }

    private static async Task<Manifest?> FindManifestAsync(RepositoryAccess access, string snapshotId, CancellationToken cancellationToken)
    {
        if (!Layout.IsSnapshotId(snapshotId) || await access.ReadAsync(Layout.Manifest(snapshotId), cancellationToken) is not { } content)
            return null;
        var (found, manifest) = ManifestFile.Read(content);
        if (found == ManifestState.Damaged || (manifest is not null && manifest.Format > Layout.FormatWithAppendBlobs))
            throw new BackupRepositoryException($"The manifest of snapshot {snapshotId} is damaged or of a newer format.");
        return manifest?.SnapshotId == snapshotId ? manifest : null;
    }

    /// <summary>Every object in the folders of segments and blobs, with its size.</summary>
    private static async Task<Dictionary<string, long>> IndexAsync(RepositoryAccess access, CancellationToken cancellationToken)
    {
        var index = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var prefix in new[] { Layout.Segments, Layout.Blobs })
        {
            foreach (var item in await access.ListAsync(prefix, cancellationToken))
                index[item.Name] = item.Size;
        }

        return index;
    }

    /// <summary>Every object a snapshot needs, with the size it must have: its segments, and the blobs its listings name.</summary>
    private static async Task<Dictionary<string, long>> ObjectsOfAsync(
        RepositoryAccess access, Manifest manifest, Dictionary<string, List<(BlobEntry Entry, string ObjectName)>> listings, CancellationToken cancellationToken)
    {
        var objects = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var segment in manifest.Tables.SelectMany(t => t.Segments))
            objects[Layout.Segment(segment.Id)] = segment.Size;
        foreach (var segment in manifest.Containers.SelectMany(c => c.Segments))
        {
            objects[Layout.Segment(segment.Id)] = segment.Size;
            foreach (var (entry, objectName) in await ReadListingAsync(access, segment, listings, cancellationToken))
                objects[objectName] = entry.Size;
        }

        return objects;
    }

    private static async Task<List<(BlobEntry Entry, string ObjectName)>> ReadListingAsync(
        RepositoryAccess access, ManifestSegment segment, Dictionary<string, List<(BlobEntry Entry, string ObjectName)>> listings, CancellationToken cancellationToken)
    {
        if (!listings.TryGetValue(segment.Id, out var entries))
            listings[segment.Id] = entries = [.. (await ReadSegmentAsync(access, segment, cancellationToken)).Select(SegmentCodec.ReadBlob)];
        return entries;
    }

    private static async Task<List<string>> ReadSegmentAsync(RepositoryAccess access, ManifestSegment segment, CancellationToken cancellationToken)
    {
        var content = await access.ReadAsync(Layout.Segment(segment.Id), cancellationToken)
            ?? throw new BackupRepositoryException($"Segment {segment.Id} is missing in the repository.");
        try
        {
            return SegmentCodec.ReadLines(content, segment.Id);
        }
        catch (InvalidDataException exception)
        {
            throw new BackupRepositoryException($"Segment {segment.Id} cannot be read: {exception.Message}", exception);
        }
    }

    /// <summary>BK-1, BK-2: the scope comes from the registered stores and the options, not from a list kept by hand.</summary>
    private (List<TableScope> Tables, List<ContainerScope> Containers) Scope()
    {
        var tables = new List<TableScope>();
        foreach (var model in registry.All)
            Add(model.Table, RoleStore, false);
        Add(Storage.MigrationsTable, RoleMigrations, false);
        Add(Storage.FilesTable, RoleFiles, false);
        Add(Storage.FailedJobsTable, RoleFailedJobs, false);
        Add(Storage.LocksTable, RoleLocks, true);
        Add(Storage.CountersTable, RoleCounters, true);
        foreach (var (name, isVolatile) in options.Tables)
            Add(name, RoleIncluded, isVolatile);

        var containers = new List<ContainerScope> { new(Storage.OverflowContainer, RoleOverflow, names.Container(Storage.OverflowContainer)) };
        AddContainer(Storage.FilesContainer, RoleFiles);

        // BK-62: files can be in these too (SPEC F-20).
        foreach (var name in Storage.FileContainers ?? [])
            AddContainer(name, RoleFiles);

        // BK-67: before the included ones, for the write stop holds until the last container that the library writes.
        foreach (var name in Storage.RawFileContainers)
            AddContainer(name, RoleRaw);
        foreach (var name in options.Containers)
            AddContainer(name, RoleIncluded);

        return (tables, containers);

        void Add(string name, string role, bool isVolatile)
        {
            var physical = names.Table(name);
            if (!StoreRegistry.IsSameTable(physical, stateTable) && tables.All(t => !StoreRegistry.IsSameTable(t.Physical, physical)))
                tables.Add(new(name, role, isVolatile, physical));
        }

        void AddContainer(string name, string role)
        {
            var physical = names.Container(name);
            if (containers.All(c => c.Physical != physical))
                containers.Add(new(name, role, physical));
        }
    }

    /// <summary>
    /// BK-64: whether a partition of a table belongs to a registered store (SPEC K-10). Rows in the other partitions of a
    /// table with confined stores belong to other code and come back as they are. A table no store is registered for any
    /// more counts as the library's.
    /// </summary>
    private bool IsOfAStore(string table, string partitionKey)
    {
        var stores = registry.All.Where(m => StoreRegistry.IsSameTable(m.Table, table)).ToList();
        return stores.Count == 0 || stores.Any(m => m.Scope.Contains(partitionKey));
    }

    /// <summary>The declared container of the file a tracking row stands for (SPEC F-20).</summary>
    private string ContainerOf(TableRow trackingRow) => trackingRow.Columns.GetValueOrDefault("Container") as string ?? Storage.FilesContainer;

    /// <summary>
    /// BK-60: whether a name of the account belongs to an environment with another NamePrefix or NameSuffix. Only asked when
    /// this one has either: with NameScope.All every name of this environment carries them; with NameScope.Library the
    /// tables and containers of the library under other ones are those of another environment.
    /// </summary>
    private bool IsOfOtherNames(string name, bool isTable)
    {
        if (names.IsIdentity)
            return false;
        var comparison = isTable ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (names.AppliesToAll)
            return name.Length < names.Prefix.Length + names.Suffix.Length || !name.StartsWith(names.Prefix, comparison) || !name.EndsWith(names.Suffix, comparison);

        string[] library = isTable
            ? [Storage.MigrationsTable, Storage.FilesTable, Storage.LocksTable, Storage.CountersTable, Storage.FailedJobsTable, options.StateTable]
            : [Storage.OverflowContainer, Storage.FilesContainer];
        foreach (var declared in library)
        {
            var at = name.IndexOf(declared, comparison);
            if (at < 0)
                continue;
            var (prefix, suffix) = (name[..at], name[(at + declared.Length)..]);
            var isPrefix = prefix.Length == 0 || (char.IsAsciiLetter(prefix[0]) && prefix.All(char.IsAsciiLetterOrDigit));
            if (isPrefix && suffix.All(char.IsAsciiLetterOrDigit) && !(prefix.Equals(names.Prefix, comparison) && suffix.Equals(names.Suffix, comparison)))
                return true;
        }

        return false;
    }

    /// <summary>Kinds and indexes of every store; a restore tells by it whether the declaration changed since (BK-38).</summary>
    private Dictionary<string, string> DeclarationDigests() => registry.All.ToDictionary(StoreKey, model =>
    {
        var indexes = model.Indexes.Select(i => $"{i.Name}:{i.Kind}:{string.Join(",", i.Parts.Select(p => p.Column))}:{i.Descending}:{i.KeysDescending}:{i.IsEach}:{i.HasNormalize}").Order(StringComparer.Ordinal);
        var text = $"{string.Join(';', indexes)}|{model.Newest is not null}|{model.NewestAcrossPartitions is not null}";
        return Layout.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
    });

    /// <summary>Stores are told apart by table and kind, confined ones that share a table without a kind (SPEC K-10) by their partitions.</summary>
    private static string StoreKey(StoreModel model) => $"{model.Table.ToLowerInvariant()}|{model.Kind}" + (model.Scope.IsAll ? "" : $"|{model.Scope}");

    private bool IsExcluded(string name) => options.Exclusions.Any(pattern => pattern.EndsWith('*')
        ? name.StartsWith(pattern[..^1], StringComparison.OrdinalIgnoreCase)
        : string.Equals(name, pattern, StringComparison.OrdinalIgnoreCase));

    private void Log(string operation, string? snapshotId, IEnumerable<BackupWarning> warnings)
    {
        foreach (var warning in warnings)
            logger.LogWarning("{Operation} {SnapshotId}: {Code} {Subject}: {Message}", operation, snapshotId ?? "-", warning.Code, warning.Subject ?? "-", warning.Message);
    }

    private static string Summarize(string counts, IReadOnlyCollection<BackupWarning> warnings) =>
        warnings.Count == 0 ? counts : $"{counts}; {warnings.Count} warning(s): {string.Join(" | ", warnings.Take(5).Select(w => $"{w.Code} {w.Subject}: {w.Message}"))}";
}
