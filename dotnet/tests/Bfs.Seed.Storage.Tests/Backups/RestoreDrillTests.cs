using Azure.Storage.Blobs;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// The restore drill of BACKUP-DESIGN section 13, end to end: an app with records, indexes, unique claims, long texts in
/// blobs, files, counters and locks is backed up several times while it changes, old snapshots are pruned, everything is
/// lost, and an older snapshot is restored into the empty storage. Runs on the fakes and on Azurite.
/// </summary>
[Trait("Area", "Backups")]
public abstract class RestoreDrillTests(StorageEnvironment environment) : BackupTestBase(environment)
{
    private static readonly CounterKey Visits = new("visits", "acme");

    protected virtual Task CleanUpAsync() => Task.CompletedTask;

    // Three minutes: with a repository on a real server the drill takes real time, more so on a busy machine.
    [Fact(Timeout = 180_000)]
    [Trait("Rule", "BK-39")]
    public async Task A_pruned_repository_restores_an_older_snapshot_into_empty_storage()
    {
        Env.TrackFlow();
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            await DrillAsync();
        }
        finally
        {
            await CleanUpAsync();
        }
    }

    private async Task DrillAsync()
    {
        var host = BackupHost(options =>
        {
            options.Retention = new BackupRetention(KeepLast: 3);
            options.SweepGrace = TimeSpan.FromHours(1);
            options.SegmentRows = 4;
        });
        var backups = Backups(host);
        var setup = await Newsroom.ArrangeAsync(host, Time);
        await host.Counters.AddAsync(Visits, 5);
        long token;
        await using (var handle = await host.Locks.AcquireAsync("nightly"))
        {
            token = handle.FencingToken;
        }

        // First night.
        await Env.SettleAsync();
        var first = await BackUpAsync(host, "before");
        var firstSnapshot = Check.NotNull(first.Snapshot, "A backup that succeeded has a snapshot.");
        Check.Equal(SnapshotConsistency.Consistent, firstSnapshot.Consistency, "BK-10: nothing wrote during the capture.");
        Check.Equal(2, first.Statistics.Passes, "BK-10: two equal passes prove a consistent capture.");
        Check.Equal(firstSnapshot.Blobs, first.Statistics.BlobsCopied, "The first backup copies every blob.");
        Assert.True(firstSnapshot.Blobs == 12, $"The snapshot must hold the 10 files and the 2 long texts, it holds {firstSnapshot.Blobs} blobs.");

        // Second night: one unit of work changed records, texts and files.
        Time.Advance(TimeSpan.FromDays(1));
        await Newsroom.PublishAsync(host, setup);
        await host.Counters.AddAsync(Visits, 2);
        await Env.SettleAsync();
        var second = await BackUpAsync(host, "after");
        var secondSnapshot = Check.NotNull(second.Snapshot, "A backup that succeeded has a snapshot.");
        var expected = await StorageStateAsync(Env.LocksTable);
        Assert.True(second.Statistics.SegmentsReused > 0, $"BK-15: segments whose rows did not change are stored once, but the second backup reused none ({second.Statistics}).");
        Assert.True(second.Statistics.BlobsReused > 0, $"BK-16: blobs that did not change are stored once, but the second backup reused none ({second.Statistics}).");
        Assert.True(second.Statistics.BlobsCopied < secondSnapshot.Blobs, $"BK-16: only new blobs are copied, but {second.Statistics.BlobsCopied} of {secondSnapshot.Blobs} were.");

        // Third night: nothing changed.
        Time.Advance(TimeSpan.FromDays(1));
        var third = await BackUpAsync(host);
        Check.Equal((0, 0L, 0L), (third.Statistics.SegmentsWritten, third.Statistics.BlobsCopied, third.Statistics.BytesWritten), "BK-15: a backup of unchanged storage writes its manifest only.");

        // Fourth night.
        Time.Advance(TimeSpan.FromDays(1));
        await host.Store<Remark>().AddAsync(new Remark("acme", "c3", "3", "late"));
        await host.Counters.AddAsync(Visits, 10);
        await Env.SettleAsync();
        var fourth = await BackUpAsync(host);
        Check.Sequence(
            [fourth.Snapshot!.Id, third.Snapshot!.Id, secondSnapshot.Id, firstSnapshot.Id], (await backups.ListAsync()).Select(s => s.Id),
            "ListAsync gives the snapshots, newest first.");

        // Retention keeps three.
        Time.Advance(TimeSpan.FromHours(2));
        var preview = await backups.PruneAsync();
        Check.Equal((true, 4), (preview.DryRun, (await backups.ListAsync()).Count), "BK-28: a prune is a dry run unless asked otherwise, and deletes nothing.");
        var prune = await backups.PruneAsync(new PruneOptions(DryRun: false));
        Check.Sequence([firstSnapshot.Id], prune.RemovedSnapshots.Select(s => s.Id), "BK-21: with KeepLast = 3 the oldest of four snapshots goes.");
        Check.Equal((preview.ObjectsDeleted, preview.BytesDeleted), (prune.ObjectsDeleted, prune.BytesDeleted), "BK-28: the dry run tells what the prune deletes.");
        Assert.True(prune.ObjectsDeleted > 0, "BK-25: what only the removed snapshot needed is deleted: at least the files the unit of work dropped.");
        foreach (var snapshot in await backups.ListAsync())
        {
            var verified = await backups.VerifyAsync(snapshot.Id, VerifyDepth.Content);
            Check.Sequence([], verified.Problems, $"BK-25: after the prune, snapshot {snapshot.Id} still has every object it needs.");
        }

        Assert.False((await backups.VerifyAsync(firstSnapshot.Id)).IsRestorable, "The pruned snapshot is gone.");

        // The disaster, and the restore of the second night.
        await WipeAsync();
        var restored = await backups.RestoreAsync(secondSnapshot.Id);
        Check.Sequence([], restored.Warnings.Select(w => w.Message), "Warnings of the restore.");
        Check.Sequence([], restored.Integrity.Errors, "BK-38: a consistent snapshot needs no repair in the partitions of its records.");
        Check.Equal((secondSnapshot.Rows, secondSnapshot.Blobs, 0L), (restored.RowsRestored, restored.BlobsRestored, restored.OutboxRowsDropped), "Rows and blobs restored, and outbox rows dropped.");
        Check.Equal(SnapshotConsistency.Consistent, restored.Consistency, "The restore tells the consistency of its snapshot.");
        CheckSameState(expected, await StorageStateAsync(Env.LocksTable), "BK-37: after the restore the storage holds what it held when the snapshot was captured");

        // A new instance of the app works on what was restored.
        var app = BackupHost();
        Check.Sequence(setup.After, await Newsroom.StateAsync(app), "The records after the restore, as the app reads them.");
        await Newsroom.AssertSoundAsync(app, "After the restore");
        Check.Equal(7L, await app.Counters.GetAsync(Visits), "BK-4: the counter as it was when the snapshot was captured.");
        await Check.ThrowsAsync<UniqueConstraintException>(
            () => app.Store<Article>().AddAsync(new Article("other", "9") { Title = "x", Slug = "THIRD" }),
            "The claims of unique values were restored: the slug of the third article is taken.");
        await using (var handle = await app.Locks.AcquireAsync("nightly"))
        {
            Assert.True(handle.FencingToken > token + 999_999, $"BK-35: a restored lock is free and its tokens are beyond any given out before ({token}), but the next one is {handle.FencingToken}.");
        }

        var state = await backups.GetStateAsync();
        Check.Equal((secondSnapshot.Id, true), (state.Restore?.SnapshotId, state.Restore?.IsCompleted), "BK-32: the marker of the restore, completed.");
        Check.Equal(restored.RowsRestored, (await backups.RestoreAsync(secondSnapshot.Id)).RowsRestored, "BK-33: a restore that completed returns its result when it is called again.");
    }
}

public sealed class RestoreDrillTests_Fake() : RestoreDrillTests(new FakeEnvironment());

public sealed class RestoreDrillTests_FakeWithShortPages() : RestoreDrillTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

/// <summary>The source on Azurite, the repository in memory: streamed copies.</summary>
[Trait("Backend", "Azurite")]
public sealed class RestoreDrillTests_Azurite() : RestoreDrillTests(new AzuriteEnvironment());

/// <summary>Source and repository on Azurite: <see cref="AzureBlobBackupRepository"/> with copies within the service where it offers them.</summary>
[Trait("Backend", "Azurite")]
public sealed class RestoreDrillTests_AzuriteToBlobRepository() : RestoreDrillTests(new AzuriteEnvironment())
{
    private BlobContainerClient? container;

    protected override IBackupRepository CreateRepository()
    {
        container ??= ((AzuriteEnvironment)Env).Clients.Blobs.GetBlobContainerClient($"b{Guid.NewGuid():N}"[..24]);
        container.CreateIfNotExists();
        return new AzureBlobBackupRepository(container, "drill");
    }

    protected override async Task CleanUpAsync()
    {
        if (container is not null)
        {
            await container.DeleteIfExistsAsync();
        }
    }
}
