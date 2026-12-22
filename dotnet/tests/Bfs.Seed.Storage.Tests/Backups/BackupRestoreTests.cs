using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>Restore (BK-31 to BK-38): into empty storage only, resumable, verified, and with what must not come back left out.</summary>
[Trait("Area", "Backups")]
public sealed class BackupRestoreTests() : BackupTestBase(new FakeEnvironment())
{
    private FakeStorage Storage => ((FakeEnvironment)Env).Storage;

    private async Task<(TestHost Host, Newsroom.Setup Setup, SnapshotInfo Snapshot)> ArrangeAsync()
    {
        var host = BackupHost();
        var setup = await Newsroom.ArrangeAsync(host, Time);
        await Env.SettleAsync();
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        Time.Advance(TimeSpan.FromHours(1));
        return (host, setup, snapshot);
    }

    [StorageFact]
    [Trait("Rule", "BK-31")]
    public async Task Storage_that_holds_data_is_never_restored_into()
    {
        Env.TrackFlow();
        var (host, _, snapshot) = await ArrangeAsync();
        var before = await StorageStateAsync();

        var exception = await Check.ThrowsAsync<RestoreTargetNotEmptyException>(() => Backups(host).RestoreAsync(snapshot.Id), "BK-31: a restore into storage that holds data.");

        Check.Contains("Table", exception.Item, "The exception names what is not empty.");
        CheckSameState(before, await StorageStateAsync(), "BK-31: nothing was written");
        var state = await Backups(host).GetStateAsync();
        Check.Equal(((RestoreMarker?)null, "Failed"), (state.Restore, state.LastRestore?.Status), "BK-32, BK-44: no marker is set, and the refused restore is recorded.");

        // One blob is enough.
        await WipeAsync();
        Storage.WriteBlob(Env.OverflowContainer, "left-over", new BinaryData(new byte[] { 1 }));
        var blob = await Check.ThrowsAsync<RestoreTargetNotEmptyException>(() => Backups(host).RestoreAsync(snapshot.Id), "BK-31: a restore into storage that holds a blob.");
        Check.Contains("Container", blob.Item, "The exception names what is not empty.");
    }

    [StorageFact]
    [Trait("Rule", "BK-31")]
    public async Task A_snapshot_that_does_not_exist_cannot_be_restored()
    {
        Env.TrackFlow();
        var (host, _, _) = await ArrangeAsync();
        await WipeAsync();

        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(host).RestoreAsync("20260101t000000z-00000000"), "A restore of an id that no snapshot has.");
        await Check.ThrowsAsync<BackupRepositoryException>(() => Backups(host).RestoreAsync("../repository.json"), "A restore of something that is no id.");
        Check.Sequence([], await RawRowsAsync(), "Nothing was written.");
    }

    [StorageFact]
    [Trait("Rule", "BK-35")]
    public async Task Jobs_that_were_committed_but_not_sent_are_dropped_and_never_sent()
    {
        Env.TrackFlow();
        var host = BackupHost();
        await Newsroom.ArrangeAsync(host, Time);
        var outboxKey = "~o" + new string('a', 32);
        await WriteRawAsync("acme", outboxKey, ("Queue", Env.Queue), ("Message", "{\"kind\":\"email\"}"));
        await Env.SettleAsync();
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        Assert.Contains(await RawRowsAsync(), r => r.RowKey == outboxKey);
        await WipeAsync();

        var restored = await Backups(host).RestoreAsync(snapshot.Id);

        Check.Equal((1L, snapshot.Rows - 1), (restored.OutboxRowsDropped, restored.RowsRestored), "BK-35: the outbox row of the snapshot is counted and not restored.");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith("~o", StringComparison.Ordinal));
        var warning = Assert.Single(restored.Warnings);
        Check.Equal(BackupWarningCode.Restore, warning.Code, "The restore tells that a job was dropped.");
        Check.Contains("1 job(s)", warning.Message, "The warning counts the jobs.");

        var app = BackupHost();
        await app.StartAsync();
        await Env.AdvanceAsync(TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1));
        Check.Equal(0, await Env.QueueHost.CountAsync(Env.Queue), "BK-35: no job is sent after a restore, also not by the app that starts on the restored storage.");
    }

    [StorageFact]
    [Trait("Rule", "BK-32")]
    public async Task A_restore_that_was_interrupted_must_be_finished_before_another_one_begins()
    {
        Env.TrackFlow();
        var (host, setup, before) = await ArrangeAsync();
        await Newsroom.PublishAsync(host, setup);
        await Env.SettleAsync();
        var after = (await BackUpAsync(host)).Snapshot!;
        await WipeAsync();
        var dying = BackupHost();
        dying.Fake.CrashBefore(c => c.Kind == CallKind.Execute && c.Target == Table, 3);
        await Check.ThrowsAsync<SimulatedCrashException>(() => Backups(dying).RestoreAsync(before.Id), "The restore dies at its third batch of rows.");

        var app = BackupHost();
        var state = await Backups(app).GetStateAsync();
        Check.Equal((before.Id, false), (state.Restore?.SnapshotId, state.Restore?.IsCompleted), "BK-32: the marker tells that the storage is half restored.");
        var refused = await Check.ThrowsAsync<RestoreInProgressException>(() => Backups(app).RestoreAsync(after.Id), "BK-32: a restore of another snapshot over a half restored one.");
        Check.Equal(before.Id, refused.SnapshotId, "The exception names the snapshot to finish.");

        var restored = await Backups(app).RestoreAsync(before.Id);

        Check.Equal(before.Rows, restored.RowsRestored, "BK-33: the restore of the same snapshot goes on although the storage is not empty, and completes.");
        Check.Sequence(setup.Before, await Newsroom.StateAsync(app), "The records of the first snapshot.");
        await Newsroom.AssertSoundAsync(app, "After a restore in two attempts");
        Check.Equal(true, (await Backups(app).GetStateAsync()).Restore?.IsCompleted, "BK-32: the marker of the completed restore.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "BK-33")]
    public async Task A_restore_that_dies_at_any_write_is_completed_by_calling_it_again(bool afterTheCall)
    {
        Env.TrackFlow();
        var (host, setup, snapshot) = await ArrangeAsync();
        var expected = await StorageStateAsync(Env.LocksTable);

        var completed = false;
        for (var i = 1; !completed; i++)
        {
            Assert.True(i < 500, "The restore never completed.");
            await WipeAsync();
            var dying = BackupHost();
            if (afterTheCall)
            {
                dying.Fake.CrashAfter(c => c.Kind == CallKind.Execute, i);
            }
            else
            {
                dying.Fake.CrashBefore(c => c.Kind == CallKind.Execute, i);
            }

            var crash = await Check.Capture(() => Backups(dying).RestoreAsync(snapshot.Id));
            Assert.True(crash is null or SimulatedCrashException, $"Restore that died at write {i}: {crash}");
            completed = crash is null;

            var restored = await Backups(BackupHost()).RestoreAsync(snapshot.Id);
            Check.Sequence([], restored.Integrity.Errors, $"BK-33: restore that died {(afterTheCall ? "after" : "before")} write {i}, called again; integrity errors.");
            CheckSameState(expected, await StorageStateAsync(Env.LocksTable), $"BK-33, BK-37: restore that died {(afterTheCall ? "after" : "before")} write {i}, called again");
        }

        var app = BackupHost();
        Check.Sequence(setup.Before, await Newsroom.StateAsync(app), "The records after the last restore.");
        await Newsroom.AssertSoundAsync(app, "After the last restore");
    }

    [StorageFact]
    [Trait("Rule", "BK-36")]
    public async Task The_history_of_migrations_is_restored_and_data_of_unknown_migrations_refused()
    {
        Env.TrackFlow();
        void WithMigration(IServiceCollection s) => s.AddNewsroom(Table).AddSingleton(new MigrationScript()).AddMigration<FirstMigration>();
        var host = BackupHost(stores: WithMigration);
        await Newsroom.ArrangeAsync(host, Time);
        Check.Sequence([FirstMigration.Name], await host.MigrateAsync(), "The migration runs.");

        // The lock of a migration that died long ago.
        await Raw.ExecuteAsync(Env.MigrationsTable, [new RowOperation(RowOperationKind.Upsert, "migrations", "lock", new Dictionary<string, object> { ["RenewedAt"] = Time.GetUtcNow().AddDays(-1) })]);
        await Env.SettleAsync();
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        await WipeAsync();

        var older = BackupHost();
        var refused = await Check.ThrowsAsync<RestoreIncompatibleException>(() => Backups(older).RestoreAsync(snapshot.Id), "BK-36: a restore by an app that does not know a migration of the snapshot.");
        Check.Contains(FirstMigration.Name, refused.Message, "The exception names the migration.");
        Check.Sequence([], await RawRowsAsync(), "BK-36: nothing was written.");

        var same = BackupHost(stores: WithMigration);
        await Backups(same).RestoreAsync(snapshot.Id);
        Check.Sequence([], await same.MigrateAsync(), "BK-36: the history is restored; a completed migration does not run again.");
        Check.Null(await Raw.GetRowAsync(Env.MigrationsTable, "migrations", "lock"), "BK-34: the lock of the migrations is not restored.");

        await WipeAsync();
        await Backups(older).RestoreAsync(snapshot.Id, new RestoreOptions { AllowNewerData = true });
        Assert.True((await RawRowsAsync()).Count > 0, "BK-36: with AllowNewerData the owner takes the risk.");
    }

    [StorageFact]
    [Trait("Rule", "BK-34")]
    public async Task Blobs_that_nothing_refers_to_are_not_restored()
    {
        Env.TrackFlow();
        var host = BackupHost();
        await Newsroom.ArrangeAsync(host, Time);
        var unattached = await host.UploadAsync("uploaded, not attached yet");
        Storage.WriteBlob(Env.OverflowContainer, "orphan-of-a-crashed-write", new BinaryData(new byte[] { 1, 2, 3 }));
        await Env.SettleAsync();
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        var expected = await StorageStateAsync(Env.LocksTable);
        expected[$"container {Env.OverflowContainer}"].RemoveAll(b => b.StartsWith("orphan", StringComparison.Ordinal));
        await WipeAsync();

        await Backups(host).RestoreAsync(snapshot.Id);

        CheckSameState(expected, await StorageStateAsync(Env.LocksTable), "BK-34: no row names the orphan, so nothing would ever delete it after a restore; it stays out");
        Check.Equal("uploaded, not attached yet", await BackupHost().Files.ReadTextAsync(unattached), "BK-7: a file that is tracked but not attached yet comes back.");
    }

    [StorageFact]
    [Trait("Rule", "BK-35")]
    public async Task A_lock_that_was_held_comes_back_free_with_tokens_beyond_any_given_out()
    {
        Env.TrackFlow();
        var host = BackupHost();
        await Newsroom.ArrangeAsync(host, Time);
        var held = await host.Locks.AcquireAsync("nightly");
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        await WipeAsync();

        var restored = await Backups(host).RestoreAsync(snapshot.Id, new RestoreOptions { FencingTokenJump = 500 });

        Check.Equal(1L, restored.LocksReleased, "BK-6: the holder of the snapshot means nothing after a restore.");
        var app = BackupHost();
        await using var handle = Check.NotNull(await app.Locks.TryAcquireAsync("nightly").WithinAsync("A restored lock is free at once."), "BK-6: the restored lock can be taken.");
        Check.Equal(held.FencingToken + 501, handle.FencingToken, "BK-34: tokens go on beyond those given out between the snapshot and the restore (SPEC L-7).");
    }

    [StorageFact]
    [Trait("Rule", "BK-15")]
    public async Task Included_tables_and_containers_come_back_with_every_type_and_value()
    {
        void Configure(BackupOptions o) => o.IncludeTable(Env.OtherTable).IncludeContainer("extra-container");
        var host = BackupHost(Configure);
        var columns = new Dictionary<string, object>
        {
            ["Text"] = "O'Brien & \"Söhne\" <😀>\r\n\t\\ \u2028 \0",
            ["Empty"] = "",
            ["Looks_like_a_date"] = "2026-01-01T00:00:00Z",
            ["Yes"] = true,
            ["No"] = false,
            ["IntMin"] = int.MinValue,
            ["IntMax"] = int.MaxValue,
            ["LongMin"] = long.MinValue,
            ["LongMax"] = long.MaxValue,
            ["LongAsInt"] = 5L,
            ["DoubleSmall"] = 1e-300,
            ["DoubleMax"] = double.MaxValue,
            ["DoubleNegative"] = -1.5e300,
            ["DoubleWhole"] = 3d,
            ["Third"] = 1d / 3,
            ["Guid"] = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff"),
            ["DateMin"] = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero),
            ["DateTicks"] = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddTicks(1234567),
            ["DateMax"] = DateTimeOffset.MaxValue,
            ["NoBytes"] = Array.Empty<byte>(),
            ["Bytes"] = new byte[] { 0, 255, 128, 10, 13 },
            ["Ümlaut_Column"] = "x",
        };
        await Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Upsert, "ä ö'ü \"p\"", "a|b%c&d=e+f 😀", columns)]);
        await Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Upsert, "", "", new Dictionary<string, object>())]);
        var big = new byte[300_000];
        new Random(3).NextBytes(big);
        Storage.WriteBlob("extra-container", "folder/big file (1).bin", new BinaryData(big));
        Storage.WriteBlob("extra-container", "empty", new BinaryData(Array.Empty<byte>()));
        var rows = await RowsOfAsync(Env.OtherTable);
        var snapshot = (await BackUpAsync(host)).Snapshot!;

        await WipeAsync();
        foreach (var row in await RawRowsAsync(Env.OtherTable))
        {
            await Raw.ExecuteAsync(Env.OtherTable, [new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: ETag.All)]);
        }

        Storage.DeleteBlob("extra-container", "folder/big file (1).bin");
        Storage.DeleteBlob("extra-container", "empty");
        var restored = await Backups(host).RestoreAsync(snapshot.Id);

        Check.Equal((2L, 2L), (restored.RowsRestored, restored.BlobsRestored), "Rows and blobs restored.");
        Check.Sequence(rows, await RowsOfAsync(Env.OtherTable), "BK-15: every column comes back with its type and value, and every key as it was.");
        var back = Check.NotNull((await Raw.GetRowAsync(Env.OtherTable, "ä ö'ü \"p\"", "a|b%c&d=e+f 😀"))?.Columns, "The row with all types.");
        foreach (var (name, value) in columns)
        {
            Check.Equal(value.GetType(), back[name].GetType(), $"Type of column {name}.");
            if (value is not byte[])
            {
                Check.Equal(value, back[name], $"Value of column {name}.");
            }
        }

        Check.Sequence(big, Storage.ReadBlob("extra-container", "folder/big file (1).bin")!.ToArray(), "BK-16: the content of an included blob.");
        Check.Equal(0, Storage.ReadBlob("extra-container", "empty")!.ToArray().Length, "An empty blob.");
    }

    [StorageFact]
    [Trait("Rule", "BK-38")]
    public async Task Indexes_that_did_not_fit_their_records_are_repaired_and_reported()
    {
        Env.TrackFlow();
        var (host, _, _) = await ArrangeAsync();

        // Behind the library's back, a record changes its category: its index rows no longer fit.
        var record = (await RawRowsAsync()).Single(r => r.Columns.GetValueOrDefault("Title") is "second" && r.Columns.ContainsKey("Category"));
        await Raw.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Upsert, record.PartitionKey, record.RowKey, new Dictionary<string, object>(record.Columns) { ["Category"] = "tech" })]);
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        Check.Equal(SnapshotConsistency.Consistent, snapshot.Consistency, "The capture cannot know that the storage was unsound.");
        await WipeAsync();

        var restored = await Backups(host).RestoreAsync(snapshot.Id);

        Assert.True(restored.Integrity.IndexRowsRepaired > 0, "BK-38: the restore compares every record with its index rows and repairs them.");
        var error = Assert.Single(restored.Integrity.Errors);
        Check.Contains("although the snapshot is consistent", error, "BK-38: in a consistent snapshot a repair in the partition of a record is an error to look at.");
        Assert.True(restored.Integrity.RecordsChecked >= 4, $"Records checked: {restored.Integrity.RecordsChecked}.");
        var app = BackupHost();
        Check.Sequence(["second"], (await app.Store<Article>().In("acme").Query().Where(x => x.Category == "tech").ToListAsync()).Select(x => x.Value.Title), "After the repair the index finds the record.");
        await Newsroom.AssertSoundAsync(app, "After a restore with repairs");
    }
}
