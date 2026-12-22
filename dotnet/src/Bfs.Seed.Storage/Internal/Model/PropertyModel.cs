namespace Bfs.Seed.Storage.Internal;

/// <summary>One stored property. The accessors are compiled once.</summary>
internal sealed class PropertyModel(
    int ordinal, string name, string column, Type declaredType, ColumnCodec codec, FileReferences? files,
    Func<object, object?> getter, Action<object, object?>? setter)
{
    /// <summary>Position in the value arrays of <see cref="StoreModel"/>.</summary>
    public int Ordinal => ordinal;

    public string Name => name;

    public string Column => column;

    public Type DeclaredType => declaredType;

    /// <summary>The type without Nullable.</summary>
    public Type ValueType { get; } = Nullable.GetUnderlyingType(declaredType) ?? declaredType;

    public bool IsNullable { get; } = !declaredType.IsValueType || Nullable.GetUnderlyingType(declaredType) is not null;

    public ColumnCodec Codec => codec;

    /// <summary>Set for properties that hold references to files (F-7).</summary>
    public FileReferences? Files => files;

    /// <summary>Part of the record or partition key: never null, restored from the key if its column is missing.</summary>
    public bool IsKey { get; set; }

    public object? Get(object instance)
    {
        var value = getter(instance);
        return codec.IsNull(value) ? null : value;
    }

    /// <summary>Null for properties that only the constructor can set.</summary>
    public Action<object, object?>? Setter => setter;
}
