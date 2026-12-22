using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Lock and history of the migrations. They share a partition, so that progress is only written together with the proof
/// that the lock is still ours (G-4).
/// </summary>
internal sealed class MigrationState(StorageCore core)
{
    private const string Partition = "migrations";
    private const string LockRow = "lock";
    private const string Holder = "Holder";
    private const string RenewedAt = "RenewedAt";
    private const string Id = "Id";
    private const string CompletedAt = "CompletedAt";
    private const string CheckpointParts = "CheckpointParts";
    private const string CheckpointPart = "Checkpoint";
    private const int MaxIdLength = 400;

    private readonly string holder = Guid.NewGuid().ToString("N");
    private readonly SemaphoreSlim gate = new(1);
    private ETag lockTag;

    private string Table => core.Options.MigrationsTable;

    /// <summary>The history by migration id.</summary>
    public async Task<Dictionary<string, MigrationRecord>> ReadHistoryAsync(CancellationToken cancellationToken)
    {
        var history = new Dictionary<string, MigrationRecord>(StringComparer.Ordinal);
        var filter = new TableFilter.Compare("PartitionKey", CompareOperator.Equal, Partition);
        string? continuation = null;
        do
        {
            var page = await core.Backend.QueryRowsAsync(Table, filter, 1000, continuation, cancellationToken);
            foreach (var row in page.Rows.Where(r => r.Columns.ContainsKey(Id)))
                history[(string)row.Columns[Id]] = new MigrationRecord(row.Columns.ContainsKey(CompletedAt), ReadCheckpoint(row));
            continuation = page.Continuation;
        }
        while (continuation is not null);
        return history;
    }

    public async Task<bool> TryLockAsync(CancellationToken cancellationToken)
    {
        var current = await core.Backend.GetRowAsync(Table, Partition, LockRow, cancellationToken);
        if (current is not null && core.Now - (DateTimeOffset)current.Columns[RenewedAt] <= core.Options.MigrationLease)
            return false;
        if (await core.TryExecuteAsync(Table, LockOperation(current?.ETag), cancellationToken) is not { } etag)
            return false;
        lockTag = etag;
        return true;
    }

    /// <summary>Extends the lock, at the start of a migration.</summary>
    public Task RenewAsync(CancellationToken cancellationToken) => WriteAsync(null, cancellationToken);

    public Task SaveCheckpointAsync(string id, string checkpoint, CancellationToken cancellationToken) =>
        WriteAsync(HistoryOperation(id, checkpoint, completedAt: null), cancellationToken);

    public Task CompleteAsync(string id, CancellationToken cancellationToken) =>
        WriteAsync(HistoryOperation(id, null, core.Now), cancellationToken);

    /// <summary>Gives the lock back if it is ours, also if we do not know because an answer got lost.</summary>
    public Task ReleaseAsync() => Quietly.RunAsync(async () =>
    {
        if (await core.Backend.GetRowAsync(Table, Partition, LockRow) is { } row && IsOurs(row))
            await core.TryExecuteAsync(Table, new RowOperation(RowOperationKind.Delete, Partition, LockRow, IfMatch: row.ETag), CancellationToken.None);
    });

    private async Task WriteAsync(RowOperation? operation, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                RowOperation[] operations = operation is null ? [LockOperation(lockTag)] : [LockOperation(lockTag), operation];
                try
                {
                    lockTag = (await core.Backend.ExecuteAsync(Table, operations, cancellationToken))[0];
                    return;
                }
                catch (RowOperationException)
                {
                    // After a lost answer the lock is still ours, but with an ETag we have not seen.
                    if (await core.Backend.GetRowAsync(Table, Partition, LockRow, cancellationToken) is not { } row || !IsOurs(row))
                        break;
                    lockTag = row.ETag;
                }
            }

            throw new MigrationLockedException();
        }
        finally
        {
            gate.Release();
        }
    }

    private bool IsOurs(TableRow row) => row.Columns.GetValueOrDefault(Holder) is string name && name == holder;

    private RowOperation LockOperation(ETag? replaced)
    {
        var columns = new Dictionary<string, object> { [Holder] = holder, [RenewedAt] = core.Now };
        return new RowOperation(replaced is null ? RowOperationKind.Insert : RowOperationKind.Replace, Partition, LockRow, columns, replaced);
    }

    private static RowOperation HistoryOperation(string id, string? checkpoint, DateTimeOffset? completedAt)
    {
        var columns = new Dictionary<string, object> { [Id] = id };
        if (completedAt is { } time)
            columns[CompletedAt] = time;
        if (checkpoint is not null)
        {
            var parts = Split(checkpoint);
            columns[CheckpointParts] = parts.Count;
            for (var i = 0; i < parts.Count; i++)
                columns[CheckpointPart + i] = parts[i];
        }

        var rowKey = "m-" + KeyText.Shorten(KeyText.Encode(id), MaxIdLength);
        return RowSize.OfRow(Partition, rowKey, columns) <= RowSize.MaxRow
            ? new RowOperation(RowOperationKind.Upsert, Partition, rowKey, columns)
            : throw new ArgumentException("The checkpoint is too long.", nameof(checkpoint));
    }

    /// <summary>A column holds 32,768 characters. Surrogate pairs stay together.</summary>
    private static List<string> Split(string text)
    {
        var parts = new List<string>();
        for (var start = 0; start < text.Length;)
        {
            var length = Math.Min(RowSize.MaxTextLength, text.Length - start);
            if (start + length < text.Length && char.IsHighSurrogate(text[start + length - 1]))
                length--;
            parts.Add(text.Substring(start, length));
            start += length;
        }

        return parts;
    }

    private static string? ReadCheckpoint(TableRow row) => row.Columns.GetValueOrDefault(CheckpointParts) is int count
        ? string.Concat(Enumerable.Range(0, count).Select(i => (string)row.Columns[CheckpointPart + i]))
        : null;
}

internal sealed record MigrationRecord(bool IsCompleted, string? Checkpoint);
