using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The rows of non-unique indexes of scope Global (I-25 to I-28). They live in a reserved partition per index, so they cannot
/// change in the batch of their record. The order makes every crash safe: rows for new values are written before the record,
/// rows of old values are removed after it. A query skips a row whose record does not have the value, so a leftover row is
/// harmless; a missing one would hide a record and never occurs.
/// <para>
/// A row is only ever removed by a conditional delete. A write that needs a row changes its ETag (by inserting it or by
/// writing it again), and every write of an existing record is conditional on the state it read. So the row of an old value,
/// read before the record was written, can go after a successful write unless somebody has written it since; and a row this
/// write has inserted itself can go after a failed one unless somebody has written it since. Everything else stays for
/// <c>ReindexAsync</c>. The row key names the creation of the record, so a record created again never shares rows with its
/// predecessor, whose removal is not conditional on anything the new creation has read.
/// </para>
/// </summary>
internal sealed class GlobalIndexRows(StorageCore core)
{
    /// <summary>The row keys of an index for a record with these values.</summary>
    public static IEnumerable<string> RowKeysOf(IndexModel index, IEnumerable<object?> values, string partitionKey, string rowKey, string? creation) =>
        values.Select(value => index.Layout.RowKey(value, partitionKey, rowKey, creation)).Distinct(StringComparer.Ordinal);

    public static IEnumerable<string> RowKeysOf(StoreModel model, IndexModel index, LoadedRecord record) =>
        RowKeysOf(index, record.IndexedValues(model, index), record.Row.PartitionKey, record.Row.RowKey, RecordMapper.Creation(record.Row));

    public static Dictionary<string, object> Columns(string partitionKey, string rowKey, DateTimeOffset now) => new()
    {
        [LibraryKeys.OwnerPartitionKey] = partitionKey,
        [LibraryKeys.OwnerRowKey] = rowKey,
        [LibraryKeys.ClaimedAt] = now,
    };

    /// <summary>Before the record is written: notes the rows of values it gives up and writes those of values it gets.</summary>
    public async Task PrepareAsync(RecordWrite write, CancellationToken cancellationToken)
    {
        if (write.IsNoOp || write.IsBlind)
            return;
        var model = write.Model;
        var request = write.Request;
        foreach (var index in model.GlobalIndexes)
        {
            var old = write.Current is { } current ? RowKeysOf(model, index, current).ToHashSet(StringComparer.Ordinal) : [];
            var wanted = request.Kind == WriteKind.Delete
                ? []
                : RowKeysOf(index, write.NewValues(index), request.PartitionKey, request.RowKey, write.Creation).ToHashSet(StringComparer.Ordinal);

            foreach (var key in old.Except(wanted))
            {
                if (await core.Backend.GetRowAsync(model.Table, index.GlobalPartition, key, cancellationToken) is { } row)
                    write.GlobalRows.Add(new GlobalIndexRow(index, key, IsOld: true) { ETag = row.ETag });
            }

            var added = wanted.Except(old).Select(key => new GlobalIndexRow(index, key, IsOld: false)).ToList();
            if (added.Count == 0)
                continue;

            // Known before the call, so that a lost answer leaves nothing untracked; without an ETag they are never removed.
            write.GlobalRows.AddRange(added);
            await WriteAsync(model, request, added, cancellationToken);
        }
    }

    /// <summary>I-27: a write that took long writes its rows again, so that ReindexAsync does not take them for leftovers.</summary>
    public async Task RenewAsync(RecordWrite write, CancellationToken cancellationToken)
    {
        foreach (var row in write.GlobalRows.Where(r => !r.IsOld && core.Now - r.WrittenAt >= core.Options.ClaimTimeout / 2))
        {
            var columns = Columns(write.Request.PartitionKey, write.Request.RowKey, core.Now);
            var replaced = row is { IsMine: true, ETag: { } etag }
                ? await core.TryExecuteAsync(write.Model.Table, new RowOperation(RowOperationKind.Replace, row.Index.GlobalPartition, row.RowKey, columns, etag), cancellationToken)
                : null;
            row.IsMine = replaced is not null;
            row.ETag = replaced;
            if (replaced is null)
                await core.Backend.ExecuteAsync(write.Model.Table, [new RowOperation(RowOperationKind.Upsert, row.Index.GlobalPartition, row.RowKey, columns)], cancellationToken);
            row.WrittenAt = core.Now;
        }
    }

    /// <summary>
    /// After the write. <paramref name="now"/> is the record as it is; <paramref name="succeeded"/> only if the write is known
    /// to have taken effect. Never throws.
    /// </summary>
    public async Task SettleAsync(RecordWrite write, LoadedRecord? now, bool succeeded)
    {
        if (write.GlobalRows.Count == 0)
            return;
        var model = write.Model;
        foreach (var group in write.GlobalRows.GroupBy(r => r.Index))
        {
            var needed = now is null ? [] : RowKeysOf(model, group.Key, now).ToHashSet(StringComparer.Ordinal);
            foreach (var row in group.Where(r => !needed.Contains(r.RowKey) && r.ETag is not null && (r.IsOld ? succeeded : r.IsMine)))
            {
                await Quietly.RunAsync(() => core.TryExecuteAsync(
                    model.Table, new RowOperation(RowOperationKind.Delete, group.Key.GlobalPartition, row.RowKey, IfMatch: row.ETag), CancellationToken.None));
            }
        }
    }

    /// <summary>Inserts the rows; one that exists is written again instead, which tells whoever wanted to remove it that it is in use.</summary>
    private async Task WriteAsync(StoreModel model, WriteRequest request, List<GlobalIndexRow> rows, CancellationToken cancellationToken)
    {
        var partition = rows[0].Index.GlobalPartition;
        foreach (var chunk in rows.Chunk(RowSize.MaxOperations))
        {
            var now = core.Now;
            var columns = Columns(request.PartitionKey, request.RowKey, now);
            try
            {
                var etags = await core.Backend.ExecuteAsync(
                    model.Table, [.. chunk.Select(r => new RowOperation(RowOperationKind.Insert, partition, r.RowKey, columns))], cancellationToken);
                for (var i = 0; i < chunk.Length; i++)
                    (chunk[i].ETag, chunk[i].IsMine, chunk[i].WrittenAt) = (etags[i], true, now);
                continue;
            }
            catch (RowOperationException)
            {
                // At least one exists: one by one.
            }

            foreach (var row in chunk)
            {
                row.WrittenAt = now;
                if (await core.TryExecuteAsync(model.Table, new RowOperation(RowOperationKind.Insert, partition, row.RowKey, columns), cancellationToken) is { } inserted)
                    (row.ETag, row.IsMine) = (inserted, true);
                else
                    await core.Backend.ExecuteAsync(model.Table, [new RowOperation(RowOperationKind.Upsert, partition, row.RowKey, columns)], cancellationToken);
            }
        }
    }
}

/// <summary>A row of a non-unique index of scope Global that a write has to do with.</summary>
/// <param name="Index">The index.</param>
/// <param name="RowKey">Its row key in the partition of the index.</param>
/// <param name="IsOld">The row of a value the record had before the write; otherwise of one it gets.</param>
internal sealed record GlobalIndexRow(IndexModel Index, string RowKey, bool IsOld)
{
    /// <summary>For an old row as read before the write, for a new one as inserted; null if this write may not remove it.</summary>
    public ETag? ETag { get; set; }

    /// <summary>This write has inserted the row and nobody is known to have written it since.</summary>
    public bool IsMine { get; set; }

    public DateTimeOffset WrittenAt { get; set; }
}
