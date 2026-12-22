using Azure;
using Bfs.Seed.Storage.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bfs.Seed.Storage.Tests.Health;

using Resource = (StorageResourceKind Kind, string Name);

/// <summary>
/// SPEC H-1 to H-4: what <see cref="IStorageHealth"/> checks and reports. On Azurite the resources are created the way
/// infrastructure code does, past the library, and a missing one is really missing; in memory every resource exists and the
/// probe of a missing one answers 404 by a fault.
/// </summary>
[Trait("Area", "Health")]
public abstract class StorageHealthTests(StorageEnvironment environment) : StorageTest(environment), IAsyncDisposable
{
    private readonly List<Resource> created = [];

    private string Legacy => Env.FilesContainer + "-legacy";

    /// <summary>An app with records, long values, files, a job queue and a migration.</summary>
    private TestHost App(Action<SentinelStorageOptions>? configure = null, Action<IServiceCollection>? more = null) => Host(s =>
    {
        s.AddStore<Note>(Table, Note.Declare).AddStore<Document>(Env.OtherTable, Document.Declare);
        s.AddJobQueue(Env.Queue, q => q.Job<Email>("email"));
        s.AddSingleton(new MigrationScript()).AddMigration<FirstMigration>();
        more?.Invoke(s);
    }, configure);

    /// <summary>What <see cref="App"/> needs: everything but the tables of locks and counters, which no declaration asks for.</summary>
    private Resource[] Needed =>
    [
        (StorageResourceKind.Table, Table), (StorageResourceKind.Table, Env.OtherTable), (StorageResourceKind.Table, Env.MigrationsTable),
        (StorageResourceKind.Table, Env.FilesTable), (StorageResourceKind.Table, Env.FailedJobsTable),
        (StorageResourceKind.Container, Env.OverflowContainer), (StorageResourceKind.Container, Env.FilesContainer),
        (StorageResourceKind.Queue, Env.Queue),
    ];

    private static IEnumerable<Resource> InOrder(IEnumerable<Resource> resources) => resources.OrderBy(r => r.Kind).ThenBy(r => r.Name, StringComparer.Ordinal);

    private static IStorageHealth Health(TestHost host) => host.Services.GetRequiredService<IStorageHealth>();

    private static RequestFailedException NotFound() => new(404, "The specified resource does not exist.", "ResourceNotFound", null);

    /// <summary>The state of the account before the check: <paramref name="present"/> exists, <paramref name="missing"/> does not.</summary>
    private async Task ProvisionAsync(TestHost host, IEnumerable<Resource> present, params Resource[] missing)
    {
        switch (Env)
        {
            case AzuriteEnvironment azurite:
                foreach (var (kind, name) in present.Except(missing))
                {
                    created.Add((kind, name));
                    await (kind switch
                    {
                        StorageResourceKind.Table => azurite.Clients.Tables.CreateTableIfNotExistsAsync(name),
                        StorageResourceKind.Container => (Task)azurite.Clients.Blobs.GetBlobContainerClient(name).CreateIfNotExistsAsync(),
                        _ => azurite.Clients.Queues.GetQueueClient(name).CreateIfNotExistsAsync(),
                    });
                }

                foreach (var resource in missing)
                    Assert.False(await ExistsAsync(azurite, resource), $"{resource} exists before the test.");
                break;
            case InMemoryEnvironment memory:
                foreach (var connection in memory.Connections)
                    connection.Faults.FailBefore(c => c.Kind == StorageCallKind.Probe && missing.Contains((c.Resource!.Value, c.Target)), NotFound(), times: 1000);
                break;
            default:
                host.Connection.Fake!.FailBefore(c => c.Kind == CallKind.Probe && missing.Contains((c.Resource!.Value, c.Target)), NotFound(), times: 1000);
                break;
        }
    }

    private static async Task<bool> ExistsAsync(AzuriteEnvironment azurite, Resource resource) => resource.Kind switch
    {
        StorageResourceKind.Table => await azurite.Clients.Tables.QueryAsync(t => t.Name == resource.Name).AnyAsync(),
        StorageResourceKind.Container => (await azurite.Clients.Blobs.GetBlobContainerClient(resource.Name).ExistsAsync()).Value,
        _ => (await azurite.Clients.Queues.GetQueueClient(resource.Name).ExistsAsync()).Value,
    };

    async ValueTask IAsyncDisposable.DisposeAsync()
    {
        if (Env is AzuriteEnvironment azurite)
        {
            // What the environment does not know about; the rest goes with it.
            foreach (var (kind, name) in created)
            {
                if (kind == StorageResourceKind.Table)
                    await azurite.Clients.Tables.DeleteTableAsync(name);
                else if (kind == StorageResourceKind.Container)
                    await azurite.Clients.Blobs.GetBlobContainerClient(name).DeleteIfExistsAsync();
                else
                    await azurite.Clients.Queues.GetQueueClient(name).DeleteIfExistsAsync();
            }
        }

        await DisposeAsync();
    }

    // H-1, H-2

    [StorageFact]
    [Trait("Rule", "H-1")]
    [Trait("Rule", "H-2")]
    public async Task Every_resource_the_registration_needs_is_checked_under_its_name_and_reported_healthy()
    {
        var app = App();
        await ProvisionAsync(app, Needed);

        var report = await Health(app).CheckAsync();

        Check.Sequence(InOrder(Needed), report.Resources.Select(r => (r.Kind, r.Name)), "Tables, then containers, then queues, each by name; the tables of locks and counters are not among them (S-4).");
        Assert.All(report.Resources, r => Check.Equal((StorageHealthStatus.Healthy, true, null, null), (r.Status, r.IsHealthy, r.Error, (object?)r.Exception), $"{r} exists and can be used."));
        Check.Equal((true, 0), (report.IsHealthy, report.Failures.Count()), "The report is healthy.");
        Check.Equal("8 storage resources are healthy", report.Description, "Description.");
        Assert.True(report.Duration >= TimeSpan.Zero && report.Resources.All(r => r.Duration >= TimeSpan.Zero), "Durations are measured.");
    }

    [StorageFact]
    [Trait("Rule", "H-2")]
    public async Task On_demand_uses_further_file_containers_the_check_queue_and_the_state_table_of_backups_are_checked_when_configured()
    {
        var state = Env.NewTable();
        var app = App(
            o =>
            {
                o.HealthOnDemand = [StoragePurpose.Locks, StoragePurpose.Counters];
                o.FileContainers = [Legacy];
                o.OutboxCheckQueue = Env.OtherQueue;
            },
            s => s.AddBackups(o => o.StateTable = state));
        Resource[] more =
        [
            (StorageResourceKind.Table, Env.LocksTable), (StorageResourceKind.Table, Env.CountersTable), (StorageResourceKind.Table, state),
            (StorageResourceKind.Container, Legacy), (StorageResourceKind.Queue, Env.OtherQueue),
        ];
        await ProvisionAsync(app, Needed.Concat(more));

        var report = await Health(app).CheckAsync();

        Check.Sequence(InOrder(Needed.Concat(more)), report.Resources.Select(r => (r.Kind, r.Name)), "Each of them once, with the others.");
        Check.Equal(true, report.IsHealthy, $"All of them exist: {report.Description}");
    }

    [StorageFact]
    [Trait("Rule", "H-2")]
    [Trait("Rule", "F-34")]
    public async Task Raw_containers_are_checked_also_without_tracked_files()
    {
        var app = Host(_ => { }, o => o.RawFileContainers = [Legacy, Env.FilesContainer + "-more"]);
        Resource[] raw = [(StorageResourceKind.Container, Legacy), (StorageResourceKind.Container, Env.FilesContainer + "-more")];
        await ProvisionAsync(app, raw, raw[1]);

        var report = await Health(app).CheckAsync();

        Check.Sequence(InOrder(raw), report.Resources.Select(r => (r.Kind, r.Name)), "Both raw containers and nothing else.");
        Check.Sequence([raw[1]], report.Failures.Select(r => (r.Kind, r.Name)), "The one that is missing.");
        Check.Equal(StorageHealthStatus.Missing, report.Failures.Single().Status, "Its status.");
    }

    [StorageFact]
    [Trait("Rule", "H-2")]
    public async Task An_app_that_declares_nothing_has_nothing_to_check()
    {
        var report = await Health(Host(_ => { })).CheckAsync();

        Check.Equal((0, true, "0 storage resources are healthy"), (report.Resources.Count, report.IsHealthy, report.Description), "No store, no queue, no migration: every resource is on demand (S-4).");
    }

    // H-3, H-4

    [StorageFact]
    [Trait("Rule", "H-3")]
    [Trait("Rule", "H-4")]
    public async Task A_missing_table_container_or_queue_is_reported_as_missing_and_not_created()
    {
        var app = App();
        Resource[] missing = [(StorageResourceKind.Table, Table), (StorageResourceKind.Container, Env.FilesContainer), (StorageResourceKind.Queue, Env.Queue)];
        await ProvisionAsync(app, Needed, missing);

        var report = await Health(app).CheckAsync();
        var again = await Health(app).CheckAsync();

        Check.Sequence(InOrder(missing), report.Failures.Select(r => (r.Kind, r.Name)), "The three that are not there.");
        Assert.All(report.Failures, r =>
        {
            Check.Equal((StorageHealthStatus.Missing, false), (r.Status, r.IsHealthy), $"{r.Kind} {r.Name}.");
            Check.Equal(404, Assert.IsAssignableFrom<RequestFailedException>(r.Exception).Status, "The exception of the service is kept.");
            Assert.StartsWith("404 ", r.Error, StringComparison.Ordinal);
            Assert.DoesNotContain("\n", r.Error);
        });
        Check.Equal(5, report.Resources.Count(r => r.Status == StorageHealthStatus.Healthy), "The others are healthy.");
        Check.Equal(false, report.IsHealthy, "The report is not.");
        Check.Equal(
            $"3 of 8 storage resources failed: table {Table} Missing; container {Env.FilesContainer} Missing; queue {Env.Queue} Missing", report.Description,
            "The description names what failed, without the texts of the service.");
        Check.Sequence(InOrder(missing), again.Failures.Select(r => (r.Kind, r.Name)), "A second check finds the same: the first one created nothing.");
        if (Env is AzuriteEnvironment azurite)
        {
            foreach (var resource in missing)
                Assert.False(await ExistsAsync(azurite, resource), $"The check created {resource}, although locally the library creates what it uses.");
        }
    }

    [StorageFact]
    [Trait("Rule", "H-3")]
    public async Task A_check_changes_no_row_no_blob_and_no_file()
    {
        var app = App();
        await app.MigrateAsync();
        await app.Store<Note>().AddAsync(new Note("f", "a", new string('ä', 40_000)));
        await app.Store<Document>().AddAsync(new Document("f", "d") { Main = await app.UploadAsync("content") });
        await app.Jobs.EnqueueAsync(new Email("ada@example.com", "hello"));
        await ProvisionAsync(app, Needed);
        async Task<List<string>> SnapshotAsync()
        {
            var state = new List<string>();
            foreach (var table in new[] { Table, Env.OtherTable, Env.MigrationsTable, Env.FilesTable, Env.FailedJobsTable })
                state.AddRange((await RawRowsAsync(table)).Select(r => $"{table}|{r.PartitionKey}|{r.RowKey}|{r.ETag}"));
            state.AddRange((await app.Files.ListAllAsync().ToListAsync()).Select(f => $"file|{f.Name}|{f.Size}|{f.LastModified:O}"));
            return state;
        }

        var before = await SnapshotAsync();
        var report = await Health(app).CheckAsync();
        await Health(app).CheckAsync();

        Check.Equal(true, report.IsHealthy, $"Everything is there: {report.Description}");
        Check.Sequence(before, await SnapshotAsync(), "Rows with their ETags and files are as before.");
        Assert.True(before.Count >= 5, $"The snapshot holds the rows and the file of the app: {before.Count} entries.");
        var message = await Env.QueueHost.ReceiveAsync(Env.Queue);
        Check.NotNull(message, "The message of the app is still in the queue.");
        Check.Null(await Env.QueueHost.ReceiveAsync(Env.Queue), "And the check sent none.");
    }
}

public sealed class StorageHealthTests_Fake() : StorageHealthTests(new FakeEnvironment());

/// <summary>On Azurite (SENTINEL_STORAGE_AZURITE=true).</summary>
[Trait("Backend", "Azurite")]
public sealed class StorageHealthTests_Azurite() : StorageHealthTests(new AzuriteEnvironment());

/// <summary>SPEC T-2, T-9: on the in-memory account of Bfs.Seed.Storage.Testing.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
[Trait("Rule", "T-9")]
public sealed class StorageHealthTests_InMemory() : StorageHealthTests(new InMemoryEnvironment());

/// <summary>SPEC H-2 to H-7: which probes a check sends, how it classifies their answers, its time limit and its sharing. Needs the call log and the faults of the fake.</summary>
[Trait("Area", "Health")]
public sealed class StorageHealthFakeTests() : FakeStorageTest
{
    private string Legacy => Env.FilesContainer + "-legacy";

    private TestHost App(Action<SentinelStorageOptions>? configure = null, Action<IServiceCollection>? more = null) => Host(s =>
    {
        s.AddStore<Note>(Table, Note.Declare).AddStore<Document>(Env.OtherTable, Document.Declare);
        s.AddJobQueue(Env.Queue, q => q.Job<Email>("email"));
        s.AddSingleton(new MigrationScript()).AddMigration<FirstMigration>();
        more?.Invoke(s);
    }, configure);

    private static IStorageHealth Health(TestHost host) => host.Services.GetRequiredService<IStorageHealth>();

    private static bool IsProbeOf(BackendCall call, StorageResourceKind kind, string name) => call.Kind == CallKind.Probe && call.Resource == kind && call.Target == name;

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; !condition(); i++)
        {
            Assert.True(i < 2000, $"Waited 20 s for: {what}.");
            await Task.Delay(10);
        }
    }

    // H-3

    [StorageTheory]
    [Trait("Rule", "H-3")]
    [Trait("Rule", "H-5")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_check_is_one_probe_per_resource_and_no_other_call(bool checksWrites)
    {
        var app = App(o =>
        {
            o.HealthChecksWrites = checksWrites;
            o.FileContainers = [Legacy];
        });

        var report = await Health(app).CheckAsync();

        Check.Equal((9, true), (report.Resources.Count, report.IsHealthy), "Eight resources and the further file container.");
        Assert.All(app.Fake.Calls, c => Check.Equal(CallKind.Probe, c.Kind, $"A check only probes: no read of a row, no write, no upload, no message. Calls:\n{app.Fake.Log}"));
        Check.Sequence(
            report.Resources.Select(r => (r.Kind, r.Name)),
            app.Fake.Calls.Select(c => (c.Resource!.Value, c.Target)).OrderBy(c => c.Item1).ThenBy(c => c.Target, StringComparer.Ordinal),
            "One probe per resource, under its name in storage.");
        string[] written = checksWrites ? [Env.FilesContainer, Env.FilesTable, Env.FailedJobsTable, Env.MigrationsTable, Env.OtherTable, Env.OverflowContainer, Table] : [];
        Check.Sequence(
            written.Order(StringComparer.Ordinal), app.Fake.Calls.Where(c => c.Writes).Select(c => c.Target).Order(StringComparer.Ordinal),
            "Writing is asked for the tables and the containers of the library, unless HealthChecksWrites is off; never for a further file container or a queue.");
    }

    [StorageFact]
    [Trait("Rule", "H-2")]
    [Trait("Rule", "S-1")]
    public async Task With_NamePrefix_and_NameSuffix_the_check_goes_to_the_names_in_storage()
    {
        var app = App(o =>
        {
            o.NamePrefix = "dev";
            o.NameSuffix = "01";
            o.NameScope = NameScope.All;
            o.FileContainers = [Legacy];
            o.OutboxCheckQueue = Env.OtherQueue;
        });
        string Named(string declared) => "dev" + declared + "01";

        var report = await Health(app).CheckAsync();

        Check.Sequence(
            new[] { Named(Table), Named(Env.OtherTable), Named(Env.MigrationsTable), Named(Env.FilesTable), Named(Env.FailedJobsTable) }.Order(StringComparer.Ordinal),
            report.Resources.Where(r => r.Kind == StorageResourceKind.Table).Select(r => r.Name), "Tables.");
        Check.Sequence(
            new[] { Named(Env.OverflowContainer), Named(Env.FilesContainer), Legacy }.Order(StringComparer.Ordinal),
            report.Resources.Where(r => r.Kind == StorageResourceKind.Container).Select(r => r.Name), "Containers: a further file container keeps its name (F-20).");
        Check.Sequence(
            new[] { Named(Env.Queue), Env.OtherQueue }.Order(StringComparer.Ordinal),
            report.Resources.Where(r => r.Kind == StorageResourceKind.Queue).Select(r => r.Name), "Queues: the check queue is not declared with AddJobQueue, so it keeps its name.");
        Check.Sequence(report.Resources.Select(r => r.Name).Order(StringComparer.Ordinal), app.Fake.Calls.Select(c => c.Target).Order(StringComparer.Ordinal), "The probes go to the same names.");
    }

    // H-4

    public static TheoryData<int, StorageHealthStatus> Answers => new()
    {
        { 404, StorageHealthStatus.Missing },
        { 401, StorageHealthStatus.Forbidden },
        { 403, StorageHealthStatus.Forbidden },
        { 409, StorageHealthStatus.Failed },
        { 500, StorageHealthStatus.Failed },
        { 503, StorageHealthStatus.Failed },
    };

    [StorageTheory]
    [Trait("Rule", "H-4")]
    [MemberData(nameof(Answers))]
    public async Task The_answer_of_the_service_decides_the_status(int answer, StorageHealthStatus expected)
    {
        var app = App();
        var exception = new RequestFailedException(answer, "The service says no.\nRequestId:1234\nTime:now", "SomeErrorCode", null);
        app.Fake.FailBefore(c => IsProbeOf(c, StorageResourceKind.Table, Env.OtherTable), exception);

        var report = await Health(app).CheckAsync();

        var failure = Assert.Single(report.Failures);
        Check.Equal((StorageResourceKind.Table, Env.OtherTable, expected), (failure.Kind, failure.Name, failure.Status), $"Status {answer}.");
        Check.Equal($"{answer} SomeErrorCode: The service says no.", failure.Error, "The error is one line: status, error code and the first line of the message.");
        Assert.Same(exception, failure.Exception);
        Check.Equal($"1 of 8 storage resources failed: table {Env.OtherTable} {expected}", report.Description, "Description.");
        Check.Equal(true, (await Health(app).CheckAsync()).IsHealthy, "The next check asks again and finds the table.");
    }

    [StorageFact]
    [Trait("Rule", "H-4")]
    public async Task Any_other_exception_is_a_failure_of_that_resource_only()
    {
        var app = App();
        app.Fake.FailBefore(c => IsProbeOf(c, StorageResourceKind.Queue, Env.Queue), new IOException("No route to host."));
        app.Fake.FailBefore(c => IsProbeOf(c, StorageResourceKind.Container, Env.OverflowContainer), new OperationCanceledException("The backend gave up."));

        var report = await Health(app).CheckAsync();

        Check.Sequence(
            [(StorageResourceKind.Container, Env.OverflowContainer, StorageHealthStatus.Failed), (StorageResourceKind.Queue, Env.Queue, StorageHealthStatus.Failed)],
            report.Failures.Select(f => (f.Kind, f.Name, f.Status)), "An exception that is no answer of the service, and a cancellation that is not the time limit.");
        Check.Equal("IOException: No route to host.", report.Failures.Last().Error, "The error names the exception.");
        Check.Equal(6, report.Resources.Count(r => r.Status == StorageHealthStatus.Healthy), "The others were checked all the same.");
    }

    [StorageFact]
    [Trait("Rule", "H-4")]
    [Trait("Rule", "H-7")]
    public async Task A_backend_that_cannot_probe_leaves_its_resources_unchecked_and_the_report_healthy()
    {
        var app = App(more: s => s.AddSingleton<IStorageBackend>(new BackendWithoutProbes(Env.Connect().Backend)));

        var report = await Health(app).CheckAsync();

        Check.Sequence(
            [.. Enumerable.Repeat(StorageHealthStatus.NotChecked, 6), StorageHealthStatus.Healthy, StorageHealthStatus.Healthy],
            report.Resources.OrderBy(r => r.Status == StorageHealthStatus.Healthy).Select(r => r.Status),
            "Tables and the container of long values go through the storage backend; the files container and the queue have backends that probe.");
        Check.Equal((true, 0), (report.IsHealthy, report.Failures.Count()), "Not checked is not unhealthy.");
        var unchecked1 = report.Resources.First(r => r.Status == StorageHealthStatus.NotChecked);
        Assert.IsType<NotSupportedException>(unchecked1.Exception);
        Check.Contains(nameof(BackendWithoutProbes), unchecked1.Error ?? "", "The error names the backend.");
    }

    // H-5

    [StorageFact]
    [Trait("Rule", "H-5")]
    public async Task What_has_not_answered_within_HealthTimeout_is_timed_out_and_the_check_returns_even_if_the_backend_never_does()
    {
        var app = App(o => o.HealthTimeout = TimeSpan.FromSeconds(3));
        app.Fake.RunBefore(c => IsProbeOf(c, StorageResourceKind.Table, Table), () => new TaskCompletionSource().Task);

        var check = Health(app).CheckAsync();
        await UntilAsync(() => app.Fake.Calls.Count(c => c.TookEffect) == 7, "the other seven probes");
        await Task.Delay(500);
        Check.Equal(false, check.IsCompleted, "The check waits for the table that does not answer.");

        Time.Advance(TimeSpan.FromSeconds(2.9));
        await Task.Delay(100);
        Check.Equal(false, check.IsCompleted, "Still within the time limit.");
        Time.Advance(TimeSpan.FromSeconds(0.1));
        var report = await check.WaitAsync(TimeSpan.FromSeconds(30));

        var failure = Assert.Single(report.Failures);
        Check.Equal((StorageResourceKind.Table, Table, StorageHealthStatus.TimedOut), (failure.Kind, failure.Name, failure.Status), "The table that did not answer.");
        Check.Equal(("No answer within 3 s.", null), (failure.Error, (object?)failure.Exception), "Error of a timeout.");
        Check.Equal(TimeSpan.FromSeconds(3), report.Duration, "The check took as long as the limit, by the clock of the app.");
    }

    [StorageFact]
    [Trait("Rule", "H-5")]
    public async Task At_most_eight_resources_are_probed_at_once()
    {
        var app = App(o => o.FileContainers = [.. Enumerable.Range(0, 16).Select(i => $"{Env.FilesContainer}-{i}")]);
        var (current, most) = (0, 0);
        var sync = new Lock();
        app.Fake.RunBefore(c => c.Kind == CallKind.Probe, async () =>
        {
            lock (sync)
                most = Math.Max(most, ++current);
            await Task.Delay(50);
            lock (sync)
                current--;
        }, times: 1000);

        var report = await Health(app).CheckAsync();

        Check.Equal((24, true), (report.Resources.Count, report.IsHealthy), "All 24 resources are checked.");
        Assert.True(most is > 1 and <= 8, $"Probes run in parallel, at most 8 at once; there were {most}.");
    }

    // H-6

    [StorageFact]
    [Trait("Rule", "H-6")]
    public async Task Callers_at_the_same_time_share_one_check_and_a_caller_that_gives_up_ends_only_its_own_wait()
    {
        var app = App();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Fake.RunBefore(c => c.Kind == CallKind.Probe, () => release.Task, times: 8);
        using var impatient = new CancellationTokenSource();

        var first = Health(app).CheckAsync(impatient.Token);
        var second = Health(app).CheckAsync();
        await UntilAsync(() => app.Fake.Calls.Count == 8, "the probes of the first check");
        await impatient.CancelAsync();
        await Check.ThrowsAsync<OperationCanceledException>(() => first, "The caller whose token is cancelled.");
        release.SetResult();
        var report = await second;

        Check.Equal((true, 8), (report.IsHealthy, report.Resources.Count), "The other caller gets the report of the check that went on.");
        Check.Equal(8, app.Fake.Calls.Count, "Both callers were served by one check: one probe per resource.");
        await Health(app).CheckAsync();
        Check.Equal(16, app.Fake.Calls.Count, "A call after the check has finished starts a new one: nothing is cached.");
    }

    [StorageFact]
    [Trait("Rule", "H-6")]
    public async Task Failures_are_logged_as_warnings()
    {
        var log = new CollectingLogs();
        var app = App(more: s => s.AddLogging(b => b.AddProvider(log)));
        app.Fake.FailBefore(c => IsProbeOf(c, StorageResourceKind.Queue, Env.Queue), new RequestFailedException(403, "Not allowed.", "AuthorizationPermissionMismatch", null));

        await Health(app).CheckAsync();

        var entry = Assert.Single(log.Entries);
        Check.Equal(("Bfs.Seed.Storage.Health", LogLevel.Warning), (entry.Category, entry.Level), "One warning for the one failure.");
        Check.Contains($"Queue {Env.Queue} is Forbidden", entry.Text, "It names kind, name and status.");
        Check.Contains("403 AuthorizationPermissionMismatch", entry.Text, "And the error.");
    }

    // H-1

    [StorageFact]
    [Trait("Rule", "H-1")]
    public async Task A_cancelled_token_and_invalid_settings_throw()
    {
        var cancelled = new CancellationToken(true);
        await Check.ThrowsAsync<OperationCanceledException>(() => Health(App()).CheckAsync(cancelled), "A token that is cancelled already.");
        await Check.ThrowsAsync<InvalidOperationException>(() => Health(App(o => o.HealthTimeout = TimeSpan.Zero)).CheckAsync(), "HealthTimeout zero.");
        await Check.ThrowsAsync<InvalidOperationException>(() => Health(App(o => o.HealthOnDemand = null!)).CheckAsync(), "HealthOnDemand null.");
        await Check.ThrowsAsync<StoreConfigurationException>(() => Health(App(o => o.NamePrefix = "Not Valid")).CheckAsync(), "A configuration that Describe() rejects (S-3).");
    }

    /// <summary>A storage backend from before the probes.</summary>
    private sealed class BackendWithoutProbes(IStorageBackend inner) : IStorageBackend
    {
        public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) => inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken);

        public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken);

        public Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default) => inner.ExecuteAsync(table, operations, cancellationToken);

        public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) => inner.WriteBlobAsync(container, name, content, cancellationToken);

        public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) => inner.ReadBlobAsync(container, name, cancellationToken);

        public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) => inner.DeleteBlobAsync(container, name, cancellationToken);
    }

    private sealed class CollectingLogs : ILoggerProvider
    {
        public List<(string Category, LogLevel Level, string Text)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Collector(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Collector(CollectingLogs logs, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (logs.Entries)
                    logs.Entries.Add((category, logLevel, formatter(state, exception)));
            }
        }
    }
}
