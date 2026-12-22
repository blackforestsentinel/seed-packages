using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Backups of environments that share a storage account (BK-58 to BK-61, SPEC S-1): with NamePrefix and NameSuffix a
/// backup reads, and a restore writes, the tables and containers of its own environment and of no other.
/// </summary>
[Trait("Area", "Backups")]
public sealed class BackupNameTests() : BackupTestBase(new FakeEnvironment())
{
    private FakeEnvironment Fake => (FakeEnvironment)Env;

    private static string Show(BackupResult result) =>
        $"{result.Status}, {result.Statistics}, warnings: {string.Join(" | ", result.Warnings.Select(w => $"{w.Code} {w.Subject}: {w.Message}"))}";

    /// <summary>An instance of the newsroom app in the environment with these names.</summary>
    private TestHost App(string prefix, NameScope scope = NameScope.All, string suffix = "", Action<BackupOptions>? configure = null)
    {
        FakeSource.FileContainers.Add(prefix + Env.FilesContainer + suffix);
        return BackupHost(configure, storage: o =>
        {
            o.NamePrefix = prefix;
            o.NameSuffix = suffix;
            o.NameScope = scope;
        });
    }

    /// <summary>Tables that hold what a restore brings back as it was: not the state of backups, and not the locks (BK-35).</summary>
    private bool IsData(string table) =>
        !table.Contains(StateTable, StringComparison.OrdinalIgnoreCase) && !table.Contains(Env.LocksTable, StringComparison.OrdinalIgnoreCase);

    private Task WriteRawAsync(string table, string partitionKey, string rowKey) =>
        Raw.ExecuteAsync(table, [new RowOperation(RowOperationKind.Upsert, partitionKey, rowKey, new Dictionary<string, object> { ["Text"] = "raw" })]);

    [Fact]
    [Trait("Rule", "BK-58")]
    [Trait("Rule", "BK-60")]
    public async Task A_backup_and_a_restore_address_the_tables_and_containers_of_their_own_environment()
    {
        Env.TrackFlow();
        var staging = App("stg");
        var prod = App("prod");
        var stagingSetup = await Newsroom.ArrangeAsync(staging, Time);
        await Newsroom.PublishAsync(staging, stagingSetup);
        var setup = await Newsroom.ArrangeAsync(prod, Time);
        await prod.Counters.AddAsync(new CounterKey("visits", "acme"), 5);
        await Env.SettleAsync();

        var result = await BackUpAsync(prod);

        var snapshot = result.Snapshot!;
        var prodRows = 0;
        foreach (var table in Fake.Storage.TableNames.Where(t => t.StartsWith("prod", StringComparison.Ordinal) && !t.Contains(StateTable, StringComparison.Ordinal)))
        {
            prodRows += (await RawRowsAsync(table)).Count;
        }

        Check.Equal((long)prodRows, snapshot.Rows, "BK-58: the snapshot holds the rows of the tables of prod, and no row of staging.");
        Check.Equal(12L, snapshot.Blobs, "BK-58: the 10 files and 2 long texts of prod.");
        Check.Sequence(
            new[] { Table, Env.MigrationsTable, Env.FilesTable, Env.FailedJobsTable, Env.LocksTable, Env.CountersTable, Env.OverflowContainer, Env.FilesContainer }.Order(StringComparer.Ordinal),
            snapshot.Items.Select(i => i.Name).Order(StringComparer.Ordinal), "BK-59: the snapshot names its tables and containers as the app declares them.");
        Check.Sequence(snapshot.Items.Select(i => "prod" + i.Name), snapshot.Items.Select(i => i.StorageName), "BK-58: and tells their names in the storage account.");

        var before = await AccountStateAsync(IsData);
        await WipeAccountAsync(name => name.StartsWith("prod", StringComparison.Ordinal));
        Check.Sequence(stagingSetup.After, await Newsroom.StateAsync(staging), "The disaster hit prod only.");

        var restored = await Backups(prod).RestoreAsync(snapshot.Id);

        Check.Sequence([], restored.Warnings.Select(w => w.Message), "Warnings of the restore.");
        Check.Sequence([], restored.Integrity.Errors, "BK-38: the stores are sound under their names in the account.");
        Check.Equal((snapshot.Rows, snapshot.Blobs), (restored.RowsRestored, restored.BlobsRestored), "Rows and blobs restored.");
        var after = await AccountStateAsync(IsData);
        Check.Sequence(before.Keys.Order(StringComparer.Ordinal), after.Keys.Order(StringComparer.Ordinal), "BK-58: the restore wrote the tables and containers of prod, and created no other.");
        CheckSameState(before, after, "BK-58: prod is back as it was, and staging was not touched");
        Check.Sequence(setup.Before, await Newsroom.StateAsync(App("prod")), "The app of prod reads its records.");
        await Newsroom.AssertSoundAsync(App("prod"), "After the restore of prod");
        Check.Sequence(stagingSetup.After, await Newsroom.StateAsync(App("stg")), "The app of staging reads its own.");
    }

    [Fact]
    [Trait("Rule", "BK-59")]
    [Trait("Rule", "BK-31")]
    public async Task A_snapshot_of_one_environment_is_restored_into_another_by_the_declared_names()
    {
        Env.TrackFlow();
        var prod = App("prod", suffix: "01");
        var setup = await Newsroom.ArrangeAsync(prod, Time);
        await Env.SettleAsync();
        var snapshot = (await BackUpAsync(prod)).Snapshot!;
        var before = await AccountStateAsync(IsData);
        var manifest = Encoding.UTF8.GetString(Repository.Content(Manifest(snapshot.Id))!);
        Check.Contains($"\"name\":\"{Table}\"", manifest, "BK-59: the manifest keeps the declared name");
        Check.Contains($"\"storageName\":\"prod{Table}01\"", manifest, "BK-58: and the name in the account.");

        var staging = App("stg");
        var restored = await Backups(staging).RestoreAsync(snapshot.Id);

        Check.Equal((snapshot.Rows, snapshot.Blobs), (restored.RowsRestored, restored.BlobsRestored), "Rows and blobs restored into staging.");
        var after = await AccountStateAsync(IsData);
        CheckSameState(before, after, "BK-59: the storage of prod was read by nobody and is as it was");
        foreach (var (name, rows) in before)
        {
            var kind = name[..(name.IndexOf(' ') + 1)];
            var declared = name[(kind.Length + 4)..^2];
            Check.Sequence(rows, after[$"{kind}stg{declared}"], $"BK-59: {kind}{declared} of the snapshot is {kind}stg{declared} in staging, with the same content.");
        }

        var app = App("stg");
        Check.Sequence(setup.Before, await Newsroom.StateAsync(app), "The app of staging reads the records of prod.");
        await Newsroom.AssertSoundAsync(app, "After the restore into staging");

        var refused = await Check.ThrowsAsync<RestoreTargetNotEmptyException>(() => Backups(prod).RestoreAsync(snapshot.Id), "BK-31: prod still holds its data.");
        Check.Contains("prod", refused.Message, "BK-31: the exception names what is not empty by its name in the account");
    }

    [Fact]
    [Trait("Rule", "BK-31")]
    [Trait("Rule", "BK-58")]
    public async Task Data_of_another_environment_under_the_declared_names_does_not_stop_a_restore_and_is_not_touched()
    {
        Env.TrackFlow();
        var prod = App("prod");
        var setup = await Newsroom.ArrangeAsync(prod, Time);
        await Env.SettleAsync();
        var snapshot = (await BackUpAsync(prod)).Snapshot!;
        await WipeAccountAsync(name => name.StartsWith("prod", StringComparison.Ordinal));

        // An environment without prefix: its tables have the names prod declares.
        var plain = App("", configure: o => o.Unlisted = UnlistedPolicy.Ignore);
        var plainSetup = await Newsroom.ArrangeAsync(plain, Time);
        await Newsroom.PublishAsync(plain, plainSetup);
        var before = await AccountStateAsync(t => !t.StartsWith("prod", StringComparison.Ordinal) && IsData(t));

        await Backups(prod).RestoreAsync(snapshot.Id);

        CheckSameState(before, await AccountStateAsync(IsData), "BK-58: the restore of prod wrote no table and no container of the environment without prefix");
        Check.Sequence(setup.Before, await Newsroom.StateAsync(App("prod")), "Prod is back.");
        Check.Sequence(plainSetup.After, await Newsroom.StateAsync(plain), "The other environment reads its own records.");
    }

    [Fact]
    [Trait("Rule", "BK-60")]
    public async Task With_NameScope_All_only_names_with_prefix_and_suffix_are_reported_as_unlisted()
    {
        Env.TrackFlow();
        var staging = App("stg", suffix: "9");
        await Newsroom.ArrangeAsync(staging, Time);
        var prod = App("prod", suffix: "9");
        await Newsroom.ArrangeAsync(prod, Time);
        await WriteRawAsync("prodextra9", "p", "r");
        await WriteRawAsync("PRODupper9", "p", "r");
        await WriteRawAsync("prodother8", "p", "r");
        await WriteRawAsync("legacy", "p", "r");
        await WriteRawAsync("prod", "p", "r");
        await Raw.WriteBlobAsync("prodblobs9", "a", BinaryData.FromString("x"));
        await Raw.WriteBlobAsync("stgblobs9", "a", BinaryData.FromString("x"));
        await Env.SettleAsync();

        var result = await Backups(prod).RunAsync().WithinAsync("A backup of quiet storage.");

        Check.Sequence(
            ["container prodblobs9", "table PRODupper9", "table prodextra9"],
            result.Warnings.Where(w => w.Code == BackupWarningCode.Unlisted).Select(w => w.Subject).Order(StringComparer.Ordinal),
            $"BK-60: what carries the prefix and suffix of prod and is in no scope is reported; staging and everything else is not ({Show(result)}).");
        Check.Equal(3, result.Warnings.Count, $"No other warning ({Show(result)}).");

        var failing = App("prod", suffix: "9", configure: o => o.Unlisted = UnlistedPolicy.Fail);
        var exception = await Check.ThrowsAsync<InvalidOperationException>(() => Backups(failing).RunAsync(), "BK-2: with UnlistedPolicy.Fail the run stops.");
        Check.Contains("prodextra9", exception.Message, "It names the table of this environment");
        Assert.DoesNotContain("stg", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Rule", "BK-60")]
    public async Task With_NameScope_Library_the_library_tables_of_other_environments_are_not_reported_as_unlisted()
    {
        Env.TrackFlow();
        var prod = App("prod", NameScope.Library, "1");
        await Newsroom.ArrangeAsync(prod, Time);
        foreach (var table in new[] { "stg" + Env.LocksTable + "1", "stg" + Env.MigrationsTable, Env.CountersTable, "stg" + StateTable + "22", "prod" + Env.FilesTable + "2" })
        {
            await WriteRawAsync(table, "p", "r");
        }

        await Raw.WriteBlobAsync("stg" + Env.OverflowContainer + "1", "a", BinaryData.FromString("x"));
        await WriteRawAsync("legacy", "p", "r");
        await WriteRawAsync("stgx", "p", "r");
        await Raw.WriteBlobAsync("uploads", "a", BinaryData.FromString("x"));
        await Env.SettleAsync();

        var result = await Backups(prod).RunAsync().WithinAsync("A backup of quiet storage.");

        Check.Sequence(
            ["container uploads", "table legacy", "table stgx"],
            result.Warnings.Where(w => w.Code == BackupWarningCode.Unlisted).Select(w => w.Subject).Order(StringComparer.Ordinal),
            $"BK-60: the tables and containers of the library under other prefixes and suffixes belong to other environments; other names nobody listed are reported ({Show(result)}).");
        Check.Equal(Table, result.Snapshot!.Items.Single(i => i.Role == "Store").StorageName, "With NameScope.Library the table of the stores keeps its name.");
        Check.Equal("prod" + Env.CountersTable + "1", result.Snapshot.Items.Single(i => i.Role == "Counters").StorageName, "And the tables of the library get prefix and suffix.");
    }

    [Fact]
    [Trait("Rule", "BK-60")]
    public async Task Without_prefix_and_suffix_every_table_nobody_listed_is_reported()
    {
        Env.TrackFlow();
        var host = BackupHost();
        await Newsroom.ArrangeAsync(host, Time);
        await WriteRawAsync("stg" + Env.LocksTable, "p", "r");
        await Env.SettleAsync();

        var result = await Backups(host).RunAsync().WithinAsync("A backup of quiet storage.");

        Check.Sequence(["table stg" + Env.LocksTable], result.Warnings.Select(w => w.Subject), $"BK-60: an environment without prefix cannot tell whose a table is ({Show(result)}).");
    }

    [Fact]
    [Trait("Rule", "BK-61")]
    public async Task The_state_of_backups_is_kept_per_environment()
    {
        Env.TrackFlow();
        var prod = App("prod");
        var staging = App("stg");
        await Newsroom.ArrangeAsync(prod, Time);
        await Env.SettleAsync();

        var snapshot = (await BackUpAsync(prod)).Snapshot!;

        Assert.Contains(await RawRowsAsync("prod" + StateTable), r => r.RowKey == "last-backup");
        Assert.DoesNotContain(StateTable, Fake.Storage.TableNames);
        Assert.DoesNotContain(snapshot.Items, i => i.Name == StateTable || i.StorageName == "prod" + StateTable);
        Check.Equal(snapshot.Id, (await Backups(prod).GetStateAsync()).LastBackup?.SnapshotId, "BK-44: prod knows its last backup.");
        Check.Null((await Backups(staging).GetStateAsync()).LastBackup, "BK-61: staging had none.");

        var invalid = App("prod", suffix: new string('x', 60));
        var exception = await Check.ThrowsAsync<StoreConfigurationException>(() => Backups(invalid).GetStateAsync(), "A state table whose name is too long with prefix and suffix.");
        Check.Contains("NamePrefix", exception.Message, "The message tells where the name comes from");
    }

    [Fact]
    [Trait("Rule", "BK-61")]
    [Trait("Rule", "BK-51")]
    public async Task A_write_stop_holds_the_writes_of_its_environment_only_and_never_its_locks_and_counters()
    {
        Env.TrackFlow();
        void Always(BackupOptions options)
        {
            options.Quiesce.Mode = BackupQuiesceMode.Always;
            options.Quiesce.Notice = TimeSpan.FromSeconds(30);
            options.Quiesce.MaxDuration = TimeSpan.FromMinutes(5);
        }

        var prod = App("prod", configure: Always);
        var writer = App("prod", configure: Always);
        var staging = App("stg", configure: Always);
        await Newsroom.ArrangeAsync(prod, Time);
        prod.Fake.CrashBefore(c => c.Kind == CallKind.Query && c.Target == "prod" + Table);

        var run = Backups(prod).RunAsync();
        await Env.AdvanceUntilAsync(run, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), mustComplete: true);
        await Check.ThrowsAsync<SimulatedCrashException>(() => run.WithinAsync("The stop begins 30 seconds after it was announced; the clock went on for a minute."), "The process of the backup died during the first pass.");
        Check.NotNull(await Raw.GetRowAsync("prod" + StateTable, "backup", "gate"), "BK-61: the stop is announced in the state table of prod.");

        var write = writer.Store<Remark>().AddAsync(new Remark("acme", "during", "1", "x"));
        await Env.AdvanceAsync(TimeSpan.FromMinutes(2), TimeSpan.FromSeconds(20));
        Assert.False(write.IsCompleted, "BK-49: a write of prod waits while the stop of prod lasts.");
        Check.Equal(1L, await writer.Counters.AddAsync(new CounterKey("visits", "acme")).WithinAsync("BK-51: counters are not stopped, under any name."), "A counter of prod during the stop.");
        await using (await writer.Locks.AcquireAsync("job").WithinAsync("BK-51: locks are not stopped under any name, or their holders would lose them."))
        {
        }

        await staging.Store<Remark>().AddAsync(new Remark("acme", "elsewhere", "1", "x")).WithinAsync("BK-61: the stop of prod does not hold the writes of staging.");

        await Env.AdvanceUntilAsync(write, TimeSpan.FromMinutes(4), TimeSpan.FromSeconds(5), mustComplete: true);
        Check.Equal("RanToCompletion", write.Status.ToString(), "BK-51: at the end of MaxDuration the write of prod goes on.");
    }

    [Fact]
    [Trait("Rule", "BK-58")]
    public async Task A_manifest_from_before_the_names_were_kept_is_restored_and_reports_the_declared_names()
    {
        Env.TrackFlow();
        var host = BackupHost();
        var setup = await Newsroom.ArrangeAsync(host, Time);
        await Env.SettleAsync();
        var snapshot = (await BackUpAsync(host)).Snapshot!;

        // The manifest as the first version wrote it: without storageName.
        var body = JsonNode.Parse(Repository.Content(Manifest(snapshot.Id))!)!["manifest"]!.AsObject();
        foreach (var item in body["tables"]!.AsArray().Concat(body["containers"]!.AsArray()))
        {
            Assert.True(item!.AsObject().Remove("storageName"), "Every table and container of a new manifest has a storageName.");
        }

        var text = body.ToJsonString();
        Repository.Remove(Manifest(snapshot.Id));
        Repository.Put(Manifest(snapshot.Id), Encoding.UTF8.GetBytes($"{{\"manifest\":{text},\"sha256\":\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}\"}}"));

        var listed = Assert.Single(await Backups(host).ListAsync());
        Check.Sequence(listed.Items.Select(i => i.Name), listed.Items.Select(i => i.StorageName), "Without a storageName the name in the account is the declared one.");
        await WipeAsync();
        var restored = await Backups(host).RestoreAsync(snapshot.Id);
        Check.Equal(snapshot.Rows, restored.RowsRestored, "The rows of the old manifest are restored.");
        Check.Sequence(setup.Before, await Newsroom.StateAsync(BackupHost()), "The app reads its records.");
    }
}
