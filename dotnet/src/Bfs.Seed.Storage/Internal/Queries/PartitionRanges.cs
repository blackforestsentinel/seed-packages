namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The partitions a query over all partitions has to read (Q-21): conditions on the leading parts of the partition key, as
/// <see cref="KeyLayout.Restrict"/> takes them for row keys, plus a list of values (Contains) on the first part. The only place
/// that turns conditions into PartitionKey ranges; queries and <see cref="IStoreQuery{T}.DeleteAllAsync"/> both use it.
/// </summary>
internal static class PartitionRanges
{
    /// <summary>
    /// The sorted, disjoint PartitionKey intervals, below the reserved keys; null if the conditions do not restrict the first
    /// part. <c>ByEquality</c>: the first part is restricted to single values, so only known partitions are read (no scan, Q-22).
    /// </summary>
    public static (IReadOnlyList<KeyInterval> Intervals, bool ByEquality)? Of(StoreModel model, IReadOnlyList<Condition> conditions)
    {
        var layout = model.PartitionLayout;
        if (model.FixedPartition is not null || layout.Parts.Count == 0)
            return null;

        var properties = conditions.OfType<PropertyCondition>().ToList();
        var first = layout.Parts[0];
        var hasEquality = properties.Any(c => c.Property == first && c.IsEquality && c is not OneOfCondition && c.Ranges is not null);
        if (!hasEquality && properties.OfType<OneOfCondition>().FirstOrDefault(c => c.Property == first && c.Ranges is not null) is { } oneOf)
        {
            // Each value is an equality of its own; the others conditions restrict the further parts as usual.
            var others = properties.Where(c => c != oneOf).ToList();
            var union = oneOf.Ranges!
                .SelectMany(range => layout.Restrict([new CompareCondition(first, Comparison.Equal, range.Low, ordersNull: false), .. others]) ?? []);
            return (Normalize(union, model.Scope), true);
        }

        return layout.Restrict(properties) is { } intervals ? (Normalize(intervals, model.Scope), hasEquality) : null;
    }

    /// <summary>Behind <paramref name="after"/>: the rest of its partition first (if it is one of them), then the partitions behind it.</summary>
    public static IEnumerable<KeyInterval> After(IReadOnlyList<KeyInterval> intervals, string? after) =>
        after is null ? intervals : intervals.Select(i => i.After(after)).Where(i => !i.IsEmpty);

    private static List<KeyInterval> Normalize(IEnumerable<KeyInterval> intervals, PartitionScope scope)
    {
        // K-10: never a partition outside the store's own, even where a condition names one.
        var below = new KeyInterval("", LibraryKeys.Reserved).Intersect(scope.Bounds);
        return [.. intervals.Select(below.Intersect).Where(i => !i.IsEmpty).Distinct().OrderBy(i => i.Low, StringComparer.Ordinal)];
    }
}
