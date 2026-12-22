namespace Bfs.Seed.Storage.Tests;

/// <summary>Retention and pruning (BK-21 to BK-28).</summary>
[Trait("Area", "Backups")]
public sealed class BackupPruneTests() : BackupTestBase(new FakeEnvironment())
{
    private static readonly PruneOptions ForReal = new(DryRun: false);
    private int nights;

    /// <summary>One row changes, a backup runs, and a day passes.</summary>
    private async Task<SnapshotInfo> NightAsync(TestHost host, TimeSpan? until = null)
    {
        await WriteRawAsync("p", "r", ("Value", $"night {++nights}"));
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        Time.Advance(until ?? TimeSpan.FromDays(1));
        return snapshot;
    }

    private async Task<List<string>> IdsAsync(TestHost host) => [.. (await Backups(host).ListAsync()).Select(s => s.Id)];

    private IEnumerable<string> Objects => Repository.Names.Where(n => !n.StartsWith("locks/", StringComparison.Ordinal));

    [StorageFact]
    [Trait("Rule", "BK-21")]
    public async Task By_default_the_last_fourteen_snapshots_are_kept()
    {
        Check.Equal(new BackupRetention(KeepLast: 14, MaxAge: null, KeepNewestBeyondMaxAge: true), new BackupOptions().Retention, "The default retention.");
        var host = BackupHost(o => o.SweepGrace = TimeSpan.Zero);
        var snapshots = new List<SnapshotInfo>();
        for (var i = 0; i < 16; i++)
        {
            snapshots.Add(await NightAsync(host));
        }

        var prune = await Backups(host).PruneAsync(ForReal);

        Check.Sequence(snapshots.Take(2).Select(s => s.Id).Reverse(), prune.RemovedSnapshots.Select(s => s.Id), "BK-21: of 16 snapshots the two oldest are removed.");
        Check.Sequence(snapshots.Skip(2).Select(s => s.Id).Reverse(), await IdsAsync(host), "The 14 newest stay.");
        Check.Equal((2L, BackupStatus.Succeeded), (prune.ObjectsDeleted, prune.Status), "BK-25: each removed snapshot had one segment of its own.");
        Check.Equal("Succeeded", (await Backups(host).GetStateAsync()).LastPrune?.Status, "BK-44: the prune in the state table.");
    }

    [StorageFact]
    [Trait("Rule", "BK-21")]
    public async Task MaxAge_removes_older_snapshots_whatever_KeepLast_says()
    {
        var host = BackupHost(o =>
        {
            o.Retention = new BackupRetention(KeepLast: 14, MaxAge: TimeSpan.FromDays(3));
            o.SweepGrace = TimeSpan.Zero;
        });
        var snapshots = new List<SnapshotInfo>();
        for (var i = 0; i < 6; i++)
        {
            snapshots.Add(await NightAsync(host));
        }

        // The snapshots are now 6, 5, 4, 3, 2 days and 1 day old.
        var prune = await Backups(host).PruneAsync(ForReal);

        Check.Sequence(snapshots.Take(3).Select(s => s.Id).Reverse(), prune.RemovedSnapshots.Select(s => s.Id), "BK-21: snapshots older than MaxAge = 3 days go, although KeepLast = 14 would keep them.");
        Check.Sequence([], prune.Warnings.Select(w => w.Message), "Warnings of the prune.");
        Assert.True(Objects.Count(n => n.StartsWith("segments/", StringComparison.Ordinal)) == 3, "BK-27: with the snapshots their content leaves the repository.");
    }

    [StorageTheory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Rule", "BK-23")]
    public async Task When_backups_stopped_the_newest_snapshot_outlives_MaxAge_unless_the_cap_is_absolute(bool keepNewest)
    {
        var host = BackupHost(o =>
        {
            o.Retention = new BackupRetention(KeepLast: 14, MaxAge: TimeSpan.FromDays(7), KeepNewestBeyondMaxAge: keepNewest);
            o.SweepGrace = TimeSpan.Zero;
        });
        var consistent = await NightAsync(host);
        var writes = 0;
        host.Fake.RunAfter(c => c.Kind == CallKind.Query && c.Target == Table, () => WriteRawAsync("z", $"w{writes++}", ("Value", "x")), times: 4);
        var fuzzy = (await Backups(host).RunAsync()).Snapshot!;
        Check.Equal(SnapshotConsistency.Fuzzy, fuzzy.Consistency, "The second snapshot is fuzzy.");
        Time.Advance(TimeSpan.FromDays(30));

        var prune = await Backups(host).PruneAsync(ForReal);

        if (keepNewest)
        {
            Check.Sequence([], prune.RemovedSnapshots.Select(s => s.Id), "BK-23: the newest snapshot and the newest consistent one are the only states left to restore; a prune keeps them.");
            Check.Sequence(
                new[] { $"RetentionExceeded {consistent.Id}", $"RetentionExceeded {fuzzy.Id}" }.Order(StringComparer.Ordinal),
                prune.Warnings.Select(w => $"{w.Code} {w.Subject}").Order(StringComparer.Ordinal), "BK-23: the prune tells that data is older than MaxAge allows.");
            Check.Equal(BackupStatus.SucceededWithWarnings, prune.Status, "Status of the prune.");
        }
        else
        {
            Check.Sequence([fuzzy.Id, consistent.Id], prune.RemovedSnapshots.Select(s => s.Id), "BK-27: with KeepNewestBeyondMaxAge = false nothing outlives MaxAge.");
            Check.Sequence(["repository.json"], Objects, "BK-27: no content of the source is left in the repository.");
        }
    }

    [StorageFact]
    [Trait("Rule", "BK-25")]
    public async Task A_prune_is_a_dry_run_unless_asked_and_sweeps_only_what_is_older_than_the_grace_period()
    {
        var host = BackupHost(o =>
        {
            o.Retention = new BackupRetention(KeepLast: 1);
            o.SweepGrace = TimeSpan.FromHours(48);
        });
        var first = await NightAsync(host, TimeSpan.FromHours(1));
        var second = await NightAsync(host, TimeSpan.FromHours(1));
        var before = Repository.Names;

        var preview = await Backups(host).PruneAsync();
        Check.Equal((true, 0L, 1L), (preview.DryRun, preview.ObjectsDeleted, preview.ObjectsKept), "BK-25: the dry run tells what a prune would do now.");
        Check.Sequence([first.Id], preview.RemovedSnapshots.Select(s => s.Id), "The snapshot a prune would remove.");
        Check.Sequence(before, Repository.Names, "BK-25: a dry run deletes nothing.");
        Check.Null((await Backups(host).GetStateAsync()).LastPrune, "A dry run is not recorded as a prune.");

        var prune = await Backups(host).PruneAsync(ForReal);
        Check.Equal((0L, 1L), (prune.ObjectsDeleted, prune.ObjectsKept), "BK-28: the segment of the removed snapshot is two hours old and stays for now: a run that began before the prune might have counted on it.");
        Check.Sequence([second.Id], await IdsAsync(host), "BK-26: the snapshot itself is gone at once.");

        Time.Advance(TimeSpan.FromHours(47));
        var later = await Backups(host).PruneAsync(ForReal);
        Check.Equal((1L, 0L), (later.ObjectsDeleted, later.ObjectsKept), "BK-28: after the grace period of 48 hours the segment is swept.");
        Assert.True(later.BytesDeleted > 0, "Bytes deleted.");
        Check.Sequence([], (await Backups(host).VerifyAsync(second.Id, VerifyDepth.Content)).Problems, "The snapshot that stays has all its objects.");
    }

    [StorageTheory]
    [InlineData(null)]
    [InlineData(10)]
    [Trait("Rule", "BK-70")]
    [Trait("Rule", "BK-27")]
    public async Task What_a_first_backup_has_copied_survives_prunes_until_there_is_a_snapshot_or_MaxAge_is_over(int? maxAgeDays)
    {
        Env.TrackFlow();
        var host = BackupHost(o =>
        {
            o.Retention = new BackupRetention(MaxAge: maxAgeDays is { } days ? TimeSpan.FromDays(days) : null);
            o.SweepGrace = TimeSpan.FromHours(48);
        });
        await Newsroom.ArrangeAsync(host, Time);
        await Env.SettleAsync();

        // Every night two blobs, then the budget is over.
        async Task<BackupResult> PartialNightAsync()
        {
            Repository.RunBefore(c => c.IsWrite && c.Name.StartsWith("blobs/", StringComparison.Ordinal), () => Time.Advance(TimeSpan.FromMinutes(9)), nth: 2);
            var result = await Backups(host).RunAsync(new BackupRunOptions { TimeBudget = TimeSpan.FromMinutes(8) });
            Repository.Restart();
            return result;
        }

        int Blobs() => Repository.Names.Count(n => n.StartsWith("blobs/", StringComparison.Ordinal));
        for (var night = 1; night <= 4; night++)
        {
            Check.Equal(BackupStatus.Incomplete, (await PartialNightAsync()).Status, $"Night {night}.");
            var prune = await Backups(host).PruneAsync(ForReal);
            Check.Equal((0L, 2L * night), (prune.ObjectsDeleted, prune.ObjectsKept), $"BK-70: the prune of night {night} keeps the work of all nights.");
            Time.Advance(TimeSpan.FromDays(1));
        }

        if (maxAgeDays is not null)
        {
            Time.Advance(TimeSpan.FromDays(20));
            Check.Equal(8L, (await Backups(host).PruneAsync(ForReal)).ObjectsDeleted, "BK-27: nothing stays longer than MaxAge.");
            Check.Equal(0, Blobs(), "Blobs in the repository.");
            return;
        }

        var last = await BackUpAsync(host);
        Check.Equal(8L, last.Statistics.BlobsReused, "The backup completes on what the nights copied.");
        Check.Sequence([], (await Backups(host).VerifyAsync(last.Snapshot!.Id, VerifyDepth.Content)).Problems, "The snapshot is whole.");

        // From now on what no snapshot names is garbage again.
        Repository.Put("blobs/x/aa/aa", [1]);
        Time.Advance(TimeSpan.FromDays(3));
        Check.Equal(1L, (await Backups(host).PruneAsync(ForReal)).ObjectsDeleted, "BK-28: garbage is swept after the grace period.");
    }

    [StorageFact]
    [Trait("Rule", "BK-28")]
    public async Task A_repository_that_does_not_tell_the_age_of_its_objects_is_not_swept()
    {
        Repository.ReportsAge = false;
        var host = BackupHost(o =>
        {
            o.Retention = new BackupRetention(KeepLast: 1);
            o.SweepGrace = TimeSpan.FromHours(48);
        });
        await NightAsync(host);
        var second = await NightAsync(host, TimeSpan.FromDays(30));

        var prune = await Backups(host).PruneAsync(ForReal);

        Check.Equal((1, 0L, 1L), (prune.RemovedSnapshots.Count, prune.ObjectsDeleted, prune.ObjectsKept), "BK-28: without an age nobody can tell garbage from the work of a run in progress; the object stays.");
        Check.Sequence([BackupWarningCode.NotSwept], prune.Warnings.Select(w => w.Code), "The prune tells that it could not sweep.");
        Check.Sequence([second.Id], await IdsAsync(host), "The snapshots after the prune.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "BK-26")]
    public async Task A_prune_that_dies_at_any_call_leaves_every_kept_snapshot_whole_and_the_next_prune_finishes(bool afterTheCall)
    {
        void Configure(BackupOptions o)
        {
            o.Retention = new BackupRetention(KeepLast: 2);
            o.SweepGrace = TimeSpan.Zero;
        }

        var seed = BackupHost(Configure);
        await Newsroom.ArrangeAsync(seed, Time);
        var snapshots = new List<SnapshotInfo>();
        for (var i = 0; i < 4; i++)
        {
            await seed.Store<Remark>().AddAsync(new Remark("acme", $"n{i}", "1", "x"));
            await seed.UploadAsync($"file of night {i}");
            snapshots.Add(await NightAsync(seed));
        }

        var kept = snapshots.Skip(2).Select(s => s.Id).Reverse().ToList();
        var master = Repository;
        Repository = master.Clone();
        await Backups(BackupHost(Configure)).PruneAsync(ForReal);
        var (calls, pruned) = (Repository.Calls, Objects.ToList());
        Assert.True(pruned.Count < master.Names.Count - 3, "The prune deletes two manifests and what only they needed.");

        for (var i = 1; i <= calls.Count; i++)
        {
            var what = $"Prune that died {(afterTheCall ? "after" : "before")} call {i} ({calls[i - 1]})";
            Repository = master.Clone();
            if (afterTheCall)
            {
                Repository.CrashAfter(_ => true, i);
            }
            else
            {
                Repository.CrashBefore(_ => true, i);
            }

            var crash = await Check.Capture(() => Backups(BackupHost(Configure)).PruneAsync(ForReal));
            Assert.True(crash is null or SimulatedCrashException, $"{what}: {crash}");
            Repository.Restart();

            var host = BackupHost(Configure);
            var listed = await IdsAsync(host);
            Check.Sequence(kept, listed.Take(2), $"BK-26: {what}; the snapshots that retention keeps.");
            foreach (var id in listed)
            {
                Check.Sequence([], (await Backups(host).VerifyAsync(id, VerifyDepth.Content)).Problems, $"BK-26: {what}; manifests go first, so a snapshot that is still listed has all its objects. Snapshot {id}");
            }

            Time.Advance(TimeSpan.FromMinutes(31));
            await Backups(host).PruneAsync(ForReal);
            Check.Sequence(pruned, Objects, $"BK-26: {what}; the next prune ends where a prune without a crash ends.");
        }
    }

    [StorageFact]
    [Trait("Rule", "BK-21")]
    public async Task Whatever_the_retention_and_the_history_a_prune_removes_what_the_rules_say_and_keeps_the_rest_whole()
    {
        for (var seed = 1; seed <= 20; seed++)
        {
            var random = new Random(seed);
            var retention = new BackupRetention(random.Next(1, 5), random.Next(3) == 0 ? null : TimeSpan.FromDays(random.Next(1, 12)), random.Next(2) == 0);
            Repository = new FakeBackupRepository(Time);
            var host = BackupHost(o =>
            {
                o.Retention = retention;
                o.SweepGrace = TimeSpan.Zero;
            });
            var snapshots = new List<SnapshotInfo>();
            for (var i = random.Next(1, 8); i > 0; i--)
            {
                snapshots.Add(await NightAsync(host, TimeSpan.FromDays(random.Next(1, 5))));
            }

            snapshots.Reverse();
            var now = Time.GetUtcNow();
            var expected = snapshots
                .Where((s, i) => retention.MaxAge is { } maxAge && now - s.CapturedAt > maxAge ? !(i == 0 && retention.KeepNewestBeyondMaxAge) : i >= retention.KeepLast && i > 0)
                .Select(s => s.Id).ToList();
            var what = $"Seed {seed}: {retention}, snapshots of an age of {string.Join(", ", snapshots.Select(s => (now - s.CapturedAt).TotalDays))} days";

            var preview = await Backups(host).PruneAsync();
            var prune = await Backups(host).PruneAsync(ForReal);

            Check.Sequence(expected, prune.RemovedSnapshots.Select(s => s.Id), $"{what}; snapshots removed.");
            Check.Sequence(expected, preview.RemovedSnapshots.Select(s => s.Id), $"{what}; snapshots the dry run named.");
            var left = await IdsAsync(host);
            Check.Sequence(snapshots.Select(s => s.Id).Except(expected), left, $"{what}; snapshots left.");
            foreach (var id in left)
            {
                Check.Sequence([], (await Backups(host).VerifyAsync(id, VerifyDepth.Content)).Problems, $"{what}; snapshot {id} after the prune.");
            }

            Check.Equal(left.Count, Objects.Count(n => n.StartsWith("segments/", StringComparison.Ordinal)), $"{what}; every snapshot has one segment of its own, and no other segment is left.");
            var again = await Backups(host).PruneAsync(ForReal);
            Check.Equal((0, 0L, 0L), (again.RemovedSnapshots.Count, again.ObjectsDeleted, again.ObjectsKept), $"{what}; a second prune finds nothing to do.");
        }
    }
}
