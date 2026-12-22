using System.Runtime.ExceptionServices;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// E-5: reads the expiry rows that are due, removes the records that have expired, and the rows nobody needs any more. A row
/// may be young because a write listed its record and has not committed it yet; such rows stay until they are older than
/// <see cref="SentinelStorageOptions.ClaimTimeout"/>, which writes do not reach without renewing them (E-4).
/// </summary>
internal sealed class ExpiredRecords(StorageCore core) : IExpiredRecords
{
    private const int PageSize = 1000;

    public async Task<int> PurgeAsync(CancellationToken cancellationToken = default)
    {
        var count = 0;
        ExceptionDispatchInfo? failure = null;
        foreach (var model in core.Registry.All.Where(m => m.Expiry is not null).ToList())
        {
            try
            {
                count += await PurgeAsync(model, cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                failure ??= ExceptionDispatchInfo.Capture(exception);
            }
        }

        failure?.Throw();
        return count;
    }

    public Task<int> PurgeAsync<T>(CancellationToken cancellationToken = default) where T : class
    {
        var model = core.Registry.Find(typeof(T)) ?? throw new InvalidOperationException($"{typeof(T).Name} is not registered with AddStore.");
        if (model.Expiry is null)
            throw new InvalidOperationException($"Records of {typeof(T).Name} do not expire: declare ExpiresAt or ExpireAfter.");
        return PurgeAsync(model, cancellationToken);
    }

    private async Task<int> PurgeAsync(StoreModel model, CancellationToken cancellationToken)
    {
        var now = core.Now;
        var run = new Run();
        if (model.Expiry!.IsScanned)
        {
            // E-10: the records themselves. The rows of E-4 from before the switch, or of instances without it, follow below.
            var scan = new List<TableFilter> { model.Scope.Filter, model.KeyLayout.Whole.ToFilter("RowKey") };
            if (ServerFilter.NotAfter(model, model.Expiry.At!, now) is { } due)
                scan.Add(due);
            await ForEachAsync(run, model, new TableFilter.And(scan), RecordMapper.ColumnsOf(model, []), row => PurgeRecordAsync(model, row, now, cancellationToken), cancellationToken);
        }

        await ForEachAsync(run, model, ExpiryRows.Due(model, now), null, row => PurgeRowAsync(model, row, now, cancellationToken), cancellationToken);
        run.Failure?.Throw();
        return run.Count;
    }

    /// <summary>One record that cannot be removed must not keep the others; the next purge tries it again.</summary>
    private async Task ForEachAsync(
        Run run, StoreModel model, TableFilter filter, IReadOnlyList<string>? columns, Func<TableRow, Task<bool>> purge, CancellationToken cancellationToken)
    {
        string? continuation = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = columns is null
                ? await core.Backend.QueryRowsAsync(model.Table, filter, PageSize, continuation, cancellationToken)
                : await core.Backend.QueryColumnsAsync(model.Table, filter, columns, PageSize, continuation, cancellationToken);
            foreach (var row in page.Rows)
            {
                try
                {
                    if (await purge(row))
                        run.Count++;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    run.Failure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            continuation = page.Continuation;
        }
        while (continuation is not null);
    }

    /// <summary>E-10: a row found by its property. True if this call removed it; the ETag keeps a record that has changed since.</summary>
    private async Task<bool> PurgeRecordAsync(StoreModel model, TableRow row, DateTimeOffset now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return !model.IsLive(row, now)
            && await ExpiryRows.PurgeAsync(core, new RecordId(model, row.PartitionKey, row.RowKey), row.ETag, cancellationToken);
    }

    /// <summary>True if this call removed the record of the row.</summary>
    private async Task<bool> PurgeRowAsync(StoreModel model, TableRow row, DateTimeOffset now, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (row.Columns.GetValueOrDefault(LibraryKeys.OwnerPartitionKey) is not string partitionKey
            || row.Columns.GetValueOrDefault(LibraryKeys.OwnerRowKey) is not string rowKey)
        {
            await core.TryExecuteAsync(model.Table, new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: row.ETag), cancellationToken);
            return false;
        }

        // K-11: confined stores of one kind share the partition; the records of another one are not for this model to judge.
        if (!model.Scope.Contains(partitionKey))
            return false;

        // U-18: a committed large unit of work may be about to give the record this expiry.
        var record = await core.Units.ReadAsync(
            model.Table, partitionKey, () => core.Backend.GetRowAsync(model.Table, partitionKey, rowKey, cancellationToken), cancellationToken);
        var removed = false;
        if (record is not null && !model.IsLive(record, now))
        {
            removed = await ExpiryRows.PurgeAsync(core, new RecordId(model, partitionKey, rowKey), record.ETag, cancellationToken);
            if (!removed)
                return false;
        }

        // A row is needed while its record has that expiry, or may get it from a write that listed it and has not committed yet.
        var listed = ExpiryModel.Stored(row);
        var expires = removed || record is null ? null : model.Expiry!.Of(model, record);
        var isUsed = expires is not null && expires == listed;
        var listedAt = row.Columns.GetValueOrDefault(ExpiryRows.ListedAt) as DateTimeOffset? ?? DateTimeOffset.MinValue;
        if (isUsed || !removed && now - listedAt < core.Options.ClaimTimeout)
            return removed;

        // E-11: a release that does not know the expiry moved it, so no row lists the record under the one it has now.
        if (expires is { } later && !model.Expiry!.IsScanned && ExpiryModel.Stored(record!) != later)
            await core.Backend.ExecuteAsync(model.Table, [ExpiryRows.Upsert(model, partitionKey, rowKey, later, core.Now)], cancellationToken);
        await core.TryExecuteAsync(model.Table, new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: row.ETag), cancellationToken);
        return removed;
    }

    /// <summary>What a purge of one store has done so far.</summary>
    private sealed class Run
    {
        public int Count { get; set; }

        public ExceptionDispatchInfo? Failure { get; set; }
    }
}
