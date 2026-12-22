using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>SPEC S-4 and S-5: IStorageManifest lists every table, container and queue of the app without touching storage.</summary>
[Trait("Area", "Manifest")]
public sealed class ManifestTests
{
    private sealed record Line(StorageResourceKind Kind, string Name, bool OnDemand, string Uses)
    {
        public override string ToString() => $"{Kind} {Name}{(OnDemand ? " (on demand)" : "")}: {Uses}";
    }

    private static List<string> Lines(StorageManifest manifest) =>
        [.. manifest.Resources.Select(r => new Line(r.Kind, r.Name, r.OnDemand, string.Join(" + ", r.Uses.Select(u => $"{u.Purpose}{(u.OnDemand ? "?" : "")}[{u.DeclaredName}]{(u.RecordType is null ? "" : $"<{u.RecordType.Name}>")}"))).ToString())];

    private static StorageManifest Describe(Action<IServiceCollection> declare, Action<SentinelStorageOptions>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSentinelStorage(configure);
        declare(services);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IStorageManifest>().Describe();
    }

    [Fact]
    [Trait("Rule", "S-4")]
    public void An_app_without_stores_has_the_tables_and_containers_of_the_library_all_on_demand()
    {
        var manifest = Describe(_ => { });

        Check.Sequence(
            [
                "Table sentinelcounters (on demand): Counters?[sentinelcounters]",
                "Table sentinelfailedjobs (on demand): FailedJobs?[sentinelfailedjobs]",
                "Table sentinelfiles (on demand): FileTracking?[sentinelfiles]",
                "Table sentinellocks (on demand): Locks?[sentinellocks]",
                "Table sentinelmigrations (on demand): Migrations?[sentinelmigrations]",
                "Container sentinel-files (on demand): Files?[sentinel-files]",
                "Container sentinel-overflow (on demand): Overflow?[sentinel-overflow]",
            ],
            Lines(manifest), "The defaults of SentinelStorageOptions, tables, containers, queues, each in the order of their names.");
        Check.Equal(0, manifest.Queues.Count(), "No queue is declared.");
    }

    [Fact]
    [Trait("Rule", "S-4")]
    public void Every_table_container_and_queue_of_the_app_is_listed_with_what_it_is_for()
    {
        var manifest = Describe(s =>
        {
            s.AddStore<Order>("Shop", b => b.Kind("order").Partition(x => x.Customer).Key(x => x.Number));
            s.AddStore<Invoice>("shop", b => b.Kind("invoice").Partition(x => x.Customer).Key(x => x.Code));
            s.AddStore<Document>("documents", Document.Declare);
            s.AddStore<GlobalUser>("users", GlobalUser.Declare);
            s.AddStore<TenantUser>("users", TenantUser.Declare);
            s.AddJobQueue("mail-jobs", q => q.Job<Email>("email").Job<Bill>("bill"));
            s.AddJobQueue("thumbnails", q => q.Job<Thumbnail>("thumbnail"));
            s.AddMigration<FirstMigration>();
        }, o =>
        {
            o.LocksTable = "applocks";
            o.OverflowContainer = "big-values";
        });

        Check.Sequence(
            [
                "Table applocks (on demand): Locks?[applocks]",
                "Table documents: Records[documents]<Document>",
                "Table sentinelcounters (on demand): Counters?[sentinelcounters]",
                "Table sentinelfailedjobs: FailedJobs[sentinelfailedjobs]",
                "Table sentinelfiles: FileTracking[sentinelfiles]",
                "Table sentinelmigrations: Migrations[sentinelmigrations]",
                "Table shop: Records[shop]<Invoice> + Records[Shop]<Order>",
                "Table users: Records[users]<GlobalUser> + Records[users]<TenantUser>",
                "Container big-values: Overflow[big-values]",
                "Container sentinel-files: Files[sentinel-files]",
                "Queue mail-jobs: Jobs[mail-jobs]<Bill> + Jobs[mail-jobs]<Email>",
                "Queue thumbnails: Jobs[thumbnails]<Thumbnail>",
            ],
            Lines(manifest), "Stores, the library's tables that the declarations need, and the queues; a table declared in two spellings is one table (M-9).");
        var users = manifest.Tables.Single(t => t.Name == "users");
        Check.Sequence(
            ["Records of GlobalUser, partition 'global'.", "Records of TenantUser, partitions starting with 'tenant:'."],
            users.Uses.Select(u => u.Description), "The descriptions say which partitions a confined store has (K-10).");
        Check.Contains("kind invoice", manifest.Tables.Single(t => t.Name == "shop").Uses[0].Description, "And the kind (K-5).");
        Assert.All(manifest.Resources.SelectMany(r => r.Uses), u => Assert.False(string.IsNullOrWhiteSpace(u.Description), $"{u.Purpose} of {u.DeclaredName} has no description."));
    }

    [Fact]
    [Trait("Rule", "S-4")]
    public void What_only_some_apps_need_is_on_demand_until_the_declarations_need_it()
    {
        static Dictionary<StoragePurpose, bool> OnDemand(StorageManifest manifest) =>
            manifest.Resources.SelectMany(r => r.Uses).Where(u => u.Purpose != StoragePurpose.Records && u.Purpose != StoragePurpose.Jobs).ToDictionary(u => u.Purpose, u => u.OnDemand);

        var plain = OnDemand(Describe(s => s.AddStore<Counted>("numbers", b => b.SinglePartition("all").Key(x => x.Number))));
        Check.Equal(true, plain[StoragePurpose.Overflow], "A store of numbers only never writes an overflow blob (M-6).");
        Check.Equal(true, plain[StoragePurpose.Files], "No store has a file property.");
        Check.Equal(true, plain[StoragePurpose.Migrations], "No migration is registered.");

        var texts = OnDemand(Describe(s => s.AddStore<Note>("notes", Note.Declare)));
        Check.Equal(false, texts[StoragePurpose.Overflow], "A string property can overflow.");
        Check.Equal(true, texts[StoragePurpose.FileTracking], "Still no file property.");

        var files = OnDemand(Describe(s => s.AddStore<Document>("documents", Document.Declare)));
        Check.Equal((false, false), (files[StoragePurpose.Files], files[StoragePurpose.FileTracking]), "A store with file properties needs the container and the table of the files.");
        Check.Equal(true, files[StoragePurpose.FailedJobs], "No queue is declared.");

        var jobs = OnDemand(Describe(s => s.AddJobQueue("jobs", q => q.Job<Email>("email"))));
        Check.Equal(false, jobs[StoragePurpose.FailedJobs], "A queue needs the table of the failed jobs.");
        Check.Equal((true, true), (jobs[StoragePurpose.Locks], jobs[StoragePurpose.Counters]), "Locks and counters are created when first used: no declaration says whether the app uses them.");

        var migrations = OnDemand(Describe(s => s.AddMigration<FirstMigration>()));
        Check.Equal(false, migrations[StoragePurpose.Migrations], "A registered migration needs the table of the migrations.");
    }

    [Theory]
    [InlineData(NameScope.Library)]
    [InlineData(NameScope.All)]
    [Trait("Rule", "S-4")]
    [Trait("Rule", "S-1")]
    public void The_names_are_those_in_storage_and_the_declared_ones_are_kept_beside_them(NameScope scope)
    {
        var manifest = Describe(s => s.AddStore<Note>("notes", Note.Declare).AddJobQueue("jobs", q => q.Job<Email>("email")), o =>
        {
            o.NamePrefix = "test";
            o.NameSuffix = "2";
            o.NameScope = scope;
        });
        var all = scope == NameScope.All;

        Check.Sequence(
            new[] { all ? "testnotes2" : "notes", "testsentinelcounters2", "testsentinelfailedjobs2", "testsentinelfiles2", "testsentinellocks2", "testsentinelmigrations2" }.Order(StringComparer.Ordinal),
            manifest.Tables.Select(t => t.Name), "Tables.");
        Check.Sequence(["testsentinel-files2", "testsentinel-overflow2"], manifest.Containers.Select(t => t.Name), "Containers.");
        Check.Sequence([all ? "testjobs2" : "jobs"], manifest.Queues.Select(t => t.Name), "Queues.");
        Check.Sequence(
            ["notes", "sentinelcounters", "sentinelfailedjobs", "sentinelfiles", "sentinellocks", "sentinelmigrations"],
            manifest.Tables.SelectMany(t => t.Uses).Select(u => u.DeclaredName).Order(StringComparer.Ordinal), "The declared names.");
    }

    [Fact]
    [Trait("Rule", "S-5")]
    public async Task Describe_touches_no_storage_and_needs_no_backend()
    {
        // No IStorageBackend, IFileBackend or IQueueBackend is registered at all.
        var manifest = Describe(s => s.AddStore<Note>("notes", Note.Declare).AddJobQueue("jobs", q => q.Job<Email>("email")));
        Check.Equal(1, manifest.Queues.Count(), "The manifest of an app without any backend.");

        await using var environment = new FakeEnvironment();
        await using var host = new TestHost(environment, environment.Time, s => s.AddStore<Note>(environment.Table, Note.Declare).AddStore<Document>(environment.OtherTable, Document.Declare), null);
        var service = host.Services.GetRequiredService<IStorageManifest>();

        var first = service.Describe();
        var second = service.Describe();

        Check.Equal(0, host.Fake.Calls.Count, "Describe calls no backend.");
        Check.Sequence(Lines(first), Lines(second), "It is the same every time.");
        Check.Sequence([], environment.Storage.TableNames, "Nothing is created.");
        Check.Sequence(
            new[] { environment.Table, environment.OtherTable, environment.MigrationsTable, environment.FilesTable, environment.LocksTable, environment.CountersTable, environment.FailedJobsTable }.Order(StringComparer.Ordinal),
            first.Tables.Select(t => t.Name), "The tables of this app.");
    }

    [Fact]
    [Trait("Rule", "S-5")]
    [Trait("Rule", "S-3")]
    public void Describe_reports_names_storage_would_refuse()
    {
        var container = Check.Throws<StoreConfigurationException>(() => Describe(_ => { }, o => o.OverflowContainer = "Overflow"), "An upper-case container.");
        Check.Contains("OverflowContainer 'Overflow'", container.Message, "The message names the option and its value.");
        var table = Check.Throws<StoreConfigurationException>(() => Describe(_ => { }, o => o.LocksTable = "my-locks"), "A table with a hyphen.");
        Check.Contains("LocksTable 'my-locks'", table.Message, "The message names the option and its value.");
    }

    [Theory]
    [InlineData("", "", NameScope.Library, "pictures")]
    [InlineData("dev", "01", NameScope.Library, "pictures")]
    [InlineData("dev", "01", NameScope.All, "devpictures01")]
    [Trait("Rule", "S-4")]
    [Trait("Rule", "F-34")]
    public void Raw_containers_are_listed_and_needed(string prefix, string suffix, NameScope scope, string expected)
    {
        var manifest = Describe(_ => { }, o =>
        {
            (o.NamePrefix, o.NameSuffix, o.NameScope) = (prefix, suffix, scope);
            o.RawFileContainers = ["pictures"];
        });

        Check.Sequence([$"Container {expected}: RawFiles[pictures]"], Lines(manifest).Where(l => l.Contains("RawFiles", StringComparison.Ordinal)), "One container, not on demand.");
    }

    [Theory]
    [InlineData("files", "", NameScope.Library, "FilesContainer")]
    [InlineData("overflow", "", NameScope.Library, "OverflowContainer")]
    [InlineData("legacy", "", NameScope.Library, "FileContainers")]
    [InlineData("files", "dev", NameScope.Library, "FilesContainer")]
    [InlineData("devfiles", "dev", NameScope.Library, "FilesContainer")]
    [InlineData("devoverflow", "dev", NameScope.Library, "OverflowContainer")]
    [InlineData("legacy", "dev", NameScope.All, "FileContainers")]
    [InlineData("gacy", "le", NameScope.All, "FileContainers")]
    [Trait("Rule", "F-34")]
    public void A_container_cannot_be_raw_and_tracked(string raw, string prefix, NameScope scope, string option)
    {
        var exception = Check.Throws<StoreConfigurationException>(() => Describe(_ => { }, o =>
        {
            (o.FilesContainer, o.OverflowContainer, o.FileContainers, o.RawFileContainers) = ("files", "overflow", ["legacy"], ["fine", raw]);
            (o.NamePrefix, o.NameScope) = (prefix, scope);
        }), "The same container, as declared or in storage.");

        Check.Contains($"'{raw}' of RawFileContainers", exception.Message, "The message names the raw container.");
        Check.Contains(option, exception.Message, "And the option it collides with.");
    }

    [Fact]
    [Trait("Rule", "F-34")]
    public void Raw_containers_need_valid_names()
    {
        Check.Contains("RawFileContainers 'Pictures'", Check.Throws<StoreConfigurationException>(() => Describe(_ => { }, o => o.RawFileContainers = ["Pictures"]), "Upper case.").Message, "The option.");
        Check.Throws<StoreConfigurationException>(() => Describe(_ => { }, o => o.RawFileContainers = [null!]), "Null in the list.");
        Check.Throws<StoreConfigurationException>(() => Describe(_ => { }, o => o.RawFileContainers = null!), "No list.");
        Check.Equal(1, Describe(_ => { }, o => o.RawFileContainers = ["twice", "twice"]).Resources.Count(r => r.Name == "twice"), "Declared twice.");
    }

    public sealed record Counted(int Number);
}
