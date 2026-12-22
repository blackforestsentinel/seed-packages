using System.Reflection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Everything known about a registered type. Records are handled as arrays with one value per property, in the order of
/// <see cref="Properties"/>; <see cref="Missing"/> stands for a column the row does not have.
/// </summary>
internal sealed partial class StoreModel
{
    public static readonly object Missing = new();

    private readonly Func<object?[], object> constructor;
    private readonly IReadOnlyList<ConstructorParameter> parameters;
    private readonly Lazy<object?[]> defaults;

    public StoreModel(
        Type type, string table, string? kind, IReadOnlyList<PropertyModel> properties, string? fixedPartition,
        IReadOnlyList<PropertyModel> partition, IReadOnlyList<PropertyModel> key, IReadOnlyList<IndexModel> indexes, bool tracksAdded,
        bool tracksAddedAcrossPartitions, Func<object?[], object> constructor, IReadOnlyList<ConstructorParameter> parameters,
        bool rawKeys = false, RawKeyFormat? rawPartition = null, RawKeyFormat? rawKey = null, PartitionScope? scope = null)
    {
        RawKeys = rawKeys;
        Scope = scope ?? PartitionScope.All;
        Type = type;
        Table = table;
        Kind = kind;
        Properties = properties;
        FixedPartition = fixedPartition;
        PartitionLayout = new KeyLayout("", partition, rawPartition);
        KeyLayout = new KeyLayout(LibraryKeys.RecordPrefix(kind), key, rawKey);
        Indexes = indexes;
        Newest = tracksAdded ? new IndexModel(IndexModel.NewestName, [], IndexKind.Ordered, descending: true, null, kind) : null;
        NewestAcrossPartitions = tracksAddedAcrossPartitions ? new OrderedIndexLayout(LibraryKeys.Reserved, descending: true) : null;
        this.constructor = constructor;
        this.parameters = parameters;
        FileProperties = [.. properties.Where(p => p.Files is not null)];
        CanOverflow = properties.Any(p => p.Codec.CanOverflow && !p.IsKey);
        defaults = new Lazy<object?[]>(FindDefaults);
    }

    public Type Type { get; }

    public string Table { get; }

    public string? Kind { get; }

    public IReadOnlyList<PropertyModel> Properties { get; }

    /// <summary>PartitionKey of all records if the store has a single partition.</summary>
    public string? FixedPartition { get; }

    public KeyLayout PartitionLayout { get; }

    /// <summary>Partition and record keys are stored as they are (K-7).</summary>
    public bool RawKeys { get; }

    /// <summary>The partitions the store owns (K-10).</summary>
    public PartitionScope Scope { get; }

    public KeyLayout KeyLayout { get; }

    public IReadOnlyList<IndexModel> Indexes { get; }

    /// <summary>The index over the creation time within a partition; null without TrackAdded.</summary>
    public IndexModel? Newest { get; }

    /// <summary>Row keys of the rows of N-7; null without acrossPartitions.</summary>
    public OrderedIndexLayout? NewestAcrossPartitions { get; }

    /// <summary>Declared with LargeUnitsOfWork(); what counts is the table, see <see cref="StoreRegistry.UsesLargeUnits"/>.</summary>
    public bool UsesLargeUnits { get; init; }

    public string NewestPartition => LibraryKeys.NewestPartition(Kind);

    public IReadOnlyList<PropertyModel> FileProperties { get; }

    /// <summary>A property can need a blob, so a write has to look for old ones.</summary>
    public bool CanOverflow { get; }

    /// <summary>Other rows depend on the values of the record, so a write has to know the old ones.</summary>
    public bool HasDependents => Indexes.Count > 0 || Newest is not null || FileProperties.Count > 0;

    /// <summary>True for properties whose old value a write has to know.</summary>
    public bool IsDependency(PropertyModel property) => property.Files is not null || Indexes.Any(i => i.Parts.Contains(property));

    /// <summary>The non-unique indexes of scope Global, whose rows are written outside the batch (I-25).</summary>
    public IEnumerable<IndexModel> GlobalIndexes => Indexes.Where(i => i.Kind == IndexKind.OrderedInTable);

    /// <summary>Records note the write that created them, so that rows outside their partition can tell creations apart (N-7, I-26).</summary>
    public bool TracksCreation => NewestAcrossPartitions is not null || Indexes.Any(i => i.Kind == IndexKind.OrderedInTable);

    public PropertyModel? FindProperty(MemberInfo member) =>
        member is PropertyInfo ? Properties.FirstOrDefault(p => p.Name == member.Name) : null;

    public object?[] GetValues(object instance)
    {
        var values = new object?[Properties.Count];
        for (var i = 0; i < values.Length; i++)
            values[i] = Properties[i].Get(instance);
        return values;
    }

    /// <summary>The stored properties the constructor takes.</summary>
    public IEnumerable<PropertyModel> ConstructorProperties => parameters.Select(p => p.Property).OfType<PropertyModel>();

    /// <summary>The value a missing column stands for (M-5); <see cref="Missing"/> if the type does not reveal it.</summary>
    public object? DefaultOf(PropertyModel property) => defaults.Value[property.Ordinal];

    /// <summary>The value of a property, with the default in place of a missing column.</summary>
    public object? ValueOf(object?[] values, PropertyModel property)
    {
        var value = values[property.Ordinal];
        if (!ReferenceEquals(value, Missing))
            return value;
        value = DefaultOf(property);
        return ReferenceEquals(value, Missing) ? null : value;
    }

    public string PartitionKeyOf(object?[] values) =>
        Scope.Check(FixedPartition ?? PartitionLayout.Encode([.. PartitionLayout.Parts.Select(p => values[p.Ordinal])], "partition"), Type);

    public string RowKeyOf(object?[] values) => KeyLayout.Encode([.. KeyLayout.Parts.Select(p => values[p.Ordinal])], "key");

    public string PartitionKeyOf(Key key) => Scope.Check(
        FixedPartition is not null && key.Parts is [string text] && !string.IsNullOrWhiteSpace(text)
            ? RawKeys ? RawKeyText.Check(text, "partition") : KeyLayout.EncodeFixedPartition(text)
            : FixedPartition is not null
                ? throw new ArgumentException("The partition of this store is a single string.")
                : PartitionLayout.Encode(key.Parts, "partition"),
        Type);

    public string RowKeyOf(Key key) => KeyLayout.Encode(key.Parts, "key");

    public object Create(object?[] values)
    {
        var arguments = new object?[parameters.Count];
        for (var i = 0; i < arguments.Length; i++)
        {
            var value = parameters[i].Property is { } property ? values[property.Ordinal] : Missing;
            arguments[i] = ReferenceEquals(value, Missing) ? parameters[i].Default : value;
        }

        var instance = constructor(arguments);

        // Properties without a column keep what the constructor or their initializer gave them.
        foreach (var property in Properties)
        {
            var value = values[property.Ordinal];
            if (property.Setter is { } set && !ReferenceEquals(value, Missing))
                set(instance, value);
        }

        return instance;
    }

    private object?[] FindDefaults()
    {
        var missing = new object?[Properties.Count];
        Array.Fill(missing, Missing);
        foreach (var useSubstitutes in new[] { false, true })
        {
            try
            {
                // A constructor may reject null, so the second attempt passes empty strings instead.
                if (useSubstitutes)
                {
                    foreach (var property in parameters.Where(p => p.Default is null).Select(p => p.Property).OfType<PropertyModel>())
                    {
                        if (property.ValueType == typeof(string))
                            missing[property.Ordinal] = "";
                    }
                }

                var found = GetValues(Create(missing));
                if (useSubstitutes)
                {
                    SetParameterDefaults(found);
                }

                return found;
            }
            catch (Exception)
            {
                // The type checks its arguments; its defaults stay unknown.
            }
        }

        Array.Fill(missing, Missing);
        SetParameterDefaults(missing);
        return missing;
    }

    private void SetParameterDefaults(object?[] values)
    {
        foreach (var parameter in parameters)
        {
            if (parameter.Property is { } property)
                values[property.Ordinal] = parameter.Default;
        }
    }
}

/// <summary>A constructor parameter, the stored property it sets (null: an ignored one) and its value if the column is missing.</summary>
internal sealed record ConstructorParameter(PropertyModel? Property, object? Default);
