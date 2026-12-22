using System.Globalization;

namespace Bfs.Seed.Storage.Tests;

/// <summary>The backup run: scope, the capture in passes, and what a run reports.</summary>
[Trait("Area", "Backups")]
public sealed class BackupRunTests() : BackupTestBase(new FakeEnvironment())
{
    private FakeStorage Storage => ((FakeEnvironment)Env).Storage;

    private static bool ReadsTable(BackendCall call, string table) => call.Kind == CallKind.Query && call.Target == table;

    private async Task SeedAsync(int rows)
    {
        for (var i = 0; i < rows; i++)
        {
            await WriteRawAsync("p", $"r{i:D4}", ("Value", $"v{i}"));
        }
    }

    private static string Show(BackupResult result) =>
        $"{result.Status}, {result.Statistics}, warnings: {string.Join(" | ", result.Warnings.Select(w => $"{w.Code} {w.Subject}: {w.Message}"))}";

    [StorageFact]
    [Trait("Rule", "BK-10")]
    public async Task Quiet_storage_is_captured_in_two_passes_and_the_outcome_recorded()
    {
        var host = BackupHost();
        await Newsroom.ArrangeAsync(host, Time);

        var result = await BackUpAsync(host, "nightly");

        var snapshot = Check.NotNull(result.Snapshot, "The snapshot of a backup that succeeded.");
        Check.Equal((SnapshotConsistency.Consistent, 2, false, "nightly"), (snapshot.Consistency, snapshot.Passes, snapshot.Quiesced, snapshot.Label), "Consistency, passes, write stop and label of the snapshot.");
        Check.Equal((await RawRowsAsync()).Count, (int)snapshot.Items.Single(i => i.Name == Table).Count, "BK-1: the snapshot holds every row of the table of the stores.");
        Check.Sequence(
            new[] { $"{Env.CountersTable}:Counters:True", $"{Env.FailedJobsTable}:FailedJobs:False", $"{Env.FilesTable}:Files:False", $"{Env.LocksTable}:Locks:True", $"{Env.MigrationsTable}:Migrations:False", $"{Table}:Store:False" }.Order(StringComparer.Ordinal),
            snapshot.Items.Where(i => !i.IsContainer).Select(i => $"{i.Name}:{i.Role}:{i.IsVolatile}").Order(StringComparer.Ordinal),
            "BK-2, BK-4: the tables in the scope come from the registered stores and the options; locks and counters are volatile.");
        Check.Sequence([$"{Env.OverflowContainer}:Overflow", $"{Env.FilesContainer}:Files"], snapshot.Items.Where(i => i.IsContainer).Select(i => $"{i.Name}:{i.Role}").Order(StringComparer.Ordinal), "The containers in the scope.");
        Check.Equal(snapshot.Id, (await Backups(host).GetAsync(snapshot.Id))?.Id, "GetAsync finds the snapshot.");

        var state = await Backups(host).GetStateAsync();
        Check.Equal(("Succeeded", snapshot.Id, Time.GetUtcNow()), (state.LastBackup?.Status, state.LastBackup?.SnapshotId, state.LastBackup!.At), "BK-44: the outcome of the run in the state table.");
        Check.Equal((snapshot.Id, (DateTimeOffset?)snapshot.CapturedAt), (state.NewestSnapshotId, state.NewestConsistentSnapshotAt), "BK-44: the newest snapshot, for the alarm on its age.");
        Assert.DoesNotContain(snapshot.Items, i => i.Name == StateTable);
    }

    [StorageFact]
    [Trait("Rule", "BK-15")]
    public async Task Unchanged_storage_writes_nothing_but_a_manifest()
    {
        var host = BackupHost(o => o.SegmentRows = 8);
        await SeedAsync(200);
        var first = await BackUpAsync(host);
        Assert.True(first.Statistics.SegmentsWritten >= 10, $"200 rows in segments of about 8 rows give many segments, not {first.Statistics.SegmentsWritten}.");
        Time.Advance(TimeSpan.FromDays(1));
        Repository.ClearLog();

        var second = await BackUpAsync(host);

        var written = Repository.Calls.Where(c => c.IsWrite).Select(c => c.Name).ToList();
        Check.Sequence([Manifest(second.Snapshot!.Id)], written.Where(n => !n.StartsWith("locks/", StringComparison.Ordinal)), "BK-15: besides its lock, a backup of unchanged storage writes its manifest only.");
        Check.Equal((0, first.Statistics.SegmentsWritten), (second.Statistics.SegmentsWritten, second.Statistics.SegmentsReused), "Segments written and reused.");
    }

    [StorageFact]
    [Trait("Rule", "BK-15")]
    public async Task A_changed_row_costs_one_segment_and_an_added_row_at_most_two()
    {
        var host = BackupHost(o => o.SegmentRows = 8);
        await SeedAsync(200);
        var first = await BackUpAsync(host);
        Time.Advance(TimeSpan.FromDays(1));

        await WriteRawAsync("p", "r0100", ("Value", "changed"));
        var changed = await BackUpAsync(host);
        Time.Advance(TimeSpan.FromDays(1));
        await WriteRawAsync("p", "r0100a", ("Value", "added"));
        var added = await BackUpAsync(host);
        Time.Advance(TimeSpan.FromDays(1));
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Delete, "p", "r0050", IfMatch: Azure.ETag.All)]);
        var deleted = await BackUpAsync(host);

        Check.Equal((1, first.Statistics.SegmentsWritten - 1), (changed.Statistics.SegmentsWritten, changed.Statistics.SegmentsReused), "BK-15: a changed row changes the one segment it is in.");
        Assert.True(added.Statistics.SegmentsWritten is 1 or 2, $"BK-15: boundaries depend on keys only, so an added row changes its segment, or cuts it in two; {added.Statistics.SegmentsWritten} segments were written.");
        Assert.True(deleted.Statistics.SegmentsWritten is 0 or 1, $"BK-15: a deleted row changes its segment, or merges it with the one before; {deleted.Statistics.SegmentsWritten} segments were written.");
    }

    [StorageFact]
    [Trait("Rule", "BK-10")]
    public async Task A_write_between_two_passes_costs_another_pass()
    {
        var host = BackupHost();
        await SeedAsync(20);
        host.Fake.RunAfter(c => ReadsTable(c, Table), () => WriteRawAsync("z", "late", ("Value", "x")));

        var result = await BackUpAsync(host);

        Check.Equal((SnapshotConsistency.Consistent, 3), (result.Snapshot!.Consistency, result.Snapshot.Passes), "BK-10: the second pass saw another table than the first, the third the same as the second.");
        Check.Equal(21L, result.Snapshot.Items.Single(i => i.Name == Table).Count, "The snapshot holds the row that was written during the capture.");
    }

    [StorageFact]
    [Trait("Rule", "BK-14")]
    public async Task Storage_that_never_rests_gives_a_fuzzy_snapshot_and_a_warning()
    {
        var host = BackupHost();
        await SeedAsync(20);
        var writes = 0;
        host.Fake.RunAfter(c => ReadsTable(c, Table), () => WriteRawAsync("z", $"w{writes++}", ("Value", "x")), times: 100);

        var result = await Backups(host).RunAsync().WithinAsync("A capture that does not converge ends after MaxCapturePasses.");

        var snapshot = Check.NotNull(result.Snapshot, $"BK-14: a capture that does not converge still gives a snapshot ({Show(result)}).");
        Check.Equal((BackupStatus.SucceededWithWarnings, SnapshotConsistency.Fuzzy, 4), (result.Status, snapshot.Consistency, snapshot.Passes), "BK-14: after MaxCapturePasses = 4 the snapshot is written and marked fuzzy.");
        var warning = Assert.Single(result.Warnings);
        Check.Equal((BackupWarningCode.Fuzzy, Table), (warning.Code, warning.Subject), "The warning of the run names the table that kept changing.");
        Assert.Contains(snapshot.Warnings, w => w.StartsWith("Fuzzy", StringComparison.Ordinal));
        var listed = Assert.Single(await Backups(host).ListAsync());
        Check.Equal(SnapshotConsistency.Fuzzy, listed.Consistency, "The snapshot is marked fuzzy in the repository.");
        Assert.True((await Backups(host).VerifyAsync(snapshot.Id, VerifyDepth.Content)).IsRestorable, "A fuzzy snapshot is complete in the repository.");

        var state = await Backups(host).GetStateAsync();
        Check.Equal("SucceededWithWarnings", state.LastBackup?.Status, "BK-44: the status in the state table.");
        Check.Contains("Fuzzy", state.LastBackup!.Summary, "BK-44: the warning in the state table.");
        Check.Null(state.NewestConsistentSnapshotAt, "No consistent snapshot exists yet.");
    }

    [StorageFact]
    [Trait("Rule", "BK-4")]
    public async Task Counters_and_locks_that_change_do_not_keep_the_capture_from_converging()
    {
        var host = BackupHost();
        var other = Host(s => s.AddNewsroom(Table));
        await SeedAsync(20);
        var key = new CounterKey("visits", "acme");
        host.Fake.RunAfter(
            c => ReadsTable(c, Table),
            async () =>
            {
                await other.Counters.AddAsync(key);
                await using var handle = await other.Locks.AcquireAsync("busy");
            },
            times: 100);

        var result = await BackUpAsync(host);

        Check.Equal((SnapshotConsistency.Consistent, 2), (result.Snapshot!.Consistency, result.Snapshot.Passes), "BK-4: volatile tables are read once, after the stable ones, and are not compared.");
        Assert.True(result.Snapshot.Items.Single(i => i.Name == Env.CountersTable).Count > 0, "The counters are in the snapshot.");
        Assert.True(result.Snapshot.Items.Single(i => i.Name == Env.LocksTable).Count > 0, "The locks are in the snapshot.");
    }

    [StorageFact]
    [Trait("Rule", "BK-11")]
    public async Task A_blob_that_is_deleted_after_its_row_was_read_costs_another_pass()
    {
        var host = BackupHost();
        var other = Host(s => s.AddNewsroom(Table));
        await host.Store<Article>().AddAsync(new Article("acme", "1") { Title = "t", Body = Newsroom.Long("body", 40_000) });
        var blob = Assert.Single(Storage.BlobNames);

        // After the second pass read the table, the record goes, and its text with it.
        host.Fake.RunAfter(
            c => ReadsTable(c, Table),
            async () =>
            {
                await other.Store<Article>().In("acme").DeleteAsync("1");
                Storage.DeleteBlob(Env.OverflowContainer, blob[(Env.OverflowContainer.Length + 1)..]);
            },
            nth: 2);

        var result = await BackUpAsync(host);

        Check.Equal((SnapshotConsistency.Consistent, 4), (result.Snapshot!.Consistency, result.Snapshot.Passes), "BK-11: two equal passes named a blob that was gone, so the capture went on until rows and blobs fit.");
        Check.Equal(0L, result.Snapshot.Blobs, "The snapshot holds neither the record nor its blob.");
    }

    [StorageFact]
    [Trait("Rule", "BK-46")]
    public async Task A_running_migration_skips_the_backup()
    {
        var host = BackupHost();
        await SeedAsync(5);
        await Raw.ExecuteAsync(Env.MigrationsTable, [new RowOperation(RowOperationKind.Upsert, "migrations", "lock", new Dictionary<string, object> { ["RenewedAt"] = Time.GetUtcNow() })]);

        var result = await Backups(host).RunAsync();

        Check.Equal((BackupStatus.Skipped, (SnapshotInfo?)null), (result.Status, result.Snapshot), "BK-46: no snapshot is taken of tables a migration is rewriting.");
        Check.Sequence([], await Backups(host).ListAsync(), "No snapshot was written.");
        Check.Equal("Skipped", (await Backups(host).GetStateAsync()).LastBackup?.Status, "BK-44: the skipped run in the state table.");

        Time.Advance(TimeSpan.FromHours(1));
        var later = await Backups(host).RunAsync();
        Assert.True(later.Snapshot is not null, $"A lock of a migration that was not renewed for an hour belongs to a crashed migration and does not hold backups up ({Show(later)}).");
    }

    [StorageFact]
    [Trait("Rule", "BK-55")]
    public async Task A_repository_that_another_run_holds_is_busy_until_its_lock_expires()
    {
        var host = BackupHost();
        await SeedAsync(5);
        var expiry = Time.GetUtcNow().AddMinutes(10).ToUnixTimeMilliseconds().ToString("D15", CultureInfo.InvariantCulture);
        Repository.Put($"locks/{expiry}-{Guid.NewGuid():N}", [1]);
        var before = Repository.Names;

        var result = await Backups(host).RunAsync();
        var prune = await Backups(host).PruneAsync(new PruneOptions(DryRun: false));

        Check.Equal((BackupStatus.Busy, BackupStatus.Busy), (result.Status, prune.Status), "BK-24: one run or prune at a time; the others return Busy.");
        Check.Sequence(before, Repository.Names, "A run that found the repository busy leaves nothing behind, also no lock of its own.");

        Time.Advance(TimeSpan.FromMinutes(11));
        await BackUpAsync(host);
        Assert.DoesNotContain(Repository.Names, n => n.StartsWith("locks/", StringComparison.Ordinal));
    }

    [StorageFact]
    [Trait("Rule", "BK-55")]
    public async Task A_lock_is_renewed_during_a_long_run_and_a_run_that_lost_it_commits_nothing()
    {
        var host = BackupHost(o => o.RepositoryLockLease = TimeSpan.FromMinutes(30));
        await SeedAsync(5);
        for (var i = 0; i < 6; i++)
        {
            Storage.WriteBlob("extra-container", $"blob{i}", new BinaryData(new byte[] { (byte)i }));
        }

        host = BackupHost(o => o.IncludeContainer("extra-container"));

        // Every blob takes 12 minutes: longer than the lease in all, renewed on the way.
        FakeSource.BeforeRead = (_, _) => Time.Advance(TimeSpan.FromMinutes(12));
        var result = await BackUpAsync(host);
        Assert.True(result.Statistics.Duration > TimeSpan.FromMinutes(60), "The run took longer than the lease of its lock.");

        // One step takes longer than the whole lease: the lock is lost.
        Storage.WriteBlob("extra-container", "slow", new BinaryData(new byte[] { 9 }));
        FakeSource.BeforeRead = (_, _) => Time.Advance(TimeSpan.FromMinutes(31));
        var snapshots = (await Backups(host).ListAsync()).Count;

        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(host).RunAsync(), "BK-24: a run whose lock expired must not commit: another run may hold the repository.");
        Check.Equal(snapshots, (await Backups(host).ListAsync()).Count, "No snapshot was written.");
        Check.Equal("Failed", (await Backups(host).GetStateAsync()).LastBackup?.Status, "BK-44: the failed run in the state table.");
    }

    [StorageFact]
    [Trait("Rule", "BK-20")]
    public async Task A_repository_belongs_to_one_source()
    {
        await SeedAsync(5);
        var snapshot = (await BackUpAsync(BackupHost())).Snapshot!;
        var before = Repository.Names;
        var stranger = BackupHost(o => o.SourceId = "another-app");

        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(stranger).RunAsync(), "BK-20: a backup into the repository of another source.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(stranger).ListAsync(), "BK-20: a listing of the repository of another source.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(stranger).PruneAsync(new PruneOptions(false)), "BK-20: a prune of the repository of another source.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(stranger).RestoreAsync(snapshot.Id), "BK-20: a restore from the repository of another source.");
        Check.Sequence(before, Repository.Names, "Nothing was written or deleted.");

        var nameless = BackupHost(o => o.SourceId = "");
        await Check.ThrowsAsync<InvalidOperationException>(() => Backups(nameless).RunAsync(), "A backup without SourceId.");
    }

    [StorageFact]
    [Trait("Rule", "BK-2")]
    public async Task What_exists_but_is_not_in_the_scope_is_reported()
    {
        await SeedAsync(5);
        await Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Upsert, "p", "r", new Dictionary<string, object> { ["A"] = 1 })]);
        Storage.WriteBlob("extra-container", "x", new BinaryData(new byte[] { 1 }));
        Storage.WriteBlob("azure-webjobs-hosts", "x", new BinaryData(new byte[] { 1 }));

        var warned = await Backups(BackupHost()).RunAsync();
        Check.Sequence(
            ["Unlisted container extra-container", $"Unlisted table {Env.OtherTable}"],
            warned.Warnings.Select(w => $"{w.Code} {w.Subject}").Order(StringComparer.Ordinal),
            "BK-2: a table and a container that nobody listed are reported; what the platform keeps in the account is left out by default.");
        Check.Equal(BackupStatus.SucceededWithWarnings, warned.Status, "The snapshot is written, with warnings.");
        var count = (await Backups(BackupHost()).ListAsync()).Count;

        Time.Advance(TimeSpan.FromHours(1));
        await Check.ThrowsAsync<InvalidOperationException>(() => Backups(BackupHost(o => o.Unlisted = UnlistedPolicy.Fail)).RunAsync(), "BK-2: with Unlisted = Fail the run fails.");
        Check.Equal(count, (await Backups(BackupHost()).ListAsync()).Count, "No snapshot was written.");

        var excluded = await Backups(BackupHost(o => o.Exclude(Env.OtherTable).Exclude("extra-*").Unlisted = UnlistedPolicy.Fail)).RunAsync();
        Check.Equal(BackupStatus.Succeeded, excluded.Status, "BK-2: what is excluded by name or prefix is not reported.");

        Time.Advance(TimeSpan.FromHours(1));
        var included = await Backups(BackupHost(o => o.IncludeTable(Env.OtherTable).IncludeContainer("extra-container").Unlisted = UnlistedPolicy.Fail)).RunAsync();
        Check.Equal(BackupStatus.Succeeded, included.Status, "BK-2: what is included is not reported.");
        Check.Sequence(
            ["extra-container:Included:1", $"{Env.OtherTable}:Included:1"],
            included.Snapshot!.Items.Where(i => i.Role == "Included").Select(i => $"{i.Name}:{i.Role}:{i.Count}").Order(StringComparer.Ordinal),
            "BK-1: included tables and containers are in the snapshot.");
    }

    [StorageFact]
    [Trait("Rule", "BK-47")]
    public async Task A_time_budget_that_ends_during_the_copy_leaves_the_rest_to_the_next_run()
    {
        var host = BackupHost(o => o.IncludeContainer("extra-container"));
        await SeedAsync(5);
        for (var i = 0; i < 6; i++)
        {
            Storage.WriteBlob("extra-container", $"blob{i}", new BinaryData(new byte[] { (byte)i, 1, 2 }));
        }

        FakeSource.BeforeRead = (_, _) => Time.Advance(TimeSpan.FromMinutes(10));

        var first = await Backups(host).RunAsync(new BackupRunOptions { TimeBudget = TimeSpan.FromMinutes(25) });

        Check.Equal((BackupStatus.Incomplete, (SnapshotInfo?)null, 3L), (first.Status, first.Snapshot, first.Statistics.BlobsCopied), "BK-47: the budget of 25 minutes ended after three copies of 10 minutes; no snapshot is written.");
        Check.Sequence([], await Backups(host).ListAsync(), "No snapshot was written.");
        Check.Equal("Incomplete", (await Backups(host).GetStateAsync()).LastBackup?.Status, "BK-44: the incomplete run in the state table.");

        FakeSource.BeforeRead = null;
        var read = FakeSource.BlobsRead;
        var second = await Backups(host).RunAsync();
        Check.Equal(3, FakeSource.BlobsRead - read, "BK-47: the next run copies only what the first did not get to.");
        Assert.True(second.Snapshot is { Blobs: 6 }, $"The next run completes ({Show(second)}).");
    }
}
