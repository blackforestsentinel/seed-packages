using System.Text.Json;
using Bfs.Seed.Storage;
using Bfs.Seed.Storage.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Bfs.Seed.Storage;

/// <summary>Settings of the library.</summary>
public sealed class SentinelStorageOptions
{
    /// <summary>Blob container for values too large for a column.</summary>
    public string OverflowContainer { get; set; } = "sentinel-overflow";

    /// <summary>Table for the migration history and lock.</summary>
    public string MigrationsTable { get; set; } = "sentinelmigrations";

    /// <summary>Blob container for files.</summary>
    public string FilesContainer { get; set; } = "sentinel-files";

    /// <summary>Table that tracks files on their way into or out of a record.</summary>
    public string FilesTable { get; set; } = "sentinelfiles";

    /// <summary>Age from which <see cref="IFileStore.CleanupAsync"/> deletes a file that belongs to no record.</summary>
    public TimeSpan FileGracePeriod { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Serializer options for JSON columns; null: web defaults, enums as strings, relaxed escaping.</summary>
    public JsonSerializerOptions? JsonOptions { get; set; }

    /// <summary>Age from which the claim of a global unique value whose record does not have it may be taken over.</summary>
    public TimeSpan ClaimTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>A crashed instance blocks migrations at most this long.</summary>
    public TimeSpan MigrationLease { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long to wait for another instance that is migrating; zero: do not wait.</summary>
    public TimeSpan MigrationWait { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Table for locks and the marks of <see cref="ILocks.RunOnceAsync"/>.</summary>
    public string LocksTable { get; set; } = "sentinellocks";

    /// <summary>How long a lock is held without renewal; a crashed holder blocks others at most this long.</summary>
    public TimeSpan LockLease { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Default wait of <see cref="ILocks.AcquireAsync"/> and <see cref="ILocks.RunOnceAsync"/>.</summary>
    public TimeSpan LockWait { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Table for counters.</summary>
    public string CountersTable { get; set; } = "sentinelcounters";

    /// <summary>Table for <see cref="IFailedJobs"/>.</summary>
    public string FailedJobsTable { get; set; } = "sentinelfailedjobs";

    /// <summary>Attempts per job, the first included. Set maxDequeueCount in host.json at least this high.</summary>
    public int JobMaxAttempts { get; set; } = 5;

    /// <summary>Delay before attempt 2, 3, and so on; the last one repeats.</summary>
    public IReadOnlyList<TimeSpan> JobRetryDelays { get; set; } = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30)];

    /// <summary>When the library checks that a job committed with a unit of work was sent (SPEC J-9); longer than any commit takes.</summary>
    public TimeSpan OutboxCheckDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Put before the names of the library's tables and containers in the storage account, and with <see cref="NameScope.All"/>
    /// before those of store tables, job queues and <see cref="RawFileContainers"/>, for environments that share an account (SPEC S-1 to S-3). Lower-case
    /// letters and digits, starting with a letter; empty: none. Changing it means other tables: existing data stays where it is.
    /// </summary>
    public string NamePrefix { get; set; } = "";

    /// <summary>Put behind the same names as <see cref="NamePrefix"/> is put before. Lower-case letters and digits; empty: none.</summary>
    public string NameSuffix { get; set; } = "";

    /// <summary>The names <see cref="NamePrefix"/> and <see cref="NameSuffix"/> apply to.</summary>
    public NameScope NameScope { get; set; } = NameScope.Library;

    /// <summary>
    /// Further blob containers that files may be uploaded to or adopted from (<see cref="FileUploadOptions.Container"/>,
    /// <see cref="FileAdoptOptions.Container"/>); <see cref="FilesContainer"/> is always allowed. References to other containers are
    /// rejected, so that a reference cannot reach any blob of the account (SPEC F-20).
    /// </summary>
    public IReadOnlyList<string> FileContainers { get; set; } = [];

    /// <summary>
    /// Blob containers whose files the app names itself and reads and writes by path with <see cref="IFileStore.Raw"/>, without
    /// tracking (SPEC F-33, F-34). A container is either raw or tracked: one that is also <see cref="FilesContainer"/>,
    /// <see cref="OverflowContainer"/> or in <see cref="FileContainers"/> is a <see cref="StoreConfigurationException"/>. Like the
    /// tables of stores they get <see cref="NamePrefix"/> and <see cref="NameSuffix"/> only with <see cref="NameScope.All"/>;
    /// otherwise environments that share an account share these containers.
    /// </summary>
    public IReadOnlyList<string> RawFileContainers { get; set; } = [];

    /// <summary>
    /// The queue that gets the check messages (J-9) of <see cref="IUnitOfWork.EnqueueRaw"/> for queues not declared with
    /// <see cref="SentinelStorageExtensions.AddJobQueue"/> (SPEC J-15), and of everything a unit of work sends to queues with
    /// <see cref="JobWireFormat.Additive"/>, whose other consumers cannot read them (SPEC J-21). It must be consumed by
    /// <see cref="IJobDispatcher"/>, and only by releases that use the library.
    /// </summary>
    public string? OutboxCheckQueue { get; set; }

    /// <summary>
    /// The time <see cref="IStorageHealth.CheckAsync"/> has for all resources together; what has not answered by then is
    /// <see cref="StorageHealthStatus.TimedOut"/> (SPEC H-5). Positive.
    /// </summary>
    public TimeSpan HealthTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// True (default): the health check also asks whether the app may write to its tables and containers, with a delete of a row
    /// or blob that does not exist, which the service counts as a failed request (404). False: it only reads, for an app that
    /// only reads or where those requests disturb the metrics (SPEC H-3).
    /// </summary>
    public bool HealthChecksWrites { get; set; } = true;

    /// <summary>
    /// Uses the health check covers although the registration does not show that the app has them
    /// (<see cref="StorageUse.OnDemand"/>), e.g. <see cref="StoragePurpose.Locks"/> and <see cref="StoragePurpose.Counters"/> for
    /// an app that uses <see cref="ILocks"/> and <see cref="ICounters"/> (SPEC H-2).
    /// </summary>
    public IReadOnlyList<StoragePurpose> HealthOnDemand { get; set; } = [];

    /// <summary>How long a large unit of work may prepare while it locks its partition; a crashed one blocks writers at most this long (SPEC U-13).</summary>
    public TimeSpan LargeUnitLease { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>How long a write waits for a partition that a large unit of work of another instance has locked; zero: do not wait.</summary>
    public TimeSpan LargeUnitWait { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Registration.</summary>
public static class SentinelStorageExtensions
{
    /// <summary>
    /// Registers the library with <see cref="IFileStore"/>, <see cref="ILocks"/>, <see cref="ICounters"/>, <see cref="IJobQueue"/>,
    /// <see cref="IJobDispatcher"/> and <see cref="IFailedJobs"/>. <see cref="IStorageBackend"/>, <see cref="IFileBackend"/>,
    /// <see cref="IQueueBackend"/> and <see cref="TimeProvider"/> are only registered when missing; the default backends need AddSeedStorage().
    /// </summary>
    public static IServiceCollection AddSentinelStorage(this IServiceCollection services, Action<SentinelStorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        var options = services.AddOptions<SentinelStorageOptions>();
        if (configure is not null)
            options.Configure(configure);

        StoreRegistry.Of(services);
        JobRegistry.Of(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IStorageBackend, AzureStorageBackend>();
        services.TryAddSingleton<IFileBackend, AzureFileBackend>();
        services.TryAddSingleton<StorageCore>();
        services.TryAddSingleton<IStorageManifest, StorageManifestService>();
        services.TryAddSingleton<IStorageHealth, StorageHealthService>();
        services.TryAddSingleton<IFileStore, FileStore>();
        services.TryAddSingleton<IMigrationRunner, MigrationRunner>();
        // A factory, so that apps without queues and SeedStorageClients still pass ValidateOnBuild.
        services.TryAddSingleton<IQueueBackend>(provider => new AzureQueueBackend(provider.GetRequiredService<SeedStorageClients>()));
        services.TryAddSingleton<IUnitRecovery>(provider => provider.GetRequiredService<StorageCore>().Units);
        services.TryAddSingleton<ILocks, LockService>();
        services.TryAddSingleton<ICounters, CounterService>();
        services.TryAddSingleton<ISequences, SequenceService>();
        services.TryAddSingleton<IExpiredRecords, ExpiredRecords>();
        services.TryAddSingleton<JobService>();
        services.TryAddSingleton<IJobQueue>(provider => provider.GetRequiredService<JobService>());
        services.TryAddSingleton<IJobDispatcher>(provider => provider.GetRequiredService<JobService>());
        services.TryAddSingleton<IFailedJobs>(provider => provider.GetRequiredService<JobService>());
        return services;
    }

    /// <summary>Registers <see cref="IStore{T}"/>. A type can be registered once.</summary>
    /// <exception cref="StoreConfigurationException">the declaration is wrong</exception>
    public static IServiceCollection AddStore<T>(this IServiceCollection services, string table, Action<StoreBuilder<T>> configure) where T : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new StoreBuilder<T>();
        configure(builder);
        StoreRegistry.Of(services).Add(builder.Declaration.Build(table));
        return services.AddSingleton<IStore<T>>(provider => new Store<T>(provider.GetRequiredService<StorageCore>()));
    }

    /// <summary>Registers a migration; its dependencies are injected.</summary>
    public static IServiceCollection AddMigration<TMigration>(this IServiceCollection services) where TMigration : class, IMigration
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddScoped<IMigration, TMigration>();
    }

    /// <summary>
    /// Declares a queue and the jobs sent to it. Every app that sends or handles these jobs declares them. A job type belongs to
    /// one queue, and a kind is unique within its queue.
    /// </summary>
    /// <exception cref="StoreConfigurationException">the declaration is wrong</exception>
    public static IServiceCollection AddJobQueue(this IServiceCollection services, string queueName, Action<JobQueueBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        var builder = new JobQueueBuilder();
        configure(builder);
        JobRegistry.Of(services).AddQueue(queueName, builder.Jobs, builder.Legacy, builder.Formats);
        return services;
    }

    /// <summary>Registers the scoped handler of a job type declared with <see cref="AddJobQueue"/>; one per type.</summary>
    public static IServiceCollection AddJobHandler<TJob, THandler>(this IServiceCollection services)
        where TJob : class
        where THandler : class, IJobHandler<TJob>
    {
        ArgumentNullException.ThrowIfNull(services);
        // Checked at the first dispatch (J-2), since queues may be declared after their handlers.
        JobRegistry.Of(services).AddHandler(typeof(TJob), typeof(THandler));
        services.AddScoped<IJobHandler<TJob>, THandler>();
        return services;
    }

    /// <summary>
    /// Registers what runs before an expired record of a type is deleted, see <see cref="IExpiryHandler{T}"/>; one handler per type,
    /// scoped. The order of AddStore and AddExpiryHandler does not matter. A second handler, or one for a type that is not registered
    /// or does not expire, is a <see cref="StoreConfigurationException"/> at the first use of the library (SPEC E-9).
    /// </summary>
    public static IServiceCollection AddExpiryHandler<T, THandler>(this IServiceCollection services)
        where T : class
        where THandler : class, IExpiryHandler<T>
    {
        ArgumentNullException.ThrowIfNull(services);
        StoreRegistry.Of(services).AddExpiryHandler(new ExpiryHandler<T>(typeof(THandler)));
        services.AddScoped<IExpiryHandler<T>, THandler>();
        return services;
    }

    /// <summary>Runs the migrations when the host starts, before it accepts work; a failure stops the start.</summary>
    public static IServiceCollection AddMigrationsOnStartup(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, MigrationStartup>());
        return services;
    }

    /// <summary>
    /// Purges expired records (<see cref="IExpiredRecords.PurgeAsync(CancellationToken)"/>) in the background, once per
    /// <paramref name="interval"/> of the registered <see cref="TimeProvider"/>, the first time one interval after the host started.
    /// A failed purge is logged and tried again at the next interval. Calling it again replaces the interval; there is one service.
    /// Without it nothing purges, unless the app calls <see cref="IExpiredRecords"/> itself. See SPEC E-8.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">the interval is not positive or longer than 30 days</exception>
    public static IServiceCollection AddExpiryPurge(this IServiceCollection services, TimeSpan interval)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (interval <= TimeSpan.Zero || interval > TimeSpan.FromDays(30))
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "The interval must be positive and at most 30 days.");
        services.Replace(ServiceDescriptor.Singleton(new ExpiryPurgeOptions(interval)));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, ExpiryPurgeService>());
        return services;
    }
}
