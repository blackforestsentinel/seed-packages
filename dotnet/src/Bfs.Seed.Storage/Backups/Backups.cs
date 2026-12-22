namespace Bfs.Seed.Storage;

/// <summary>
/// Backups of the whole storage to a repository, snapshots of the last backups, and restore. Registered by
/// <see cref="BackupExtensions.AddBackups"/>; needs an <see cref="IBackupRepository"/>. Every operation can be repeated after a
/// failure. See docs/BACKUP-DESIGN.md; its rules are numbered BK-n.
/// </summary>
public interface IBackups
{
    /// <summary>
    /// Captures a snapshot. Returns <see cref="BackupStatus.Busy"/> at once when another backup or prune holds the repository,
    /// <see cref="BackupStatus.Incomplete"/> when the time budget ended while blobs were copied (call again to continue), and
    /// <see cref="BackupStatus.Skipped"/> while a migration runs. A capture that did not converge is still written, as
    /// <see cref="SnapshotConsistency.Fuzzy"/>, with a warning in the result and in the log.
    /// </summary>
    Task<BackupResult> RunAsync(BackupRunOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>The snapshots of the repository, newest first.</summary>
    Task<IReadOnlyList<SnapshotInfo>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>One snapshot; null when it does not exist.</summary>
    Task<SnapshotInfo?> GetAsync(string snapshotId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes snapshots by <see cref="BackupOptions.Retention"/> and the objects no remaining snapshot needs. Deletes nothing
    /// unless <see cref="PruneOptions.DryRun"/> is false.
    /// </summary>
    /// <exception cref="BackupRepositoryException">a committed manifest is damaged; nothing was deleted</exception>
    Task<PruneResult> PruneAsync(PruneOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>Checks that a snapshot can be restored: that its objects exist with their sizes, or also that their content is intact.</summary>
    Task<VerifyResult> VerifyAsync(string snapshotId, VerifyDepth depth = VerifyDepth.Listing, CancellationToken cancellationToken = default);

    /// <summary>
    /// Restores a snapshot into the storage of this process, which must be empty, and verifies it. Continues an unfinished
    /// restore of the same snapshot; a finished one returns its stored result. Outbox rows are not restored, so no job is
    /// sent again (BK-35).
    /// </summary>
    /// <exception cref="RestoreTargetNotEmptyException">the target holds data; nothing was written</exception>
    /// <exception cref="RestoreInProgressException">a restore of a different snapshot than <paramref name="snapshotId"/> is unfinished; call again with the snapshot the exception names</exception>
    /// <exception cref="RestoreIncompatibleException">the snapshot holds migrations this app does not know</exception>
    /// <exception cref="RestoreVerificationException">the restored data differs from the snapshot, or cannot be made sound</exception>
    /// <exception cref="BackupRepositoryException">the snapshot does not exist or is damaged</exception>
    Task<RestoreResult> RestoreAsync(string snapshotId, RestoreOptions? options = null, CancellationToken cancellationToken = default);

    /// <summary>What the last runs did and whether a restore is unfinished, from <see cref="BackupOptions.StateTable"/>; reads no repository.</summary>
    Task<BackupState> GetStateAsync(CancellationToken cancellationToken = default);
}

/// <summary>Settings of backups.</summary>
public sealed class BackupOptions
{
    internal List<(string Name, bool IsVolatile)> Tables { get; } = [];

    internal List<string> Containers { get; } = [];

    internal List<string> Exclusions { get; } = ["azure-webjobs-*", "$*", "deploymentpackage", "AzureWebJobs*"];

    /// <summary>Names the storage this repository belongs to, e.g. "myapp-prod". A repository of another source is refused (BK-20).</summary>
    public string SourceId { get; set; } = "";

    /// <summary>Which snapshots <see cref="IBackups.PruneAsync"/> keeps.</summary>
    public BackupRetention Retention { get; set; } = new();

    /// <summary>The short write stop that makes a capture converge under load.</summary>
    public BackupQuiesce Quiesce { get; set; } = new();

    /// <summary>Table in the storage of the app for the outcome of runs, the restore marker and the write stop. Not part of a snapshot.</summary>
    public string StateTable { get; set; } = "sentinelbackups";

    /// <summary>Capture passes before a snapshot is written as <see cref="SnapshotConsistency.Fuzzy"/>; at least 2.</summary>
    public int MaxCapturePasses { get; set; } = 4;

    /// <summary>Blob copies at a time. Tables are read one after the other.</summary>
    public int MaxParallelism { get; set; } = 4;

    /// <summary>
    /// Objects no snapshot names are swept only when they are older than this; longer than any run, and than all runs together
    /// that a snapshot takes under a <see cref="BackupRunOptions.TimeBudget"/>. Until the first snapshot exists, what was copied
    /// is kept in any case, at most for <see cref="BackupRetention.MaxAge"/> (BK-70).
    /// </summary>
    public TimeSpan SweepGrace { get; set; } = TimeSpan.FromHours(48);

    /// <summary>What a run does about tables and containers that are neither in scope nor excluded.</summary>
    public UnlistedPolicy Unlisted { get; set; } = UnlistedPolicy.Warn;

    /// <summary>Average rows per segment. Changing it only costs the sharing of segments with older snapshots.</summary>
    public int SegmentRows { get; set; } = 4096;

    /// <summary>How long the repository lock is held without renewal; a crashed run blocks others at most this long.</summary>
    public TimeSpan RepositoryLockLease { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>Attempts per repository call, the first included (BK-42).</summary>
    public int RepositoryAttempts { get; set; } = 5;

    /// <summary>Wait before the second attempt of a repository call; it doubles with every further one.</summary>
    public TimeSpan RepositoryRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Adds a table that no store is registered for. Volatile: captured once and not waited for (counters, logs).</summary>
    public BackupOptions IncludeTable(string table, bool isVolatile = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(table);
        Tables.Add((table, isVolatile));
        return this;
    }

    /// <summary>Adds a blob container besides the library's.</summary>
    public BackupOptions IncludeContainer(string container)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(container);
        Containers.Add(container);
        return this;
    }

    /// <summary>Leaves a table or container out of the report of unlisted ones; a trailing * matches any rest.</summary>
    public BackupOptions Exclude(string tableOrContainer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableOrContainer);
        Exclusions.Add(tableOrContainer);
        return this;
    }
}

/// <summary>Which snapshots are kept (BK-21 to BK-23).</summary>
/// <param name="KeepLast">The newest so many snapshots stay.</param>
/// <param name="MaxAge">A snapshot older than this is removed whatever <paramref name="KeepLast"/> says: the cap a deletion promise needs. Null: no cap.</param>
/// <param name="KeepNewestBeyondMaxAge">
/// True: the newest snapshot and the newest consistent one survive <paramref name="MaxAge"/> with the warning
/// <see cref="BackupWarningCode.RetentionExceeded"/>, because when backups stopped working they are the only restorable
/// states. False: the cap is absolute, also when no snapshot is left then.
/// </param>
public sealed record BackupRetention(int KeepLast = 14, TimeSpan? MaxAge = null, bool KeepNewestBeyondMaxAge = true);

/// <summary>When writes are stopped for a capture.</summary>
public enum BackupQuiesceMode
{
    /// <summary>Never; the capture is repeated until it converges or is written as fuzzy.</summary>
    Off,

    /// <summary>Only after two passes differed: no stop at all on a quiet night.</summary>
    WhenNeeded,

    /// <summary>For every capture.</summary>
    Always,
}

/// <summary>
/// The write stop (BK-49 to BK-53). While it lasts, writes of every app instance that registered backups wait; reads go on,
/// and so do locks and counters. It ends when the capture is done and at the latest after <see cref="MaxDuration"/>.
/// </summary>
public sealed class BackupQuiesce
{
    /// <summary>When writes are stopped.</summary>
    public BackupQuiesceMode Mode { get; set; } = BackupQuiesceMode.WhenNeeded;

    /// <summary>The longest time writes wait. A capture that needs longer goes on without the stop.</summary>
    public TimeSpan MaxDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long before the stop it is announced. Instances look for an announcement at most every half of this, so a write
    /// must not take longer than the other half.
    /// </summary>
    public TimeSpan Notice { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Options of one run.</summary>
public sealed record BackupRunOptions
{
    /// <summary>Stop copying blobs after this long and return <see cref="BackupStatus.Incomplete"/>; null: no limit.</summary>
    public TimeSpan? TimeBudget { get; init; }

    /// <summary>Free text kept in the manifest, e.g. "before migration 2026-12-19-x".</summary>
    public string? Label { get; init; }
}

/// <summary>How a run ended.</summary>
public enum BackupStatus
{
    /// <summary>Done, nothing to report.</summary>
    Succeeded,

    /// <summary>Done; see the warnings.</summary>
    SucceededWithWarnings,

    /// <summary>The time budget ended before a snapshot could be written; the next run continues.</summary>
    Incomplete,

    /// <summary>Another backup or prune holds the repository.</summary>
    Busy,

    /// <summary>A migration runs; no snapshot was written.</summary>
    Skipped,
}

/// <summary>What a snapshot guarantees (BK-12, BK-14).</summary>
public enum SnapshotConsistency
{
    /// <summary>The state of the source at one instant.</summary>
    Consistent,

    /// <summary>Each row is a committed state from within the capture window, nothing more. Restoring repairs what it can.</summary>
    Fuzzy,
}

/// <summary>How deep <see cref="IBackups.VerifyAsync"/> looks.</summary>
public enum VerifyDepth
{
    /// <summary>Every object exists with its size.</summary>
    Listing,

    /// <summary>Every object is read: segments must have the content their name promises, blobs their length.</summary>
    Content,
}

/// <summary>What a run does about tables and containers nobody listed.</summary>
public enum UnlistedPolicy
{
    /// <summary>Nothing.</summary>
    Ignore,

    /// <summary>A warning per name.</summary>
    Warn,

    /// <summary>The run fails before it captures anything.</summary>
    Fail,
}

/// <summary>Kinds of warnings.</summary>
public enum BackupWarningCode
{
    /// <summary>The capture did not converge; the snapshot is fuzzy.</summary>
    Fuzzy,

    /// <summary>The capture did not fit into the write stop and went on without it.</summary>
    QuiesceWindowExceeded,

    /// <summary>A table or container exists that is neither in scope nor excluded.</summary>
    Unlisted,

    /// <summary>A table or container in scope does not exist.</summary>
    Missing,

    /// <summary>A snapshot names an object that is missing or has another size.</summary>
    Damaged,

    /// <summary>A blob a captured row names could not be captured.</summary>
    MissingBlob,

    /// <summary>A blob kept changing while it was copied.</summary>
    BlobChanged,

    /// <summary>A snapshot older than <see cref="BackupRetention.MaxAge"/> was kept because it is the newest.</summary>
    RetentionExceeded,

    /// <summary>A manifest that was never completed; it is not a snapshot.</summary>
    IncompleteManifest,

    /// <summary>An object could not be deleted or its age is unknown; it stays.</summary>
    NotSwept,

    /// <summary>The restore repaired or dropped something; see the message.</summary>
    Restore,

    /// <summary>
    /// An earlier attempt of the restore died while it compared a store with its index rows. What it had repaired there is
    /// not in the counts of <see cref="IntegrityReport"/>; the store is sound all the same (BK-66).
    /// </summary>
    RestoreInterrupted,

    /// <summary>A container in scope holds blobs of a kind that is not backed up; the message tells how many (BK-69).</summary>
    BlobsLeftOut,
}

/// <summary>Something a person should know about a run.</summary>
/// <param name="Code">The kind.</param>
/// <param name="Message">What happened, without record content.</param>
/// <param name="Subject">The table, container, snapshot or object concerned.</param>
public sealed record BackupWarning(BackupWarningCode Code, string Message, string? Subject = null);

/// <summary>Numbers of a backup run.</summary>
/// <param name="Passes">Capture passes over the stable tables.</param>
/// <param name="RowsRead">Rows read in all passes.</param>
/// <param name="SegmentsWritten">Segments this run stored.</param>
/// <param name="SegmentsReused">Segments of the snapshot that were in the repository already.</param>
/// <param name="BlobsCopied">Blobs this run stored.</param>
/// <param name="BlobsCopiedByService">Of those, copied by the repository's service without passing through the app.</param>
/// <param name="BlobsReused">Blobs of the snapshot that were in the repository already.</param>
/// <param name="BytesWritten">Bytes this run stored, as the repository holds them.</param>
/// <param name="Quiesced">The snapshot was captured while writes were stopped.</param>
/// <param name="WriteStop">How long writes were stopped.</param>
/// <param name="Duration">How long the run took.</param>
public sealed record BackupStatistics(
    int Passes, long RowsRead, int SegmentsWritten, int SegmentsReused, long BlobsCopied, long BlobsCopiedByService, long BlobsReused, long BytesWritten,
    bool Quiesced, TimeSpan WriteStop, TimeSpan Duration);

/// <summary>What <see cref="IBackups.RunAsync"/> did.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Snapshot">Null unless a snapshot was written.</param>
/// <param name="Warnings">Also in the log.</param>
/// <param name="Statistics">Numbers.</param>
public sealed record BackupResult(BackupStatus Status, SnapshotInfo? Snapshot, IReadOnlyList<BackupWarning> Warnings, BackupStatistics Statistics);

/// <summary>A table or container of a snapshot.</summary>
/// <param name="Name">Its name as the app declares it (SPEC S-2); a restore goes by it (BK-59).</param>
/// <param name="IsContainer">False: a table.</param>
/// <param name="Role">What the library uses it for: Store, Files, Locks, Counters, Migrations, FailedJobs, Overflow, Raw or Included.</param>
/// <param name="IsVolatile">Captured once and not waited for (BK-4).</param>
/// <param name="IsMissing">It did not exist in the source.</param>
/// <param name="Count">Rows or blobs.</param>
/// <param name="Bytes">Bytes of the blobs; for a table, of its segments in the repository.</param>
public sealed record SnapshotItem(string Name, bool IsContainer, string Role, bool IsVolatile, bool IsMissing, long Count, long Bytes)
{
    /// <summary>Its name in the storage account when it was captured: <see cref="Name"/> with the NamePrefix and NameSuffix of then (BK-58).</summary>
    public string StorageName { get => field ?? Name; init; }
}

/// <summary>A restorable state of the source.</summary>
/// <param name="Id">Orders by time.</param>
/// <param name="CapturedAt">The instant the snapshot shows: the start of its last pass.</param>
/// <param name="Consistency">What it guarantees.</param>
/// <param name="Passes">Capture passes it took.</param>
/// <param name="Quiesced">Captured while writes were stopped.</param>
/// <param name="Rows">Rows of all tables.</param>
/// <param name="Blobs">Blobs of all containers.</param>
/// <param name="BlobBytes">Their bytes.</param>
/// <param name="Label">From <see cref="BackupRunOptions.Label"/>.</param>
/// <param name="Items">Tables and containers.</param>
/// <param name="Warnings">The warnings of its run.</param>
public sealed record SnapshotInfo(
    string Id, DateTimeOffset CapturedAt, SnapshotConsistency Consistency, int Passes, bool Quiesced, long Rows, long Blobs, long BlobBytes, string? Label,
    IReadOnlyList<SnapshotItem> Items, IReadOnlyList<string> Warnings);

/// <summary>Options of <see cref="IBackups.PruneAsync"/>.</summary>
/// <param name="DryRun">True: nothing is deleted, the result says what would be (BK-25).</param>
public sealed record PruneOptions(bool DryRun = true);

/// <summary>What a prune removed, or would remove.</summary>
/// <param name="Status">Busy when another backup or prune holds the repository.</param>
/// <param name="DryRun">Nothing was deleted.</param>
/// <param name="RemovedSnapshots">Snapshots removed by retention.</param>
/// <param name="ObjectsDeleted">Objects no remaining snapshot names.</param>
/// <param name="BytesDeleted">Their bytes.</param>
/// <param name="ObjectsKept">Objects no snapshot names that stay for now: younger than the grace period, of unknown age, or copied for a first snapshot that is not complete yet (BK-70).</param>
/// <param name="Warnings">Also in the log.</param>
public sealed record PruneResult(
    BackupStatus Status, bool DryRun, IReadOnlyList<SnapshotInfo> RemovedSnapshots, long ObjectsDeleted, long BytesDeleted, long ObjectsKept,
    IReadOnlyList<BackupWarning> Warnings);

/// <summary>What <see cref="IBackups.VerifyAsync"/> found.</summary>
/// <param name="SnapshotId">The snapshot.</param>
/// <param name="Depth">How deep it looked.</param>
/// <param name="IsRestorable">No problem was found.</param>
/// <param name="ObjectsChecked">Segments and blobs looked at.</param>
/// <param name="Problems">One line per object that is missing or wrong.</param>
public sealed record VerifyResult(string SnapshotId, VerifyDepth Depth, bool IsRestorable, long ObjectsChecked, IReadOnlyList<string> Problems);

/// <summary>Options of <see cref="IBackups.RestoreAsync"/>.</summary>
public sealed record RestoreOptions
{
    /// <summary>Added to every fencing token (SPEC L-7), so that a token given out after the snapshot is not given out again.</summary>
    public long FencingTokenJump { get; init; } = 1_000_000;

    /// <summary>
    /// Added to the value of every sequence (SPEC R-2), so that a value handed out after the snapshot is not handed out again;
    /// the values in between are a gap. 0: sequences go on where the snapshot saw them, beyond every value a restored record uses (BK-63).
    /// </summary>
    public long SequenceJump { get; init; }

    /// <summary>Accept a snapshot with completed migrations this app does not know.</summary>
    public bool AllowNewerData { get; init; }
}

/// <summary>What the check of the library's invariants after a restore found (BK-38).</summary>
/// <param name="RecordsChecked">Records of registered stores that were read.</param>
/// <param name="IndexRowsRepaired">
/// Index rows in the partitions of records that were added or removed, over all attempts of the restore. Too low if the
/// result has a warning <see cref="BackupWarningCode.RestoreInterrupted"/>.
/// </param>
/// <param name="OtherRowsRepaired">Claims of unique values and newest-first rows that were added or removed, counted likewise; a crash leaves such rows too.</param>
/// <param name="Errors">What must not happen: differences a consistent snapshot cannot have, and references to blobs that are missing.</param>
public sealed record IntegrityReport(long RecordsChecked, long IndexRowsRepaired, long OtherRowsRepaired, IReadOnlyList<string> Errors);

/// <summary>What a restore did.</summary>
/// <param name="SnapshotId">The snapshot.</param>
/// <param name="Consistency">What it guaranteed.</param>
/// <param name="RowsRestored">Rows written.</param>
/// <param name="BlobsRestored">Blobs in place.</param>
/// <param name="OutboxRowsDropped">
/// Jobs that were committed but not sent at the time of the snapshot, in outbox rows and in large units of work that
/// were not applied yet; they are not sent (BK-35).
/// </param>
/// <param name="LocksReleased">Lock rows restored without their holder.</param>
/// <param name="Integrity">The check of the invariants.</param>
/// <param name="Duration">Of this call; the measured part of the recovery time.</param>
/// <param name="Warnings">Also in the log.</param>
public sealed record RestoreResult(
    string SnapshotId, SnapshotConsistency Consistency, long RowsRestored, long BlobsRestored, long OutboxRowsDropped, long LocksReleased,
    IntegrityReport Integrity, TimeSpan Duration, IReadOnlyList<BackupWarning> Warnings);

/// <summary>How an operation ended, as recorded in the state table (BK-44).</summary>
/// <param name="At">When it ended.</param>
/// <param name="Status">A <see cref="BackupStatus"/>, "Restored", "Verified" or "Failed".</param>
/// <param name="SnapshotId">The snapshot concerned, if any.</param>
/// <param name="Duration">How long it took.</param>
/// <param name="Summary">Counts and the first warnings; no record content.</param>
public sealed record BackupOutcome(DateTimeOffset At, string Status, string? SnapshotId, TimeSpan Duration, string Summary);

/// <summary>The restore marker (BK-32).</summary>
/// <param name="SnapshotId">The snapshot.</param>
/// <param name="IsCompleted">False: the storage is half restored; call <see cref="IBackups.RestoreAsync"/> again.</param>
/// <param name="StartedAt">When the restore began.</param>
/// <param name="CompletedAt">When it was done.</param>
public sealed record RestoreMarker(string SnapshotId, bool IsCompleted, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt);

/// <summary>What <see cref="IBackups.GetStateAsync"/> returns: the signals for alerts (BK-45).</summary>
/// <param name="LastBackup">The last backup run.</param>
/// <param name="LastPrune">The last prune that was not a dry run.</param>
/// <param name="LastRestore">The last restore.</param>
/// <param name="NewestSnapshotId">The snapshot the last successful backup wrote.</param>
/// <param name="NewestConsistentSnapshotAt">When the newest consistent snapshot was captured; alert when it is older than a day and some hours.</param>
/// <param name="Restore">The marker of the last restore into this storage.</param>
public sealed record BackupState(
    BackupOutcome? LastBackup, BackupOutcome? LastPrune, BackupOutcome? LastRestore, string? NewestSnapshotId, DateTimeOffset? NewestConsistentSnapshotAt,
    RestoreMarker? Restore);

/// <summary>The repository cannot be used as asked: it belongs to another source, has an unknown format, a snapshot is missing or damaged, or its lock was lost.</summary>
public sealed class BackupRepositoryException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>The restore target holds data; nothing was written.</summary>
public sealed class RestoreTargetNotEmptyException(string item) : Exception($"{item} is not empty. A snapshot is restored into empty storage only.")
{
    /// <summary>The table or container that holds data.</summary>
    public string Item { get; } = item;
}

/// <summary>
/// A restore is unfinished in this storage and it is not the snapshot that was asked for (BK-33). <see cref="SnapshotId"/> is the
/// unfinished one: call <c>RestoreAsync</c> with it to finish it; only then can another snapshot be restored.
/// </summary>
public sealed class RestoreInProgressException(string snapshotId) : Exception($"The restore of snapshot {snapshotId} is unfinished; call RestoreAsync with it again.")
{
    /// <summary>The snapshot whose restore is unfinished (not the one that was asked for).</summary>
    public string SnapshotId { get; } = snapshotId;
}

/// <summary>The snapshot holds data newer than this app.</summary>
public sealed class RestoreIncompatibleException(string message) : Exception(message);

/// <summary>The restored data differs from the snapshot or cannot be made sound. The marker stays unfinished; call RestoreAsync again after the cause is removed.</summary>
public sealed class RestoreVerificationException(IReadOnlyList<string> problems)
    : Exception($"The restore could not be verified: {string.Join(" | ", problems.Take(5))}{(problems.Count > 5 ? $" (and {problems.Count - 5} more)" : "")}")
{
    /// <summary>One line per difference.</summary>
    public IReadOnlyList<string> Problems { get; } = problems;
}
