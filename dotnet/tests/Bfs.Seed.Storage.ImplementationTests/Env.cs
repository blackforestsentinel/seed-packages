using Bfs.Seed.Storage;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>An app on the fakes. Further instances share the storage.</summary>
public sealed class Env : IAsyncDisposable
{
    private readonly Action<IServiceCollection> configure;
    private readonly List<Env> family;
    private bool disposed;

    public Env(Action<IServiceCollection> configure, Env? shared = null)
        : this(configure, shared, shared?.ConnectionString)
    {
    }

    private Env(Action<IServiceCollection> configure, Env? shared, string? connectionString)
    {
        ConnectionString = connectionString;
        this.configure = configure;
        family = shared?.family ?? [];
        Time = shared?.Time ?? new TestClock(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        Faults = shared?.Faults ?? new Faults();
        Tables = shared?.Tables ?? new FakeTables(Faults);
        Blobs = shared?.Blobs ?? new FakeFiles(Faults);
        Queues = shared?.Queues ?? new FakeQueues(Faults, Time);
        Services = Build();
        lock (family)
            family.Add(this);
    }

    /// <summary>Set: Azure backends instead of the fakes.</summary>
    public string? ConnectionString { get; private init; }

    public static Env OnAzurite(Action<IServiceCollection> configure, string connectionString) => new(configure, null, connectionString);

    public FakeTimeProvider Time { get; }
    public Faults Faults { get; }
    public FakeTables Tables { get; }
    public FakeFiles Blobs { get; }
    public FakeQueues Queues { get; }
    public ILocks Locks => Services.GetRequiredService<ILocks>();
    public ICounters Counters => Services.GetRequiredService<ICounters>();
    public IJobQueue Jobs => Services.GetRequiredService<IJobQueue>();
    public IJobDispatcher Dispatcher => Services.GetRequiredService<IJobDispatcher>();
    public IFailedJobs FailedJobs => Services.GetRequiredService<IFailedJobs>();
    public ServiceProvider Services { get; }
    public IFileStore Files => Services.GetRequiredService<IFileStore>();
    public IMigrationRunner Migrations => Services.GetRequiredService<IMigrationRunner>();

    public IStore<T> Store<T>() where T : class => Services.GetRequiredService<IStore<T>>();

    /// <summary>
    /// On Azurite: deletes the tables, containers and queues of this env and of every <see cref="Another"/> of it, and only those:
    /// the names come from the <see cref="IStorageManifest"/> of each, so that other runs on the same Azurite are left alone.
    /// A failure of the clean-up is written to the error output and not thrown, so that it never hides the failure of a test.
    /// On the fakes it only disposes the services.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;
        if (ConnectionString is null)
        {
            await Services.DisposeAsync();
            return;
        }

        Env[] all;
        lock (family)
            all = [.. family];
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var containers = new HashSet<string>(StringComparer.Ordinal);
        var queues = new HashSet<string>(StringComparer.Ordinal);
        var failures = new List<Exception>();
        SeedStorageClients? clients = null;
        // Names of SentinelStorageOptions that a test left at their defaults are shared with other runs: never deleted.
        var defaults = typeof(SentinelStorageOptions).GetProperties().Where(p => p.PropertyType == typeof(string) && p.GetIndexParameters().Length == 0)
            .Select(p => p.GetValue(new SentinelStorageOptions()) as string).Where(v => !string.IsNullOrEmpty(v)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var env in all)
        {
            try
            {
                clients ??= env.Services.GetRequiredService<SeedStorageClients>();
                foreach (var resource in env.Services.GetRequiredService<IStorageManifest>().Describe().Resources.Where(r => !defaults.Contains(r.Name)))
                    (resource.Kind switch { StorageResourceKind.Table => tables, StorageResourceKind.Container => containers, _ => queues }).Add(resource.Name);
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }

        if (clients is not null)
        {
            foreach (var table in tables)
                await TryAsync(() => clients.Tables.DeleteTableAsync(table));
            foreach (var container in containers)
                await TryAsync(() => clients.Blobs.GetBlobContainerClient(container).DeleteIfExistsAsync());
            foreach (var queue in queues)
                await TryAsync(() => clients.Queues.GetQueueClient(queue).DeleteIfExistsAsync());
        }

        foreach (var env in all)
        {
            env.disposed = true;
            await TryAsync(async () => await env.Services.DisposeAsync());
        }

        // Never thrown: a failing clean-up must not replace or hide the failure of the test that is being disposed.
        if (failures.Count > 0)
            Console.Error.WriteLine("Clean-up of Azurite failed: " + string.Join(" | ", failures.Select(f => f.Message)));

        async Task TryAsync(Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception e)
            {
                failures.Add(e);
            }
        }
    }

    public Env Another(Action<IServiceCollection>? other = null) => new(other ?? configure, this);

    /// <summary>
    /// The first statement of a test that moves the clock: from here on the fakes see every continuation of the test and
    /// of the library it calls (<see cref="FlowContext"/>), so that <see cref="SettleAsync"/> knows when the library is at rest.
    /// </summary>
    public void TrackFlow() => Faults.Flow.Track();

    /// <summary>
    /// Waits until the library is at rest on the fakes, see <see cref="Faults.WhenAtRestAsync"/>: what the test or a timer
    /// started has run on to a wait on the clock or to its end. Only then does the next <c>Advance</c> find the timers it is
    /// meant for. Not a pause; the minute is a guard against a call that a hook of a test never lets go.
    /// </summary>
    public Task SettleAsync()
    {
        if (ConnectionString is not null)
            throw new InvalidOperationException("Only the fakes tell when the library is at rest.");
        if (SynchronizationContext.Current != Faults.Flow)
            throw new InvalidOperationException("Call TrackFlow() as the first statement of the test: without it the fakes do not see all the library does between its calls.");
        return WaitAsync();

        async Task WaitAsync()
        {
            // Not in the flow: the test itself counts until it waits here.
            FlowContext.Leave();
            try
            {
                await Faults.WhenAtRestAsync().WaitAsync(TimeSpan.FromMinutes(1)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Assert.Fail($"The library is not at rest after a minute of real time: {Faults.Busy} call(s) or continuation(s) are under way.");
            }
        }
    }

    /// <summary>Advances the clock in steps and lets the library come to rest before the first and after each.</summary>
    public async Task AdvanceAsync(TimeSpan total, TimeSpan step)
    {
        await SettleAsync();
        for (var done = TimeSpan.Zero; done < total; done += step)
        {
            Time.Advance(step);
            await SettleAsync();
        }
    }

    private ServiceProvider Build()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(Time);
        if (ConnectionString is null)
        {
            services.AddSingleton<IStorageBackend>(Tables);
            services.AddSingleton<IFileBackend>(Blobs);
            services.AddSingleton<IQueueBackend>(Queues);
        }
        else
        {
            services.AddSingleton(new SeedStorageClients(Options.Create(new SeedStorageOptions { ConnectionString = ConnectionString })));
        }

        services.AddSentinelStorage();
        configure(services);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
