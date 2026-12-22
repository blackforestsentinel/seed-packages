namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Sequences in <see cref="SentinelStorageOptions.CountersTable"/>. Each has a partition of its own, "~s,name", which no counter
/// can have (KeyText never writes '~'). Its row "v" holds the last value handed out; the rows "o,id" record the ranges of calls
/// with an operation id, written in the same batch as the value (R-4). Every write is conditional and repeated after a conflict (R-3).
/// </summary>
internal sealed class SequenceService(StorageCore core) : ISequences
{
    /// <summary>R-3: a call that loses more than this many times in a row gives up.</summary>
    public const int MaxConflicts = 50;

    public const string ValueRow = "v";
    public const string Value = "Value";
    public const string PartitionPrefix = "~s,";
    private const string First = "First";
    private const string Last = "Last";
    private const string RecordedAt = "At";
    private const int MaxNameLength = 100;
    private const int MaxOperationIdLength = 100;

    private string Table => core.Options.CountersTable;

    public async Task<long> NextAsync(string name, string? operationId = null, CancellationToken cancellationToken = default) =>
        (await ReserveAsync(name, 1, operationId, cancellationToken)).First;

    public async Task<SequenceRange> ReserveAsync(string name, int count, string? operationId = null, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        ValidateOperationId(operationId);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        var partition = Partition(name);
        var operationRow = operationId is null ? null : OperationRow(operationId);
        for (var conflicts = 0; conflicts <= MaxConflicts; conflicts++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The id before the value: a repetition whose first call has just won reports that call's range (R-4).
            if (operationRow is not null && await core.Backend.GetRowAsync(Table, partition, operationRow, cancellationToken) is { } recorded)
                return new SequenceRange(Number(recorded, First), Number(recorded, Last));
            var row = await core.Backend.GetRowAsync(Table, partition, ValueRow, cancellationToken);
            var current = row is null ? 0 : Number(row, Value);
            if (current > long.MaxValue - count)
                throw new InvalidOperationException($"The sequence {name} is at {current}; {count} more values would exceed {long.MaxValue}.");

            var range = new SequenceRange(current + 1, current + count);
            var operations = new List<RowOperation> { WriteValue(partition, row, range.Last) };
            if (operationRow is not null)
            {
                operations.Add(new RowOperation(RowOperationKind.Insert, partition, operationRow, new Dictionary<string, object>
                {
                    [First] = range.First,
                    [Last] = range.Last,
                    [RecordedAt] = core.Now,
                }));
            }

            try
            {
                await core.Backend.ExecuteAsync(Table, operations, cancellationToken);
                return range;
            }
            catch (RowOperationException)
            {
                // Another call has handed out values or recorded the id; read again.
            }
        }

        throw new SequenceBusyException(name);
    }

    public async Task<long> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        return await core.Backend.GetRowAsync(Table, Partition(name), ValueRow, cancellationToken) is { } row ? Number(row, Value) : 0;
    }

    public async Task<long> EnsureAtLeastAsync(string name, long value, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        var partition = Partition(name);
        for (var conflicts = 0; conflicts <= MaxConflicts; conflicts++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var row = await core.Backend.GetRowAsync(Table, partition, ValueRow, cancellationToken);
            var current = row is null ? 0 : Number(row, Value);
            if (current >= value)
                return current;
            if (await core.TryExecuteAsync(Table, WriteValue(partition, row, value), cancellationToken) is not null)
                return value;
        }

        throw new SequenceBusyException(name);
    }

    public async Task<int> PurgeOperationIdsAsync(string name, DateTimeOffset recordedBefore, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        var partition = Partition(name);
        var filter = new TableFilter.And([
            new TableFilter.Compare("PartitionKey", CompareOperator.Equal, partition),
            KeyInterval.Prefix("o,").ToFilter("RowKey"),
            new TableFilter.Compare(RecordedAt, CompareOperator.LessThan, recordedBefore.ToUniversalTime())]);
        var count = 0;
        var pending = new List<TableRow>();
        string? continuation = null;
        do
        {
            var page = await core.Backend.QueryRowsAsync(Table, filter, 1000, continuation, cancellationToken);
            foreach (var row in page.Rows)
            {
                if (row.Columns.GetValueOrDefault(RecordedAt) is not DateTimeOffset at || at >= recordedBefore)
                    continue;
                if (pending.Count == RowSize.MaxOperations)
                    count += await DeleteAsync(pending, cancellationToken);
                pending.Add(row);
            }

            continuation = page.Continuation;
        }
        while (continuation is not null);

        return count + await DeleteAsync(pending, cancellationToken);
    }

    /// <summary>Deletes rows of one partition and empties the list; returns the number deleted.</summary>
    private async Task<int> DeleteAsync(List<TableRow> rows, CancellationToken cancellationToken)
    {
        var remaining = rows.ToList();
        rows.Clear();
        while (remaining.Count > 0)
        {
            try
            {
                await core.Backend.ExecuteAsync(
                    Table, [.. remaining.Select(r => new RowOperation(RowOperationKind.Delete, r.PartitionKey, r.RowKey, IfMatch: r.ETag))], cancellationToken);
                return remaining.Count;
            }
            catch (RowOperationException exception) when (exception.FailedIndex >= 0 && exception.FailedIndex < remaining.Count)
            {
                // Gone already, by a parallel purge.
                remaining.RemoveAt(exception.FailedIndex);
            }
        }

        return 0;
    }

    private static RowOperation WriteValue(string partition, TableRow? row, long value)
    {
        var columns = new Dictionary<string, object> { [Value] = value };
        return row is null
            ? new RowOperation(RowOperationKind.Insert, partition, ValueRow, columns)
            : new RowOperation(RowOperationKind.Replace, partition, ValueRow, columns, row.ETag);
    }

    private static long Number(TableRow row, string column) => row.Columns.GetValueOrDefault(column) switch
    {
        long value => value,
        int value => value,
        _ => 0,
    };

    /// <summary>At most 3 + 400 characters (L-1).</summary>
    private static string Partition(string name) => PartitionPrefix + KeyText.Shorten(KeyText.Encode(name), 400);

    /// <summary>At most 2 + 100 characters (L-1).</summary>
    private static string OperationRow(string operationId) => "o," + KeyText.Shorten(KeyText.Encode(operationId), MaxOperationIdLength);

    private static void ValidateName(string name)
    {
        if (name is null || name.Length is 0 or > MaxNameLength)
            throw new ArgumentException($"A sequence name has 1 to {MaxNameLength} characters.", nameof(name));
    }

    private static void ValidateOperationId(string? operationId)
    {
        if (operationId is { Length: 0 or > MaxOperationIdLength })
            throw new ArgumentException($"An operation id has 1 to {MaxOperationIdLength} characters.", nameof(operationId));
    }
}
