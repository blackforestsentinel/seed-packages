using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>SPEC S-1 to S-3: NamePrefix, NameSuffix and NameScope give every environment tables, containers and queues of its own.</summary>
[Trait("Area", "Names")]
public sealed class NameTests() : JobTestBase(new FakeEnvironment())
{
    private static readonly string Large = new('ä', 40_000);

    private FakeEnvironment Fake => (FakeEnvironment)Env;

    private TestHost App(JobScript script, string prefix, string suffix, NameScope scope, Action<IServiceCollection>? more = null) => Host(s =>
    {
        s.AddSingleton(script).AddScoped<ScopedProbe>();
        s.AddStore<Note>(Table, Note.Declare).AddStore<Document>(Env.OtherTable, Document.Declare);
        s.AddJobQueue(Env.Queue, DeclareAll);
        HandleAll(s);
        s.AddSingleton(new MigrationScript()).AddMigration<FirstMigration>();
        more?.Invoke(s);
    }, o =>
    {
        o.JobMaxAttempts = 1;
        o.NamePrefix = prefix;
        o.NameSuffix = suffix;
        o.NameScope = scope;
    });

    /// <summary>Uses every table, container and queue of the library once.</summary>
    private async Task UseEverythingAsync(TestHost host, string physicalQueue)
    {
        await host.MigrateAsync();
        await host.Store<Note>().AddAsync(new Note("f", "a", Large));
        await host.Store<Document>().AddAsync(new Document("f", "d") { Main = await host.UploadAsync("content") });
        await using (await host.Locks.AcquireAsync("lock"))
        {
            await host.Counters.AddAsync(new CounterKey("counter", "scope"));
        }

        await host.Jobs.EnqueueAsync(new Email("ada@example.com", "fails"));
        var deliveries = await Queue.RunUntilIdleAsync(host.Dispatcher, physicalQueue);
        Check.Sequence([JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"The job fails for good on its only attempt: {Describe(deliveries)}");
    }

    /// <summary>The tables with rows, the containers with blobs or files and the queues that exist; <paramref name="named"/> is how a renamed container would be called.</summary>
    private (List<string> Tables, List<string> Containers, List<string> Queues) Used(Func<string, string>? named = null)
    {
        string[] fileContainers = [Env.FilesContainer, named?.Invoke(Env.FilesContainer) ?? Env.FilesContainer];
        return (
            [.. Fake.Storage.TableNames.Order(StringComparer.Ordinal)],
            [.. Fake.Storage.BlobNames.Select(b => b[..b.IndexOf('/')]).Concat(fileContainers.Where(c => Fake.Files.Names(c).Count > 0)).Distinct().Order(StringComparer.Ordinal)],
            [.. Fake.QueueStorage.QueueNames.Order(StringComparer.Ordinal)]);
    }

    [Fact]
    [Trait("Rule", "S-1")]
    public async Task Without_prefix_and_suffix_every_name_is_the_declared_one()
    {
        var host = App(new JobScript().FailAlways(), "", "", NameScope.All);

        await UseEverythingAsync(host, Env.Queue);

        var used = Used();
        Check.Sequence(new[] { Table, Env.OtherTable, Env.MigrationsTable, Env.FilesTable, Env.LocksTable, Env.CountersTable, Env.FailedJobsTable }.Order(StringComparer.Ordinal), used.Tables, "Tables.");
        Check.Sequence(new[] { Env.OverflowContainer, Env.FilesContainer }.Order(StringComparer.Ordinal), used.Containers, "Containers.");
        Check.Sequence([Env.Queue], used.Queues, "Queues.");
    }

    [Fact]
    [Trait("Rule", "S-1")]
    public async Task With_NameScope_Library_the_tables_and_containers_of_the_library_get_prefix_and_suffix()
    {
        var host = App(new JobScript().FailAlways(), "dev", "01", NameScope.Library);

        await UseEverythingAsync(host, Env.Queue);

        string Named(string declared) => "dev" + declared + "01";
        var used = Used(Named);
        Check.Sequence(
            new[] { Table, Env.OtherTable, Named(Env.MigrationsTable), Named(Env.FilesTable), Named(Env.LocksTable), Named(Env.CountersTable), Named(Env.FailedJobsTable) }.Order(StringComparer.Ordinal),
            used.Tables, "The tables of the stores keep their names, those of the library are dev…01.");
        Check.Sequence(new[] { Named(Env.OverflowContainer), Named(Env.FilesContainer) }.Order(StringComparer.Ordinal), used.Containers, "Both containers are the library's.");
        Check.Sequence([Env.Queue], used.Queues, "The queue is the app's and keeps its name.");
    }

    [Fact]
    [Trait("Rule", "S-1")]
    [Trait("Rule", "S-2")]
    public async Task With_NameScope_All_the_tables_of_the_stores_and_the_queues_get_them_too_and_the_app_still_sees_the_declared_names()
    {
        var script = new JobScript().FailAlways();
        var host = App(script, "dev", "01", NameScope.All);
        string Named(string declared) => "dev" + declared + "01";

        await UseEverythingAsync(host, Named(Env.Queue));

        var used = Used(Named);
        Check.Sequence(
            new[] { Table, Env.OtherTable, Env.MigrationsTable, Env.FilesTable, Env.LocksTable, Env.CountersTable, Env.FailedJobsTable }.Select(Named).Order(StringComparer.Ordinal),
            used.Tables, "Every table is dev…01.");
        Check.Sequence(new[] { Named(Env.OverflowContainer), Named(Env.FilesContainer) }.Order(StringComparer.Ordinal), used.Containers, "Containers.");
        Check.Sequence([Named(Env.Queue)], used.Queues, "The queue.");

        // S-2: what the app sees are the names it declared.
        Check.Equal(Table, host.Store<Note>().TableName, "IStore.TableName.");
        Check.Equal(Env.Queue, Assert.Single(script.Handled).Context.Queue, "JobContext.Queue.");
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal(Env.Queue, failed.Queue, "FailedJob.Queue.");
        Check.Equal(Large, (await host.Store<Note>().In("f").GetAsync("a"))?.Value.Text, "The overflow value is read from the renamed container.");
        var document = Check.NotNull(await host.Store<Document>().In("f").GetAsync("d"), "The document.").Value;
        Check.Equal("content", await host.Files.ReadTextAsync(document.Main!), "The file is read from the renamed container.");
        Time.Advance(TimeSpan.FromDays(2));
        Check.Equal(0, await host.Files.CleanupAsync(), "Cleanup finds the owner of the file in the renamed table and keeps the file (F-14).");

        // A retry of the failed job goes to the renamed queue.
        script.OnHandle = null;
        Check.Equal(true, await host.FailedJobs.RetryAsync(failed.Id), "RetryAsync.");
        var again = await Queue.RunUntilIdleAsync(host.Dispatcher, Named(Env.Queue));
        Check.Sequence([JobOutcome.Completed], again.Select(d => d.Outcome), $"The retried job: {Describe(again)}");
        Check.Sequence([Named(Env.Queue)], Fake.QueueStorage.QueueNames, "No other queue was used.");
    }

    [Fact]
    [Trait("Rule", "S-2")]
    [Trait("Rule", "U-8")]
    public async Task A_job_of_a_unit_of_work_is_sent_to_the_renamed_queue()
    {
        var script = new JobScript();
        var host = App(script, "dev", "", NameScope.All);

        await host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("ada@example.com", "from a unit of work")).CommitAsync();
        Time.Advance(TimeSpan.FromMinutes(10));
        var deliveries = await Queue.RunUntilIdleAsync(host.Dispatcher, "dev" + Env.Queue);

        Check.Equal(new Email("ada@example.com", "from a unit of work"), Assert.Single(script.Handled).Job, $"The job was handled once: {Describe(deliveries)}");
        Check.Sequence(["dev" + Table], Fake.Storage.TableNames, "The record and its outbox rows are in the renamed table, and no outbox row is left.");
        Check.Equal(1, Fake.Storage.Rows("dev" + Table).Count, "Only the record is left.");
    }

    [Fact]
    [Trait("Rule", "S-1")]
    public async Task Two_environments_in_one_storage_account_share_nothing()
    {
        var devScript = new MigrationScript();
        var testScript = new MigrationScript();
        var dev = App(new JobScript(), "dev", "", NameScope.All, s => s.AddSingleton(devScript));
        var test = App(new JobScript(), "test", "", NameScope.All, s => s.AddSingleton(testScript));

        Check.Sequence([FirstMigration.Name], await dev.MigrateAsync(), "Migrations of dev.");
        Check.Sequence([FirstMigration.Name], await test.MigrateAsync(), "The same migration runs in test: its history is another table (G-1).");
        Check.Sequence([], await App(new JobScript(), "dev", "", NameScope.All).MigrateAsync(), "And once per environment.");
        await dev.Store<Note>().AddAsync(new Note("f", "a", "dev"));
        await test.Store<Note>().AddAsync(new Note("f", "a", "test"));
        await dev.Counters.AddAsync(new CounterKey("c", "s"), 5);
        await using var held = await dev.Locks.AcquireAsync("job");

        Check.Equal("dev", (await dev.Store<Note>().In("f").GetAsync("a"))?.Value.Text, "The note of dev.");
        Check.Equal("test", (await test.Store<Note>().In("f").GetAsync("a"))?.Value.Text, "The note of test.");
        Check.Equal(0L, await test.Counters.GetAsync(new CounterKey("c", "s")), "The counter of test.");
        await using var other = Check.NotNull(await test.Locks.TryAcquireAsync("job"), "The lock of the same name in test is free.");
    }

    [Fact]
    [Trait("Rule", "S-2")]
    [Trait("Rule", "G-2")]
    public async Task The_backend_of_a_migration_resolves_declared_names_and_leaves_others_alone()
    {
        var script = new MigrationScript().On(FirstMigration.Name, async context =>
        {
            await context.Backend.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Upsert, "f", "raw", new Dictionary<string, object> { ["Text"] = "written raw" })]);
            await context.Backend.ExecuteAsync("legacytable", [new RowOperation(RowOperationKind.Upsert, "p", "r", new Dictionary<string, object> { ["A"] = 1 })]);
            await context.Backend.WriteBlobAsync("legacy-container", "blob", BinaryData.FromString("x"));
            await context.Store<Note>().AddAsync(new Note("f", "typed"));
        });
        var host = App(new JobScript(), "dev", "", NameScope.All, s => s.AddSingleton(script));

        await host.MigrateAsync();

        Check.Sequence(["raw", "typed"], Fake.Storage.Rows("dev" + Table).Select(r => r.RowKey), "A declared table name means the table of this environment, as in the stores.");
        Check.Equal("written raw", (await host.Store<Note>().In("f").GetAsync("raw"))?.Value.Text, "The store reads what the migration wrote past it.");
        Check.Equal(1, Fake.Storage.Rows("legacytable").Count, "A table the app did not declare keeps its name: a migration can read the tables of the old code.");
        Check.Sequence(["legacy-container/blob"], Fake.Storage.BlobNames, "So does a container.");
    }

    [Fact]
    [Trait("Rule", "S-1")]
    public async Task Changing_the_prefix_means_other_tables_and_the_data_stays_behind()
    {
        await App(new JobScript(), "", "", NameScope.All).Store<Note>().AddAsync(new Note("f", "a", "written without prefix"));

        var renamed = App(new JobScript(), "dev", "", NameScope.All).Store<Note>();

        Check.Null(await renamed.In("f").GetAsync("a"), "An app with a prefix reads other tables: data must be copied (S-1).");
        Check.Equal(1, Fake.Storage.Rows(Table).Count, "The row is where it was.");
    }

    public static TheoryData<string, string, string, NameScope, string> Invalid => new()
    {
        { "upper-case prefix", "Dev", "", NameScope.Library, "NamePrefix" },
        { "prefix starting with a digit", "1dev", "", NameScope.Library, "NamePrefix" },
        { "prefix with a hyphen", "dev-", "", NameScope.Library, "NamePrefix" },
        { "prefix with an umlaut", "tür", "", NameScope.Library, "NamePrefix" },
        { "prefix of a space", " ", "", NameScope.Library, "NamePrefix" },
        { "suffix with a hyphen", "", "-dev", NameScope.Library, "NameSuffix" },
        { "upper-case suffix", "", "Dev", NameScope.Library, "NameSuffix" },
        { "undefined scope", "dev", "", (NameScope)7, "NameScope" },
        { "library table too long", new string('p', 43), "", NameScope.Library, "64 characters" },
        { "store table too long", new string('p', 43), "", NameScope.All, "64 characters" },
        { "suffix too long", "", new string('s', 43), NameScope.Library, "64 characters" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    [Trait("Rule", "S-3")]
    public async Task Names_that_storage_would_refuse_are_reported_before_anything_is_stored(string what, string prefix, string suffix, NameScope scope, string named)
    {
        // The names of the tests have 21 characters: with 43 more they have 64, one more than a table, container or queue may have.
        var host = App(new JobScript(), prefix, suffix, scope);

        var onDescribe = Check.Throws<StoreConfigurationException>(() => host.Services.GetRequiredService<IStorageManifest>().Describe(), $"IStorageManifest.Describe with {what}.");
        var onUse = await Check.ThrowsAsync<StoreConfigurationException>(() => host.Store<Note>().AddAsync(new Note("f", "a")), $"The first use of a store with {what}.");

        Check.Contains(named, onDescribe.Message, "The message says what is wrong.");
        Check.Equal(onDescribe.Message, onUse.Message, "Both report the same.");
        Check.Equal(0, host.Fake.Calls.Count, "Nothing reached the backend.");
        Check.Sequence([], Fake.Storage.TableNames, "Nothing was written.");
    }

    [Theory]
    [InlineData(NameScope.Library)]
    [InlineData(NameScope.All)]
    [Trait("Rule", "S-3")]
    public async Task The_longest_names_are_accepted(NameScope scope)
    {
        // 21 + 42 = 63 characters.
        var host = App(new JobScript().FailAlways(), new string('p', 21), new string('5', 21), scope);
        var queue = scope == NameScope.All ? new string('p', 21) + Env.Queue + new string('5', 21) : Env.Queue;

        await UseEverythingAsync(host, queue);

        Assert.All(Fake.Storage.TableNames, name => Assert.True(name.Length is 21 or 63, $"Table {name} has {name.Length} characters."));
        Check.Equal(scope == NameScope.All ? 7 : 5, Fake.Storage.TableNames.Count(n => n.Length == 63), "Renamed tables.");
        Check.Equal(63, host.Services.GetRequiredService<IStorageManifest>().Describe().Containers.Max(c => c.Name.Length), "Containers of 63 characters.");
    }

    [Fact]
    [Trait("Rule", "S-3")]
    public void Two_declared_names_that_become_one_table_are_reported()
    {
        // LocksTable "locks" becomes "devlocks" with NameScope.Library; a store declares exactly that table.
        TestHost With(string storeTable, NameScope scope, string prefix = "dev") => Host(s => s.AddStore<Note>(storeTable, Note.Declare), o =>
        {
            o.LocksTable = "locks";
            o.NamePrefix = prefix;
            o.NameScope = scope;
        });
        StorageManifest Describe(TestHost host) => host.Services.GetRequiredService<IStorageManifest>().Describe();

        var same = Check.Throws<StoreConfigurationException>(() => Describe(With("devlocks", NameScope.Library)), "A store in table devlocks and the locks in dev + locks.");
        Check.Contains("devlocks", same.Message, "The message names the table.");
        Check.Contains("locks", same.Message, "And both declared names.");
        Check.Throws<StoreConfigurationException>(() => Describe(With("DevLocks", NameScope.Library)), "Table names differ in case only (M-9).");
        Check.Equal(1, Describe(With("devlocks", NameScope.All)).Tables.Count(t => t.Name == "devdevlocks"), "With NameScope.All the store's table is devdevlocks, which is another one.");

        var shared = Check.Throws<StoreConfigurationException>(() => Describe(With("locks", NameScope.Library)), "A store in the table of the locks, of which only the library's use would be renamed.");
        Check.Contains("NameScope.All", shared.Message, "The message says how to solve it.");
        Check.Equal(2, Describe(With("locks", NameScope.All)).Tables.Single(t => t.Name == "devlocks").Uses.Count, "With NameScope.All both mean devlocks.");
        Check.Equal(2, Describe(With("locks", NameScope.Library, prefix: "")).Tables.Single(t => t.Name == "locks").Uses.Count, "Without a prefix nothing is renamed and sharing stays allowed.");
    }

    [Theory]
    [InlineData("ab", "", true)] // "ab" alone is too short for a table, "ab" + declared is not
    [InlineData("x", "", true)]
    [InlineData("", "0", true)]
    [InlineData("a1b2", "9z", true)]
    [InlineData("", "", true)]
    [InlineData("a_b", "", false)]
    [InlineData("", "a.b", false)]
    [Trait("Rule", "S-3")]
    public void Prefix_and_suffix_are_lower_case_letters_and_digits(string prefix, string suffix, bool valid)
    {
        var host = App(new JobScript(), prefix, suffix, NameScope.All);

        var exception = Record.Exception(() => host.Services.GetRequiredService<IStorageManifest>().Describe());

        Assert.True(valid ? exception is null : exception is StoreConfigurationException, $"NamePrefix '{prefix}', NameSuffix '{suffix}': {exception}");
    }
}

/// <summary>SPEC S-1 on Azurite: the renamed tables, containers and queues are created and used like the others.</summary>
[Trait("Area", "Names")]
[Trait("Category", "Azurite")]
public sealed class NameTests_Azurite() : JobTestBase(new AzuriteEnvironment())
{
    [StorageFact]
    [Trait("Rule", "S-1")]
    [Trait("Rule", "S-2")]
    public async Task Renamed_tables_containers_and_queues_work_on_Azurite()
    {
        var clients = ((AzuriteEnvironment)Env).Clients;
        string Named(string declared) => "dev" + declared + "x9";
        string[] tables = [Table, Env.OtherTable, Env.MigrationsTable, Env.FilesTable, Env.LocksTable, Env.CountersTable, Env.FailedJobsTable];
        var script = new JobScript();
        var large = new string('ä', 40_000);
        var host = Host(s =>
        {
            s.AddSingleton(script).AddScoped<ScopedProbe>();
            s.AddStore<Note>(Table, Note.Declare).AddStore<Document>(Env.OtherTable, Document.Declare);
            s.AddJobQueue(Env.Queue, DeclareAll);
            HandleAll(s);
            s.AddSingleton(new MigrationScript()).AddMigration<FirstMigration>();
        }, o =>
        {
            o.NamePrefix = "dev";
            o.NameSuffix = "x9";
            o.NameScope = NameScope.All;
        });

        try
        {
            Check.Sequence([FirstMigration.Name], await host.MigrateAsync(), "Migrations.");
            await host.Store<Note>().AddAsync(new Note("f", "a", large));
            await host.Store<Document>().AddAsync(new Document("f", "d") { Main = await host.UploadAsync("content") });
            await using (await host.Locks.AcquireAsync("lock"))
            {
                await host.Counters.AddAsync(new CounterKey("counter", "scope"));
            }

            await host.Jobs.EnqueueAsync(new Email("ada@example.com", "hello"));
            var deliveries = await Queue.RunUntilIdleAsync(host.Dispatcher, Named(Env.Queue));

            Check.Sequence([JobOutcome.Completed], deliveries.Select(d => d.Outcome), $"The job arrived in the renamed queue: {Describe(deliveries)}");
            Check.Equal(large, (await host.Store<Note>().In("f").GetAsync("a"))?.Value.Text, "The overflow value.");
            var document = Check.NotNull(await host.Store<Document>().In("f").GetAsync("d"), "The document.").Value;
            Check.Equal("content", await host.Files.ReadTextAsync(document.Main!), "The file.");
            Check.Equal(1, (await RawRowsAsync(Named(Table))).Count, "The note is in the renamed table.");
            Check.Equal(0, (await RawRowsAsync(Table)).Count, "And not in the declared one.");
            Check.Equal(1L, await host.Counters.GetAsync(new CounterKey("counter", "scope")), "The counter.");
        }
        finally
        {
            foreach (var table in tables)
            {
                await clients.Tables.DeleteTableAsync(Named(table));
            }

            await clients.Queues.GetQueueClient(Named(Env.Queue)).DeleteIfExistsAsync();
            await clients.Blobs.GetBlobContainerClient(Named(Env.OverflowContainer)).DeleteIfExistsAsync();
            await clients.Blobs.GetBlobContainerClient(Named(Env.FilesContainer)).DeleteIfExistsAsync();
        }
    }
}
