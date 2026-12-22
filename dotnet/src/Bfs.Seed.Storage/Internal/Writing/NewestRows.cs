namespace Bfs.Seed.Storage.Internal;

/// <summary>The rows that list the records of a store by creation time across partitions (N-7).</summary>
internal static class NewestRows
{
    public static string RowKey(StoreModel model, string partitionKey, string rowKey, DateTimeOffset? addedAt) =>
        model.NewestAcrossPartitions!.RowKey(addedAt, partitionKey, rowKey);

    public static RowOperation Insert(StoreModel model, string partitionKey, string rowKey, DateTimeOffset? addedAt, string? creation)
    {
        var columns = new Dictionary<string, object>
        {
            [LibraryKeys.OwnerPartitionKey] = partitionKey,
            [LibraryKeys.OwnerRowKey] = rowKey,
        };
        if (creation is not null)
            columns[RecordMapper.CreationColumn] = creation;
        return new RowOperation(RowOperationKind.Insert, model.NewestPartition, RowKey(model, partitionKey, rowKey, addedAt), columns);
    }

    /// <summary>
    /// Makes the row with this key agree with the record as it is now. Instances whose clocks show the same tick can create and
    /// delete the same record in turn, and all their rows have this key. So every change is conditional, and whoever has
    /// changed the row looks at the record once more: the last one to change either of them sees both.
    /// </summary>
    /// <param name="core">The shared parts.</param>
    /// <param name="model">The store.</param>
    /// <param name="partitionKey">PartitionKey of the record.</param>
    /// <param name="rowKey">RowKey of the record.</param>
    /// <param name="key">RowKey of the row of N-7.</param>
    /// <param name="finished">A creation that is over, so its row can go unless the record comes from it. Rows of other creations
    /// may belong to a write that is about to commit its record.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task ReconcileAsync(
        StorageCore core, StoreModel model, string partitionKey, string rowKey, string key, string? finished, CancellationToken cancellationToken)
    {
        var over = new HashSet<string?> { finished };
        while (true)
        {
            var row = await core.Backend.GetRowAsync(model.Table, model.NewestPartition, key, cancellationToken);
            var record = await core.Backend.GetRowAsync(model.Table, partitionKey, rowKey, cancellationToken);
            RowOperation change;
            if (record is not null && RowKey(model, partitionKey, rowKey, RecordMapper.AddedAt(record)) == key)
            {
                var creation = RecordMapper.Creation(record);
                if (row is not null && RecordMapper.Creation(row) == creation)
                    return;
                over.Add(creation);
                change = Insert(model, partitionKey, rowKey, RecordMapper.AddedAt(record), creation);
                if (row is not null)
                    change = change with { Kind = RowOperationKind.Replace, IfMatch = row.ETag };
            }
            else if (row is not null && over.Contains(RecordMapper.Creation(row)))
            {
                change = new RowOperation(RowOperationKind.Delete, model.NewestPartition, key, IfMatch: row.ETag);
            }
            else
            {
                return;
            }

            await core.TryExecuteAsync(model.Table, change, cancellationToken);
        }
    }
}
