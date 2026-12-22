using Azure;

namespace Bfs.Seed.Storage.Internal;

internal enum WriteKind
{
    Add,
    Replace,
    Upsert,
    Delete,
}

/// <summary>Where a record is stored.</summary>
internal readonly record struct RecordId(StoreModel Model, string PartitionKey, string RowKey);

/// <summary>One write as the caller wants it. Values are converted here, so that mistakes show before anything is written.</summary>
internal sealed class WriteRequest
{
    private WriteRequest(StoreModel model, WriteKind kind, string partitionKey, string rowKey, object?[]? values, Dictionary<string, object>? columns)
    {
        Model = model;
        Kind = kind;
        PartitionKey = partitionKey;
        RowKey = rowKey;
        Values = values;
        Columns = columns;
    }

    public StoreModel Model { get; }

    public WriteKind Kind { get; }

    public RecordId Id => new(Model, PartitionKey, RowKey);

    public string PartitionKey { get; }

    public string RowKey { get; }

    /// <summary>Null for a delete.</summary>
    public object?[]? Values { get; }

    public Dictionary<string, object>? Columns { get; }

    /// <summary>The state the record must have; null: any.</summary>
    public ETag? Expected { get; init; }

    /// <summary>A delete succeeds although there is no record.</summary>
    public bool MissingIsFine { get; init; }

    /// <summary>The record as just read, if the caller has it.</summary>
    public LoadedRecord? Known { get; init; }

    /// <summary>Wins against concurrent changes by trying again (W-5, U-7).</summary>
    public bool Retries => Kind != WriteKind.Add && Expected is null;

    /// <summary>E-5: deletes a record although it has expired, which every other write treats as absent (E-3).</summary>
    public bool IgnoresExpiry { get; init; }

    public static WriteRequest Purge(RecordId record, ETag version) =>
        new(record.Model, WriteKind.Delete, record.PartitionKey, record.RowKey, null, null) { Expected = version, MissingIsFine = true, IgnoresExpiry = true };

    public static WriteRequest Put(StorageCore core, StoreModel model, WriteKind kind, object value, ETag? expected = null) =>
        Put(core, model, kind, model.GetValues(value), expected, null);

    /// <summary>Replaces a record that was just read and keeps the columns that belong to no property.</summary>
    public static WriteRequest Modify(StorageCore core, StoreModel model, object?[] values, LoadedRecord known) =>
        Put(core, model, WriteKind.Replace, values, known.Row.ETag, known);

    public static WriteRequest Delete(StoreModel model, string partitionKey, string rowKey, ETag? expected, bool missingIsFine, LoadedRecord? known = null) =>
        new(model, WriteKind.Delete, partitionKey, rowKey, null, null) { Expected = expected, MissingIsFine = missingIsFine, Known = known };

    private static WriteRequest Put(StorageCore core, StoreModel model, WriteKind kind, object?[] values, ETag? expected, LoadedRecord? known)
    {
        var partitionKey = model.PartitionKeyOf(values);
        var rowKey = model.RowKeyOf(values);
        var columns = core.Mapper.ToColumns(model, values);
        foreach (var index in model.Indexes.Where(i => i.IsUnique))
        {
            if (index.ValueOf(property => values[property.Ordinal]) is { } comparable && IndexModel.IsTooLong(comparable))
                throw new ArgumentException($"{index.PartNames} has more than {IndexModel.MaxUniqueLength} characters, too many for the unique index {index.Name}.");
        }

        // I-31: an exception of the function of a normalizing index stops the write here, before anything is written.
        foreach (var index in model.Indexes.Where(i => i is { HasNormalize: true, IsUnique: false }))
            index.ValueOf(property => values[property.Ordinal]);

        foreach (var index in model.Indexes.Where(i => i.IsEach))
        {
            if (index.ValuesOf(property => values[property.Ordinal]).Count() is var count && count > IndexModel.MaxElements)
                throw new ArgumentException($"{index.PartNames} has {count} distinct elements; the index {index.Name} takes at most {IndexModel.MaxElements} per record.");
        }

        if (known is not null)
        {
            foreach (var (name, value) in RecordMapper.ForeignColumns(model, known.Row))
                columns[name] = value;
        }

        return new WriteRequest(model, kind, partitionKey, rowKey, values, columns) { Expected = expected, Known = known };
    }
}

/// <summary>What became of a write. <paramref name="Existed"/> is false for a delete without a record.</summary>
internal readonly record struct WriteResult(bool Existed, ETag ETag, DateTimeOffset? AddedAt);
