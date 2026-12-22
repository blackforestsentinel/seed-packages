using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>Base of all tests: an environment, a clock, and app instances on them.</summary>
public abstract class StorageTest(StorageEnvironment environment) : IAsyncDisposable
{
    private readonly List<TestHost> hosts = [];
    private StorageConnection? raw;

    protected static DateTimeOffset Start { get; } = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    protected StorageEnvironment Env { get; } = environment;

    protected string Table => Env.Table;

    protected FakeTimeProvider Time => Env.Time;

    /// <summary>Direct access to the rows, not logged with any host.</summary>
    protected IStorageBackend Raw => (raw ??= Env.Connect()).Backend;

    /// <summary>Direct access to the files, not logged with any host.</summary>
    protected IFileBackend RawFiles => (raw ??= Env.Connect()).Files;

    /// <summary>An app instance: a service provider of its own on the shared data and clock.</summary>
    protected TestHost Host(Action<IServiceCollection> stores, Action<SentinelStorageOptions>? configure = null) => Host(Time, stores, configure);

    /// <summary>An app instance with a clock of its own, e.g. one that stands still like that of a hung process.</summary>
    protected TestHost Host(TimeProvider time, Action<IServiceCollection> stores, Action<SentinelStorageOptions>? configure = null)
    {
        var host = new TestHost(Env, time, stores, configure);
        hosts.Add(host);
        return host;
    }

    /// <summary>An app instance with one store in <see cref="Table"/>.</summary>
    protected TestHost Host<T>(Action<StoreBuilder<T>> store, Action<SentinelStorageOptions>? configure = null) where T : class =>
        Host(services => services.AddStore(Table, store), configure);

    /// <summary>All rows of a table read past the library, records and internal ones.</summary>
    protected async Task<IReadOnlyList<TableRow>> RawRowsAsync(string? table = null)
    {
        var rows = new List<TableRow>();
        string? continuation = null;
        do
        {
            var page = await Raw.QueryRowsAsync(table ?? Table, null, 1000, continuation);
            rows.AddRange(page.Rows);
            continuation = page.Continuation;
        }
        while (continuation is not null);
        return rows;
    }

    /// <summary>Writes a row past the library, as an app from before it would have.</summary>
    protected Task WriteRawAsync(string partitionKey, string rowKey, params (string Name, object Value)[] columns) =>
        Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Upsert, partitionKey, rowKey, columns.ToDictionary(c => c.Name, c => c.Value))]);

    public async ValueTask DisposeAsync()
    {
        foreach (var host in hosts)
        {
            await host.DisposeAsync();
        }

        await Env.DisposeAsync();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Base of tests that need the log, faults or hooks of the fake.</summary>
public abstract class FakeStorageTest(FakePaging? paging = null) : StorageTest(new FakeEnvironment(paging))
{
    protected FakeStorage Storage => ((FakeEnvironment)Env).Storage;

    protected FakeFiles FileStorage => ((FakeEnvironment)Env).Files;

    protected FakeQueues QueueStorage => ((FakeEnvironment)Env).QueueStorage;
}

/// <summary>One instance of an app that uses the library.</summary>
public sealed class TestHost : IAsyncDisposable
{
    private readonly ServiceProvider services;

    public TestHost(StorageEnvironment environment, TimeProvider time, Action<IServiceCollection> stores, Action<SentinelStorageOptions>? configure)
    {
        Connection = environment.Connect();
        var collection = new ServiceCollection();
        collection.AddSingleton(Connection.Backend);
        collection.AddSingleton(Connection.Files);
        if (Connection.Queues is not null)
        {
            collection.AddSingleton(Connection.Queues);
        }

        collection.AddSingleton(time);
        collection.AddSentinelStorage(options =>
        {
            options.OverflowContainer = environment.OverflowContainer;
            options.MigrationsTable = environment.MigrationsTable;
            options.FilesContainer = environment.FilesContainer;
            options.FilesTable = environment.FilesTable;
            options.LocksTable = environment.LocksTable;
            options.CountersTable = environment.CountersTable;
            options.FailedJobsTable = environment.FailedJobsTable;
            configure?.Invoke(options);
        });
        stores(collection);
        services = collection.BuildServiceProvider();
    }

    public StorageConnection Connection { get; }

    public IStorageBackend Backend => Connection.Backend;

    /// <summary>The fake of this instance, with its log and faults, which include those of the files.</summary>
    public FakeBackend Fake => (FakeBackend)Backend;

    public IFileStore Files => services.GetRequiredService<IFileStore>();

    public IServiceProvider Services => services;

    public ILocks Locks => services.GetRequiredService<ILocks>();

    public ICounters Counters => services.GetRequiredService<ICounters>();

    public IJobQueue Jobs => services.GetRequiredService<IJobQueue>();

    public IJobDispatcher Dispatcher => services.GetRequiredService<IJobDispatcher>();

    public IFailedJobs FailedJobs => services.GetRequiredService<IFailedJobs>();

    public IStore<T> Store<T>() where T : class => services.GetRequiredService<IStore<T>>();

    public Task<IReadOnlyList<string>> MigrateAsync(CancellationToken cancellationToken = default) =>
        services.GetRequiredService<IMigrationRunner>().RunAsync(cancellationToken);

    /// <summary>Starts the hosted services as a host does.</summary>
    public async Task StartAsync()
    {
        IHostedService[] hosted = [.. services.GetServices<IHostedService>()];
        foreach (var service in hosted.OfType<IHostedLifecycleService>())
        {
            await service.StartingAsync(CancellationToken.None);
        }

        foreach (var service in hosted)
        {
            await service.StartAsync(CancellationToken.None);
        }
    }

    public ValueTask DisposeAsync() => services.DisposeAsync();
}
