namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The partitions a store owns (K-10): all that are not reserved for the library, one, or those whose key starts with a
/// text. Scans, ReindexAsync and writes stay inside, so that other rows can live in the rest of the table.
/// </summary>
internal sealed class PartitionScope
{
    private readonly string? exact;
    private readonly string? prefix;

    private PartitionScope(string? exact, string? prefix) => (this.exact, this.prefix) = (exact, prefix);

    /// <summary>Every partition below the reserved ones: a store that is not confined.</summary>
    public static PartitionScope All { get; } = new(null, null);

    public static PartitionScope Exactly(string partitionKey) => new(partitionKey, null);

    public static PartitionScope StartingWith(string prefix) => new(null, prefix);

    public bool IsAll => exact is null && prefix is null;

    private KeyInterval Interval => prefix is null ? RawKeyText.Whole : RawKeyText.StartingWith(prefix);

    /// <summary>The PartitionKeys of the scope as one interval; that of all keys if the store is not confined.</summary>
    public KeyInterval Bounds => exact is not null ? KeyInterval.Point(exact) : Interval;

    /// <summary>All partitions of the scope.</summary>
    public TableFilter Filter => exact is not null ? new TableFilter.Compare("PartitionKey", CompareOperator.Equal, exact)
        : prefix is null ? new TableFilter.Compare("PartitionKey", CompareOperator.LessThan, LibraryKeys.Reserved)
        : Interval.ToFilter("PartitionKey");

    public bool Contains(string partitionKey) => exact is not null ? partitionKey == exact
        : prefix is not null ? partitionKey.StartsWith(prefix, StringComparison.Ordinal)
        : string.CompareOrdinal(partitionKey, LibraryKeys.Reserved) < 0;

    /// <summary>The partitions of the scope behind one; null if there are none.</summary>
    public TableFilter? After(string partitionKey) =>
        exact is null && Interval.After(partitionKey) is { IsEmpty: false } rest ? rest.ToFilter("PartitionKey") : null;

    /// <summary>True if a partition can belong to both.</summary>
    public bool Overlaps(PartitionScope other) => (exact, prefix, other.exact, other.prefix) switch
    {
        ({ } mine, _, _, _) => other.Contains(mine),
        (_, _, { } theirs, _) => Contains(theirs),
        (_, { } mine, _, { } theirs) => mine.StartsWith(theirs, StringComparison.Ordinal) || theirs.StartsWith(mine, StringComparison.Ordinal),
        _ => true,
    };

    /// <exception cref="ArgumentException">the partition is outside the scope of a confined store</exception>
    public string Check(string partitionKey, Type type) => IsAll || Contains(partitionKey)
        ? partitionKey
        : throw new ArgumentException($"The partition '{RawKeyText.Shown(partitionKey)}' is outside the partitions of {type.Name}, which is confined to {this}.");

    public override string ToString() => exact is not null ? $"partition '{exact}'" : prefix is not null ? $"partitions starting with '{prefix}'" : "all partitions";
}
