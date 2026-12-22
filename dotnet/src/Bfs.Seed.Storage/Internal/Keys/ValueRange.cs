namespace Bfs.Seed.Storage.Internal;

/// <summary>A set of values of one property, before it is encoded for a key or an index. Open ends are null.</summary>
internal sealed record ValueRange(object? Low = null, bool LowExclusive = false, object? High = null, bool HighExclusive = false, string? Prefix = null)
{
    public static ValueRange Equal(object value) => new(value, false, value, false) { IsPoint = true };

    public static ValueRange StartingWith(string prefix) => new(Prefix: prefix);

    public bool IsPoint { get; private init; }
}
