using System.Collections;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A declared index, or the built-in one over the creation time.</summary>
internal sealed class IndexModel
{
    /// <summary>Longest value of a unique index in characters (I-3); for several parts the sum of their texts (I-17).</summary>
    public const int MaxUniqueLength = 256;

    /// <summary>Most distinct elements a record may have in an index over elements (I-23).</summary>
    public const int MaxElements = 40;

    public const string NewestName = "$newest";

    // Rows across partitions hold two keys and the creation, and Azurite takes keys of at most 512 characters.
    private const int MaxValueLengthAcrossPartitions = 160;

    private readonly Func<string, string?>? normalize;
    private readonly string? storeKind;

    public IndexModel(
        string name, IReadOnlyList<PropertyModel> parts, IndexKind kind, bool descending, Func<string, string?>? normalize, string? storeKind,
        bool keysDescending = false, bool isEach = false)
    {
        Name = name;
        Parts = parts;
        Kind = kind;
        Descending = descending;
        KeysDescending = keysDescending;
        IsEach = isEach;
        this.normalize = normalize;
        this.storeKind = storeKind;
        var partCount = Math.Max(parts.Count, 1);
        Layout = kind == IndexKind.OrderedInTable
            ? new OrderedIndexLayout("v", descending, partCount, keysDescending, MaxValueLengthAcrossPartitions)
            : new OrderedIndexLayout(LibraryKeys.OrderedIndexPrefix(storeKind, name), descending, partCount, keysDescending);
        GlobalPartition = LibraryKeys.GlobalIndexPartition(storeKind, name);
    }

    public string Name { get; }

    /// <summary>The indexed properties in order; empty for the index over the creation time, which is no property.</summary>
    public IReadOnlyList<PropertyModel> Parts { get; }

    public IndexKind Kind { get; }

    public bool Descending { get; }

    /// <summary>Records with the same value come in descending key order (Q-18).</summary>
    public bool KeysDescending { get; }

    /// <summary>One entry per element of a collection property (I-22).</summary>
    public bool IsEach { get; }

    public bool IsNewest => Parts.Count == 0;

    public bool HasNormalize => normalize is not null;

    /// <summary>The function of <see cref="IndexOptions.Normalize"/> or of a unique index; null without one.</summary>
    public Func<string, string?>? Normalizer => normalize;

    /// <summary>True for a part whose values the index holds normalized: a string property of an index with a normalizer (I-29).</summary>
    public bool IsNormalized(PropertyModel part) => normalize is not null && part.ValueType == typeof(string) && Parts.Contains(part);

    public bool IsUnique => Kind is IndexKind.UniqueInPartition or IndexKind.UniqueInTable;

    /// <summary>The rows live in the partition of their record and change in its batch (I-1).</summary>
    public bool IsInPartition => Kind is IndexKind.Ordered or IndexKind.UniqueInPartition;

    /// <summary>The names of the parts, for messages and fingerprints.</summary>
    public string PartNames => string.Join(",", Parts.Select(p => p.Name));

    /// <summary>Row keys of a non-unique index: within the partition, or in <see cref="GlobalPartition"/> for <see cref="IndexKind.OrderedInTable"/>.</summary>
    public OrderedIndexLayout Layout { get; }

    /// <summary>PartitionKey of the rows of a non-unique index of scope Global (I-25).</summary>
    public string GlobalPartition { get; }

    /// <summary>
    /// The value to compare. For a unique index null if it is exempt (I-5); a non-unique index holds what the normalizer returns,
    /// also an empty or blank text (I-29).
    /// </summary>
    public object? Comparable(object? value)
    {
        if (normalize is null || value is not string text)
            return value;
        var normalized = normalize(text);
        return IsUnique && string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    /// <summary>
    /// The value the index holds for a record whose properties <paramref name="get"/> returns. Several parts make a
    /// <see cref="CompositeValue"/>; for a unique index it is null as soon as one part is (I-17). Not for <see cref="IsEach"/>.
    /// </summary>
    public object? ValueOf(Func<PropertyModel, object?> get)
    {
        if (Parts.Count == 1)
            return Comparable(get(Parts[0]));

        var values = new object?[Parts.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = Comparable(Utc.AsStored(get(Parts[i])));
            if (values[i] is null && IsUnique)
                return null;
        }

        return new CompositeValue(values);
    }

    /// <summary>All values the index holds for a record: one, or for <see cref="IsEach"/> its distinct elements without nulls.</summary>
    public IEnumerable<object?> ValuesOf(Func<PropertyModel, object?> get)
    {
        if (!IsEach)
            return [ValueOf(get)];
        if (get(Parts[0]) is not IEnumerable elements || ReferenceEquals(elements, StoreModel.Missing))
            return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<object?>();
        foreach (var element in elements)
        {
            if (element is not null && Utc.AsStored(element) is { } stored && seen.Add(KeyPart.Encode(stored)))
                result.Add(stored);
        }

        return result;
    }

    public static bool IsTooLong(object value) => value switch
    {
        string { Length: > MaxUniqueLength } => true,
        CompositeValue composite => composite.Parts.Sum(p => p is string text ? text.Length : 0) > MaxUniqueLength,
        _ => false,
    };

    public string UniqueRow(object comparable) => LibraryKeys.UniqueRow(storeKind, Name, comparable);

    public string ClaimPartition(object comparable) => LibraryKeys.ClaimPartition(storeKind, Name, comparable);
}

/// <summary>The value of an index over several properties. Equal when all parts encode equally.</summary>
internal sealed class CompositeValue(object?[] parts) : IEquatable<CompositeValue>
{
    private string? encoded;

    public IReadOnlyList<object?> Parts => parts;

    /// <summary>The parts as key text, joined by a character no part contains. Null parts are empty.</summary>
    public string Encoded => encoded ??= string.Join(',', parts.Select(p => p is null ? "" : KeyPart.Encode(p)));

    public bool Equals(CompositeValue? other) => other is not null && other.Encoded == Encoded && other.Parts.Count == parts.Length
        && other.Parts.Select(p => p is null).SequenceEqual(parts.Select(p => p is null));

    public override bool Equals(object? obj) => Equals(obj as CompositeValue);

    public override int GetHashCode() => Encoded.GetHashCode(StringComparison.Ordinal);

    public override string ToString() => $"({string.Join(", ", parts)})";
}

internal enum IndexKind
{
    Ordered,
    UniqueInPartition,
    UniqueInTable,

    /// <summary>Non-unique across partitions; its rows live in a reserved partition (I-25).</summary>
    OrderedInTable,
}
