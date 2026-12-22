namespace Bfs.Seed.Storage.Internal;

/// <summary>FindByUniqueAsync (I-6, I-13).</summary>
internal static class UniqueLookup
{
    private const int Attempts = 5;

    public static IndexModel Require(StoreModel model, string indexName, params IndexKind[] kinds)
    {
        var index = model.Indexes.FirstOrDefault(i => i.Name == indexName);
        return index is not null && kinds.Contains(index.Kind)
            ? index
            : throw new ArgumentException(
                index is null ? $"{model.Type.Name} has no index {indexName}."
                : index.IsUnique ? $"The unique index {indexName} only holds within a partition; search it there."
                : $"The index {indexName} is not unique.",
                nameof(indexName));
    }

    /// <summary>The value as the index compares it; null if it is exempt. Several properties are given as a <see cref="Key"/> (I-21).</summary>
    private static object? Fit(IndexModel index, object value)
    {
        if (index.Parts.Count == 1)
        {
            var fitting = KeyPart.Fit(value, index.Parts[0].ValueType)
                ?? throw new ArgumentException($"The value for index {index.Name} must be {index.Parts[0].ValueType.Name}, not {value.GetType().Name}.", nameof(value));
            return index.Comparable(fitting);
        }

        if (value is not Key { Parts: var given } || given.Count != index.Parts.Count)
            throw new ArgumentException($"The value for index {index.Name} must be Key.Of with its {index.Parts.Count} values ({index.PartNames}).", nameof(value));
        var fitted = new object?[given.Count];
        for (var i = 0; i < fitted.Length; i++)
        {
            var type = index.Parts[i].ValueType;
            fitted[i] = given[i] is { } part && KeyPart.Fit(part, type) is { } fits
                ? fits
                : throw new ArgumentException($"Value {i + 1} for index {index.Name} must be {type.Name}, not {given[i]?.GetType().Name ?? "null"}.", nameof(value));
        }

        return index.ValueOf(part => fitted[index.Parts.ToList().IndexOf(part)]);
    }

    /// <param name="core">Shared services.</param>
    /// <param name="model">The store.</param>
    /// <param name="index">A unique index.</param>
    /// <param name="value">As passed by the caller.</param>
    /// <param name="partitionKey">Only records of this partition; null: of any.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public static async Task<LoadedRecord?> FindAsync(
        StorageCore core, StoreModel model, IndexModel index, object value, string? partitionKey, CancellationToken cancellationToken)
    {
        if (value is null)
            throw new ArgumentException($"The value for index {index.Name} is null.", nameof(value));
        if (Fit(index, value) is not { } comparable || IndexModel.IsTooLong(comparable))
            return null;

        Azure.ETag? seen = null;
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var row = index.Kind == IndexKind.UniqueInTable
                ? await core.Backend.GetRowAsync(model.Table, index.ClaimPartition(comparable), LibraryKeys.ClaimRow, cancellationToken)
                : await core.Backend.GetRowAsync(model.Table, partitionKey!, index.UniqueRow(comparable), cancellationToken);
            if (row is null || row.ETag == seen)
                return null;

            var owner = index.Kind == IndexKind.UniqueInTable ? UniqueClaims.Owner(row) : (PartitionKey: partitionKey!, RowKey: IndexPlan.OwnerOf(row));
            if (partitionKey is not null && owner.PartitionKey != partitionKey)
                return null;
            // Within a partition the caller keeps large units of work out (U-15); across partitions the owner is only known here.
            var found = partitionKey is not null
                ? await core.Mapper.GetAsync(model, owner.PartitionKey, owner.RowKey, cancellationToken)
                : await core.Units.ReadAsync(
                    model.Table, owner.PartitionKey, () => core.Mapper.GetAsync(model, owner.PartitionKey, owner.RowKey, cancellationToken), cancellationToken);
            if (found is { } record && model.IsLive(record.Row, core.Now)
                && UniqueClaims.HasValue(model, index, record, comparable))
                return record;

            // The value may have moved to another record between the two reads.
            seen = row.ETag;
        }

        return null;
    }
}
