using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// What a repository on a dumb store can do to a backup: calls fail, answers get lost (SPEC B-8), writes stop half way,
/// the process dies at any call, objects disappear. A manifest that exists must always be a snapshot that can be restored.
/// </summary>
[Trait("Area", "Backups")]
public sealed class BackupFaultTests() : BackupTestBase(new FakeEnvironment())
{
    private static bool IsSegment(RepositoryCall call) => call.Name.StartsWith("segments/", StringComparison.Ordinal);

    private static bool IsBlob(RepositoryCall call) => call.Name.StartsWith("blobs/", StringComparison.Ordinal);

    /// <summary>Storage with records, long texts and files, a clean backup of it, and the calls that backup made.</summary>
    private async Task<(BackupResult Reference, FakeBackupRepository Repository)> ArrangeAsync()
    {
        var host = BackupHost();
        await Newsroom.ArrangeAsync(host, Time);
        await Env.SettleAsync();
        var reference = await BackUpAsync(host);
        var repository = Repository;
        Time.Advance(TimeSpan.FromHours(1));
        return (reference, repository);
    }

    private async Task CheckRestorableAsync(string snapshotId, string because)
    {
        var verified = await Backups(BackupHost()).VerifyAsync(snapshotId, VerifyDepth.Content);
        Check.Sequence([], verified.Problems, $"{because}: problems of snapshot {snapshotId}.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "BK-18")]
    public async Task A_run_that_dies_at_any_call_leaves_no_half_snapshot_and_the_next_run_completes(bool afterTheCall)
    {
        Env.TrackFlow();
        var (reference, clean) = await ArrangeAsync();
        var calls = clean.Calls.Count;
        Assert.True(calls > 30, $"The reference run made {calls} calls.");

        for (var i = 1; i <= calls; i++)
        {
            var what = $"Run that died {(afterTheCall ? "after" : "before")} call {i} ({clean.Calls[i - 1]})";
            Repository = new FakeBackupRepository(Time);
            if (afterTheCall)
            {
                Repository.CrashAfter(_ => true, i);
            }
            else
            {
                Repository.CrashBefore(_ => true, i);
            }

            var crash = await Check.Capture(() => Backups(BackupHost()).RunAsync());
            Assert.True(crash is null or SimulatedCrashException, $"{what}: {crash}");
            Repository.Restart();

            var listed = await Backups(BackupHost()).ListAsync();
            Assert.True(listed.Count <= 1, $"{what}: {listed.Count} snapshots are listed.");
            foreach (var snapshot in listed)
            {
                await CheckRestorableAsync(snapshot.Id, $"BK-18: {what}; the manifest is written last, so a snapshot that is listed is complete");
            }

            // The lock of the dead run expires.
            Time.Advance(TimeSpan.FromMinutes(31));
            var next = await Backups(BackupHost()).RunAsync();
            Check.Sequence([], next.Warnings.Select(w => $"{w.Code}: {w.Message}"), $"{what}: warnings of the next run.");
            Check.Equal((reference.Snapshot!.Rows, reference.Snapshot.Blobs), (next.Snapshot?.Rows, next.Snapshot?.Blobs), $"{what}: rows and blobs of the snapshot of the next run.");
            await CheckRestorableAsync(next.Snapshot!.Id, $"BK-17: {what}; the next run uses or replaces what was left");
            Check.Equal(0, Repository.Overwrites, $"BK-17: {what}; writes to names that existed.");
        }
    }

    [StorageFact]
    [Trait("Rule", "BK-17")]
    public async Task A_dead_run_holds_the_repository_until_its_lock_expires()
    {
        Env.TrackFlow();
        await ArrangeAsync();
        Repository = new FakeBackupRepository(Time);
        Repository.CrashBefore(c => c.IsWrite && IsSegment(c), 3);
        await Check.ThrowsAsync<SimulatedCrashException>(() => Backups(BackupHost()).RunAsync(), "The run dies at its third segment.");
        Repository.Restart();

        Check.Equal(BackupStatus.Busy, (await Backups(BackupHost()).RunAsync()).Status, "BK-24: nobody can tell a dead run from a slow one before its lock expires.");
        Time.Advance(TimeSpan.FromMinutes(31));
        Check.Equal(BackupStatus.Succeeded, (await Backups(BackupHost()).RunAsync()).Status, "BK-24: after the lease of 30 minutes the lock of the dead run is removed.");
    }

    [StorageFact]
    [Trait("Rule", "BK-43")]
    public async Task A_write_whose_answer_is_lost_is_looked_up_and_not_repeated()
    {
        Env.TrackFlow();
        var (reference, clean) = await ArrangeAsync();
        var writes = clean.Calls.Count(c => c.IsWrite);

        for (var i = 1; i <= writes; i++)
        {
            Repository = new FakeBackupRepository(Time);
            Repository.FailAfter(c => c.IsWrite, i);

            var result = await Backups(BackupHost()).RunAsync();

            var what = $"The answer to write {i} of {writes} was lost";
            Check.Equal((BackupStatus.Succeeded, reference.Snapshot!.Rows), (result.Status, result.Snapshot?.Rows), $"BK-43: {what}; the run finds the object and goes on.");
            Check.Equal(0, Repository.Overwrites, $"BK-43: {what}; the write must not be sent again to a name that exists.");
            await CheckRestorableAsync(result.Snapshot!.Id, what);
            Time.Advance(TimeSpan.FromMinutes(1));
        }
    }

    [StorageFact]
    [Trait("Rule", "BK-42")]
    public async Task A_call_that_fails_once_is_repeated()
    {
        Env.TrackFlow();
        var (reference, clean) = await ArrangeAsync();

        for (var i = 1; i <= clean.Calls.Count; i++)
        {
            Repository = new FakeBackupRepository(Time);
            Repository.FailBefore(_ => true, i);

            var result = await Backups(BackupHost()).RunAsync();

            Check.Equal((BackupStatus.Succeeded, reference.Snapshot!.Rows), (result.Status, result.Snapshot?.Rows), $"BK-42: call {i} ({clean.Calls[i - 1]}) failed once; the run repeats it.");
            Check.Equal(0, Repository.Overwrites, "Writes to names that existed.");
            Time.Advance(TimeSpan.FromMinutes(31));
        }
    }

    [StorageFact]
    [Trait("Rule", "BK-42")]
    public async Task A_repository_that_stays_down_fails_the_run_without_a_snapshot()
    {
        Env.TrackFlow();
        await ArrangeAsync();
        Repository = new FakeBackupRepository(Time);
        Repository.FailBefore(c => c.IsWrite && IsSegment(c), times: 1000);
        var host = BackupHost(o => o.RepositoryAttempts = 3);

        await Check.ThrowsAsync<IOException>(() => Backups(host).RunAsync(), "BK-42: after RepositoryAttempts the failure passes to the caller.");

        Check.Equal(3, Repository.Calls.Count(c => c.IsWrite && IsSegment(c)), "Attempts to write the first segment.");
        var state = await Backups(host).GetStateAsync();
        Check.Equal("Failed", state.LastBackup?.Status, "BK-44: the failed run in the state table.");
        Check.Contains("IOException", state.LastBackup!.Summary, "BK-44: the reason in the state table.");
        Repository.Restart();
        Check.Sequence([], await Backups(host).ListAsync(), "No snapshot was written.");
        Assert.DoesNotContain(Repository.Names, n => n.StartsWith("locks/", StringComparison.Ordinal));
    }

    [StorageFact]
    [Trait("Rule", "BK-17")]
    public async Task A_write_that_stopped_half_way_is_removed_and_repeated()
    {
        Env.TrackFlow();
        var (reference, _) = await ArrangeAsync();
        Repository = new FakeBackupRepository(Time);
        Repository.CutWrite(c => c.IsWrite && IsSegment(c), 2);
        Repository.CutWrite(c => c.IsWrite && IsBlob(c), 3);
        Repository.CutWrite(c => c.IsWrite && c.Name.EndsWith("manifest.json", StringComparison.Ordinal));

        var result = await Backups(BackupHost()).RunAsync();

        Check.Equal((BackupStatus.Succeeded, reference.Snapshot!.Rows), (result.Status, result.Snapshot?.Rows), "BK-17: a store without atomic writes leaves half an object; the run deletes it and writes it again.");
        await CheckRestorableAsync(result.Snapshot!.Id, "After three writes that stopped half way");
        Check.Equal(0, Repository.Overwrites, "BK-17: the half object is deleted before the write is repeated.");
    }

    [StorageFact]
    [Trait("Rule", "BK-17")]
    public async Task Half_objects_of_a_dead_run_are_replaced()
    {
        Env.TrackFlow();
        var (reference, clean) = await ArrangeAsync();
        var segment = clean.Names.First(n => n.StartsWith("segments/", StringComparison.Ordinal));
        var blob = clean.Names.First(n => n.StartsWith("blobs/", StringComparison.Ordinal) && clean.Content(n)!.Length > 4);
        Repository = new FakeBackupRepository(Time);
        Repository.Put(segment, clean.Content(segment)![..5]);
        Repository.Put(blob, clean.Content(blob)![..3]);

        var result = await BackUpAsync(BackupHost());

        Check.Sequence(clean.Content(segment)!, Repository.Content(segment)!, "BK-17: a segment that no snapshot vouches for and that has another size than expected was left by a dead run, and is replaced.");
        Check.Sequence(clean.Content(blob)!, Repository.Content(blob)!, "BK-17: the same for a blob.");
        Check.Equal(reference.Snapshot!.Rows, result.Snapshot!.Rows, "Rows of the snapshot.");
        await CheckRestorableAsync(result.Snapshot.Id, "After half objects were replaced");
    }

    [StorageFact]
    [Trait("Rule", "BK-56")]
    public async Task A_manifest_that_was_cut_off_is_not_a_snapshot_and_is_swept_later()
    {
        Env.TrackFlow();
        var (reference, _) = await ArrangeAsync();
        var manifest = Repository.Content(Manifest(reference.Snapshot!.Id))!;
        const string Cut = "20260101t000000z-0000abcd";
        Repository.Put(Manifest(Cut), manifest[..(manifest.Length / 2)]);
        var host = BackupHost(o => o.SweepGrace = TimeSpan.FromHours(48));

        Check.Sequence([reference.Snapshot.Id], (await Backups(host).ListAsync()).Select(s => s.Id), "BK-18, BK-56: half a manifest is not a snapshot.");
        Check.Null(await Backups(host).GetAsync(Cut), "GetAsync of half a manifest.");
        Assert.False((await Backups(host).VerifyAsync(Cut)).IsRestorable, "Half a manifest cannot be restored.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(host).RestoreAsync(Cut), "A restore of half a manifest.");

        var run = await Backups(host).RunAsync();
        Check.Sequence([$"IncompleteManifest {Cut}"], run.Warnings.Select(w => $"{w.Code} {w.Subject}"), "BK-56: the next run reports what a dead run left.");

        Assert.Contains(Manifest(Cut), Repository.Names);
        await Backups(host).PruneAsync(new PruneOptions(false));
        Assert.Contains(Manifest(Cut), Repository.Names);
        Time.Advance(TimeSpan.FromHours(49));
        await Backups(host).PruneAsync(new PruneOptions(false));
        Assert.DoesNotContain(Manifest(Cut), Repository.Names);
        Check.Equal(2, (await Backups(host).ListAsync()).Count, "The snapshots stay.");
    }

    [StorageFact]
    [Trait("Rule", "BK-56")]
    public async Task A_manifest_that_was_changed_is_damage_and_stops_every_prune()
    {
        Env.TrackFlow();
        var (reference, _) = await ArrangeAsync();
        var second = await BackUpAsync(BackupHost());
        var name = Manifest(reference.Snapshot!.Id);
        var text = Encoding.UTF8.GetString(Repository.Content(name)!);
        Assert.Contains("\"passes\":2", text);
        Repository.Put(name, Encoding.UTF8.GetBytes(text.Replace("\"passes\":2", "\"passes\":7", StringComparison.Ordinal)));
        var host = BackupHost(o =>
        {
            o.Retention = new BackupRetention(KeepLast: 1);
            o.SweepGrace = TimeSpan.Zero;
        });
        var before = Repository.Names;

        Check.Sequence([second.Snapshot!.Id], (await Backups(host).ListAsync()).Select(s => s.Id), "BK-56: a manifest whose digest does not fit is not listed.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(host).GetAsync(reference.Snapshot.Id), "BK-56: asking for the damaged snapshot by id tells the damage.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(host).RestoreAsync(reference.Snapshot.Id), "A restore of a damaged manifest.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(host).PruneAsync(new PruneOptions(false)), "BK-26: a snapshot that cannot be read may need any object; a prune deletes nothing.");
        Check.Sequence(before, Repository.Names, "Nothing was deleted.");
        Check.Equal("Failed", (await Backups(host).GetStateAsync()).LastPrune?.Status, "BK-44: the failed prune in the state table.");

        Time.Advance(TimeSpan.FromHours(1));
        var run = await Backups(host).RunAsync();
        Check.Sequence([$"Damaged {reference.Snapshot.Id}"], run.Warnings.Select(w => $"{w.Code} {w.Subject}"), "BK-19: the next run reports the damage.");
    }

    [StorageFact]
    [Trait("Rule", "BK-19")]
    public async Task Objects_that_are_lost_or_changed_are_found_and_lost_segments_come_back_with_the_next_run()
    {
        Env.TrackFlow();
        var (reference, _) = await ArrangeAsync();
        var id = reference.Snapshot!.Id;
        var host = BackupHost();
        var segment = Repository.Names.Last(n => n.StartsWith("segments/", StringComparison.Ordinal));
        var content = Repository.Content(segment)!;

        // Changed, with the same size.
        var changed = content.ToArray();
        changed[changed.Length / 2] ^= 0x55;
        Repository.Put(segment, changed);
        var deep = await Backups(host).VerifyAsync(id, VerifyDepth.Content);
        Assert.False(deep.IsRestorable, "BK-19: reading the content finds a segment that does not fit its name.");
        Check.Contains(Path.GetFileName(segment).Split('.')[0], string.Join(" ", deep.Problems), "The problem names the segment.");

        // Lost.
        Repository.Remove(segment);
        var shallow = await Backups(host).VerifyAsync(id);
        Assert.False(shallow.IsRestorable, "BK-19: a listing finds an object that is gone.");
        Check.Contains("missing", string.Join(" ", shallow.Problems), "The problem tells that the segment is missing.");

        var run = await Backups(host).RunAsync();
        Check.Sequence([$"Damaged {id}"], run.Warnings.Select(w => $"{w.Code} {w.Subject}"), "BK-19: every run checks that every snapshot still has its objects.");
        Check.Sequence(content, Repository.Content(segment) ?? [], "A segment is named by its content: while the rows are unchanged, the next run writes the lost one again.");
        Check.Sequence([], (await Backups(host).VerifyAsync(id, VerifyDepth.Content)).Problems, "The old snapshot is whole again.");
    }
}
