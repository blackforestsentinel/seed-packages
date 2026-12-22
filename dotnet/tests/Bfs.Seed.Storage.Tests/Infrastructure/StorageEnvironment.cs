using System.Globalization;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Bfs.Seed.Storage;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>What a client gets that uses a signed link.</summary>
public sealed record LinkResponse(int Status, byte[] Body, string? ContentType = null, string? ContentDisposition = null)
{
    public bool IsSuccess => Status is >= 200 and < 300;
}

/// <summary>The ports of one app instance.</summary>
public sealed record StorageConnection(IStorageBackend Backend, IFileBackend Files, FakeConnection? Fake, IQueueBackend? Queues = null);

/// <summary>Where a test stores its data. Every test has an environment of its own.</summary>
public abstract class StorageEnvironment : IAsyncDisposable
{
    private readonly string suffix = Guid.NewGuid().ToString("N")[..20];
    private int extraTables;

    /// <summary>Table of the test.</summary>
    public string Table => $"t{suffix}";

    /// <summary>A second table.</summary>
    public string OtherTable => $"o{suffix}";

    public string MigrationsTable => $"m{suffix}";

    public string OverflowContainer => $"c{suffix}";

    public string FilesContainer => $"f{suffix}";

    public string FilesTable => $"f{suffix}";

    public string LocksTable => $"l{suffix}";

    public string CountersTable => $"n{suffix}";

    public string FailedJobsTable => $"j{suffix}";

    /// <summary>A queue of the test.</summary>
    public string Queue => $"q{suffix}";

    /// <summary>A second queue.</summary>
    public string OtherQueue => $"r{suffix}";

    /// <summary>All queues the test may have used.</summary>
    protected IEnumerable<string> Queues => [Queue, OtherQueue];

    /// <summary>What the Functions host does with the queues.</summary>
    public abstract QueueDriver QueueHost { get; }

    /// <summary>The backend calls of all connections that are under way, see <see cref="Clock.SettleAsync"/>.</summary>
    public BackendActivity Activity { get; } = new();

    /// <summary>
    /// The first statement of a test that moves the clock: from here on the environment sees every continuation of the
    /// test and of the library it calls (<see cref="FlowContext"/>), so that <see cref="Clock.SettleAsync"/> knows when the
    /// library is idle.
    /// </summary>
    public void TrackFlow() => Activity.Flow.Track();

    /// <summary>The clock of the test. Starts now on Azurite, because the service checks the expiry of links with its own.</summary>
    public abstract FakeTimeProvider Time { get; }

    /// <summary>All tables the test may have created.</summary>
    protected IEnumerable<string> Tables => [Table, OtherTable, MigrationsTable, FilesTable, LocksTable, CountersTable, FailedJobsTable, .. Enumerable.Range(1, extraTables).Select(i => $"x{suffix}{i}")];

    /// <summary>A name for one more table.</summary>
    public string NewTable() => $"x{suffix}{++extraTables}";

    /// <summary>A new connection to the same data, as another instance of the app has it.</summary>
    public abstract StorageConnection Connect();

    /// <summary>A GET on a link, as a browser does it.</summary>
    public abstract Task<LinkResponse> GetLinkAsync(Uri link);

    /// <summary>A PUT on a link, as a client with an upload ticket does it.</summary>
    public abstract Task<LinkResponse> PutLinkAsync(Uri link, IReadOnlyDictionary<string, string> headers, byte[] content);

    public abstract ValueTask DisposeAsync();
}

/// <summary>In memory.</summary>
public sealed class FakeEnvironment : StorageEnvironment
{
    private readonly FakePaging? paging;

    public FakeEnvironment(FakePaging? paging = null)
    {
        this.paging = paging;
        Files.Time = Time;
        QueueStorage = new(Time);
        QueueHost = new FakeQueueDriver(QueueStorage, Time);
    }

    public FakeStorage Storage { get; } = new();

    public FakeFiles Files { get; } = new();

    /// <summary>The queues, with their limits; time comes from <see cref="Time"/>.</summary>
    public FakeQueues QueueStorage { get; }

    public override QueueDriver QueueHost { get; }

    public override FakeTimeProvider Time { get; } = new TestClock(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero));

    public override StorageConnection Connect()
    {
        var connection = new FakeConnection(Activity);
        return new(new FakeBackend(Storage, connection, paging), new FakeFileBackend(Files, connection, paging), connection, new FakeQueueBackend(QueueStorage, connection));
    }

    public override Task<LinkResponse> GetLinkAsync(Uri link) => Task.FromResult(Files.Get(link, Time.GetUtcNow()));

    public override Task<LinkResponse> PutLinkAsync(Uri link, IReadOnlyDictionary<string, string> headers, byte[] content) => Files.PutAsync(link, headers, content, Time.GetUtcNow());

    public override ValueTask DisposeAsync()
    {
        Files.Dispose();
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// <see cref="AzureStorageBackend"/> on Azurite. Only with SENTINEL_STORAGE_AZURITE=true, otherwise the test is
/// skipped; if Azurite is not reachable then, the test fails. Azurite runs on its default ports, or on those of the
/// connection string in SENTINEL_STORAGE_AZURITE_CONNECTION, as in the ImplementationTests.
/// </summary>
public sealed class AzuriteEnvironment : StorageEnvironment
{
    public const string Variable = "SENTINEL_STORAGE_AZURITE";
    public const string ConnectionVariable = "SENTINEL_STORAGE_AZURITE_CONNECTION";
    private static readonly Lazy<string?> Unreachable = new(Probe);
    private static readonly HttpClient Http = new();

    private readonly SeedStorageClients clients;

    /// <summary>The connection string of the Azurite that the tests use.</summary>
    public static string ConnectionString { get; } =
        Environment.GetEnvironmentVariable(ConnectionVariable) is { Length: > 0 } given ? given : "UseDevelopmentStorage=true";

    public AzuriteEnvironment()
    {
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable(Variable), "true", StringComparison.OrdinalIgnoreCase),
            $"Needs Azurite: start it and set {Variable}=true.");
        Assert.True(Unreachable.Value is null, $"{Variable}=true, but Azurite is not reachable: {Unreachable.Value}. Start it with: azurite --skipApiVersionCheck");
        clients = new SeedStorageClients(Options.Create(new SeedStorageOptions { ConnectionString = ConnectionString }));
        QueueHost = new AzureQueueDriver(clients);
    }

    /// <summary>The clients the Azure backends use.</summary>
    public SeedStorageClients Clients => clients;

    public override QueueDriver QueueHost { get; }

    public override FakeTimeProvider Time { get; } = new TestClock(new DateTimeOffset(DateTime.UtcNow.Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero));

    public override StorageConnection Connect() =>
        new(new TrackedBackend(new AzureStorageBackend(clients), Activity), new AzureFileBackend(clients), null, new TrackedQueueBackend(new AzureQueueBackend(clients), Activity));

    public override async Task<LinkResponse> GetLinkAsync(Uri link)
    {
        using var response = await Http.GetAsync(link);
        return await ReadAsync(response);
    }

    public override async Task<LinkResponse> PutLinkAsync(Uri link, IReadOnlyDictionary<string, string> headers, byte[] content)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, link) { Content = new ByteArrayContent(content) };
        foreach (var (name, value) in headers)
        {
            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                request.Content.Headers.Remove(name);
                request.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        using var response = await Http.SendAsync(request);
        return await ReadAsync(response);
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var table in Tables)
        {
            await clients.Tables.DeleteTableAsync(table);
        }

        foreach (var queue in Queues)
        {
            await clients.Queues.GetQueueClient(queue).DeleteIfExistsAsync();
        }

        await clients.Blobs.GetBlobContainerClient(OverflowContainer).DeleteIfExistsAsync();
        await clients.Blobs.GetBlobContainerClient(FilesContainer).DeleteIfExistsAsync();
    }

    private static async Task<LinkResponse> ReadAsync(HttpResponseMessage response) => new(
        (int)response.StatusCode,
        await response.Content.ReadAsByteArrayAsync(),
        response.Content.Headers.NonValidated.TryGetValues("Content-Type", out var type) ? type.ToString() : null,
        response.Content.Headers.NonValidated.TryGetValues("Content-Disposition", out var disposition) ? disposition.ToString() : null);

    private static string? Probe()
    {
        foreach (var port in new[] { PortOf("Blob", 10000), PortOf("Table", 10002) })
        {
            try
            {
                using var client = new TcpClient();
                if (!client.ConnectAsync("127.0.0.1", port).Wait(TimeSpan.FromSeconds(5)))
                {
                    return $"no answer on port {port}";
                }
            }
            catch (AggregateException e)
            {
                return $"port {port}: {e.InnerException?.Message}";
            }
        }

        return null;
    }

    /// <summary>The port of a service in the connection string; the default port of Azurite when it names none.</summary>
    private static int PortOf(string service, int byDefault) =>
        Regex.Match(ConnectionString, $@"{service}Endpoint=https?://[^:;/]+:(\d+)") is { Success: true } match
            ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture)
            : byDefault;
}

/// <summary>Passes every call on and counts it in a <see cref="BackendActivity"/>.</summary>
public sealed class TrackedBackend(IStorageBackend inner, BackendActivity activity) : IStorageBackend
{
    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken));

    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken));

    public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.GetColumnsAsync(table, partitionKey, rowKey, columns, cancellationToken));

    public Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.QueryColumnsAsync(table, filter, columns, maxRows, continuation, cancellationToken));

    public Task<IReadOnlyList<Azure.ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.ExecuteAsync(table, operations, cancellationToken));

    public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(async () =>
        {
            await inner.WriteBlobAsync(container, name, content, cancellationToken);
            return true;
        });

    public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.ReadBlobAsync(container, name, cancellationToken));

    public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.DeleteBlobAsync(container, name, cancellationToken));

    public Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) => inner.ProbeTableAsync(table, write, cancellationToken);

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) => inner.ProbeContainerAsync(container, write, cancellationToken);
}

/// <summary>Passes every send on and counts it in a <see cref="BackendActivity"/>.</summary>
public sealed class TrackedQueueBackend(IQueueBackend inner, BackendActivity activity) : IQueueBackend
{
    public Task<string> SendAsync(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive, CancellationToken cancellationToken = default) =>
        activity.TrackAsync(() => inner.SendAsync(queue, message, delay, timeToLive, cancellationToken));

    public Task ProbeQueueAsync(string queue, CancellationToken cancellationToken = default) => inner.ProbeQueueAsync(queue, cancellationToken);
}
