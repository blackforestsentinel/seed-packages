using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// BK-33 with the steps that change what a restore wrote (BK-66): a restore that dies while or after it completes large
/// units of work (SPEC U-20) or repairs index rows (BK-38) is finished by calling it again, whichever call it died at.
/// BK-35: the jobs of such a unit are dropped like those in outbox rows, and no check message sends one of them.
/// </summary>
[Trait("Area", "Backups")]
public abstract class BackupRestoreResumeTests(StorageEnvironment environment) : BackupTestBase(environment)
{
    /// <summary>The rows of jobs that the snapshot of <see cref="ArrangeUnitsAsync"/> holds; the other jobs lie in the journals.</summary>
    private int jobRowsInSnapshot;

    /// <summary>An app instance with the members store, and the hooks on its calls to tables and blobs.</summary>
    private (TestHost Host, FakeConnection Calls) App(Action<BackupOptions>? configure = null, bool largeUnits = false, JobScript? jobs = null) =>
        App(
            services => services.AddStore<Member>(Table, store =>
            {
                Member.Declare(store);
                if (largeUnits)
                    store.LargeUnitsOfWork();
            }),
            configure, jobs);

    /// <summary>
    /// An app instance with these stores. With <paramref name="jobs"/> it declares the jobs of <see cref="JobTestBase"/> in
    /// <see cref="StorageEnvironment.Queue"/> and handles them with the script; the check messages of texts for queues that
    /// no dispatcher reads go to that queue too (SPEC J-15).
    /// </summary>
    private (TestHost Host, FakeConnection Calls) App(Action<IServiceCollection> stores, Action<BackupOptions>? configure = null, JobScript? jobs = null)
    {
        var hooks = Env is FakeEnvironment ? null : new FakeConnection();
        var host = BackupHost(
            configure,
            services =>
            {
                stores(services);
                if (jobs is not null)
                {
                    services.AddSingleton(jobs).AddScoped<ScopedProbe>().AddJobQueue(Env.Queue, JobTestBase.DeclareAll);
                    JobTestBase.HandleAll(services);
                }

                if (hooks is not null)
                    services.AddSingleton<IStorageBackend>(new HookedBackend(Env.Connect().Backend, hooks));
            },
            jobs is null ? null : options =>
            {
                options.OutboxCheckQueue = Env.Queue;

                // The delay of a check message takes real time on Azurite.
                options.OutboxCheckDelay = Env is AzuriteEnvironment ? TimeSpan.FromSeconds(1) : TimeSpan.FromMinutes(5);
            });
        return (host, hooks ?? host.Connection.Fake!);
    }

    private (TestHost Host, FakeConnection Calls) Units(JobScript? jobs = null) => App(largeUnits: true, jobs: jobs);

    /// <summary>An app instance with notes in large units of work, and jobs.</summary>
    private (TestHost Host, FakeConnection Calls) Notes(JobScript jobs) => App(
        services => services.AddStore<Note>(Table, store =>
        {
            Note.Declare(store);
            store.LargeUnitsOfWork();
        }),
        jobs: jobs);

    private static bool IsOutboxRow(TableRow row) => row.RowKey.StartsWith("~o", StringComparison.Ordinal);

    /// <summary>Takes every message out of the queue of the jobs, also delayed ones, and returns their texts.</summary>
    private async Task<List<string>> TakeMessagesAsync()
    {
        var texts = new List<string>();
        while (await Env.QueueHost.WaitForMessageAsync(Env.Queue))
        {
            if (await Env.QueueHost.ReceiveAsync(Env.Queue) is not { } message)
                continue;
            texts.Add(message.Text);
            await Env.QueueHost.DeleteAsync(message);
            Assert.True(texts.Count <= 100, "The queue never gets empty.");
        }

        return texts;
    }

    /// <summary>
    /// SPEC J-9: delivers check messages as the queue does, here once more each: a message is delivered at least once, and
    /// the ones of the jobs of a snapshot can arrive whenever. Nothing may come of them.
    /// </summary>
    private async Task CheckNothingIsSentAsync(TestHost app, JobScript script, IReadOnlyList<string> checks, string because)
    {
        foreach (var check in checks)
            Check.Equal(JobOutcome.OutboxChecked, await app.Dispatcher.DispatchAsync(check, 1), $"{because}; a check message of a job of the snapshot is dispatched.");
        Check.Equal(
            (0, 0, 0), (await Env.QueueHost.CountAsync(Env.Queue), await Env.QueueHost.CountAsync(Env.OtherQueue), script.Handled.Count),
            $"BK-35: {because}; no job of the snapshot is sent: messages in the queue of the jobs, in the queue of the texts, and jobs handled.");
    }

    private static Member Person(string team, int number) => new(team, $"m{number:000}")
    {
        City = number % 2 == 0 ? "Ulm" : "Bonn",
        Score = number,
        Email = $"m{number}@example.org",
        Biography = number == 3 ? new string('b', 40_000) : null,
    };

    /// <summary>A write of the restore, of the units it completes and of the repair: to a table, or the removal of a blob.</summary>
    private static bool Writes(BackendCall call) => call.Kind is CallKind.Execute or CallKind.DeleteBlob;

    /// <summary>The position a batch of a committed unit moves the journal to and the number of its batches; null for any other call.</summary>
    private static (int Next, int Chunks)? Position(BackendCall call) =>
        call.Kind == CallKind.Execute && call.Operations.FirstOrDefault(o => o is { RowKey: "~wj", Kind: RowOperationKind.Replace } && o.Columns?.GetValueOrDefault("State") is "committed") is { } journal
            ? (Convert.ToInt32(journal.Columns!["Next"]), Convert.ToInt32(journal.Columns["Chunks"]))
            : null;

    /// <summary>The disaster, in batches: Azurite takes a call per batch.</summary>
    private async Task LoseEverythingAsync(params string[] furtherTables)
    {
        foreach (var table in LibraryTables.Concat(furtherTables).Append(StateTable))
        {
            foreach (var partition in (await RawRowsAsync(table)).GroupBy(r => r.PartitionKey))
            {
                foreach (var chunk in partition.Chunk(100))
                    await Raw.ExecuteAsync(table, [.. chunk.Select(r => new RowOperation(RowOperationKind.Delete, r.PartitionKey, r.RowKey, IfMatch: ETag.All))]);
            }
        }

        await WipeAsync();
    }

    private async Task PrepareContainersAsync()
    {
        if (Env is AzuriteEnvironment azurite)
        {
            // Provisioned storage has the containers of the library; Azurite only those something was written to (BK-2).
            await azurite.Clients.Blobs.GetBlobContainerClient(Env.OverflowContainer).CreateIfNotExistsAsync();
            await azurite.Clients.Blobs.GetBlobContainerClient(Env.FilesContainer).CreateIfNotExistsAsync();
        }
    }

    /// <summary>
    /// Five members of a team, then a unit that changes two of them, deletes one and adds 30; the process dies at
    /// <paramref name="crash"/>. Returns the blob of the long value that the unit replaces.
    /// </summary>
    private async Task<string> DieInAUnitAsync(string team, Func<BackendCall, bool> crash, JobScript? jobs = null)
    {
        var (host, calls) = Units(jobs);
        var store = host.Store<Member>();
        var blobs = await BlobsOfAsync(Env.OverflowContainer);
        for (var i = 0; i < 5; i++)
            await store.AddAsync(Person(team, i));
        await Env.SettleAsync();
        var replaced = Assert.Single((await BlobsOfAsync(Env.OverflowContainer)).Except(blobs));

        var stored = (await store.In(team).Query().ToListAsync()).ToDictionary(m => m.Value.Id);
        var unit = store.In(team).BeginUnitOfWork();
        if (jobs is not null)
            unit.Enqueue(new Email(team, "first of the unit"));
        unit.Replace(stored["m000"].Value with { City = "Kiel" }, stored["m000"].ETag);
        unit.Replace(stored["m003"].Value with { Biography = new string('c', 50_000) }, stored["m003"].ETag);
        unit.Delete<Member>("m004");
        for (var i = 100; i < 130; i++)
            unit.Add(Person(team, i));
        if (jobs is not null)
            unit.EnqueueRaw(Env.OtherQueue, $"text of the unit of team {team}").Enqueue(new Email(team, "last of the unit"));
        calls.CrashAfter(crash);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), $"The process dies in the unit of team {team}.");
        await Env.SettleAsync();
        return replaced;
    }

    /// <summary>
    /// A snapshot with two units under way: the one of team t was committed and half applied, the one of team u committed and
    /// not applied. Returns it with the storage as the library itself leaves it when it completes both (SPEC U-14, U-19).
    /// </summary>
    private async Task<(SnapshotInfo Snapshot, Dictionary<string, List<string>> Expected, Dictionary<string, int> Batches)> ArrangeUnitsAsync(JobScript? jobs = null)
    {
        await PrepareContainersAsync();
        var replaced = await DieInAUnitAsync("t", call => Position(call) is (1, _), jobs);
        await DieInAUnitAsync("u", call => Position(call) is (0, _), jobs);
        var snapshot = (await BackUpAsync(Units(jobs).Host)).Snapshot!;
        Check.Equal(SnapshotConsistency.Consistent, snapshot.Consistency, "BK-10: nothing wrote during the capture.");
        var journals = (await RawRowsAsync()).Where(r => r.RowKey == "~wj").ToDictionary(r => r.PartitionKey);
        Check.Equal(
            ("committed", 1, "committed", 0), (journals["t"].Columns["State"], (int)journals["t"].Columns["Next"], journals["u"].Columns["State"], (int)journals["u"].Columns["Next"]),
            "The snapshot is taken with both units under way.");
        var batches = journals.ToDictionary(j => j.Key, j => (int)j.Value.Columns["Chunks"]);
        jobRowsInSnapshot = (await RawRowsAsync()).Count(IsOutboxRow);
        Assert.True(jobRowsInSnapshot <= (jobs is null ? 0 : 3), $"{jobRowsInSnapshot} rows of jobs: no batch of the unit of team u is applied, so its jobs lie in its journal only.");
        Assert.True(batches["t"] > 1, $"The unit has {batches["t"]} batches; one of them was applied.");

        // The markers of the dead units are older than the lease, for the library on the storage that was lost and for the restore alike.
        Time.Advance(TimeSpan.FromHours(1));
        Check.Equal(2, await Units(jobs).Host.Services.GetRequiredService<IUnitRecovery>().RecoverAsync(), "SPEC U-19: the library completes both units on the storage the snapshot was taken of.");
        var expected = await StorageStateAsync(Env.LocksTable);
        if (jobs is not null)
        {
            // SPEC U-18: completing the units wrote the rows of their jobs; the instances that would have sent them are dead.
            // A restore holds none of them (BK-35).
            Check.Equal(6, expected[$"table {Table}"].RemoveAll(row => row.Contains(" | ~o", StringComparison.Ordinal)), "Each unit has three jobs.");
        }

        // The batch that was applied replaced a long value. Its blob is named by no row of the snapshot, so nothing would ever
        // delete it after a restore, and it is not in the snapshot (BK-34).
        Assert.True(expected[$"container {Env.OverflowContainer}"].Remove(replaced), "The blob of the long value that the applied batch replaced is still in the storage that was lost.");
        var rows = await RawRowsAsync();
        Check.Equal((2, 0), (rows.Count(r => r.RowKey == "~wj" && r.Columns["State"] is "idle" && r.Columns["Gen"] is 1L), rows.Count(r => r.PartitionKey == "~w")), "SPEC U-14, U-19: both journals count one unit and are idle, and no marker is left.");
        Assert.DoesNotContain(expected[$"container {Env.OverflowContainer}"], blob => blob.StartsWith("unit-", StringComparison.Ordinal));
        return (snapshot, expected, batches);
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "BK-33")]
    [Trait("Rule", "BK-66")]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "U-20")]
    public async Task A_restore_that_dies_at_any_write_while_it_completes_large_units_is_completed_by_calling_it_again(bool afterTheCall)
    {
        Env.TrackFlow();
        var (snapshot, expected, batches) = await ArrangeUnitsAsync();

        var completed = false;
        var diedCompleting = 0;
        for (var i = 1; !completed; i++)
        {
            Assert.True(i < 200, "The restore never completed.");
            var what = $"restore that died {(afterTheCall ? "after" : "before")} write {i}, called again";
            await LoseEverythingAsync();
            var (dying, dyingCalls) = Units();
            if (afterTheCall)
                dyingCalls.CrashAfter(Writes, i);
            else
                dyingCalls.CrashBefore(Writes, i);

            var crash = await Check.Capture(() => Backups(dying).RestoreAsync(snapshot.Id));
            Assert.True(crash is null or SimulatedCrashException, $"Restore that died at write {i}: {crash}");
            completed = crash is null;
            if (!completed && dyingCalls.Calls.Any(c => c.TookEffect && Position(c) is not null))
                diedCompleting++;

            var (resuming, resumingCalls) = Units();
            var restored = await Backups(resuming).RestoreAsync(snapshot.Id);

            Check.Sequence([], restored.Integrity.Errors, $"BK-33: {what}; integrity errors.");
            Check.Equal(
                (snapshot.Rows, snapshot.Blobs, 0L, 0L), (restored.RowsRestored, restored.BlobsRestored, restored.Integrity.IndexRowsRepaired, restored.Integrity.OtherRowsRepaired),
                $"BK-66: {what}; the report counts what the snapshot holds, and completing a unit is no repair.");
            CheckSameState(expected, await StorageStateAsync(Env.LocksTable), $"BK-33, U-20: {what}; the storage holds the snapshot with both units completed");

            // U-11: over both attempts every batch that was left is applied once, in its order.
            var applied = dyingCalls.Calls.Concat(resumingCalls.Calls).Where(c => c.TookEffect && Position(c) is not null).ToLookup(c => c.PartitionKey!, c => Position(c)!.Value.Next);
            Check.Sequence(Enumerable.Range(2, batches["t"] - 1), applied["t"], $"U-11: {what}; the batches applied of the unit that was half applied.");
            Check.Sequence(Enumerable.Range(1, batches["u"]), applied["u"], $"U-11: {what}; the batches applied of the unit that was not applied.");
            Check.Equal(true, (await Backups(resuming).GetStateAsync()).Restore?.IsCompleted, $"BK-32: {what}; the marker.");
        }

        Assert.True(
            diedCompleting >= batches["t"] - 1 + batches["u"],
            $"The restore died {diedCompleting} times after it had applied a batch of a unit; with {batches["t"] - 1 + batches["u"]} batches to apply it must have died at least that often.");
        var app = Units().Host.Store<Member>();
        foreach (var team in new[] { "t", "u" })
        {
            var all = await app.In(team).Query().ToListAsync();
            Check.Sequence(new[] { 0, 1, 2, 3 }.Concat(Enumerable.Range(100, 30)).Select(i => $"m{i:000}"), all.Select(m => m.Value.Id), $"Team {team}: the records after the unit.");
            Check.Equal(("Kiel", new string('c', 50_000)), (all[0].Value.City, all[3].Value.Biography), $"Team {team}: the changes of the unit, the long value from its blob.");
            Check.Equal(15, await app.In(team).Query().Where(m => m.City == "Bonn" && m.Score >= 100).CountAsync(), $"Team {team}: by index.");
        }
    }

    [StorageFact]
    [Trait("Rule", "BK-33")]
    [Trait("Rule", "BK-66")]
    public async Task A_restore_that_died_while_it_completed_a_unit_still_refuses_another_snapshot()
    {
        Env.TrackFlow();
        var (snapshot, expected, _) = await ArrangeUnitsAsync();
        var other = (await BackUpAsync(Units().Host)).Snapshot!;
        Assert.NotEqual(snapshot.Id, other.Id);
        await LoseEverythingAsync();
        var (dying, calls) = Units();
        calls.CrashAfter(call => Position(call) is not null);
        await Check.ThrowsAsync<SimulatedCrashException>(() => Backups(dying).RestoreAsync(snapshot.Id), "The restore dies after the first batch of a unit it completes.");

        var app = Units().Host;
        var state = await Backups(app).GetStateAsync();
        Check.Equal((snapshot.Id, false), (state.Restore?.SnapshotId, state.Restore?.IsCompleted), "BK-32: the marker tells that the restore is not finished.");
        var refused = await Check.ThrowsAsync<RestoreInProgressException>(() => Backups(app).RestoreAsync(other.Id), "BK-33: a restore of another snapshot over one that is not finished.");
        Check.Equal(snapshot.Id, refused.SnapshotId, "The exception names the snapshot to finish.");

        await Backups(app).RestoreAsync(snapshot.Id);

        CheckSameState(expected, await StorageStateAsync(Env.LocksTable), "BK-33: the restore of the same snapshot goes on and completes");
    }

    /// <summary>
    /// Six members; one of them changed its city, but its index rows are the ones from before, as when a capture reads the
    /// record after a write and the index rows before it. Returns the storage as the library wrote it, with the index rows in place.
    /// </summary>
    private async Task<Dictionary<string, List<string>>> ArrangeStaleIndexAsync(bool largeUnits = false)
    {
        var host = App(largeUnits: largeUnits).Host;
        var store = host.Store<Member>();
        for (var i = 0; i < 6; i++)
            await store.AddAsync(Person("t", i));
        var before = await RawRowsAsync();
        var moved = Check.NotNull(await store.In("t").GetAsync("m001"), "The member.");
        await store.ReplaceAsync(moved.Value with { City = "Kiel" }, moved.ETag);
        await Env.SettleAsync();
        await PrepareContainersAsync();
        var sound = await StorageStateAsync(Env.LocksTable);

        // Behind the library's back the index row of the new city goes and the one of the old city comes back.
        var after = await RawRowsAsync();
        var added = after.Where(a => !before.Any(b => (b.PartitionKey, b.RowKey) == (a.PartitionKey, a.RowKey))).ToList();
        var removed = before.Where(b => !after.Any(a => (a.PartitionKey, a.RowKey) == (b.PartitionKey, b.RowKey))).ToList();
        Check.Equal((1, 1, "t", "t"), (added.Count, removed.Count, added.FirstOrDefault()?.PartitionKey, removed.FirstOrDefault()?.PartitionKey), "The change of the city replaced one index row in the partition of the record.");
        await Raw.ExecuteAsync(Table,
        [
            new RowOperation(RowOperationKind.Delete, "t", added[0].RowKey, IfMatch: ETag.All),
            new RowOperation(RowOperationKind.Insert, "t", removed[0].RowKey, removed[0].Columns),
        ]);
        return sound;
    }

    [StorageTheory]
    [InlineData(SnapshotConsistency.Fuzzy, false)]
    [InlineData(SnapshotConsistency.Fuzzy, true)]
    [InlineData(SnapshotConsistency.Consistent, false)]
    [InlineData(SnapshotConsistency.Consistent, true)]
    [Trait("Rule", "BK-33")]
    [Trait("Rule", "BK-38")]
    [Trait("Rule", "BK-66")]
    public async Task A_restore_that_dies_at_any_write_while_it_repairs_index_rows_is_completed_by_calling_it_again(SnapshotConsistency consistency, bool afterTheCall)
    {
        Env.TrackFlow();
        var expected = await ArrangeStaleIndexAsync();
        void Configure(BackupOptions options)
        {
            options.IncludeTable(Env.OtherTable);
            options.MaxCapturePasses = 2;
        }

        // A table beside the stores: when it changes with every pass of the capture, the snapshot is fuzzy.
        await Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Upsert, "p", "r", new Dictionary<string, object> { ["Value"] = 0 })]);
        var (capturing, capturingCalls) = App(Configure);
        var passes = 0;
        if (consistency == SnapshotConsistency.Fuzzy)
        {
            capturingCalls.RunAfter(
                c => c.Kind == CallKind.Query && c.Target == Env.OtherTable,
                () => Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Upsert, "p", "r", new Dictionary<string, object> { ["Value"] = ++passes })]), times: 100);
        }

        var snapshot = Check.NotNull((await Backups(capturing).RunAsync()).Snapshot, "The backup gives a snapshot.");
        Check.Equal(consistency, snapshot.Consistency, "The consistency of the snapshot.");

        var completed = false;
        var lastReport = (Repaired: -1L, Interrupted: true);
        var reports = new HashSet<(long Repaired, bool Interrupted)>();
        for (var i = 1; !completed; i++)
        {
            Assert.True(i < 200, "The restore never completed.");
            var what = $"restore that died {(afterTheCall ? "after" : "before")} write {i}, called again";
            await LoseEverythingAsync(Env.OtherTable);
            var (dying, dyingCalls) = App(Configure);
            if (afterTheCall)
                dyingCalls.CrashAfter(Writes, i);
            else
                dyingCalls.CrashBefore(Writes, i);

            var crash = await Check.Capture(() => Backups(dying).RestoreAsync(snapshot.Id));
            Assert.True(crash is null or SimulatedCrashException, $"Restore that died at write {i}: {crash}");
            completed = crash is null;

            var restored = await Backups(App(Configure).Host).RestoreAsync(snapshot.Id);

            CheckSameState(expected, await StorageStateAsync(Env.LocksTable), $"BK-33, BK-38: {what}; the storage holds the snapshot with its index rows repaired");
            Check.Equal(1, (await RawRowsAsync(Env.OtherTable)).Count, $"{what}: rows of the included table.");
            Check.Equal((snapshot.Rows, snapshot.Blobs), (restored.RowsRestored, restored.BlobsRestored), $"BK-66: {what}; the report counts what the snapshot holds.");

            // BK-66: what an attempt repaired is in the report of the restore that completes, or the report tells that it may not be.
            var interrupted = restored.Warnings.Any(w => w.Code == BackupWarningCode.RestoreInterrupted);
            var repaired = restored.Integrity.IndexRowsRepaired;
            Assert.True(repaired == 2 || (interrupted && repaired is >= 0 and < 2), $"BK-38, BK-66: {what}; one index row was added and one removed, but the report counts {repaired}{(interrupted ? " and tells that an attempt was interrupted" : " and tells of no interruption")}.");
            if (consistency == SnapshotConsistency.Consistent)
            {
                Assert.True(
                    interrupted || restored.Integrity.Errors.Any(e => e.Contains("although the snapshot is consistent", StringComparison.Ordinal)),
                    $"BK-38, BK-66: {what}; a repair in the partition of a record is an error of a consistent snapshot, and a crash must not hide it. Errors: {string.Join(" | ", restored.Integrity.Errors)}");
            }
            else
            {
                Check.Sequence([], restored.Integrity.Errors, $"BK-38: {what}; a fuzzy snapshot may need repairs.");
            }

            reports.Add((repaired, interrupted));
            if (!completed)
                lastReport = (repaired, interrupted);
        }

        Assert.True(reports.Contains((1L, true)), $"One attempt died between the two repairs: its restore, called again, repairs and counts one row and tells of the interruption. Reports: {string.Join(", ", reports)}");

        // The last write of a restore is the one that completes its marker: an attempt that died there had done and noted everything.
        Check.Equal((2L, false), lastReport, $"BK-66: restore that died {(afterTheCall ? "after" : "before")} its last write, called again; repairs counted, and whether the report tells of an interruption.");
        var app = App(Configure).Host.Store<Member>();
        Check.Sequence(["m001"], (await app.In("t").Query().Where(m => m.City == "Kiel").ToListAsync()).Select(m => m.Value.Id), "After the repair the index finds the record.");
        Check.Sequence(["m003", "m005"], (await app.In("t").Query().Where(m => m.City == "Bonn").ToListAsync()).Select(m => m.Value.Id), "And no longer under its old city.");
    }

    [StorageFact]
    [Trait("Rule", "BK-38")]
    [Trait("Rule", "BK-66")]
    public async Task A_store_that_cannot_be_made_sound_fails_the_restore_until_a_person_resolves_it_and_calls_again()
    {
        Env.TrackFlow();
        var host = App().Host;
        for (var i = 0; i < 4; i++)
            await host.Store<Member>().AddAsync(Person("t", i));
        await Env.SettleAsync();
        await PrepareContainersAsync();

        // Behind the library's back a member gets the mail address of another one, which is unique in the team.
        var twin = (await RawRowsAsync()).Single(r => r is { PartitionKey: "t", RowKey: "m002" });
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Upsert, "t", "m002", new Dictionary<string, object>(twin.Columns) { ["Email"] = "m1@example.org" })]);
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        await LoseEverythingAsync();

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var app = App().Host;
            var unsound = await Check.ThrowsAsync<RestoreVerificationException>(() => Backups(app).RestoreAsync(snapshot.Id), $"BK-38: attempt {attempt} of a restore whose snapshot holds one unique value on two records.");
            Check.Contains("cannot be made sound", Assert.Single(unsound.Problems), $"BK-38, BK-66: attempt {attempt}; the one problem is the store, and what the restore itself changed is none.");
            var state = await Backups(app).GetStateAsync();
            Check.Equal((snapshot.Id, false, "Failed"), (state.Restore?.SnapshotId, state.Restore?.IsCompleted, state.LastRestore?.Status), $"BK-32, BK-44: attempt {attempt}; the marker stays, and the failure is recorded.");
        }

        // The person decides that the second member gets an address of its own.
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Upsert, "t", "m002", new Dictionary<string, object>(twin.Columns) { ["Email"] = "second@example.org" })]);
        var restored = await Backups(App().Host).RestoreAsync(snapshot.Id);

        Check.Equal((snapshot.Rows, snapshot.Blobs, 2L), (restored.RowsRestored, restored.BlobsRestored, restored.Integrity.IndexRowsRepaired), "BK-66: the restore completes; over all attempts the index row of the new address was added and the one of the old address removed.");
        Check.Contains("although the snapshot is consistent", Assert.Single(restored.Integrity.Errors), "BK-38: a repair in the partition of a record is an error of a consistent snapshot.");
        Assert.DoesNotContain(restored.Warnings, w => w.Code == BackupWarningCode.RestoreInterrupted);
        var store = App().Host.Store<Member>().In("t");
        Check.Equal(("m002", "m001"), ((await store.FindByUniqueAsync("Email", "second@example.org"))?.Value.Id, (await store.FindByUniqueAsync("Email", "m1@example.org"))?.Value.Id), "After the restore both members are found by their addresses.");
        Check.Equal(true, (await Backups(App().Host).GetStateAsync()).Restore?.IsCompleted, "BK-32: the marker of the completed restore.");
    }

    [StorageFact]
    [Trait("Rule", "BK-38")]
    [Trait("Rule", "U-9")]
    public async Task Repairs_in_a_table_with_large_units_are_counted_without_gate_and_journal()
    {
        Env.TrackFlow();
        var expected = await ArrangeStaleIndexAsync(largeUnits: true);
        var snapshot = (await BackUpAsync(Units().Host)).Snapshot!;
        await LoseEverythingAsync();

        var restored = await Backups(Units().Host).RestoreAsync(snapshot.Id);

        Check.Equal(2L, restored.Integrity.IndexRowsRepaired, "BK-38: one index row was added and one removed; the gate that every batch to the partition carries (SPEC U-9) is no repair.");
        CheckSameState(expected, await StorageStateAsync(Env.LocksTable), "BK-38: the storage holds the snapshot with its index rows repaired");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "BK-33")]
    [Trait("Rule", "BK-35")]
    [Trait("Rule", "BK-66")]
    public async Task A_restore_that_dies_at_any_write_reports_the_jobs_it_dropped_and_the_locks_it_freed_when_it_is_called_again(bool afterTheCall)
    {
        Env.TrackFlow();
        var host = App().Host;
        for (var i = 0; i < 6; i++)
            await host.Store<Member>().AddAsync(Person("t", i));
        var outboxKey = "~o" + new string('a', 32);
        await WriteRawAsync("t", outboxKey, ("Queue", Env.Queue), ("Message", "{\"kind\":\"email\"}"));
        var held = await host.Locks.AcquireAsync("nightly");
        await Env.SettleAsync();
        await PrepareContainersAsync();
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        await held.DisposeAsync();
        var expected = await StorageStateAsync(Env.LocksTable);
        Assert.True(expected[$"table {Table}"].RemoveAll(row => row.Contains(outboxKey, StringComparison.Ordinal)) == 1, "The snapshot holds the outbox row.");

        var completed = false;
        for (var i = 1; !completed; i++)
        {
            Assert.True(i < 200, "The restore never completed.");
            var what = $"restore that died {(afterTheCall ? "after" : "before")} write {i}, called again";
            await LoseEverythingAsync();
            var (dying, dyingCalls) = App();
            if (afterTheCall)
                dyingCalls.CrashAfter(Writes, i);
            else
                dyingCalls.CrashBefore(Writes, i);

            var crash = await Check.Capture(() => Backups(dying).RestoreAsync(snapshot.Id));
            Assert.True(crash is null or SimulatedCrashException, $"Restore that died at write {i}: {crash}");
            completed = crash is null;

            var restored = await Backups(App().Host).RestoreAsync(snapshot.Id);

            Check.Equal(
                (snapshot.Rows - 1, snapshot.Blobs, 1L, 1L), (restored.RowsRestored, restored.BlobsRestored, restored.OutboxRowsDropped, restored.LocksReleased),
                $"BK-35, BK-66: {what}; the report counts the rows, the job that was dropped and the lock that came back free.");
            Check.Sequence(["1 job(s)"], restored.Warnings.Where(w => w.Code == BackupWarningCode.Restore).Select(w => w.Message[..8]), $"BK-35: {what}; the warning of the job that is not sent.");
            Check.Sequence([], restored.Integrity.Errors, $"BK-33: {what}; integrity errors.");
            CheckSameState(expected, await StorageStateAsync(Env.LocksTable), $"BK-33, BK-35: {what}; the storage holds the snapshot without the outbox row");
        }
    }

    [StorageTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [Trait("Rule", "BK-35")]
    [Trait("Rule", "BK-64")]
    [Trait("Rule", "U-18")]
    [Trait("Rule", "J-9")]
    public async Task The_jobs_of_a_large_unit_that_a_restore_completes_are_dropped_and_never_sent(int applied)
    {
        Env.TrackFlow();
        await PrepareContainersAsync();
        var script = new JobScript();
        var (host, calls) = Notes(script);
        var unit = host.Store<Note>().In("f").BeginUnitOfWork().EnqueueRaw(Env.OtherQueue, "first of the unit");
        for (var i = 0; i < 250; i++)
            unit.Add(new Note("f", $"n{i:000}"));
        unit.EnqueueRaw(Env.OtherQueue, "last of the unit");
        calls.CrashAfter(call => Position(call) is var (next, _) && next == applied);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), $"The process dies after the unit is committed and {applied} of its three batches are applied.");
        await Env.SettleAsync();
        var inRows = (await RawRowsAsync()).Count(IsOutboxRow);
        var journal = (await RawRowsAsync()).Single(r => r.RowKey == "~wj");
        Check.Equal(("committed", applied, 3), (journal.Columns["State"], journal.Columns["Next"], journal.Columns["Chunks"]), "The unit when the snapshot is taken.");
        if (applied == 3)
            Check.Equal(2, inRows, "SPEC U-18: with every batch applied both jobs are rows; the instance died before it sent them.");
        var snapshot = (await BackUpAsync(Notes(script).Host)).Snapshot!;
        Check.Equal(0, await Env.QueueHost.CountAsync(Env.OtherQueue), "SPEC U-18: the jobs of a large unit are sent after it is applied, so none is sent yet.");

        // The marker of the dead unit is older than the lease.
        Time.Advance(TimeSpan.FromHours(1));
        await LoseEverythingAsync();
        var restored = await Backups(Notes(script).Host).RestoreAsync(snapshot.Id);

        Check.Equal(
            (2L, snapshot.Rows - inRows), (restored.OutboxRowsDropped, restored.RowsRestored),
            $"BK-35: both jobs of the unit were committed and not sent at T, whether in a row ({inRows} of them) or still in the journal; rows restored.");
        Check.Sequence(["2 job(s)"], restored.Warnings.Where(w => w.Code == BackupWarningCode.Restore).Select(w => w.Message[..8]), "BK-35: the warning of the jobs that are not sent.");
        var rows = await RawRowsAsync();
        Check.Equal(
            (250, 0, "idle"), (rows.Count(r => r.PartitionKey == "f" && !r.RowKey.StartsWith('~')), rows.Count(IsOutboxRow), rows.Single(r => r.RowKey == "~wj").Columns["State"]),
            "SPEC U-20, BK-35: the restore completed the unit: its records, no row of a job, the journal.");

        // The app goes on. The check messages of the two jobs are still in their queue (SPEC J-9); they find nothing to send.
        var app = Notes(script).Host;
        await app.StartAsync();
        var deliveries = await Env.QueueHost.RunUntilIdleAsync(app.Dispatcher, Env.Queue);
        Check.Sequence([JobOutcome.OutboxChecked, JobOutcome.OutboxChecked], deliveries.Select(d => d.Outcome), $"SPEC J-9: the check messages of both jobs are dispatched: {string.Join(", ", deliveries)}");
        await app.Store<Note>().AddAsync(new Note("f", "later"));
        var later = app.Store<Note>().In("f").BeginUnitOfWork();
        for (var i = 0; i < 120; i++)
            later.Add(new Note("f", $"z{i:000}"));
        await later.CommitAsync();
        Time.Advance(TimeSpan.FromHours(1));
        Check.Sequence([], (await Env.QueueHost.RunUntilIdleAsync(app.Dispatcher, Env.Queue)).Select(d => d.ToString()), "BK-64: the next writes to the partition, a large unit among them, send nothing.");
        Check.Equal(
            (0, 0, 371), (await Env.QueueHost.CountAsync(Env.OtherQueue), (await RawRowsAsync()).Count(IsOutboxRow), await app.Store<Note>().In("f").Query().CountAsync()),
            "BK-35, BK-64: no job of the snapshot is sent after the restore: messages in the queue of the texts, rows of jobs; and the records.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "BK-33")]
    [Trait("Rule", "BK-35")]
    [Trait("Rule", "BK-66")]
    [Trait("Rule", "U-18")]
    public async Task A_restore_that_dies_at_any_write_sends_no_job_of_the_large_units_it_completes_when_it_is_called_again(bool afterTheCall)
    {
        Env.TrackFlow();
        var script = new JobScript();
        var (snapshot, expected, _) = await ArrangeUnitsAsync(script);
        var checks = await TakeMessagesAsync();
        Check.Equal(6, checks.Count, "SPEC J-9, U-18: each of the six jobs has its check message, sent before the commit point.");

        var completed = false;
        for (var i = 1; !completed; i++)
        {
            Assert.True(i < 200, "The restore never completed.");
            var what = $"restore that died {(afterTheCall ? "after" : "before")} write {i}, called again";
            await LoseEverythingAsync();
            var (dying, dyingCalls) = Units(script);
            if (afterTheCall)
                dyingCalls.CrashAfter(Writes, i);
            else
                dyingCalls.CrashBefore(Writes, i);

            var crash = await Check.Capture(() => Backups(dying).RestoreAsync(snapshot.Id));
            Assert.True(crash is null or SimulatedCrashException, $"Restore that died at write {i}: {crash}");
            completed = crash is null;

            var resuming = Units(script).Host;
            var restored = await Backups(resuming).RestoreAsync(snapshot.Id);

            Check.Equal(
                (6L, snapshot.Rows - jobRowsInSnapshot, snapshot.Blobs), (restored.OutboxRowsDropped, restored.RowsRestored, restored.BlobsRestored),
                $"BK-35, BK-66: {what}; the report counts the six jobs, those in rows and those in the journals, and the rows and blobs of the snapshot.");
            Check.Sequence(["6 job(s)"], restored.Warnings.Where(w => w.Code == BackupWarningCode.Restore).Select(w => w.Message[..8]), $"BK-35: {what}; the warning of the jobs that are not sent.");
            Check.Sequence([], restored.Integrity.Errors, $"BK-33: {what}; integrity errors.");
            await CheckNothingIsSentAsync(resuming, script, checks, what);
            CheckSameState(expected, await StorageStateAsync(Env.LocksTable), $"BK-33, BK-35: {what}; the storage holds the snapshot with both units completed and without the rows of their jobs");
        }

        // BK-64: the app goes on and writes to both partitions; nothing of the snapshot is sent then either.
        var app = Units(script).Host;
        await app.StartAsync();
        foreach (var team in new[] { "t", "u" })
        {
            await app.Store<Member>().AddAsync(Person(team, 500));
            var unit = app.Store<Member>().In(team).BeginUnitOfWork();
            for (var i = 600; i < 630; i++)
                unit.Add(Person(team, i));
            await unit.CommitAsync();
        }

        Time.Advance(TimeSpan.FromHours(1));
        await CheckNothingIsSentAsync(app, script, checks, "the next writes of the app to the partitions, a large unit each");
        Check.Equal(0, (await RawRowsAsync()).Count(IsOutboxRow), "BK-35: rows of jobs after the app went on.");
    }

    [StorageFact]
    [Trait("Rule", "BK-35")]
    [Trait("Rule", "BK-66")]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-18")]
    [Trait("Rule", "J-9")]
    public async Task A_check_message_that_arrives_while_a_restore_is_interrupted_sends_no_job_of_a_unit_in_the_snapshot()
    {
        Env.TrackFlow();
        var script = new JobScript();
        var (snapshot, expected, _) = await ArrangeUnitsAsync(script);
        var checks = await TakeMessagesAsync();
        Check.Equal(6, checks.Count, "SPEC J-9, U-18: each of the six jobs has its check message.");
        await LoseEverythingAsync();
        var (dying, calls) = Units(script);
        calls.CrashBefore(call => Position(call) is not null);
        await Check.ThrowsAsync<SimulatedCrashException>(() => Backups(dying).RestoreAsync(snapshot.Id), "The restore dies before the first batch of a unit it completes.");
        Check.Equal(2, (await RawRowsAsync()).Count(r => r.RowKey == "~wj" && r.Columns["State"] is "committed"), "Both units are restored as committed and not completed.");

        // SPEC U-18: a check message reads its row past the journal, so it completes the unit that carries the job.
        var app = Units(script).Host;
        await CheckNothingIsSentAsync(app, script, checks, "check messages that arrive between two calls of the restore");
        Check.Equal(0, (await RawRowsAsync()).Count(IsOutboxRow), "BK-35: whoever completes a restored unit writes no row of a job.");

        var restored = await Backups(app).RestoreAsync(snapshot.Id);

        Check.Equal(6L, restored.OutboxRowsDropped, "BK-35, BK-66: the restore that is called again reports the jobs it dropped.");
        await CheckNothingIsSentAsync(app, script, checks, "the restore called again");
        CheckSameState(expected, await StorageStateAsync(Env.LocksTable), "BK-33, BK-35: the storage holds the snapshot with both units completed and without the rows of their jobs");
    }
}

public sealed class BackupRestoreResumeTests_Fake() : BackupRestoreResumeTests(new FakeEnvironment());

public sealed class BackupRestoreResumeTests_FakeWithShortPages() : BackupRestoreResumeTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class BackupRestoreResumeTests_Azurite() : BackupRestoreResumeTests(new AzuriteEnvironment());
