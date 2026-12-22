using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The index rows a batch has to change, one entry per row key. Records of the batch can pass a unique value on to each
/// other (U-6): then the row gets a new owner instead of being deleted and inserted, which a batch does not allow.
/// </summary>
internal sealed class IndexPlan
{
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public static IndexPlan Create(IEnumerable<RecordWrite> writes)
    {
        var plan = new IndexPlan();
        foreach (var write in writes.Where(w => !w.IsNoOp && !w.IsBlind))
        {
            foreach (var index in write.Model.Indexes.Where(i => i.IsInPartition).Concat(write.Model.Newest is { } newest ? [newest] : []))
            {
                // An index over elements has a row per distinct element (I-22); all others have one value.
                if (write.Current is not null)
                {
                    foreach (var old in RowKeysFor(write.Model, write.Request.RowKey, index, write.OldValues(index)))
                        plan.GetOrAdd(old, index).Giver = write;
                }

                if (write.Request.Kind != WriteKind.Delete)
                {
                    foreach (var key in RowKeysFor(write.Model, write.Request.RowKey, index, write.NewValues(index)))
                        plan.Take(key, index, write);
                }
            }
        }

        return plan;
    }

    /// <summary>Entries whose rows may be missing although the record exists: it is older than the index.</summary>
    public async Task CheckRowsAsync(StorageCore core, string table, string partitionKey, bool all, CancellationToken cancellationToken)
    {
        foreach (var (rowKey, entry) in entries.Where(e => e.Value.Changes && (all || e.Value.IsDoubtful)))
        {
            entry.IsChecked = true;
            entry.Row = await core.Backend.GetRowAsync(table, partitionKey, rowKey, cancellationToken);
            if (entry is { Index.IsUnique: true, Taker: { } taker, Row: { } row } && OwnerOf(row) is var owner
                && owner != taker.Request.RowKey && owner != entry.Giver?.Request.RowKey)
                throw Violation(entry.Index, taker);
        }
    }

    public IEnumerable<(RowOperation Operation, RecordWrite Write, IndexModel Index)> Operations(string partitionKey)
    {
        foreach (var (rowKey, entry) in entries.Where(e => e.Value.Changes))
        {
            var exists = entry.IsChecked ? entry.Row is not null : entry.Giver is not null;
            var etag = entry.Row?.ETag ?? ETag.All;
            if (entry.Taker is not { } taker)
            {
                if (exists)
                    yield return (new RowOperation(RowOperationKind.Delete, partitionKey, rowKey, IfMatch: etag), entry.Giver!, entry.Index);
                continue;
            }

            var columns = Columns(taker.Request.RowKey);
            if (!entry.Index.IsUnique)
                yield return (new RowOperation(RowOperationKind.Upsert, partitionKey, rowKey, columns), taker, entry.Index);
            else if (exists)
                yield return (new RowOperation(RowOperationKind.Replace, partitionKey, rowKey, columns, etag), taker, entry.Index);
            else
                yield return (new RowOperation(RowOperationKind.Insert, partitionKey, rowKey, columns), taker, entry.Index);
        }
    }

    public static string? RowKeyFor(StoreModel model, string recordKey, IndexModel index, object? value)
    {
        if (!index.IsUnique)
            return index.Layout.RowKey(value, recordKey);

        // A longer value can only be in a record from before the index.
        return value is null || IndexModel.IsTooLong(value) ? null : index.UniqueRow(value);
    }

    /// <summary>The row keys for all values of a record in an index, each once.</summary>
    public static IEnumerable<string> RowKeysFor(StoreModel model, string recordKey, IndexModel index, IEnumerable<object?> values) =>
        values.Select(value => RowKeyFor(model, recordKey, index, value)).OfType<string>().Distinct(StringComparer.Ordinal);

    public static Dictionary<string, object> Columns(string recordKey) => new() { [LibraryKeys.OwnerRowKey] = recordKey };

    public static string OwnerOf(TableRow row) => (string)row.Columns[LibraryKeys.OwnerRowKey];

    public static UniqueConstraintException Violation(IndexModel index, RecordWrite write, Exception? inner = null) =>
        new(index.Name, write.Model.Table, write.Request.PartitionKey, write.Request.RowKey, inner);

    private Entry GetOrAdd(string rowKey, IndexModel index)
    {
        if (!entries.TryGetValue(rowKey, out var entry))
            entries.Add(rowKey, entry = new Entry(index));
        return entry;
    }

    private void Take(string rowKey, IndexModel index, RecordWrite write)
    {
        var entry = GetOrAdd(rowKey, index);
        if (entry.Taker is not null)
            throw Violation(index, write);
        entry.Taker = write;
    }

    private sealed class Entry(IndexModel index)
    {
        public IndexModel Index => index;

        public RecordWrite? Giver { get; set; }

        public RecordWrite? Taker { get; set; }

        public TableRow? Row { get; set; }

        public bool IsChecked { get; set; }

        public bool Changes => Giver != Taker;

        /// <summary>Only ReindexAsync gives records from before TrackAdded a row (N-9).</summary>
        public bool IsDoubtful => index.IsNewest && Giver is { Current.AddedAt: null };
    }
}
