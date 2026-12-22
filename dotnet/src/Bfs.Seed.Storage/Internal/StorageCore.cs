using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The parts of the library that every store shares; one instance per service provider.</summary>
internal sealed class StorageCore
{
    private readonly Lazy<IQueueBackend> queues;

    public StorageCore(
        IStorageBackend backend, IFileBackend files, IOptions<SentinelStorageOptions> options, TimeProvider time, StoreRegistry registry, JobRegistry jobs,
        IServiceProvider services)
    {
        // The names in the storage account (S-2); a wrong one stops the first use of the library.
        Names = StorageLayout.Create(options.Value, registry, jobs);
        backend = Names.Wrap(backend);

        // Resolved on first use: stores work without a queue backend (the default one needs SeedStorageClients).
        queues = new Lazy<IQueueBackend>(() => Names.Wrap(services.GetRequiredService<IQueueBackend>()));
        Jobs = jobs;
        Backend = backend;
        FileBackend = Names.Wrap(files);
        Options = options.Value;
        Time = time;
        // E-9: like the names, a wrong registration stops the first use, since stores may be added after their handlers.
        registry.ValidateExpiryHandlers();
        Registry = registry;
        ExpiryHandlers = new ExpiryHandlers(services);
        Mapper = new RecordMapper(backend, Options);
        Clock = new CreationClock(time);
        Claims = new UniqueClaims(this);
        FilePlaces = new FilePlaces(this);
        GlobalRows = new GlobalIndexRows(this);
        FileRows = new FileRows(this);
        FileTracker = new FileTracker(this);
        Writes = new WritePipeline(this);
        Units = new LargeUnits(this);
    }

    public StorageLayout Names { get; }

    public IStorageBackend Backend { get; }

    public IFileBackend FileBackend { get; }

    public IQueueBackend Queues => queues.Value;

    public JobRegistry Jobs { get; }

    public SentinelStorageOptions Options { get; }

    public TimeProvider Time { get; }

    public StoreRegistry Registry { get; }

    public ExpiryHandlers ExpiryHandlers { get; }

    public RecordMapper Mapper { get; }

    public CreationClock Clock { get; }

    public UniqueClaims Claims { get; }

    public FilePlaces FilePlaces { get; }
    public GlobalIndexRows GlobalRows { get; }

    public FileRows FileRows { get; }

    public FileTracker FileTracker { get; }

    public WritePipeline Writes { get; }

    public LargeUnits Units { get; }

    public DateTimeOffset Now => Time.GetUtcNow().ToUniversalTime();

    public StoreModel Require(Type type) => Registry.Find(type)
        ?? throw new InvalidOperationException($"{type.Name} is not registered; call AddStore<{type.Name}>().");

    /// <summary>Executes one operation and returns the new ETag, or null if it was rejected.</summary>
    public async Task<Azure.ETag?> TryExecuteAsync(string table, RowOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            return (await Backend.ExecuteAsync(table, [operation], cancellationToken))[0];
        }
        catch (RowOperationException)
        {
            return null;
        }
    }
}
