namespace Bfs.Seed.Storage;

/// <summary>
/// A built-in way to store the values of one property, chosen with
/// <c>StoreBuilder&lt;T&gt;.Column(property, encoding)</c> (SPEC M-11).
/// </summary>
public enum ColumnEncoding
{
    /// <summary>As SPEC M-2 says for the type of the property.</summary>
    Default,

    /// <summary>
    /// An enum as its numeric value: an int column, a long column for enums of <c>uint</c> or <c>long</c>. Undefined values
    /// are stored too. Conditions with equality and ranges are sent to the server (SPEC M-12).
    /// </summary>
    EnumAsInt,

    /// <summary>
    /// A decimal as a double column. Only values that a double holds exactly enough to come back equal can be written, about
    /// 15 significant digits; others are an <see cref="ArgumentException"/>. Trailing zeros (the scale) are not kept.
    /// Conditions with equality and ranges are sent to the server (SPEC M-12).
    /// </summary>
    DecimalAsDouble,
}

/// <summary>Which comparisons on the column of an <see cref="IColumnCodec{TValue, TColumn}"/> mean the same as on the values.</summary>
public enum ColumnComparisons
{
    /// <summary>None: every condition on the property is evaluated by the library on the values read.</summary>
    None,

    /// <summary>
    /// Two values are <see cref="object.Equals(object)"/> exactly when their columns are equal: equality and
    /// <c>Contains</c> are sent to the server.
    /// </summary>
    Equality,

    /// <summary>
    /// Also the order of the columns (ordinal for text) is that of <see cref="IComparable"/> on the values, which the value
    /// type must implement: ranges are sent to the server too. Not for bool, Guid and byte[] columns.
    /// </summary>
    Order,
}

/// <summary>
/// Stores the values of a property in a column of a native type of Table Storage, declared with
/// <c>StoreBuilder&lt;T&gt;.Column(property, codec)</c>
/// (SPEC M-11 to M-15). Null never gets here: it is stored as no column (M-5).
/// </summary>
/// <typeparam name="TValue">The type of the property, without <see cref="Nullable{T}"/>.</typeparam>
/// <typeparam name="TColumn">string, bool, int, long, double, Guid, DateTime, DateTimeOffset or byte[].</typeparam>
public interface IColumnCodec<TValue, TColumn>
    where TValue : notnull
    where TColumn : notnull
{
    /// <summary>Which conditions the server may evaluate on the column. When in doubt, <see cref="ColumnComparisons.None"/>.</summary>
    ColumnComparisons Comparisons { get; }

    /// <summary>The column for a value. Must not return null. Decode(Encode(v)) must equal v (SPEC M-3); the library does not check it.</summary>
    TColumn Encode(TValue value);

    /// <summary>
    /// The value of a column. A <see cref="FormatException"/>, <see cref="InvalidCastException"/>, <see cref="OverflowException"/> or
    /// <see cref="ArgumentException"/> marks the row as unreadable (an <see cref="InvalidOperationException"/> naming the property).
    /// </summary>
    TValue Decode(TColumn column);
}
