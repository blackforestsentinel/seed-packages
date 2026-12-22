using System.Globalization;
using System.Linq.Expressions;
using System.Collections.Immutable;
using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

/// <summary>How the values of one property type are stored in a column (M-2).</summary>
internal enum ColumnKind
{
    String,
    Bool,
    Int,
    Long,
    Double,
    Guid,
    DateTime,
    DateTimeOffset,
    Bytes,
    Decimal,
    Enum,
    DateOnly,
    TimeSpan,
    Json,
}

/// <summary>Converts between property values and column values. Null never gets here: it is an absent column.</summary>
internal sealed class ColumnCodec
{
    private readonly Type type;
    private readonly Func<object, bool>? isDefaultArray;
    private readonly ColumnSpec? spec;

    /// <summary>The codec of the column type of a custom codec, for the checks of M-7 and lenient reading.</summary>
    private readonly ColumnCodec? native;

    public ColumnCodec(Type valueType, ColumnSpec? spec = null)
    {
        type = valueType;
        Kind = KindOf(valueType);
        this.spec = spec is { Encoding: ColumnEncoding.Default, Json: null, Custom: null } ? null : spec;
        if (spec?.Custom is { } custom)
            native = new ColumnCodec(custom.ColumnType);
        StoredKind = spec switch
        {
            { Custom: not null } => native!.Kind,
            { Encoding: ColumnEncoding.EnumAsInt } => IsLongEnum(valueType) ? ColumnKind.Long : ColumnKind.Int,
            { Encoding: ColumnEncoding.DecimalAsDouble } => ColumnKind.Double,
            _ => Kind,
        };
        if (valueType.IsGenericType && valueType.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
        {
            var value = Expression.Parameter(typeof(object));
            isDefaultArray = Expression.Lambda<Func<object, bool>>(Expression.Property(Expression.Convert(value, valueType), "IsDefault"), value).Compile();
        }
    }

    /// <summary>The kind of the property's type (M-2).</summary>
    public ColumnKind Kind { get; }

    /// <summary>The kind of the column written: that of the type, unless an encoding or codec says otherwise (M-11).</summary>
    public ColumnKind StoredKind { get; }

    /// <summary>The column is not stored as M-2 says: conditions need <see cref="TryEncodeForFilter"/> (M-12, M-13).</summary>
    public bool IsEncoded => spec is { Encoding: not ColumnEncoding.Default } or { Custom: not null };

    /// <summary>A codec of the app; conditions on the property follow its <see cref="ColumnComparisons"/>.</summary>
    public CustomCodec? Custom => spec?.Custom;

    /// <summary>Only these can be longer than a column allows.</summary>
    public bool CanOverflow => StoredKind is ColumnKind.String or ColumnKind.Bytes or ColumnKind.Json;

    /// <summary>Whether a comparison on the property can be evaluated with the values of the property's type (M-13).</summary>
    public bool Supports(bool isEquality) =>
        spec?.Custom is not { } custom || custom.Comparisons == ColumnComparisons.Order || isEquality && custom.Comparisons == ColumnComparisons.Equality;

    /// <summary>
    /// The value of a condition as the column holds it, of <see cref="StoredKind"/>; false if the server cannot compare it so that
    /// the result is that of the values (M-12, M-13).
    /// </summary>
    public bool TryEncodeForFilter(object value, bool isEquality, out object? column)
    {
        column = null;
        try
        {
            switch (spec)
            {
                case { Custom: { } custom }:
                    if (!Supports(isEquality) || custom.Comparisons == ColumnComparisons.None || custom.Encode(value) is not { } encoded)
                        return false;
                    column = encoded;
                    return true;
                case { Encoding: ColumnEncoding.EnumAsInt }:
                    column = ToColumn(value, "", DefaultJson.Options);
                    return true;
                case { Encoding: ColumnEncoding.DecimalAsDouble }:
                    column = DoubleOf((decimal)value);
                    return DecimalOf((double)column) == (decimal)value;
                default:
                    return false;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or FormatException or InvalidCastException or OverflowException)
        {
            return false;
        }
    }

    /// <summary>An uninitialized ImmutableArray counts as null; its serializer throws.</summary>
    public bool IsNull(object? value) => value is null || isDefaultArray is not null && isDefaultArray(value);

    public object ToColumn(object value, string property, JsonSerializerOptions json) => spec switch
    {
        null => ToNativeColumn(value, property, json),
        { Custom: { } custom } => native!.ToColumn(
            custom.Encode(value) ?? throw new ArgumentException($"The codec {custom.Name} of {property} returned null.", property), property, json),
        { Encoding: ColumnEncoding.EnumAsInt } => StoredKind == ColumnKind.Long
            ? (object)Convert.ToInt64(value, CultureInfo.InvariantCulture)
            : Convert.ToInt32(value, CultureInfo.InvariantCulture),
        { Encoding: ColumnEncoding.DecimalAsDouble } => DecimalToDouble((decimal)value, property),
        { Json: { } options } => ToNativeColumn(value, property, options),
        _ => ToNativeColumn(value, property, json),
    };

    private object ToNativeColumn(object value, string property, JsonSerializerOptions json) => Kind switch
    {
        ColumnKind.String or ColumnKind.Bool or ColumnKind.Int or ColumnKind.Long or ColumnKind.Guid or ColumnKind.Bytes => value,
        ColumnKind.Double => double.IsFinite((double)value)
            ? value
            : throw new ArgumentException($"{property} is {((double)value).ToString(CultureInfo.InvariantCulture)}; Table Storage cannot store that.", property),
        ColumnKind.DateTime => CheckDate(Utc.From((DateTime)value), property),
        ColumnKind.DateTimeOffset => CheckDate(((DateTimeOffset)value).ToUniversalTime(), property),
        ColumnKind.Decimal => DecimalText((decimal)value),
        ColumnKind.Enum => value.ToString()!,
        ColumnKind.DateOnly => ((DateOnly)value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        ColumnKind.TimeSpan => ((TimeSpan)value).Ticks,
        _ => ToJson(value, property, json),
    };

    private string ToJson(object value, string property, JsonSerializerOptions json)
    {
        try
        {
            return JsonSerializer.Serialize(value, type, json);
        }
        catch (StrictJson.HalfSurrogateException exception)
        {
            throw new ArgumentException($"{property} holds text with half a surrogate pair; a value stored as JSON cannot keep that.", property, exception);
        }
        catch (ArgumentException exception)
        {
            // The serializer, about NaN and infinities: it does not say where.
            throw new ArgumentException($"{property} cannot be stored as JSON: {exception.Message}", property, exception);
        }
    }

    /// <summary>
    /// Lenient where a column was written by other code, e.g. an int column for a long property, or in the other encoding
    /// (M-15).
    /// </summary>
    public object? FromColumn(object column, string property, JsonSerializerOptions json)
    {
        if (spec is { Custom: { } custom })
        {
            var stored = native!.FromColumn(column, property, json)!;
            try
            {
                return custom.Decode(stored);
            }
            catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException or ArgumentException)
            {
                throw new UnreadableRecordException($"The codec {custom.Name} cannot read the column of {property}: {column.GetType().Name} '{column}'.", exception);
            }
        }

        try
        {
            if (spec is { Encoding: ColumnEncoding.EnumAsInt })
            {
                return column is string name
                    ? Enum.Parse(type, name, ignoreCase: true)
                    : Enum.ToObject(type, Convert.ChangeType(column is int or long ? column : throw new InvalidCastException(), Enum.GetUnderlyingType(type), CultureInfo.InvariantCulture));
            }

            if (spec is { Encoding: ColumnEncoding.DecimalAsDouble })
            {
                return column switch
                {
                    string text => decimal.Parse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture),
                    double number => DecimalOf(number),
                    _ => Convert.ToDecimal(column, CultureInfo.InvariantCulture),
                };
            }

            if (spec is { Json: { } options })
                json = options;

            return Kind switch
            {
                ColumnKind.String => column as string ?? Convert.ToString(column, CultureInfo.InvariantCulture),
                ColumnKind.Bool => column is bool ? column : Convert.ToBoolean(column, CultureInfo.InvariantCulture),
                ColumnKind.Int => column is int ? column : Convert.ToInt32(column, CultureInfo.InvariantCulture),
                ColumnKind.Long => column is long ? column : Convert.ToInt64(column, CultureInfo.InvariantCulture),
                ColumnKind.Double => column is double ? column : Convert.ToDouble(column, CultureInfo.InvariantCulture),
                ColumnKind.Guid => column is Guid ? column : Guid.Parse((string)column),
                ColumnKind.DateTime => ToDate(column).UtcDateTime,
                ColumnKind.DateTimeOffset => ToDate(column),
                ColumnKind.Bytes => (byte[])column,
                ColumnKind.Decimal => column is double number ? DecimalOf(number) : Convert.ToDecimal(column, CultureInfo.InvariantCulture),
                ColumnKind.Enum => Enum.Parse(type, Convert.ToString(column, CultureInfo.InvariantCulture)!, ignoreCase: true),
                ColumnKind.DateOnly => DateOnly.ParseExact((string)column, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                ColumnKind.TimeSpan => TimeSpan.FromTicks(Convert.ToInt64(column, CultureInfo.InvariantCulture)),
                _ => JsonSerializer.Deserialize((string)column, type, json),
            };
        }
        catch (Exception exception) when (exception is FormatException or InvalidCastException or OverflowException or ArgumentException)
        {
            throw new UnreadableRecordException($"The column of {property} holds {column.GetType().Name} '{column}', which is no {type.Name}.", exception);
        }
    }

    private static bool IsLongEnum(Type type) => type.IsEnum && Enum.GetUnderlyingType(type) is var underlying && (underlying == typeof(long) || underlying == typeof(uint) || underlying == typeof(ulong));

    /// <summary>Only a value that comes back equal (M-3); like M-7 otherwise.</summary>
    private static double DecimalToDouble(decimal value, string property)
    {
        var number = DoubleOf(value);
        bool exact;
        try
        {
            exact = DecimalOf(number) == value;
        }
        catch (OverflowException)
        {
            exact = false;
        }

        return exact
            ? number == 0 ? 0.0 : number
            : throw new ArgumentException($"{property} is {value.ToString(CultureInfo.InvariantCulture)}, which a double column does not hold exactly (DecimalAsDouble).", property);
    }

    /// <summary>
    /// The double nearest to a decimal. Through text, because the conversion operators of the runtimes differ (P-1): .NET 11
    /// converts a double to the exact decimal of its binary value (0.1 to 0.1000000000000000055511151231), .NET 10 rounds to
    /// 15 digits.
    /// </summary>
    private static double DoubleOf(decimal value) => double.Parse(value.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>The decimal of the shortest text that reads back as the double, on every runtime. NaN and infinities are a FormatException.</summary>
    private static decimal DecimalOf(double value) =>
        decimal.Parse(value.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>Keeps the scale, but not a negative zero, so that equal numbers differ only in trailing zeros.</summary>
    public static string DecimalText(decimal value) => (value == 0 ? Math.Abs(value) : value).ToString(CultureInfo.InvariantCulture);

    private static ColumnKind KindOf(Type type) =>
        type == typeof(string) ? ColumnKind.String
        : type == typeof(bool) ? ColumnKind.Bool
        : type == typeof(int) ? ColumnKind.Int
        : type == typeof(long) ? ColumnKind.Long
        : type == typeof(double) ? ColumnKind.Double
        : type == typeof(Guid) ? ColumnKind.Guid
        : type == typeof(DateTime) ? ColumnKind.DateTime
        : type == typeof(DateTimeOffset) ? ColumnKind.DateTimeOffset
        : type == typeof(byte[]) ? ColumnKind.Bytes
        : type == typeof(decimal) ? ColumnKind.Decimal
        : type.IsEnum ? ColumnKind.Enum
        : type == typeof(DateOnly) ? ColumnKind.DateOnly
        : type == typeof(TimeSpan) ? ColumnKind.TimeSpan
        : ColumnKind.Json;

    private static DateTimeOffset CheckDate(DateTimeOffset time, string property) => time >= Utc.Minimum
        ? time
        : throw new ArgumentException($"{property} is {time:yyyy-MM-dd}; Table Storage stores dates from 1601-01-01.", property);

    private static DateTimeOffset ToDate(object column) => column switch
    {
        DateTimeOffset time => time.ToUniversalTime(),
        DateTime time => Utc.From(time),
        _ => DateTimeOffset.Parse((string)column, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal),
    };
}
