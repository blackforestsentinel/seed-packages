using System.Globalization;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The text of raw keys (K-7): what Table Storage accepts (B-3), below the keys reserved for the library (K-5).</summary>
internal static class RawKeyText
{
    /// <summary>First character of the keys reserved for the library; raw keys start below it.</summary>
    public const char Reserved = '~';

    /// <summary>Every raw key: all text below the reserved keys.</summary>
    public static KeyInterval Whole { get; } = new("", LibraryKeys.Reserved);

    /// <summary>What keeps a text from being part of a raw key, or null.</summary>
    public static string? Problem(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c is '/' or '\\' or '#' or '?')
                return $"contains '{c}', which Table Storage does not allow in keys";
            if (char.IsControl(c))
                return $"contains the control character U+{(int)c:X4}";
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                i++;
            else if (char.IsSurrogate(c))
                return "contains half a surrogate pair";
        }

        return null;
    }

    /// <summary>What keeps a text from being a whole raw key, or null.</summary>
    public static string? KeyProblem(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return "is empty";
        if (key.Length > KeyText.MaxLength)
            return $"has {key.Length} characters; {KeyText.MaxLength} are allowed";
        if (key[0] >= Reserved)
            return $"starts with '{key[0]}'; raw keys start with a character below '{Reserved}', the keys behind are reserved for the library";
        return Problem(key);
    }

    /// <exception cref="ArgumentException">the key cannot be stored as it is</exception>
    public static string Check(string key, string what) =>
        KeyProblem(key) is { } problem ? throw new ArgumentException($"The {what} '{Shown(key)}' {problem}.") : key;

    /// <summary>The smallest text behind all that start with the prefix, or null if there is none that can be sent.</summary>
    public static string? After(string prefix)
    {
        for (var length = prefix.Length; length > 0; length--)
        {
            // Characters from the surrogates on have no successor that is certain to be well-formed; a shorter prefix covers more.
            if (prefix[length - 1] < '\uD7FF')
                return prefix[..(length - 1)] + (char)(prefix[length - 1] + 1);
        }

        return null;
    }

    /// <summary>All raw keys that start with the prefix, or a little more.</summary>
    public static KeyInterval StartingWith(string prefix) =>
        prefix.Length == 0 ? Whole : Whole.Intersect(new KeyInterval(prefix, After(prefix) ?? Whole.High));

    public static string Shown(string text) => text.Length <= 80 ? text : text[..80] + "...";
}

/// <summary>
/// How a raw RowKey or PartitionKey is composed of properties (K-8): fixed text with one place per property, like
/// "tu|{0}|{1}". The text behind a place ends its part, so a part must not contain it; that keeps different values apart
/// and lets a key be taken apart again (M-8). Keys order as their text does.
/// </summary>
internal sealed class RawKeyFormat
{
    private const string DateTimeDefault = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
    private const string DateOnlyDefault = "yyyy-MM-dd";

    /// <summary>literals[0] stands before the first part, literals[i + 1] behind part i.</summary>
    private readonly string[] literals;
    private readonly string?[] formats;
    private readonly IReadOnlyList<PropertyModel> parts;

    private RawKeyFormat(IReadOnlyList<PropertyModel> parts, string[] literals, string?[] formats)
    {
        this.parts = parts;
        this.literals = literals;
        this.formats = formats;
    }

    /// <summary>The text every key of this format starts with.</summary>
    public string LeadingText => literals[0];

    /// <summary>True if keys order as the values of the only part do: one string with nothing behind it.</summary>
    public bool OrdersLikeItsPart => parts.Count == 1 && parts[0].ValueType == typeof(string) && literals[1].Length == 0;

    /// <summary>Parses a format; null stands for "{0}".</summary>
    /// <exception cref="FormatException">the format is wrong; the message completes "the format ..."</exception>
    public static RawKeyFormat Parse(string? format, IReadOnlyList<PropertyModel> parts)
    {
        if (format is null)
        {
            if (parts.Count != 1)
                throw new FormatException($"is missing: a raw key of {parts.Count} properties needs a format that says how they are joined");
            return Checked(new RawKeyFormat(parts, ["", ""], [null]));
        }

        var literals = new List<string>();
        var formats = new List<string?>();
        var text = new StringBuilder();
        for (var i = 0; i < format.Length; i++)
        {
            var c = format[i];
            if (c is '{' or '}' && i + 1 < format.Length && format[i + 1] == c)
            {
                text.Append(c);
                i++;
            }
            else if (c == '{')
            {
                var end = format.IndexOf('}', i);
                if (end < 0)
                    throw new FormatException($"'{format}' has a place that is not closed");
                var place = format[(i + 1)..end];
                var colon = place.IndexOf(':');
                var number = colon < 0 ? place : place[..colon];
                if (number != formats.Count.ToString(CultureInfo.InvariantCulture))
                    throw new FormatException($"'{format}' must name its places {{0}}, {{1}} and so on, in this order; found {{{place}}}");
                if (formats.Count > 0 && text.Length == 0)
                    throw new FormatException($"'{format}' has two places without text between them, so their parts could not be told apart");
                literals.Add(text.ToString());
                text.Clear();
                formats.Add(colon < 0 ? null : place[(colon + 1)..]);
                i = end;
            }
            else if (c == '}')
            {
                throw new FormatException($"'{format}' has a '}}' without a place; write '}}}}' for the character");
            }
            else
            {
                text.Append(c);
            }
        }

        literals.Add(text.ToString());
        if (formats.Count != parts.Count)
            throw new FormatException($"'{format}' has {formats.Count} places for {parts.Count} properties");
        return Checked(new RawKeyFormat(parts, [.. literals], [.. formats]));
    }

    /// <summary>Composes the key of one value per part. Throws <see cref="ArgumentException"/> for everything K-1, K-7 and K-8 forbid.</summary>
    public string Encode(IReadOnlyList<object?> values, string what)
    {
        if (values.Count != parts.Count)
            throw new ArgumentException($"The {what} has {values.Count} parts instead of {parts.Count}.");

        var key = new StringBuilder(literals[0]);
        for (var i = 0; i < parts.Count; i++)
        {
            var value = values[i] ?? throw new ArgumentException($"Part {parts[i].Name} of the {what} is null.");
            var fitting = KeyPart.Fit(value, parts[i].ValueType)
                ?? throw new ArgumentException($"Part {parts[i].Name} of the {what} must be {parts[i].ValueType.Name}, not {value.GetType().Name}.");
            if (fitting is string text && string.IsNullOrWhiteSpace(text))
                throw new ArgumentException($"Part {parts[i].Name} of the {what} is empty.");
            var part = Text(i, fitting);
            if (PartProblem(i, part) is { } problem)
                throw new ArgumentException($"Part {parts[i].Name} of the {what} ('{RawKeyText.Shown(part)}') {problem}.");
            key.Append(part).Append(literals[i + 1]);
        }

        return RawKeyText.Check(key.ToString(), what);
    }

    /// <summary>The values of the parts, or null for a key that this format does not produce.</summary>
    public object?[]? Decode(string key)
    {
        if (!key.StartsWith(literals[0], StringComparison.Ordinal))
            return null;
        var values = new object?[parts.Count];
        var position = literals[0].Length;
        for (var i = 0; i < parts.Count; i++)
        {
            var end = literals[i + 1].Length == 0 ? key.Length : key.IndexOf(literals[i + 1], position, StringComparison.Ordinal);
            if (end <= position || Parse(i, key[position..end]) is not { } value)
                return null;
            values[i] = value;
            position = end + literals[i + 1].Length;
        }

        return position == key.Length ? values : null;
    }

    /// <summary>
    /// The keys that can fulfil the conditions on the leading parts, or a few more: equality on any number of them, then
    /// StartsWith or, for a string at the end of the key, a range. Null if the first part is not restricted.
    /// </summary>
    public IReadOnlyList<KeyInterval>? Restrict(IReadOnlyList<PropertyCondition> conditions)
    {
        var current = literals[0];
        for (var i = 0; i < parts.Count; i++)
        {
            var usable = conditions.Where(c => c.Property == parts[i] && c is not OneOfCondition && c.Ranges is not null).ToList();
            if (usable.FirstOrDefault(c => c.IsEquality) is { } equality)
            {
                // Null or a value no key can hold: no record matches.
                if (equality.Ranges is not [{ Low: { } value }] || TryText(i, value) is not { } text)
                    return [];
                current += text + literals[i + 1];
                if (current.Length > KeyText.MaxLength)
                    return [];
                if (i == parts.Count - 1)
                    return RawKeyText.KeyProblem(current) is null ? [KeyInterval.Point(current)] : [];
                continue;
            }

            if (usable.Count > 0)
            {
                IReadOnlyList<KeyInterval> result = [RawKeyText.Whole];
                foreach (var condition in usable)
                    result = KeyInterval.Intersect(result, [.. condition.Ranges!.Select(range => Interval(current, i, range)).OfType<KeyInterval>()]);
                return result;
            }

            return i == 0 ? null : [RawKeyText.StartingWith(current)];
        }

        return null;
    }

    /// <summary>The keys of a format with one part whose value lies in one of the ranges, or a few more.</summary>
    public IReadOnlyList<KeyInterval> IntervalsOfSinglePart(IReadOnlyList<ValueRange> ranges) =>
        [.. ranges.Select(range => Interval(literals[0], 0, range)).OfType<KeyInterval>().Where(i => !i.IsEmpty)];

    /// <summary>Null if no key has a value of the range.</summary>
    private KeyInterval? Interval(string start, int i, ValueRange range)
    {
        var isLast = i == parts.Count - 1 && literals[i + 1].Length == 0;
        if (range.IsPoint)
        {
            if (TryText(i, range.Low!) is not { } text || start.Length + text.Length > KeyText.MaxLength)
                return null;
            return isLast ? KeyInterval.Point(start + text) : RawKeyText.StartingWith(start + text + literals[i + 1]);
        }

        if (range.Prefix is { } startsWith)
            return Clamp(RawKeyText.StartingWith(start + startsWith));

        // Only a string at the end of the key orders as the key does.
        if (!isLast || parts[i].ValueType != typeof(string))
            return RawKeyText.StartingWith(start);

        var all = RawKeyText.StartingWith(start);
        var low = range.Low is string from ? new KeyInterval(start + from, all.High, range.LowExclusive) : all;
        // No key lies between a text and the same text with a space: characters below the space are not allowed in keys.
        var high = range.High is string to ? new KeyInterval(all.Low, range.HighExclusive ? start + to : start + to + ' ') : all;
        return Clamp(all.Intersect(low).Intersect(high));
    }

    /// <summary>The same or a slightly larger interval with bounds no longer than a key.</summary>
    private static KeyInterval Clamp(KeyInterval interval) => new(
        interval.Low.Length <= KeyText.MaxLength ? interval.Low : interval.Low[..KeyText.MaxLength],
        interval.High.Length <= KeyText.MaxLength + 1 ? interval.High : RawKeyText.After(interval.High[..KeyText.MaxLength]) ?? RawKeyText.Whole.High,
        interval.LowExclusive && interval.Low.Length <= KeyText.MaxLength);

    /// <summary>The text of a value in a condition, or null if no key can hold it.</summary>
    private string? TryText(int i, object value)
    {
        if (KeyPart.Fit(value, parts[i].ValueType) is not { } fitting || fitting is string text && string.IsNullOrWhiteSpace(text))
            return null;
        var part = Text(i, fitting);
        return PartProblem(i, part) is null ? part : null;
    }

    private string? PartProblem(int i, string part)
    {
        if (RawKeyText.Problem(part) is { } problem)
            return problem;
        var behind = literals[i + 1];
        return behind.Length > 0 && (part + behind).IndexOf(behind, StringComparison.Ordinal) != part.Length
            ? $"contains '{behind}', which ends this part in the key"
            : null;
    }

    private string Text(int i, object value) => value switch
    {
        string text => text,
        Guid guid => guid.ToString(formats[i] ?? "D"),
        int number => number.ToString(formats[i] ?? "D", CultureInfo.InvariantCulture),
        long number => number.ToString(formats[i] ?? "D", CultureInfo.InvariantCulture),
        bool flag => flag ? bool.TrueString : bool.FalseString,
        DateTime time => Utc.From(time).UtcDateTime.ToString(formats[i] ?? DateTimeDefault, CultureInfo.InvariantCulture),
        DateTimeOffset time => time.UtcDateTime.ToString(formats[i] ?? DateTimeDefault, CultureInfo.InvariantCulture),
        DateOnly date => date.ToString(formats[i] ?? DateOnlyDefault, CultureInfo.InvariantCulture),
        Enum member => member.ToString(),
        _ => throw new ArgumentException($"{value.GetType().Name} cannot be part of a key."),
    };

    /// <summary>The value a part of a key stands for; null if the text is not what <see cref="Text"/> writes.</summary>
    private object? Parse(int i, string text)
    {
        const DateTimeStyles AsUtc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        var type = parts[i].ValueType;
        object? value;
        if (type == typeof(string))
            value = text;
        else if (type == typeof(Guid))
            value = Guid.TryParseExact(text, formats[i] ?? "D", out var guid) ? guid : null;
        else if (type == typeof(int))
            value = int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;
        else if (type == typeof(long))
            value = long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : null;
        else if (type == typeof(bool))
            value = text == bool.TrueString ? true : text == bool.FalseString ? false : null;
        else if (type == typeof(DateTime))
            value = DateTime.TryParseExact(text, formats[i] ?? DateTimeDefault, CultureInfo.InvariantCulture, AsUtc, out var time) ? time : null;
        else if (type == typeof(DateTimeOffset))
            value = DateTimeOffset.TryParseExact(text, formats[i] ?? DateTimeDefault, CultureInfo.InvariantCulture, AsUtc, out var time) ? time : null;
        else if (type == typeof(DateOnly))
            value = DateOnly.TryParseExact(text, formats[i] ?? DateOnlyDefault, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
        else
            value = Enum.TryParse(type, text, ignoreCase: false, out var member) ? member : null;

        // "007" for an unpadded number or "D" in another case is a key of other code, not of this format.
        return value is not null && Text(i, value) == text ? value : null;
    }

    private static RawKeyFormat Checked(RawKeyFormat format)
    {
        for (var i = 0; i < format.parts.Count; i++)
        {
            var (type, spec) = (format.parts[i].ValueType, format.formats[i]);
            var isValid = spec is null
                || type == typeof(Guid) && spec is "N" or "D"
                || (type == typeof(int) || type == typeof(long)) && spec is ['D', .. var digits] && digits.Length is > 0 and <= 2 && digits.All(char.IsAsciiDigit)
                || (type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(DateOnly)) && IsDateFormat(type, spec);
            if (!isValid)
                throw new FormatException($"cannot write {format.parts[i].Name} of type {type.Name} as '{spec}': Guid takes N or D, int and long D with a width, dates a custom format, other types none");
        }

        foreach (var literal in format.literals)
        {
            if (RawKeyText.Problem(literal) is { } problem)
                throw new FormatException($"has the text '{literal}', which {problem}");
        }

        if (format.literals[0].Length > 0 && format.literals[0][0] >= RawKeyText.Reserved)
            throw new FormatException($"starts with '{format.literals[0][0]}'; keys from '{RawKeyText.Reserved}' on are reserved for the library");
        return format;
    }

    /// <summary>A custom format that writes text a key can hold, of at least two characters (one is a standard format, which depends on the culture).</summary>
    private static bool IsDateFormat(Type type, string spec)
    {
        if (spec.Length < 2)
            return false;
        try
        {
            var sample = new DateTime(2026, 11, 23, 14, 5, 9, DateTimeKind.Utc);
            var text = type == typeof(DateOnly) ? DateOnly.FromDateTime(sample).ToString(spec, CultureInfo.InvariantCulture) : sample.ToString(spec, CultureInfo.InvariantCulture);
            return text.Length > 0 && RawKeyText.Problem(text) is null;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
