using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

/// <summary>How a declaration wants one property stored, instead of M-2 (M-11).</summary>
internal sealed class ColumnSpec
{
    private ColumnSpec(ColumnEncoding encoding, JsonSerializerOptions? json, CustomCodec? custom, string? problem)
    {
        Encoding = encoding;
        Json = json;
        Custom = custom;
        Problem = problem;
    }

    public ColumnEncoding Encoding { get; }

    /// <summary>Options for a JSON column (M-14).</summary>
    public JsonSerializerOptions? Json { get; }

    /// <summary>A codec of the app (M-13).</summary>
    public CustomCodec? Custom { get; }

    /// <summary>What is wrong with the declaration itself; reported by AddStore.</summary>
    public string? Problem { get; }

    public static ColumnSpec Of(ColumnEncoding encoding) =>
        new(encoding, null, null, Enum.IsDefined(encoding) ? null : $"the encoding {(int)encoding} is not defined");

    public static ColumnSpec OfJson(JsonSerializerOptions? options) =>
        new(ColumnEncoding.Default, options is null ? null : StrictJson.For(options), null, options is null ? "the JSON options are null" : null);

    public static ColumnSpec Of<TValue, TColumn>(IColumnCodec<TValue, TColumn>? codec)
        where TValue : notnull
        where TColumn : notnull
    {
        if (codec is null)
            return new(ColumnEncoding.Default, null, null, "the codec is null");
        var comparisons = codec.Comparisons;
        if (!Enum.IsDefined(comparisons))
            return new(ColumnEncoding.Default, null, null, $"the codec {codec.GetType().Name} declares the undefined comparisons {(int)comparisons}");
        var custom = new CustomCodec(
            typeof(TValue), typeof(TColumn), comparisons, codec.GetType().Name,
            value => codec.Encode((TValue)value),
            column => codec.Decode((TColumn)column));
        return new(ColumnEncoding.Default, null, custom, null);
    }
}

/// <summary>An <see cref="IColumnCodec{TValue, TColumn}"/> without its type parameters.</summary>
internal sealed record CustomCodec(
    Type ValueType, Type ColumnType, ColumnComparisons Comparisons, string Name, Func<object, object?> Encode, Func<object, object?> Decode);
