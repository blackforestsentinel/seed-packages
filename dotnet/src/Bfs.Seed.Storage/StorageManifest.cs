namespace Bfs.Seed.Storage;

/// <summary>Which names <see cref="SentinelStorageOptions.NamePrefix"/> and <see cref="SentinelStorageOptions.NameSuffix"/> apply to.</summary>
public enum NameScope
{
    /// <summary>The tables and containers of the library itself, those named in <see cref="SentinelStorageOptions"/>.</summary>
    Library,

    /// <summary>Also the tables of all stores, the job queues and <see cref="SentinelStorageOptions.RawFileContainers"/>.</summary>
    All,
}

/// <summary>
/// Lists every table, blob container and queue the registered configuration uses, under the names they have in the
/// storage account (SPEC section S). Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>. It reads
/// only the registration and the options, never storage, so it also works where no storage account is reachable, for
/// example to generate infrastructure definitions or to tell a backup what to copy.
/// </summary>
public interface IStorageManifest
{
    /// <summary>The resources, tables first, then containers, then queues, each in ordinal order of their names.</summary>
    /// <exception cref="StoreConfigurationException">a name is not valid for its resource, also after prefix and suffix were applied</exception>
    StorageManifest Describe();
}

/// <summary>What an app's configuration needs in its storage account.</summary>
/// <param name="Resources">Every table, container and queue once.</param>
public sealed record StorageManifest(IReadOnlyList<StorageResource> Resources)
{
    /// <summary>The tables.</summary>
    public IEnumerable<StorageResource> Tables => Resources.Where(r => r.Kind == StorageResourceKind.Table);

    /// <summary>The blob containers.</summary>
    public IEnumerable<StorageResource> Containers => Resources.Where(r => r.Kind == StorageResourceKind.Container);

    /// <summary>The queues.</summary>
    public IEnumerable<StorageResource> Queues => Resources.Where(r => r.Kind == StorageResourceKind.Queue);
}

/// <summary>A table, container or queue.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Name">Its name in the storage account, with prefix and suffix.</param>
/// <param name="Uses">What it is used for; several stores can share a table.</param>
public sealed record StorageResource(StorageResourceKind Kind, string Name, IReadOnlyList<StorageUse> Uses)
{
    /// <summary>True if the library touches it only when the app uses the feature behind it; false if the registered stores, jobs or migrations need it.</summary>
    public bool OnDemand => Uses.All(u => u.OnDemand);
}

/// <summary>One use of a <see cref="StorageResource"/>.</summary>
/// <param name="Purpose">What for.</param>
/// <param name="DeclaredName">The name as registered, without prefix and suffix.</param>
/// <param name="Description">A sentence for people, such as the record type and its partitions.</param>
/// <param name="OnDemand">True if nothing in the registration shows that the feature is used.</param>
/// <param name="RecordType">The type of a store or job; null for the library's own resources and for raw containers.</param>
public sealed record StorageUse(StoragePurpose Purpose, string DeclaredName, string Description, bool OnDemand, Type? RecordType = null);

/// <summary>The kind of a <see cref="StorageResource"/>.</summary>
public enum StorageResourceKind
{
    /// <summary>A table.</summary>
    Table,

    /// <summary>A blob container.</summary>
    Container,

    /// <summary>A queue.</summary>
    Queue,
}

/// <summary>What a <see cref="StorageResource"/> is used for.</summary>
public enum StoragePurpose
{
    /// <summary>The records of a store, with their index rows and claims.</summary>
    Records,

    /// <summary>History and lock of the migrations (<see cref="SentinelStorageOptions.MigrationsTable"/>).</summary>
    Migrations,

    /// <summary>Files on their way into or out of a record (<see cref="SentinelStorageOptions.FilesTable"/>).</summary>
    FileTracking,

    /// <summary>Locks (<see cref="SentinelStorageOptions.LocksTable"/>).</summary>
    Locks,

    /// <summary>Counters (<see cref="SentinelStorageOptions.CountersTable"/>).</summary>
    Counters,

    /// <summary>Jobs that failed for good (<see cref="SentinelStorageOptions.FailedJobsTable"/>).</summary>
    FailedJobs,

    /// <summary>Values too large for a column (<see cref="SentinelStorageOptions.OverflowContainer"/>).</summary>
    Overflow,

    /// <summary>File content (<see cref="SentinelStorageOptions.FilesContainer"/>).</summary>
    Files,

    /// <summary>The messages of a job queue.</summary>
    Jobs,

    /// <summary>Files the app names itself, not tracked (<see cref="SentinelStorageOptions.RawFileContainers"/>).</summary>
    RawFiles,
}
