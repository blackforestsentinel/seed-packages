using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Makes index rows, claims and the rows of N-7 match the records of a store while other instances keep writing (G-5).
/// Reads records and index rows partition by partition and compares them by hashes, which keeps memory small. Every
/// difference is checked against the record as it is then: a new row after it was written, an old one before it is deleted,
/// and then only if it is unchanged.
/// </summary>
internal sealed class Reindexer(StorageCore core, StoreModel model, Func<CancellationToken, Task> keepLock)
{
    private const int ParallelReads = 16;
    private const int PageSize = 1000;

    private readonly string token = Guid.NewGuid().ToString("N");
    private readonly List<MissingRow> missing = [];
    private readonly List<MissingRow> missingListings = [];
    private readonly List<RowOperation> missingExpiries = [];
    private HashSet<UInt128>? expiries;
    private readonly List<MissingRow> missingGlobalRows = [];
    private readonly List<IndexElementLimitViolation> overLimit = [];
    private int overLimitCount;
    private DateTimeOffset lastRenewal;

    /// <summary>Only the partitions of the store: other rows of the table are not its records (K-10).</summary>
    private TableFilter RecordPartitions => model.Scope.Filter;

    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        lastRenewal = core.Now;
        var claims = await HashesAsync(Claims(cancellationToken));
        var listings = await HashesAsync(Listings(cancellationToken));
        expiries = model.Expiry is null or { IsScanned: true } ? null : await HashesAsync(PartitionRows(model.ExpiryPartition, null, cancellationToken));
        var globalRows = new HashSet<UInt128>();
        foreach (var index in model.GlobalIndexes)
            globalRows.UnionWith(await HashesAsync(PartitionRows(index.GlobalPartition, null, cancellationToken)));

        var count = 0;
        await using var records = RowsAsync(RecordPartitions, model.KeyLayout.Whole, cancellationToken).GetAsyncEnumerator(cancellationToken);
        await using var indexRows = RowsAsync(RecordPartitions, LibraryKeys.IndexRows(model.Kind), cancellationToken).GetAsyncEnumerator(cancellationToken);
        var hasRecord = await records.MoveNextAsync();
        var hasIndexRow = await indexRows.MoveNextAsync();
        while (hasRecord || hasIndexRow)
        {
            var partition = !hasIndexRow ? records.Current.PartitionKey
                : !hasRecord || string.CompareOrdinal(indexRows.Current.PartitionKey, records.Current.PartitionKey) < 0 ? indexRows.Current.PartitionKey
                : records.Current.PartitionKey;

            var present = new HashSet<UInt128>();
            for (; hasIndexRow && indexRows.Current.PartitionKey == partition; hasIndexRow = await indexRows.MoveNextAsync())
                present.Add(HashOf(indexRows.Current));

            for (; hasRecord && records.Current.PartitionKey == partition; hasRecord = await records.MoveNextAsync())
            {
                count++;
                if (await core.Mapper.LoadAsync(model, records.Current, model.IsDependency, cancellationToken) is { } record)
                {
                    NoteElementLimit(record);
                    await CompareAsync(record, present, claims, listings, cancellationToken);
                    await CompareGlobalRowsAsync(record, globalRows, cancellationToken);
                }
            }

            await WriteMissingAsync(missing, partition, cancellationToken);
            if (present.Count > 0)
                await RemoveOrphansAsync(PartitionRows(partition, LibraryKeys.IndexRows(model.Kind), cancellationToken), present, cancellationToken);
        }

        await WriteMissingAsync(missingListings, model.NewestPartition, cancellationToken);
        await WriteExpiriesAsync(cancellationToken);
        if (listings.Count > 0)
            await RemoveOrphansAsync(Listings(cancellationToken), listings, cancellationToken);
        await WriteMissingGlobalRowsAsync(cancellationToken);
        foreach (var index in model.GlobalIndexes.Where(_ => globalRows.Count > 0))
            await RemoveGlobalOrphansAsync(index, globalRows, cancellationToken);
        if (claims.Count > 0)
            await RemoveOrphansAsync(Claims(cancellationToken).Where(IsExpired), claims, cancellationToken);
        await RemoveUndeclaredGlobalIndexesAsync(cancellationToken);

        // G-11: only now, so that the indexes are complete whatever the records are like.
        return overLimitCount == 0 ? count : throw new IndexElementLimitException(model.Table, IndexModel.MaxElements, overLimitCount, overLimit);
    }

    /// <summary>G-11: a record no write would accept (I-23). It gets its rows all the same, and the run fails at its end.</summary>
    private void NoteElementLimit(LoadedRecord record)
    {
        foreach (var index in model.Indexes.Where(i => i.IsEach))
        {
            var elements = record.IndexedValues(model, index).Count();
            if (elements <= IndexModel.MaxElements)
                continue;
            overLimitCount++;
            if (overLimit.Count < IndexElementLimitException.MaxListed)
                overLimit.Add(new IndexElementLimitViolation(index.Name, record.Row.PartitionKey, record.Row.RowKey, elements));
        }
    }

    /// <summary>
    /// I-28: removes the rows of non-unique global indexes of this kind that the store does not declare any more. Only rows
    /// older than ClaimTimeout, and each only as it was read: an instance of the deployment before may still write them.
    /// Interrupted anywhere, the next run goes on with what is left.
    /// </summary>
    private async Task RemoveUndeclaredGlobalIndexesAsync(CancellationToken cancellationToken)
    {
        var declared = model.GlobalIndexes.Select(i => i.GlobalPartition).ToHashSet(StringComparer.Ordinal);
        var batch = new List<RowOperation>();
        await foreach (var row in RowsAsync(LibraryKeys.GlobalIndexPartitions(model.Kind).ToFilter("PartitionKey"), null, cancellationToken))
        {
            if (batch.Count > 0 && (batch.Count == RowSize.MaxOperations || batch[0].PartitionKey != row.PartitionKey))
                await RemoveAsync(batch, cancellationToken);
            if (!declared.Contains(row.PartitionKey) && IsLeftAlone(row))
                batch.Add(new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: row.ETag));
        }

        await RemoveAsync(batch, cancellationToken);
    }

    /// <summary>Nobody has written the row for ClaimTimeout. A row without a time is none of a write under way.</summary>
    private bool IsLeftAlone(TableRow row) =>
        row.Columns.GetValueOrDefault(LibraryKeys.ClaimedAt) is not DateTimeOffset written || core.Now - written >= core.Options.ClaimTimeout;

    /// <summary>Deletes rows of one partition in a batch; if one has changed or gone, one by one, leaving those.</summary>
    private async Task RemoveAsync(List<RowOperation> batch, CancellationToken cancellationToken)
    {
        if (batch.Count == 0)
            return;
        await KeepLockAsync(cancellationToken);
        try
        {
            await core.Backend.ExecuteAsync(model.Table, batch, cancellationToken);
        }
        catch (RowOperationException)
        {
            foreach (var operation in batch)
                await core.TryExecuteAsync(model.Table, operation, cancellationToken);
        }

        batch.Clear();
    }

    /// <summary>The index rows a record must have in its own partition.</summary>
    private IEnumerable<(string RowKey, IndexModel Index)> IndexRowsOf(LoadedRecord record)
    {
        foreach (var index in model.Indexes.Where(i => i.IsInPartition).Concat(model.Newest is { } newest ? [newest] : []))
        {
            foreach (var rowKey in IndexPlan.RowKeysFor(model, record.Row.RowKey, index, record.IndexedValues(model, index)))
                yield return (rowKey, index);
        }
    }

    private IEnumerable<(string Partition, IndexModel Index, object Value)> ClaimsOf(LoadedRecord record)
    {
        foreach (var index in model.Indexes.Where(i => i.Kind == IndexKind.UniqueInTable))
        {
            if (record.IndexedValue(model, index) is { } value && !IndexModel.IsTooLong(value))
                yield return (index.ClaimPartition(value), index, value);
        }
    }

    private async Task CompareAsync(
        LoadedRecord record, HashSet<UInt128> present, HashSet<UInt128> claims, HashSet<UInt128> listings, CancellationToken cancellationToken)
    {
        var (partitionKey, rowKey) = (record.Row.PartitionKey, record.Row.RowKey);
        foreach (var index in model.Indexes.Where(i => i.IsUnique))
        {
            if (record.IndexedValue(model, index) is { } value && IndexModel.IsTooLong(value))
                throw new ArgumentException($"{index.PartNames} of {model.Table}({partitionKey}, {rowKey}) has more than {IndexModel.MaxUniqueLength} characters, too many for the unique index {index.Name}.");
        }

        foreach (var (indexKey, index) in IndexRowsOf(record))
        {
            if (present.Remove(Hash(partitionKey, indexKey, partitionKey, rowKey)))
                continue;
            if (missing.Count == RowSize.MaxOperations || missing.Any(m => m.Operation.RowKey == indexKey))
                await WriteMissingAsync(missing, partitionKey, cancellationToken);
            var kind = index.IsUnique ? RowOperationKind.Insert : RowOperationKind.Upsert;
            missing.Add(new MissingRow(new RowOperation(kind, partitionKey, indexKey, IndexPlan.Columns(rowKey)), index, record));
        }

        if (model.NewestAcrossPartitions is not null)
        {
            var insert = NewestRows.Insert(model, partitionKey, rowKey, record.AddedAt, RecordMapper.Creation(record.Row));
            if (!listings.Remove(Hash(insert.PartitionKey, insert.RowKey, partitionKey, rowKey)))
            {
                if (missingListings.Count == RowSize.MaxOperations)
                    await WriteMissingAsync(missingListings, model.NewestPartition, cancellationToken);
                missingListings.Add(new MissingRow(insert with { Kind = RowOperationKind.Upsert }, null, record));
            }
        }

        foreach (var (claimPartition, index, value) in ClaimsOf(record))
        {
            if (!claims.Remove(Hash(claimPartition, LibraryKeys.ClaimRow, partitionKey, rowKey)))
                await core.Claims.RestoreAsync(new RecordId(model, partitionKey, rowKey), index, value, token, cancellationToken);
        }

        // E-7: records from before the expiry was declared get the row that lets purging find them. Rows are only ever added
        // here; those the records do not need any more are left to purging (E-5). A store that purges by scan has none (E-10).
        if (expiries is not null && model.Expiry!.Of(model, record.Row) is { } expires)
        {
            var listing = ExpiryRows.Upsert(model, partitionKey, rowKey, expires, core.Now);
            if (!expiries.Contains(Hash(listing.PartitionKey, listing.RowKey, partitionKey, rowKey)))
            {
                missingExpiries.Add(listing);
                if (missingExpiries.Count == RowSize.MaxOperations)
                    await WriteExpiriesAsync(cancellationToken);
            }
        }
    }

    private async Task WriteExpiriesAsync(CancellationToken cancellationToken)
    {
        if (missingExpiries.Count == 0)
            return;
        await KeepLockAsync(cancellationToken);
        await core.Backend.ExecuteAsync(model.Table, [.. missingExpiries], cancellationToken);
        missingExpiries.Clear();
    }

    private async Task CompareGlobalRowsAsync(LoadedRecord record, HashSet<UInt128> present, CancellationToken cancellationToken)
    {
        var (partitionKey, rowKey) = (record.Row.PartitionKey, record.Row.RowKey);
        foreach (var index in model.GlobalIndexes)
        {
            foreach (var key in GlobalIndexRows.RowKeysOf(model, index, record))
            {
                if (present.Remove(Hash(index.GlobalPartition, key, partitionKey, rowKey)))
                    continue;
                if (missingGlobalRows.Count == RowSize.MaxOperations || missingGlobalRows.Count > 0 && missingGlobalRows[0].Index != index)
                    await WriteMissingGlobalRowsAsync(cancellationToken);
                var columns = GlobalIndexRows.Columns(partitionKey, rowKey, core.Now);
                missingGlobalRows.Add(new MissingRow(new RowOperation(RowOperationKind.Insert, index.GlobalPartition, key, columns), index, record));
            }
        }
    }

    /// <summary>
    /// Inserts the collected rows of one index of scope Global (I-28). A row that exists is left alone. One this run has
    /// inserted goes again if the record has changed since and does not need it, unless a write has taken it over.
    /// </summary>
    private async Task WriteMissingGlobalRowsAsync(CancellationToken cancellationToken)
    {
        var rows = missingGlobalRows;
        if (rows.Count == 0)
            return;
        await KeepLockAsync(cancellationToken);
        List<ETag?> etags;
        try
        {
            etags = [.. await core.Backend.ExecuteAsync(model.Table, [.. rows.Select(r => r.Operation)], cancellationToken)];
        }
        catch (RowOperationException)
        {
            etags = [];
            foreach (var row in rows)
                etags.Add(await core.TryExecuteAsync(model.Table, row.Operation, cancellationToken));
        }

        foreach (var chunk in rows.Zip(etags).Chunk(ParallelReads))
        {
            await Task.WhenAll(chunk.Select(async pair =>
            {
                var (row, written) = pair;
                if (written is not { } etag)
                    return;
                var current = await core.Backend.GetRowAsync(model.Table, row.Record.Row.PartitionKey, row.Record.Row.RowKey, cancellationToken);
                if (current?.ETag == row.Record.Row.ETag)
                    return;
                var now = current is null ? null : await core.Mapper.LoadAsync(model, current, model.IsDependency, cancellationToken);
                if (now is null || !GlobalIndexRows.RowKeysOf(model, row.Index!, now).Contains(row.Operation.RowKey))
                    await core.TryExecuteAsync(model.Table, row.Operation with { Kind = RowOperationKind.Delete, Columns = null, IfMatch = etag }, cancellationToken);
            }));
        }

        rows.Clear();
    }

    /// <summary>Removes rows no record needs. A young one may belong to a write that is about to commit its record (I-27).</summary>
    private async Task RemoveGlobalOrphansAsync(IndexModel index, HashSet<UInt128> candidates, CancellationToken cancellationToken)
    {
        await foreach (var row in PartitionRows(index.GlobalPartition, null, cancellationToken))
        {
            if (!candidates.Contains(HashOf(row)) || !IsExpired(row))
                continue;
            var (partitionKey, rowKey) = OwnerOf(row);
            if (await ReloadAsync(partitionKey, rowKey, cancellationToken) is { } owner && GlobalIndexRows.RowKeysOf(model, index, owner).Contains(row.RowKey))
                continue;
            await core.TryExecuteAsync(model.Table, new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: row.ETag), cancellationToken);
        }
    }

    /// <summary>Writes the collected rows, then removes those whose records have changed in the meantime.</summary>
    private async Task WriteMissingAsync(List<MissingRow> rows, string partitionKey, CancellationToken cancellationToken)
    {
        if (rows.Count == 0)
            return;
        await KeepLockAsync(cancellationToken);
        List<ETag?> etags;
        try
        {
            etags = [.. await core.Units.ExecuteAsync(model.Table, partitionKey, [.. rows.Select(r => r.Operation)], cancellationToken)];
        }
        catch (RowOperationException)
        {
            etags = [];
            foreach (var row in rows)
                etags.Add(await WriteAloneAsync(row, cancellationToken));
        }

        foreach (var chunk in rows.Zip(etags).Chunk(ParallelReads))
        {
            await Task.WhenAll(chunk.Select(async pair =>
            {
                var (row, written) = pair;
                if (written is not { } etag)
                    return;
                var current = await core.Backend.GetRowAsync(model.Table, row.Record.Row.PartitionKey, row.Record.Row.RowKey, cancellationToken);
                if (current?.ETag == row.Record.Row.ETag)
                    return;
                if (partitionKey == model.NewestPartition)
                    await NewestRows.ReconcileAsync(
                        core, model, row.Record.Row.PartitionKey, row.Record.Row.RowKey, row.Operation.RowKey, RecordMapper.Creation(row.Record.Row), cancellationToken);
                else
                    await RemoveIfOrphanAsync(partitionKey, row.Operation.RowKey, etag, row.Record.Row.PartitionKey, row.Record.Row.RowKey, cancellationToken);
            }));
        }

        rows.Clear();
    }

    /// <summary>Null if the record has changed and does not need the row any more.</summary>
    private async Task<ETag?> WriteAloneAsync(MissingRow row, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (await TryExecuteAsync(row.Operation, cancellationToken) is { } etag)
                return etag;

            // Only a unique value can be taken: by another record, by this one since it was read, or by an orphan.
            var (partitionKey, rowKey) = (row.Operation.PartitionKey, row.Record.Row.RowKey);
            if (await core.Backend.GetRowAsync(model.Table, partitionKey, row.Operation.RowKey, cancellationToken) is not { } existing)
                continue;
            var owner = IndexPlan.OwnerOf(existing);
            if (owner == rowKey)
                return existing.ETag;
            if (await ReloadAsync(partitionKey, owner, cancellationToken) is { } other && IndexRowsOf(other).Any(i => i.RowKey == existing.RowKey))
            {
                if (await ReloadAsync(partitionKey, rowKey, cancellationToken) is not { } own || IndexRowsOf(own).All(i => i.RowKey != existing.RowKey))
                    return null;
                throw new UniqueConstraintException(row.Index!.Name, model.Table, partitionKey, rowKey);
            }

            if (await TryExecuteAsync(row.Operation with { Kind = RowOperationKind.Replace, IfMatch = existing.ETag }, cancellationToken) is { } replaced)
                return replaced;
        }
    }

    private async Task RemoveOrphansAsync(IAsyncEnumerable<TableRow> rows, HashSet<UInt128> candidates, CancellationToken cancellationToken)
    {
        await foreach (var row in rows)
        {
            if (!candidates.Contains(HashOf(row)))
                continue;
            var (partitionKey, rowKey) = OwnerOf(row);
            if (row.PartitionKey == model.NewestPartition && model.NewestAcrossPartitions is not null)
                await NewestRows.ReconcileAsync(core, model, partitionKey, rowKey, row.RowKey, RecordMapper.Creation(row), cancellationToken);
            else
                await RemoveIfOrphanAsync(row.PartitionKey, row.RowKey, row.ETag, partitionKey, rowKey, cancellationToken);
        }
    }

    /// <summary>Deletes a library row unless its record, as it is now, needs it.</summary>
    private async Task RemoveIfOrphanAsync(
        string partitionKey, string rowKey, ETag etag, string ownerPartitionKey, string ownerRowKey, CancellationToken cancellationToken)
    {
        if (await ReloadAsync(ownerPartitionKey, ownerRowKey, cancellationToken) is { } owner)
        {
            var isNeeded = partitionKey == ownerPartitionKey ? IndexRowsOf(owner).Any(i => i.RowKey == rowKey)
                : ClaimsOf(owner).Any(c => c.Partition == partitionKey);
            if (isNeeded)
                return;
        }

        await TryExecuteAsync(new RowOperation(RowOperationKind.Delete, partitionKey, rowKey, IfMatch: etag), cancellationToken);
    }

    /// <summary>Executes one operation, behind the gate of its partition if the table has large units of work (U-17); null if it was rejected.</summary>
    private async Task<ETag?> TryExecuteAsync(RowOperation operation, CancellationToken cancellationToken)
    {
        try
        {
            return (await core.Units.ExecuteAsync(model.Table, operation.PartitionKey, [operation], cancellationToken))[0];
        }
        catch (RowOperationException)
        {
            return null;
        }
    }

    /// <summary>The record as it is now; a committed large unit of work that is about to change it comes first (U-18).</summary>
    private async Task<LoadedRecord?> ReloadAsync(string partitionKey, string rowKey, CancellationToken cancellationToken) =>
        await core.Units.ReadAsync(
            model.Table, partitionKey, () => core.Backend.GetRowAsync(model.Table, partitionKey, rowKey, cancellationToken), cancellationToken) is { } row
            ? await core.Mapper.LoadAsync(model, row, model.IsDependency, cancellationToken)
            : null;

    /// <summary>A younger claim may belong to a write that is about to commit its record.</summary>
    private bool IsExpired(TableRow claim) => core.Now - UniqueClaims.ClaimedAt(claim) >= core.Options.ClaimTimeout;

    private IAsyncEnumerable<TableRow> Claims(CancellationToken cancellationToken) =>
        RowsAsync(LibraryKeys.ClaimPartitions(model.Kind).ToFilter("PartitionKey"), null, cancellationToken).Where(IsOwn);

    private IAsyncEnumerable<TableRow> Listings(CancellationToken cancellationToken) => PartitionRows(model.NewestPartition, null, cancellationToken).Where(IsOwn);

    /// <summary>Rows in reserved partitions are shared by the stores of a kind; each one handles those of its own records (K-11).</summary>
    private bool IsOwn(TableRow row) => model.Scope.Contains(OwnerOf(row).PartitionKey);

    private IAsyncEnumerable<TableRow> PartitionRows(string partitionKey, KeyInterval? rowKeys, CancellationToken cancellationToken) =>
        RowsAsync(new TableFilter.Compare("PartitionKey", CompareOperator.Equal, partitionKey), rowKeys, cancellationToken);

    private async IAsyncEnumerable<TableRow> RowsAsync(TableFilter partitions, KeyInterval? rowKeys, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var filter = rowKeys is { } interval ? new TableFilter.And([partitions, interval.ToFilter("RowKey")]) : partitions;
        string? continuation = null;
        do
        {
            await KeepLockAsync(cancellationToken);
            var page = await core.Backend.QueryRowsAsync(model.Table, filter, PageSize, continuation, cancellationToken);
            foreach (var row in page.Rows)
                yield return row;
            continuation = page.Continuation;
        }
        while (continuation is not null);
    }

    private async Task KeepLockAsync(CancellationToken cancellationToken)
    {
        if (core.Now - lastRenewal < core.Options.MigrationLease / 3)
            return;
        await keepLock(cancellationToken);
        lastRenewal = core.Now;
    }

    private static async Task<HashSet<UInt128>> HashesAsync(IAsyncEnumerable<TableRow> rows)
    {
        var hashes = new HashSet<UInt128>();
        await foreach (var row in rows)
            hashes.Add(HashOf(row));
        return hashes;
    }

    private static (string PartitionKey, string RowKey) OwnerOf(TableRow row) =>
        (row.Columns.GetValueOrDefault(LibraryKeys.OwnerPartitionKey) as string ?? row.PartitionKey, (string)row.Columns[LibraryKeys.OwnerRowKey]);

    private static UInt128 HashOf(TableRow row)
    {
        var (partitionKey, rowKey) = OwnerOf(row);
        return Hash(row.PartitionKey, row.RowKey, partitionKey, rowKey);
    }

    private static UInt128 Hash(params string[] parts) =>
        BinaryPrimitives.ReadUInt128BigEndian(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));

    /// <summary>A row to write for a record. Without an index it is one of N-7.</summary>
    private sealed record MissingRow(RowOperation Operation, IndexModel? Index, LoadedRecord Record);
}
