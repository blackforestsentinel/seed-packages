using Azure;
using Bfs.Seed.Storage.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

public sealed record ShopOrder(string Shop, string Id, int Quantity)
{
    public string? Note { get; init; }
}

public sealed record Shipment(string Shop, string OrderId);

/// <summary>Counts the jobs it handles and fails the first <see cref="Failures"/> attempts, or all of them.</summary>
public sealed class ShipmentScript
{
    private readonly List<(Shipment Job, JobContext Context, DateTimeOffset At)> handled = [];

    public int Failures { get; set; }

    public IReadOnlyList<(Shipment Job, JobContext Context, DateTimeOffset At)> Handled
    {
        get
        {
            lock (handled)
            {
                return [.. handled];
            }
        }
    }

    public void Add(Shipment job, JobContext context, DateTimeOffset at)
    {
        lock (handled)
        {
            handled.Add((job, context, at));
        }

        if (context.Attempt <= Failures)
        {
            throw new InvalidDataException($"attempt {context.Attempt} fails");
        }
    }
}

public sealed class ShipmentHandler(ShipmentScript script, TimeProvider time) : IJobHandler<Shipment>
{
    public Task HandleAsync(Shipment job, JobContext context, CancellationToken cancellationToken)
    {
        script.Add(job, context, time.GetUtcNow());
        return Task.CompletedTask;
    }
}

/// <summary>A dispatcher that throws as a dispatcher does whose outcome could not be recorded.</summary>
public sealed class ThrowingDispatcher : IJobDispatcher
{
    public Task<JobOutcome> DispatchAsync(Azure.Storage.Queues.Models.QueueMessage message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<JobOutcome> DispatchAsync(string message, long dequeueCount, CancellationToken cancellationToken = default) =>
        throw new IOException($"delivery {dequeueCount} of {message} fails");
}

/// <summary>A dispatcher whose every message sends another one.</summary>
public sealed class EchoDispatcher(IQueueBackend queues, string queue) : IJobDispatcher
{
    public Task<JobOutcome> DispatchAsync(Azure.Storage.Queues.Models.QueueMessage message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public async Task<JobOutcome> DispatchAsync(string message, long dequeueCount, CancellationToken cancellationToken = default)
    {
        await queues.SendAsync(queue, message + "+", TimeSpan.FromSeconds(1), null, cancellationToken);
        return JobOutcome.Completed;
    }
}

/// <summary>
/// The package Bfs.Seed.Storage.Testing as an app's tests use it (SPEC section T): registration, clock, faults, limits and
/// the job host. That it behaves like Azure is shown by <see cref="InMemoryFidelityTests"/> and the *_InMemory suites.
/// </summary>
[Trait("Area", "Testing")]
[Trait("Backend", "InMemory")]
public sealed class InMemoryStorageTests : IAsyncDisposable
{
    private const string Queue = "shipments";
    private readonly List<ServiceProvider> providers = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var provider in providers)
        {
            await provider.DisposeAsync();
        }
    }

    // Registration (T-1)

    [Fact]
    [Trait("Rule", "T-1")]
    public async Task After_AddSentinelStorage_the_app_runs_on_memory_without_Azure_or_Azurite()
    {
        var services = new ServiceCollection().AddSentinelStorage().AddStore<ShopOrder>("orders", Declare);
        services.AddSentinelStorageInMemory();
        var provider = Build(services);

        var orders = provider.GetRequiredService<IStore<ShopOrder>>();
        await orders.AddAsync(new ShopOrder("s1", "o1", 3));

        var storage = provider.GetRequiredService<InMemoryStorage>();
        Check.Equal(3, (await orders.In("s1").GetAsync("o1"))!.Value.Quantity, "The record is read back.");
        Check.Sequence(["orders"], storage.TableNames, "The record is in the in-memory table, not anywhere else.");
        Assert.Same(storage.Clock, provider.GetRequiredService<TimeProvider>());
        Assert.Same(storage.Clock, provider.GetRequiredService<FakeTimeProvider>());
        Assert.Same(provider.GetRequiredService<InMemoryConnection>().Tables, provider.GetRequiredService<IStorageBackend>());
        Assert.Same(provider.GetRequiredService<InMemoryConnection>().Files, provider.GetRequiredService<IFileBackend>());
        Assert.Same(provider.GetRequiredService<InMemoryConnection>().Queues, provider.GetRequiredService<IQueueBackend>());
    }

    [Fact]
    [Trait("Rule", "T-1")]
    public async Task Before_AddSentinelStorage_works_the_same_and_a_second_call_replaces_the_first()
    {
        var first = new InMemoryStorage();
        var second = new InMemoryStorage();
        var services = new ServiceCollection().AddSentinelStorageInMemory(first).AddSentinelStorageInMemory(second);
        services.AddSentinelStorage().AddStore<ShopOrder>("orders", Declare);
        var provider = Build(services);

        await provider.GetRequiredService<IStore<ShopOrder>>().AddAsync(new ShopOrder("s1", "o1", 3));

        foreach (var type in new[] { typeof(InMemoryStorage), typeof(InMemoryConnection), typeof(IStorageBackend), typeof(IFileBackend), typeof(IQueueBackend), typeof(TimeProvider), typeof(FakeTimeProvider) })
        {
            Check.Equal(1, services.Count(s => s.ServiceType == type), $"Registrations of {type.Name}.");
        }

        Check.Sequence([], first.TableNames, "The first storage is replaced: the record is in the second.");
        Assert.NotNull(await second.Connect().Tables.GetRowAsync("orders", "s1", "o1"));
    }

    [Fact]
    [Trait("Rule", "T-1")]
    public async Task Two_app_instances_on_one_storage_see_each_others_writes_and_conflict_as_on_Azure()
    {
        var storage = new InMemoryStorage();
        var a = Instance(storage);
        var b = Instance(storage);

        var added = await a.GetRequiredService<IStore<ShopOrder>>().AddAsync(new ShopOrder("s1", "o1", 1));
        var read = Check.NotNull(await b.GetRequiredService<IStore<ShopOrder>>().In("s1").GetAsync("o1"), "Instance b reads what a wrote.");
        await b.GetRequiredService<IStore<ShopOrder>>().ReplaceAsync(read.Value with { Quantity = 2 }, read.ETag);

        await Check.ThrowsAsync<ConcurrencyException>(() => a.GetRequiredService<IStore<ShopOrder>>().ReplaceAsync(added.Value with { Quantity = 5 }, added.ETag), "Instance a replaces with the ETag from before b's write: 412.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => b.GetRequiredService<IStore<ShopOrder>>().AddAsync(new ShopOrder("s1", "o1", 9)), "Instance b adds the key a added: 409.");
        Check.Equal(2, (await a.GetRequiredService<IStore<ShopOrder>>().In("s1").GetAsync("o1"))!.Value.Quantity, "The record is as b's replace left it.");
    }

    [Fact]
    [Trait("Rule", "T-1")]
    public void Wrong_arguments_are_rejected_at_once()
    {
        Assert.Throws<ArgumentNullException>(() => SentinelStorageTestingExtensions.AddSentinelStorageInMemory(null!));
        Assert.Throws<ArgumentNullException>(() => SentinelStorageTestingExtensions.CreateJobHost(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemoryStorage(paging: new InMemoryPaging(0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new InMemoryStorage(paging: new InMemoryPaging(1001)));
        Assert.Throws<ArgumentNullException>(() => new InMemoryJobHost(null!, new ThrowingDispatcher()));
        Assert.Throws<ArgumentNullException>(() => new InMemoryJobHost(new InMemoryStorage(), null!));
        var faults = new InMemoryStorage().Connect().Faults;
        Assert.Throws<ArgumentOutOfRangeException>(() => faults.FailBefore(_ => true, new IOException(), nth: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => faults.FailAfter(_ => true, new IOException(), times: 0));
        Assert.Throws<ArgumentNullException>(() => faults.FailBefore(_ => true, null!));
        Assert.Throws<ArgumentNullException>(() => faults.RunBefore(null!, () => Task.CompletedTask));
    }

    // Clock (T-4)

    [Fact]
    [Trait("Rule", "T-4")]
    public async Task The_library_and_the_account_go_by_the_clock_of_the_test()
    {
        var provider = Instance(new InMemoryStorage());
        var storage = provider.GetRequiredService<InMemoryStorage>();
        Check.Equal(InMemoryStorage.DefaultStart, storage.Clock.GetUtcNow(), "A new account starts at its default start.");
        var orders = provider.GetRequiredService<IStore<ShopOrder>>();

        storage.Clock.Advance(TimeSpan.FromDays(3));
        var added = await orders.AddAsync(new ShopOrder("s1", "o1", 1));

        Check.Equal((DateTimeOffset?)InMemoryStorage.DefaultStart.AddDays(3), added.AddedAt, "TrackAdded takes the time of the clock.");
        var files = provider.GetRequiredService<IFileBackend>();
        await files.UploadAsync("box", "a", new MemoryStream([1, 2]), "application/octet-stream");
        var link = await files.CreateReadUrlAsync("box", "a", storage.Clock.GetUtcNow().AddMinutes(5), "application/octet-stream", null);
        Check.Equal(200, storage.GetLink(link).Status, "The link works before it expires.");
        storage.Clock.Advance(TimeSpan.FromMinutes(5));
        Check.Equal(403, storage.GetLink(link).Status, "And not from its expiry on the clock of the test.");
    }

    [Fact]
    [Trait("Rule", "T-4")]
    public async Task A_given_clock_is_used_and_links_cannot_be_forged()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2030, 5, 1, 0, 0, 0, TimeSpan.Zero));
        using var storage = new InMemoryStorage(clock);
        var files = storage.Connect().Files;
        await files.UploadAsync("box", "a", new MemoryStream([1]), "text/plain");
        await files.UploadAsync("box", "b", new MemoryStream([2]), "text/plain");
        var link = await files.CreateReadUrlAsync("box", "a", clock.GetUtcNow().AddMinutes(1), "text/plain", null);

        Assert.Same(clock, storage.Clock);
        Check.Equal(200, storage.GetLink(link).Status, "The link as created.");
        var later = new Uri(link.ToString().Replace($"se={clock.GetUtcNow().AddMinutes(1).UtcTicks}", $"se={clock.GetUtcNow().AddDays(1).UtcTicks}", StringComparison.Ordinal));
        Assert.NotEqual(link, later);
        Check.Equal(403, storage.GetLink(later).Status, "The link with a later expiry written into it.");
        Check.Equal(403, storage.GetLink(new Uri(link.ToString().Replace("/box/a?", "/box/b?", StringComparison.Ordinal))).Status, "The link with the name of another file.");
        Check.Equal(403, storage.GetLink(new Uri("https://files.invalid/box/a?sp=r&se=99999999999999999")).Status, "A link without a signature.");
    }

    // Limits and paging (T-2, T-5)

    [Fact]
    [Trait("Rule", "T-5")]
    public async Task Requests_beyond_the_limits_of_Azure_are_rejected_with_status_400_and_change_nothing()
    {
        using var storage = new InMemoryStorage();
        var connection = storage.Connect();
        var tables = connection.Tables;
        RowOperation Row(string partition, string key, object value) => new(RowOperationKind.Insert, partition, key, new Dictionary<string, object> { ["V"] = value });
        TableFilter Many(int count) => new TableFilter.Or([.. Enumerable.Range(0, count).Select(i => new TableFilter.Compare("V", CompareOperator.Equal, i))]);

        var cases = new (string What, Func<Task> Call)[]
        {
            ("a string of 32,769 characters", () => tables.ExecuteAsync("orders", [Row("p", "a", new string('x', 32_769))])),
            ("65,537 bytes", () => tables.ExecuteAsync("orders", [Row("p", "a", new byte[65_537])])),
            ("a batch over two partitions", () => tables.ExecuteAsync("orders", [Row("p", "a", 1), Row("q", "b", 1)])),
            ("a batch of 101 operations", () => tables.ExecuteAsync("orders", [.. Enumerable.Range(0, 101).Select(i => Row("p", $"r{i}", i))])),
            ("a batch that names a row twice", () => tables.ExecuteAsync("orders", [Row("p", "a", 1), Row("p", "a", 2)])),
            ("a key with a slash", () => tables.ExecuteAsync("orders", [Row("p", "a/b", 1)])),
            ("a decimal column", () => tables.ExecuteAsync("orders", [Row("p", "a", 1.5m)])),
            ("a table name with a hyphen", () => tables.ExecuteAsync("my-orders", [Row("p", "a", 1)])),
            ("a filter of 16 comparisons", () => tables.QueryRowsAsync("orders", Many(16), 10, null)),
            ("maxRows of 1,001", () => tables.QueryRowsAsync("orders", null, 1001, null)),
            ("a continuation of no query", () => tables.QueryRowsAsync("orders", null, 10, "bm90IGEgY29udGludWF0aW9u")),
            ("a blob container with capitals", () => tables.WriteBlobAsync("Overflow", "a", new BinaryData([1]))),
            ("a queue message of 48 KiB and more", () => connection.Queues.SendAsync(Queue, new string('x', (48 * 1024) + 1), null, null)),
            ("a delay of 1.5 seconds", () => connection.Queues.SendAsync(Queue, "x", TimeSpan.FromSeconds(1.5), null)),
            ("a delay of 8 days", () => connection.Queues.SendAsync(Queue, "x", TimeSpan.FromDays(8), null)),
            ("a queue name with capitals", () => connection.Queues.SendAsync("Shipments", "x", null, null)),
        };

        foreach (var (what, call) in cases)
        {
            var e = await Check.ThrowsAsync<RequestFailedException>(call, $"Rejected: {what}.");
            Assert.IsType<StorageRequestRejectedException>(e);
            Check.Equal(400, e.Status, $"Status for {what}.");
        }

        Check.Sequence([], storage.TableNames, "No row is written.");
        Check.Sequence([], storage.BlobNames, "No blob is written.");
        Check.Sequence([], storage.QueueNames, "No message is sent.");
        Check.Equal(cases.Length, connection.Faults.Calls.Count, "Every request is logged.");
        Assert.All(connection.Faults.Calls, c => Assert.False(c.TookEffect));
    }

    [Fact]
    [Trait("Rule", "T-2")]
    public async Task Short_and_empty_pages_are_followed_by_the_library()
    {
        var provider = Instance(new InMemoryStorage(paging: InMemoryPaging.ShortAndEmpty));
        var orders = provider.GetRequiredService<IStore<ShopOrder>>();
        for (var i = 0; i < 10; i++)
        {
            await orders.AddAsync(new ShopOrder("s1", $"o{i}", i));
        }

        var first = await provider.GetRequiredService<IStorageBackend>().QueryRowsAsync("orders", null, 1000, null);
        var all = await orders.In("s1").Query().ToListAsync();

        Check.Equal(0, first.Rows.Count, "The first page is empty...");
        Assert.NotNull(first.Continuation);
        Check.Equal(10, all.Count, "...and the library reads all ten records through pages of three and empty pages.");
        Check.Equal(10, await orders.In("s1").Query().Where(o => o.Quantity >= 0).CountAsync(), "So does a query with a server filter.");
    }

    // Faults (T-6)

    [Fact]
    [Trait("Rule", "T-6")]
    public async Task A_failure_before_a_call_changes_nothing_and_a_failure_after_it_loses_only_the_answer()
    {
        using var storage = new InMemoryStorage();
        var connection = storage.Connect();
        var before = new IOException("before");
        var after = new IOException("after");
        connection.Faults.FailBefore(c => c.Kind == StorageCallKind.Execute && c.Operations[0].RowKey == "a", before);
        connection.Faults.FailAfter(c => c.Kind == StorageCallKind.Execute && c.Operations[0].RowKey == "b", after);

        Assert.Same(before, await Check.ThrowsAsync<IOException>(() => Insert(connection, "a"), "The write of a fails before it takes effect."));
        Assert.Same(after, await Check.ThrowsAsync<IOException>(() => Insert(connection, "b"), "The write of b takes effect, its answer is lost."));
        await Insert(connection, "c");

        Check.Sequence(["b", "c"], storage.Rows("orders").Select(r => r.RowKey), "Rows written.");
        Check.Sequence([false, true, true], connection.Faults.Calls.Select(c => c.TookEffect), "TookEffect in the log.");
        Check.Sequence(["a", "b", "c"], connection.Faults.Calls.Select(c => c.Operations[0].RowKey), "The log has every call in order.");
    }

    [Fact]
    [Trait("Rule", "T-6")]
    public async Task Faults_fire_from_the_nth_matching_call_for_the_given_number_of_times_and_can_be_cleared()
    {
        using var storage = new InMemoryStorage();
        var connection = storage.Connect();
        connection.Faults.FailBefore(c => c.Kind == StorageCallKind.Execute, new IOException("busy"), nth: 2, times: 2);

        var outcomes = new List<string>();
        foreach (var key in new[] { "a", "b", "c", "d" })
        {
            try
            {
                await Insert(connection, key);
                outcomes.Add("ok");
            }
            catch (IOException)
            {
                outcomes.Add("failed");
            }
        }

        connection.Faults.FailBefore(c => c.Kind == StorageCallKind.Execute, new IOException("never"));
        connection.Faults.ClearFaults();
        await Insert(connection, "e");

        Check.Sequence(["ok", "failed", "failed", "ok"], outcomes, "Calls 2 and 3 fail.");
        Check.Sequence(["a", "d", "e"], storage.Rows("orders").Select(r => r.RowKey), "Rows written; the cleared fault did not fire.");
        Check.Equal(5, connection.Faults.Calls.Count, "Calls logged.");
        connection.Faults.ClearLog();
        Check.Equal(0, connection.Faults.Calls.Count, "The log is cleared.");
        Check.Equal("(no calls)", connection.Faults.Log, "The log as text.");
    }

    [Fact]
    [Trait("Rule", "T-6")]
    public async Task Cancellation_and_a_crash_stop_calls_before_they_take_effect_and_a_crash_stops_all_later_ones()
    {
        using var storage = new InMemoryStorage();
        var connection = storage.Connect();
        var other = storage.Connect();
        connection.Faults.CancelBefore(c => c.Operations is [{ RowKey: "a" }]);
        connection.Faults.CrashBefore(c => c.Operations is [{ RowKey: "c" }]);

        await Check.ThrowsAsync<OperationCanceledException>(() => Insert(connection, "a"), "The write of a is cancelled.");
        await Insert(connection, "b");
        await Check.ThrowsAsync<Testing.SimulatedCrashException>(() => Insert(connection, "c"), "The process dies before the write of c.");
        await Check.ThrowsAsync<Testing.SimulatedCrashException>(() => connection.Tables.GetRowAsync("orders", "p", "b"), "Every later call of the dead connection fails.");
        await Check.ThrowsAsync<Testing.SimulatedCrashException>(() => connection.Queues.SendAsync(Queue, "x", null, null), "On every port.");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Check.ThrowsAsync<OperationCanceledException>(() => other.Tables.ExecuteAsync("orders", [new(RowOperationKind.Insert, "p", "d")], cancelled.Token), "A cancelled token stops the call before it takes effect.");
        await Insert(other, "e");

        Check.Sequence(["b", "e"], storage.Rows("orders").Select(r => r.RowKey), "Rows written: another instance goes on.");
    }

    [Fact]
    [Trait("Rule", "T-6")]
    public async Task Another_instance_can_write_between_a_read_and_a_write_and_ModifyAsync_retries()
    {
        var storage = new InMemoryStorage();
        var a = Instance(storage);
        var b = Instance(storage);
        await a.GetRequiredService<IStore<ShopOrder>>().AddAsync(new ShopOrder("s1", "o1", 1));
        var faults = a.GetRequiredService<InMemoryConnection>().Faults;
        faults.ClearLog();
        faults.RunBefore(
            c => c.Kind == StorageCallKind.Execute && c.Target == "orders",
            () => b.GetRequiredService<IStore<ShopOrder>>().In("s1").ModifyAsync("o1", o => o with { Note = "from b" }));

        var modified = await a.GetRequiredService<IStore<ShopOrder>>().In("s1").ModifyAsync("o1", o => o with { Quantity = o.Quantity + 1 });

        Check.Equal((2, "from b"), (modified!.Value.Quantity, modified.Value.Note), "Both changes are kept: a's first write meets 412 and a reads again.");
        Check.Equal(2, faults.Calls.Count(c => c.Kind == StorageCallKind.Execute), $"Writes of a. Calls:\n{faults.Log}");
        Assert.Contains(faults.Calls, c => c.Kind == StorageCallKind.GetRow && c.RowsReturned == 1);
    }

    [Fact]
    [Trait("Rule", "T-6")]
    public async Task Queries_are_logged_with_their_server_filter()
    {
        var provider = Instance(new InMemoryStorage());
        var orders = provider.GetRequiredService<IStore<ShopOrder>>();
        await orders.AddAsync(new ShopOrder("s1", "o1", 5));
        var faults = provider.GetRequiredService<InMemoryConnection>().Faults;
        faults.ClearLog();

        var found = await orders.In("s1").Query().Where(o => o.Quantity == 5).ToListAsync();

        var query = Assert.Single(faults.Calls, c => c.Kind == StorageCallKind.QueryRows);
        Check.Equal(1, found.Count, "The record is found.");
        Assert.Contains("Quantity", DescribeColumns(query.Filter), StringComparer.Ordinal);
        Check.Equal(1, query.RowsReturned, $"Rows the query returned. Log:\n{faults.Log}");
    }

    [Fact]
    [Trait("Rule", "T-8")]
    public async Task Only_the_columns_asked_for_come_back_and_the_log_shows_them()
    {
        var provider = Instance(new InMemoryStorage());
        var orders = provider.GetRequiredService<IStore<ShopOrder>>();
        await orders.AddAsync(new ShopOrder("s1", "o1", 5) { Note = "fragile" });
        var connection = provider.GetRequiredService<InMemoryConnection>();
        var whole = (await connection.Tables.GetRowAsync("orders", "s1", "o1"))!;
        connection.Faults.ClearLog();

        var some = (await connection.Tables.GetColumnsAsync("orders", "s1", "o1", ["Quantity", "Missing"]))!;
        var page = await connection.Tables.QueryColumnsAsync("orders", new TableFilter.Compare("Note", CompareOperator.Equal, "fragile"), ["Note"], 10, null);
        var direct = connection.Faults.Calls.ToList();
        connection.Faults.ClearLog();
        var quantities = await orders.In("s1").Query().Select(o => new { o.Quantity }).ToListAsync();
        var plain = await orders.In("s1").Query().ToListAsync();

        Check.Sequence(["Quantity"], some.Columns.Keys, "Columns of a row read with the columns Quantity and Missing.");
        Check.Equal((whole.ETag, 5), (some.ETag, (int)some.Columns["Quantity"]), "ETag and value of the row.");
        Check.Sequence(["Note"], Assert.Single(page.Rows).Columns.Keys, "Columns of a queried row: the one asked for; the filter saw the others.");
        Check.Sequence(["Quantity,Missing", "Note"], direct.Select(c => string.Join(",", c.Columns ?? ["whole rows"])), "The log shows the columns each call asked for.");
        Check.Equal(5, Assert.Single(quantities).Value.Quantity, "A query with Select on the in-memory account.");
        var logged = connection.Faults.Calls.Where(c => c.Kind == StorageCallKind.QueryRows).ToList();
        Assert.Contains("Quantity", logged[0].Columns ?? []);
        Assert.DoesNotContain("Note", logged[0].Columns ?? []);
        Check.Null(logged[^1].Columns, "The query without Select asked for whole rows.");
        Check.Equal("fragile", Assert.Single(plain).Value.Note, "The query without Select.");
    }

    [Fact]
    [Trait("Rule", "T-9")]
    public async Task The_health_check_finds_every_resource_and_a_fault_on_a_probe_makes_one_missing_or_forbidden()
    {
        var provider = Instance(new InMemoryStorage());
        var health = provider.GetRequiredService<IStorageHealth>();
        var faults = provider.GetRequiredService<InMemoryConnection>().Faults;

        var healthy = await health.CheckAsync();
        var probes = faults.Calls.ToList();
        faults.FailBefore(c => c.Kind == StorageCallKind.Probe && c.Target == "orders", new RequestFailedException(404, "The table specified does not exist.", "TableNotFound", null));
        faults.FailBefore(c => c.Kind == StorageCallKind.Probe && c.Resource == StorageResourceKind.Queue, new RequestFailedException(403, "Not allowed.", "AuthorizationPermissionMismatch", null));
        var unhealthy = await health.CheckAsync();

        Check.Equal(true, healthy.IsHealthy, $"Nothing was written yet, and still every resource is there: {healthy.Description}");
        Assert.All(probes, c => Check.Equal(StorageCallKind.Probe, c.Kind, "The check only probes."));
        Check.Sequence(
            healthy.Resources.Select(r => (r.Kind, r.Name)), probes.Select(c => (c.Resource!.Value, c.Target)).OrderBy(c => c.Item1).ThenBy(c => c.Target, StringComparer.Ordinal),
            "The log shows one probe per resource, with its kind.");
        Check.Sequence(
            healthy.Resources.Where(r => r.Kind != StorageResourceKind.Queue).Select(r => r.Name).Order(StringComparer.Ordinal), probes.Where(c => c.Writes).Select(c => c.Target).Order(StringComparer.Ordinal),
            "Probes of tables and containers also ask for writing.");
        Check.Sequence(
            [(StorageResourceKind.Table, "orders", StorageHealthStatus.Missing), (StorageResourceKind.Queue, "shipments", StorageHealthStatus.Forbidden)],
            unhealthy.Failures.Select(f => (f.Kind, f.Name, f.Status)), "The faults on the probes.");
    }

    // Job host (T-7)

    [Fact]
    [Trait("Rule", "T-7")]
    public async Task A_delayed_job_is_handled_when_the_clock_reaches_it_and_not_before()
    {
        var script = new ShipmentScript();
        var provider = Instance(new InMemoryStorage(), script);
        var storage = provider.GetRequiredService<InMemoryStorage>();
        var host = provider.CreateJobHost();
        await provider.GetRequiredService<IJobQueue>().EnqueueAsync(new Shipment("s1", "o1"), new JobOptions { Delay = TimeSpan.FromMinutes(10) });

        Check.Null(await host.DeliverNextAsync(Queue), "Nothing is visible before the delay; DeliverNextAsync does not move the clock.");
        Check.Equal(InMemoryStorage.DefaultStart, storage.Clock.GetUtcNow(), "The clock stands.");
        var deliveries = await host.RunUntilIdleAsync(Queue);

        var delivery = Assert.Single(deliveries);
        Check.Equal((JobOutcome?)JobOutcome.Completed, delivery.Outcome, "Outcome.");
        Check.Equal(InMemoryStorage.DefaultStart.AddMinutes(10), Assert.Single(script.Handled).At, "The handler runs at the end of the delay on the clock of the test.");
        Check.Sequence([], storage.Messages(Queue), "The queue is empty.");
    }

    [Fact]
    [Trait("Rule", "T-7")]
    public async Task Retries_follow_the_delays_of_the_options_and_a_job_that_keeps_failing_ends_in_IFailedJobs()
    {
        var script = new ShipmentScript { Failures = 2 };
        var provider = Instance(new InMemoryStorage(), script);
        var host = provider.CreateJobHost();
        await provider.GetRequiredService<IJobQueue>().EnqueueAsync(new Shipment("s1", "o1"));

        var deliveries = await host.RunUntilIdleAsync(Queue);

        Check.Sequence([JobOutcome.RetryScheduled, JobOutcome.RetryScheduled, JobOutcome.Completed], deliveries.Select(d => d.Outcome!.Value), "Two failed attempts, then success.");
        var start = InMemoryStorage.DefaultStart;
        Check.Sequence([start, start.AddSeconds(30), start.AddSeconds(30).AddMinutes(2)], script.Handled.Select(h => h.At), "Attempts at the delays of JobRetryDelays: 30 s, then 2 min.");

        script.Failures = int.MaxValue;
        await provider.GetRequiredService<IJobQueue>().EnqueueAsync(new Shipment("s1", "o2"));
        var failing = await host.RunUntilIdleAsync(Queue);

        Check.Equal(JobOutcome.Failed, failing[^1].Outcome, "After JobMaxAttempts the job fails for good.");
        Check.Equal(5, failing.Count, "Five attempts (JobMaxAttempts).");
        var failed = Assert.Single((await provider.GetRequiredService<IFailedJobs>().ListAsync(10)).Items);
        Check.Equal(5, failed.Attempts, "The failed job is recorded with its attempts.");
        Check.Sequence([], host.Poisoned, "Nothing is poisoned: the dispatcher decides about retries.");
    }

    [Fact]
    [Trait("Rule", "T-7")]
    public async Task A_message_whose_delivery_throws_comes_again_until_MaxDequeueCount_and_is_then_poisoned()
    {
        using var storage = new InMemoryStorage();
        await storage.Connect().Queues.SendAsync(Queue, "m", null, null);
        var host = new InMemoryJobHost(storage, new ThrowingDispatcher()) { MaxDequeueCount = 3 };

        var deliveries = await host.RunUntilIdleAsync(Queue);

        Check.Sequence([1L, 2L, 3L], deliveries.Select(d => d.Message.DequeueCount), "Three deliveries with growing dequeue count.");
        Assert.All(deliveries, d => Assert.IsType<IOException>(d.Error));
        Check.Equal("m", Assert.Single(host.Poisoned).Text, "Poisoned after the third.");
        Check.Sequence([], storage.Messages(Queue), "The queue is empty.");
        Check.Equal(InMemoryStorage.DefaultStart, storage.Clock.GetUtcNow(), "A released message is visible again at once; the clock does not move.");
    }

    [Fact]
    [Trait("Rule", "T-7")]
    public async Task A_message_that_comes_back_forever_stops_the_run_instead_of_hanging()
    {
        using var storage = new InMemoryStorage();
        var queues = storage.Connect().Queues;
        await queues.SendAsync(Queue, "m", null, null);
        var host = new InMemoryJobHost(storage, new EchoDispatcher(queues, Queue));

        var e = await Check.ThrowsAsync<JobHostLoopException>(() => host.RunUntilIdleAsync(Queue, maxDeliveries: 5), "Every delivery sends a new message.");

        Assert.Contains("5", e.Message, StringComparison.Ordinal);
        Check.Equal(InMemoryStorage.DefaultStart.AddSeconds(4), storage.Clock.GetUtcNow(), "The clock moved one second to each new message: the fifth delivery was at 4 s, and the run stopped before moving on to the sixth.");
    }

    private static void Declare(StoreBuilder<ShopOrder> store) => store.Partition(o => o.Shop).Key(o => o.Id).TrackAdded();

    private static Task Insert(InMemoryConnection connection, string key) =>
        connection.Tables.ExecuteAsync("orders", [new RowOperation(RowOperationKind.Insert, "p", key, new Dictionary<string, object> { ["V"] = 1 })]);

    private static IEnumerable<string> DescribeColumns(TableFilter? filter) => filter switch
    {
        TableFilter.And and => and.Filters.SelectMany(DescribeColumns),
        TableFilter.Or or => or.Filters.SelectMany(DescribeColumns),
        TableFilter.Compare compare => [compare.Column],
        _ => [],
    };

    private ServiceProvider Instance(InMemoryStorage storage, ShipmentScript? script = null)
    {
        var services = new ServiceCollection()
            .AddSentinelStorage()
            .AddStore<ShopOrder>("orders", Declare)
            .AddJobQueue(Queue, q => q.Job<Shipment>("shipment"))
            .AddJobHandler<Shipment, ShipmentHandler>()
            .AddSingleton(script ?? new ShipmentScript())
            .AddSentinelStorageInMemory(storage);
        return Build(services);
    }

    private ServiceProvider Build(IServiceCollection services)
    {
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        providers.Add(provider);
        return provider;
    }
}
