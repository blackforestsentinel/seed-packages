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
        var filter = ExpiryRows.Due(model, now);
        var count = 0;
        ExceptionDispatchInfo? failure = null;
        string? continuation = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await core.Backend.QueryRowsAsync(model.Table, filter, PageSize, continuation, cancellationToken);
            foreach (var row in page.Rows)
            {
                // One record that cannot be removed must not keep the others; the next purge tries it again.
                try
                {
                    if (await PurgeRowAsync(model, row, now, cancellationToken))
                        count++;
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    failure ??= ExceptionDispatchInfo.Capture(exception);
                }
            }

            continuation = page.Continuation;
        }
        while (continuation is not null);

        failure?.Throw();
        return count;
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
        var isUsed = !removed && record is not null && (ExpiryModel.Stored(record) ?? model.Expiry!.Of(record)) == listed;
        var listedAt = row.Columns.GetValueOrDefault(ExpiryRows.ListedAt) as DateTimeOffset? ?? DateTimeOffset.MinValue;
        if (!isUsed && (removed || now - listedAt >= core.Options.ClaimTimeout))
            await core.TryExecuteAsync(model.Table, new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: row.ETag), cancellationToken);
        return removed;
    }
}
