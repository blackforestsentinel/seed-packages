namespace Bfs.Seed.Storage.Internal;

/// <summary>Keys from <paramref name="Low"/> (exclusive if <paramref name="LowExclusive"/>) up to but not including <paramref name="High"/>.</summary>
internal readonly record struct KeyInterval(string Low, string High, bool LowExclusive = false)
{
    /// <summary>Sorts before every character that can follow in a key, so [key, key + Successor) holds only that key.</summary>
    public const char Successor = '!';

    /// <summary>Sorts after every character that can follow in a key, so [prefix, prefix + PrefixEnd) holds all its extensions.</summary>
    public const char PrefixEnd = '}';

    public static KeyInterval Point(string key) => new(key, key + Successor);

    public static KeyInterval Prefix(string prefix) => new(prefix, prefix + PrefixEnd);

    public bool IsPoint => !LowExclusive && High.Length == Low.Length + 1 && High[^1] == Successor && High.StartsWith(Low, StringComparison.Ordinal);

    public bool IsEmpty => string.CompareOrdinal(Low, High) >= 0;

    public KeyInterval Intersect(KeyInterval other)
    {
        var low = string.CompareOrdinal(Low, other.Low);
        return new KeyInterval(
            low >= 0 ? Low : other.Low,
            string.CompareOrdinal(High, other.High) <= 0 ? High : other.High,
            low == 0 ? LowExclusive || other.LowExclusive : low > 0 ? LowExclusive : other.LowExclusive);
    }

    /// <summary>The part behind <paramref name="key"/>.</summary>
    public KeyInterval After(string key) => Intersect(new KeyInterval(key, High, LowExclusive: true));

    /// <summary>The same or a slightly larger interval with bounds no longer than a key, for conditions with very long values.</summary>
    public KeyInterval Clamp() => new(
        Low.Length <= KeyText.MaxLength ? Low : Low[..KeyText.MaxLength],
        High.Length <= KeyText.MaxLength + 1 ? High : High[..KeyText.MaxLength] + PrefixEnd,
        LowExclusive && Low.Length <= KeyText.MaxLength);

    public static IReadOnlyList<KeyInterval> Intersect(IReadOnlyList<KeyInterval> left, IReadOnlyList<KeyInterval> right) =>
        [.. left.SelectMany(a => right.Select(a.Intersect)).Where(i => !i.IsEmpty).Distinct().OrderBy(i => i.Low, StringComparer.Ordinal)];

    public TableFilter ToFilter(string column) => IsPoint
        ? new TableFilter.Compare(column, CompareOperator.Equal, Low)
        : new TableFilter.And([
            new TableFilter.Compare(column, LowExclusive ? CompareOperator.GreaterThan : CompareOperator.GreaterThanOrEqual, Low),
            new TableFilter.Compare(column, CompareOperator.LessThan, High)]);
}
