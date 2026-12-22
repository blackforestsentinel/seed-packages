using System.Text.Json;
using Azure;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The ports as the app registered them, before <see cref="BackupExtensions.AddBackups"/> put the write stop in front.</summary>
internal sealed record InnerPorts(IStorageBackend Backend, IFileBackend Files);

/// <summary>An announced write stop (BK-49): writes wait from <see cref="From"/> until <see cref="Until"/> or until the row is gone.</summary>
internal sealed record GateState(DateTimeOffset From, DateTimeOffset Until, string RunId);

/// <summary>The marker of a restore with its progress (BK-32).</summary>
/// <param name="SnapshotId">The snapshot.</param>
/// <param name="IsCompleted">False: the storage is half restored.</param>
/// <param name="StartedAt">When the restore began.</param>
/// <param name="CompletedAt">When it was done.</param>
/// <param name="Checkpoint">The table and segment at which the writing of rows goes on (BK-33).</param>
/// <param name="Report">The result of the completed restore.</param>
/// <param name="Progress">A <see cref="RestoreProgress"/> once blobs and rows were compared with the snapshot; null before (BK-66).</param>
internal sealed record RestoreMarkerRow(string SnapshotId, bool IsCompleted, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt, string? Checkpoint, string? Report, string? Progress = null);

/// <summary>
/// What a restore knows from the moment on at which the storage equalled the snapshot (BK-66): the counts of that
/// comparison, which is not made again because the steps behind it change the storage, and how far these steps came.
/// </summary>
/// <param name="Rows">Rows that were compared.</param>
/// <param name="Blobs">Blobs that were compared.</param>
/// <param name="OutboxDropped">Outbox rows of the snapshot that were not restored (BK-35).</param>
/// <param name="LocksReleased">Lock rows restored without their holder.</param>
/// <param name="Errors">Errors of the comparison that do not fail a restore.</param>
/// <param name="Stores">The comparison of the stores with their index rows (BK-38), by store.</param>
internal sealed record RestoreProgress(long Rows, long Blobs, long OutboxDropped, long LocksReleased, IReadOnlyList<string> Errors, IReadOnlyDictionary<string, StoreRepairs> Stores);

/// <summary>What the attempts of a restore repaired in one store (BK-38), as far as they could note it.</summary>
/// <param name="InRecordPartitions">Index rows written or removed in the partitions of records.</param>
/// <param name="InReservedPartitions">Claims, newest-first rows and other rows written or removed in reserved partitions.</param>
/// <param name="IsOpen">An attempt began to compare the store and has not noted the end.</param>
/// <param name="WasInterrupted">An attempt died or failed while it compared the store: what it repaired is not in the counts.</param>
internal sealed record StoreRepairs(long InRecordPartitions, long InReservedPartitions, bool IsOpen, bool WasInterrupted);

/// <summary>
/// The rows of <see cref="BackupOptions.StateTable"/>: outcomes of the last runs (BK-44), the restore marker and the write
/// stop. They share a partition. The table is in the storage of the app and not part of a snapshot.
/// </summary>
/// <param name="backend">The backend under the names of the storage account.</param>
/// <param name="table">The table in the storage account (BK-61).</param>
internal sealed class BackupStateStore(IStorageBackend backend, string table)
{
    public const string Backup = "last-backup";
    public const string Prune = "last-prune";
    public const string Restore = "last-restore";

    private const string Partition = "backup";
    private const string GateRow = "gate";
    private const string MarkerRow = "restore";
    private const string NewestRow = "newest";
    private const int MaxText = 30_000;

    /// <summary>The table in the storage account: the declared one with NamePrefix and NameSuffix, like the tables of the library (BK-61).</summary>
    public string Table => table;

    public static string TableOf(StorageLayout names, BackupOptions options) => names.LibraryTable(options.StateTable, "BackupOptions.StateTable");

    /// <summary>Never throws: the outcome of the operation must not depend on its record.</summary>
    public Task RecordAsync(string row, BackupOutcome outcome) => Quietly.RunAsync(() => UpsertAsync(row, new()
    {
        ["At"] = outcome.At,
        ["Status"] = outcome.Status,
        ["SnapshotId"] = outcome.SnapshotId ?? "",
        ["Duration"] = outcome.Duration.Ticks,
        ["Summary"] = Shorten(outcome.Summary),
    }, CancellationToken.None));

    public Task RecordNewestAsync(string snapshotId, DateTimeOffset? consistentAt) => Quietly.RunAsync(async () =>
    {
        var columns = new Dictionary<string, object> { ["SnapshotId"] = snapshotId };
        var known = consistentAt ?? (await backend.GetRowAsync(Table, Partition, NewestRow))?.Columns.GetValueOrDefault("ConsistentAt") as DateTimeOffset?;
        if (known is { } time)
            columns["ConsistentAt"] = time;
        await UpsertAsync(NewestRow, columns, CancellationToken.None);
    });

    public async Task<BackupState> ReadAsync(CancellationToken cancellationToken)
    {
        var rows = new Dictionary<string, TableRow>(StringComparer.Ordinal);
        var filter = new TableFilter.Compare("PartitionKey", CompareOperator.Equal, Partition);
        string? continuation = null;
        do
        {
            var page = await backend.QueryRowsAsync(Table, filter, 1000, continuation, cancellationToken);
            foreach (var row in page.Rows)
                rows[row.RowKey] = row;
            continuation = page.Continuation;
        }
        while (continuation is not null);

        var newest = rows.GetValueOrDefault(NewestRow);
        return new BackupState(
            Outcome(rows.GetValueOrDefault(Backup)), Outcome(rows.GetValueOrDefault(Prune)), Outcome(rows.GetValueOrDefault(Restore)),
            newest?.Columns.GetValueOrDefault("SnapshotId") as string, newest?.Columns.GetValueOrDefault("ConsistentAt") as DateTimeOffset?,
            ToMarker(rows.GetValueOrDefault(MarkerRow)) is { } marker ? new RestoreMarker(marker.SnapshotId, marker.IsCompleted, marker.StartedAt, marker.CompletedAt) : null);
    }

    public async Task<RestoreMarkerRow?> GetMarkerAsync(CancellationToken cancellationToken) =>
        ToMarker(await backend.GetRowAsync(Table, Partition, MarkerRow, cancellationToken));

    public Task WriteMarkerAsync(RestoreMarkerRow marker, CancellationToken cancellationToken)
    {
        var columns = new Dictionary<string, object>
        {
            ["SnapshotId"] = marker.SnapshotId,
            ["State"] = marker.IsCompleted ? "Restored" : "Restoring",
            ["StartedAt"] = marker.StartedAt,
        };
        if (marker.CompletedAt is { } completedAt)
            columns["CompletedAt"] = completedAt;
        if (marker.Checkpoint is not null)
            columns["Checkpoint"] = marker.Checkpoint;
        if (marker.Report is not null)
            columns["Report"] = marker.Report;
        if (marker.Progress is not null)
            columns["Progress"] = marker.Progress;
        return UpsertAsync(MarkerRow, columns, cancellationToken);
    }

    public async Task<GateState?> ReadGateAsync(CancellationToken cancellationToken) =>
        await backend.GetRowAsync(Table, Partition, GateRow, cancellationToken) is { } row
        && row.Columns.GetValueOrDefault("From") is DateTimeOffset from && row.Columns.GetValueOrDefault("Until") is DateTimeOffset until
            ? new GateState(from, until, row.Columns.GetValueOrDefault("RunId") as string ?? "")
            : null;

    public Task AnnounceGateAsync(GateState gate, CancellationToken cancellationToken) =>
        UpsertAsync(GateRow, new() { ["From"] = gate.From, ["Until"] = gate.Until, ["RunId"] = gate.RunId }, cancellationToken);

    /// <summary>Removes the gate of this run; one of a later run stays.</summary>
    public async Task ClearGateAsync(string runId)
    {
        if (await backend.GetRowAsync(Table, Partition, GateRow) is not { } row || row.Columns.GetValueOrDefault("RunId") as string != runId)
            return;
        try
        {
            await backend.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Delete, Partition, GateRow, IfMatch: row.ETag)]);
        }
        catch (RowOperationException)
        {
            // Gone or replaced meanwhile.
        }
    }

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, ManifestFile.Json);

    public static T? FromJson<T>(string? text) where T : class
    {
        try
        {
            return text is null ? null : JsonSerializer.Deserialize<T>(text, ManifestFile.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private Task<IReadOnlyList<ETag>> UpsertAsync(string rowKey, Dictionary<string, object> columns, CancellationToken cancellationToken) =>
        backend.ExecuteAsync(Table, [new RowOperation(RowOperationKind.Upsert, Partition, rowKey, columns)], cancellationToken);

    private static string Shorten(string text) => text.Length <= MaxText ? text : text[..MaxText];

    private static BackupOutcome? Outcome(TableRow? row) => row is null || row.Columns.GetValueOrDefault("At") is not DateTimeOffset at
        ? null
        : new BackupOutcome(
            at, row.Columns.GetValueOrDefault("Status") as string ?? "", row.Columns.GetValueOrDefault("SnapshotId") is string { Length: > 0 } id ? id : null,
            TimeSpan.FromTicks(row.Columns.GetValueOrDefault("Duration") as long? ?? 0), row.Columns.GetValueOrDefault("Summary") as string ?? "");

    private static RestoreMarkerRow? ToMarker(TableRow? row) =>
        row is null || row.Columns.GetValueOrDefault("SnapshotId") is not string id || row.Columns.GetValueOrDefault("StartedAt") is not DateTimeOffset startedAt
            ? null
            : new RestoreMarkerRow(
                id, row.Columns.GetValueOrDefault("State") as string == "Restored", startedAt, row.Columns.GetValueOrDefault("CompletedAt") as DateTimeOffset?,
                row.Columns.GetValueOrDefault("Checkpoint") as string, row.Columns.GetValueOrDefault("Report") as string, row.Columns.GetValueOrDefault("Progress") as string);
}

/// <summary>
/// The write stop as every app instance sees it (BK-49 to BK-52). An instance looks for an announcement at most every half
/// notice period, and only when it is about to write. While the stop lasts, writes wait: until it is withdrawn, which a
/// waiting instance checks every second, and at the latest until its end, whatever happened to the run that announced it.
/// Errors while looking count as "no stop": the capture proves its consistency itself (BK-10), the stop only helps it.
/// </summary>
internal sealed class BackupGate
{
    private static readonly TimeSpan PollWhileWaiting = TimeSpan.FromSeconds(1);

    private readonly BackupStateStore state;
    private readonly BackupOptions options;
    private readonly TimeProvider time;
    private readonly HashSet<string> exempt;
    private readonly SemaphoreSlim refreshing = new(1);
    private GateState? current;
    private DateTimeOffset readAt = DateTimeOffset.MinValue;
    private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public BackupGate(InnerPorts ports, IOptions<BackupOptions> options, IOptions<SentinelStorageOptions> storage, TimeProvider time, StoreRegistry registry, JobRegistry jobs)
    {
        this.options = options.Value;
        this.time = time;
        // The gate sits below the names of the storage account (SPEC S-2): it sees and compares those (BK-58).
        var names = StorageLayout.Create(storage.Value, registry, jobs);
        state = new BackupStateStore(ports.Backend, BackupStateStore.TableOf(names, this.options));

        // Volatile tables do not take part in the capture's comparison (BK-4), and locks must stay renewable.
        exempt = new(StringComparer.OrdinalIgnoreCase) { state.Table, names.Table(storage.Value.LocksTable), names.Table(storage.Value.CountersTable) };
        exempt.UnionWith(this.options.Tables.Where(t => t.IsVolatile).Select(t => names.Table(t.Name)));
    }

    /// <summary>Returns when a write to the table or container may go on.</summary>
    public async ValueTask WaitAsync(string target, CancellationToken cancellationToken)
    {
        if (options.Quiesce.Mode == BackupQuiesceMode.Off || exempt.Contains(target))
            return;

        for (var force = false; ; force = true)
        {
            var gate = await CurrentAsync(force, cancellationToken);
            var now = time.GetUtcNow();
            if (gate is null || now < gate.From || now >= gate.Until)
                return;

            var remaining = gate.Until - now;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await Task.WhenAny(Task.Delay(remaining < PollWhileWaiting ? remaining : PollWhileWaiting, time, stop.Token), Volatile.Read(ref changed).Task);
            await stop.CancelAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>What the run in this process announced or withdrew; wakes the writes that wait here.</summary>
    public void Set(GateState? gate)
    {
        current = gate;
        readAt = time.GetUtcNow();
        Interlocked.Exchange(ref changed, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    }

    private async Task<GateState?> CurrentAsync(bool force, CancellationToken cancellationToken)
    {
        if (!force && time.GetUtcNow() - readAt < options.Quiesce.Notice / 2)
            return current;

        await refreshing.WaitAsync(cancellationToken);
        try
        {
            if (force || time.GetUtcNow() - readAt >= options.Quiesce.Notice / 2)
            {
                try
                {
                    current = await state.ReadGateAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    current = null;
                }

                readAt = time.GetUtcNow();
            }

            return current;
        }
        finally
        {
            refreshing.Release();
        }
    }
}

/// <summary><see cref="IStorageBackend"/> with the write stop in front of every write.</summary>
internal sealed class GatedStorageBackend(IStorageBackend inner, BackupGate gate) : IStorageBackend
{
    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
        inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken);

    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken);

    public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        inner.GetColumnsAsync(table, partitionKey, rowKey, columns, cancellationToken);

    public Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        inner.QueryColumnsAsync(table, filter, columns, maxRows, continuation, cancellationToken);

    public async Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(table, cancellationToken);
        return await inner.ExecuteAsync(table, operations, cancellationToken);
    }

    public async Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(container, cancellationToken);
        await inner.WriteBlobAsync(container, name, content, cancellationToken);
    }

    public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        inner.ReadBlobAsync(container, name, cancellationToken);

    public async Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(container, cancellationToken);
        return await inner.DeleteBlobAsync(container, name, cancellationToken);
    }

    // Probes change nothing, so they do not wait for the write stop.
    public Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) => inner.ProbeTableAsync(table, write, cancellationToken);

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) => inner.ProbeContainerAsync(container, write, cancellationToken);
}

/// <summary><see cref="IFileBackend"/> with the write stop in front of uploads and deletes. Uploads by signed link cannot be stopped.</summary>
internal sealed class GatedFileBackend(IFileBackend inner, BackupGate gate) : IFileBackend
{
    public async Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(container, cancellationToken);
        return await inner.UploadAsync(container, name, content, contentType, cancellationToken);
    }

    public async Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(container, cancellationToken);
        return await inner.ReplaceAsync(container, name, content, contentType, cancellationToken);
    }

    public Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, ETag? version, CancellationToken cancellationToken = default) =>
        inner.ReadPartAsync(container, name, offset, count, version, cancellationToken);

    public Task<Uri> CreateFileUrlAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken = default) =>
        inner.CreateFileUrlAsync(container, name, expiresAt, windowStart, cancellationToken);

    public Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default) =>
        inner.GetSizeAsync(container, name, cancellationToken);

    public Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default) =>
        inner.ReadRangeAsync(container, name, offset, count, cancellationToken);

    public async Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(container, cancellationToken);
        return await inner.DeleteAsync(container, name, cancellationToken);
    }

    public Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default) =>
        inner.CreateReadUrlAsync(container, name, expiresAt, contentType, contentDisposition, cancellationToken);

    public Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        inner.CreateUploadUrlAsync(container, name, expiresAt, cancellationToken);

    public Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken = default) =>
        inner.ListAsync(container, prefix, maxBlobs, continuation, cancellationToken);

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) => inner.ProbeContainerAsync(container, write, cancellationToken);
}
