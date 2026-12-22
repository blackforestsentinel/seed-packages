using System.Globalization;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Encodes the values allowed in keys and indexes so that the text orders like the value.</summary>
internal static class KeyPart
{
    private static readonly Type[] SupportedTypes =
        [typeof(string), typeof(Guid), typeof(int), typeof(long), typeof(bool), typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly)];

    public static bool IsSupported(Type type) => type.IsEnum || SupportedTypes.Contains(type);

    /// <summary>The value as the type of the property, or null if it does not fit: exactly that type, or int for long.</summary>
    public static object? Fit(object value, Type type) => value switch
    {
        int number when type == typeof(long) => (long)number,
        _ when value.GetType() == type => value,
        _ => null,
    };

    public static string Encode(object value) => value switch
    {
        string text => KeyText.Encode(text),
        Guid guid => guid.ToString("N"),
        int number => ((uint)number ^ 0x8000_0000u).ToString("X8", CultureInfo.InvariantCulture),
        long number => Sortable(number),
        bool flag => flag ? "1" : "0",
        DateTime time => Sortable(Utc.From(time).UtcTicks),
        DateTimeOffset time => Sortable(time.UtcTicks),
        DateOnly date => date.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
        Enum member => KeyText.Encode(member.ToString()),
        CompositeValue composite => composite.Encoded,
        _ => throw new ArgumentException($"{value.GetType().Name} cannot be part of a key."),
    };

    public static object? Decode(ReadOnlySpan<char> text, Type type)
    {
        if (type == typeof(string))
            return KeyText.Decode(text);
        if (type == typeof(Guid))
            return Guid.TryParseExact(text, "N", out var guid) ? guid : null;
        if (type == typeof(int))
            return uint.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number) ? (int)(number ^ 0x8000_0000u) : null;
        if (type == typeof(long))
            return FromSortable(text) is { } value ? value : null;
        if (type == typeof(bool))
            return text is "1" ? true : text is "0" ? false : null;
        if (type == typeof(DateTime))
            return FromSortable(text) is { } ticks && ticks >= 0 && ticks <= DateTime.MaxValue.Ticks ? new DateTime(ticks, DateTimeKind.Utc) : null;
        if (type == typeof(DateTimeOffset))
            return FromSortable(text) is { } ticks && ticks >= 0 && ticks <= DateTime.MaxValue.Ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        if (type == typeof(DateOnly))
            return DateOnly.TryParseExact(text, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
        return KeyText.Decode(text) is { } name && Enum.TryParse(type, name, ignoreCase: true, out var member) ? member : null;
    }

    private static string Sortable(long number) => ((ulong)number ^ 0x8000_0000_0000_0000ul).ToString("X16", CultureInfo.InvariantCulture);

    private static long? FromSortable(ReadOnlySpan<char> text) =>
        ulong.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var number) ? (long)(number ^ 0x8000_0000_0000_0000ul) : null;
}

internal static class Utc
{
    /// <summary>The earliest date Table Storage accepts.</summary>
    public static readonly DateTimeOffset Minimum = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>The value a property has once it was stored: a DateTime in UTC, everything else unchanged.</summary>
    public static object? AsStored(object? value) => value is DateTime { Kind: not DateTimeKind.Utc } time ? From(time).UtcDateTime : value;

    /// <summary>Local times are converted, unspecified ones taken as UTC (M-3).</summary>
    public static DateTimeOffset From(DateTime time) => time.Kind == DateTimeKind.Local
        ? new DateTimeOffset(time.ToUniversalTime().Ticks, TimeSpan.Zero)
        : new DateTimeOffset(time.Ticks, TimeSpan.Zero);
}
