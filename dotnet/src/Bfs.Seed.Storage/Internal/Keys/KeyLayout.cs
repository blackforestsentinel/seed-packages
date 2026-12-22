namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// How a RowKey or PartitionKey is built from properties: prefix, then the encoded parts joined by ','. The separator sorts
/// below every encoded character, so keys order part by part. A key of one string without a prefix is stored unchanged if
/// K-3 allows it, otherwise as '|' and the encoded text; '|' sorts behind all unchanged keys.
/// </summary>
internal sealed class KeyLayout(string prefix, IReadOnlyList<PropertyModel> parts, RawKeyFormat? raw = null)
{
    private const char Separator = ',';
    private const char BehindSeparator = '-';
    private const char EncodedMarker = '|';

    private readonly bool verbatim = prefix.Length == 0 && parts.Count == 1 && parts[0].ValueType == typeof(string);

    /// <summary>Every key of this layout. Without a prefix that leaves out the keys of kinds, which start with '(', and reserved ones.</summary>
    public KeyInterval Whole { get; } = raw is not null ? RawKeyText.Whole : prefix.Length == 0 ? new KeyInterval("*", "~") : KeyInterval.Prefix(prefix);

    public IReadOnlyList<PropertyModel> Parts => parts;

    /// <summary>The format of raw keys (K-7, K-8); null for the keys the library encodes.</summary>
    public RawKeyFormat? Raw => raw;

    /// <summary>True if the keys of a layout with one part order as its values do (Q-5).</summary>
    public bool OrdersLikeItsPart => raw?.OrdersLikeItsPart ?? true;

    /// <summary>Encodes one value per part. Throws <see cref="ArgumentException"/> for everything K-1 forbids.</summary>
    public string Encode(IReadOnlyList<object?> values, string what)
    {
        if (raw is not null)
            return raw.Encode(values, what);
        if (values.Count != parts.Count)
            throw new ArgumentException($"The {what} has {values.Count} parts instead of {parts.Count}.");

        var encoded = new string[values.Count];
        for (var i = 0; i < encoded.Length; i++)
        {
            var value = values[i] ?? throw new ArgumentException($"Part {parts[i].Name} of the {what} is null.");
            var fitting = KeyPart.Fit(value, parts[i].ValueType)
                ?? throw new ArgumentException($"Part {parts[i].Name} of the {what} must be {parts[i].ValueType.Name}, not {value.GetType().Name}.");
            if (fitting is string text && string.IsNullOrWhiteSpace(text))
                throw new ArgumentException($"Part {parts[i].Name} of the {what} is empty.");
            encoded[i] = EncodePart(fitting);
        }

        return CheckLength(prefix + string.Join(Separator, encoded), what);
    }

    public static string EncodeFixedPartition(string partitionKey) =>
        CheckLength(EncodeText(partitionKey), "partition");

    /// <summary>The values of the parts, or null for a key that this layout does not produce.</summary>
    public object?[]? Decode(string key)
    {
        if (raw is not null)
            return raw.Decode(key);
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
            return null;
        if (verbatim)
            return [key.StartsWith(EncodedMarker) ? KeyText.Decode(key.AsSpan(1)) ?? key : key];

        var texts = key[prefix.Length..].Split(Separator);
        return texts.Length == parts.Count ? [.. texts.Select((text, i) => KeyPart.Decode(text, parts[i].ValueType))] : null;
    }

    /// <summary>
    /// The keys that fulfil the conditions on the leading parts: equality on any number of them, then a range on the next.
    /// Null if the first part is not restricted.
    /// </summary>
    public IReadOnlyList<KeyInterval>? Restrict(IReadOnlyList<PropertyCondition> conditions)
    {
        if (raw is not null)
            return raw.Restrict(conditions);
        var current = prefix;
        for (var i = 0; i < parts.Count; i++)
        {
            var usable = conditions.Where(c => c.Property == parts[i] && c is not OneOfCondition && c.Ranges is not null).ToList();
            if (usable.FirstOrDefault(c => c.IsEquality) is { } equality)
            {
                // Null, empty or overlong: no record can have such a key.
                if (equality.Ranges is not [{ Low: { } value }] || value is string text && string.IsNullOrWhiteSpace(text))
                    return [];
                current += EncodePart(value);
                if (current.Length > KeyText.MaxLength)
                    return [];
                if (i == parts.Count - 1)
                    return [KeyInterval.Point(current)];
                current += Separator;
                continue;
            }

            if (usable.Count > 0)
            {
                IReadOnlyList<KeyInterval> result = [Whole];
                foreach (var condition in usable)
                    result = KeyInterval.Intersect(result, [.. condition.Ranges!.SelectMany(range => Intervals(current, range)).Select(i => i.Clamp())]);
                return result;
            }

            return i == 0 ? null : [KeyInterval.Prefix(current)];
        }

        return null;
    }

    /// <summary>The keys of a layout with one part whose value lies in one of the ranges.</summary>
    public IReadOnlyList<KeyInterval> IntervalsOfSinglePart(IReadOnlyList<ValueRange> ranges) => raw is not null
        ? raw.IntervalsOfSinglePart(ranges)
        : [.. ranges.SelectMany(range => Intervals(prefix, range)).Select(i => Whole.Intersect(i.Clamp())).Where(i => !i.IsEmpty)];

    private IEnumerable<KeyInterval> Intervals(string start, ValueRange range)
    {
        if (!verbatim)
            return [EncodedInterval(start, range)];
        if (range.IsPoint)
            return [KeyInterval.Point(EncodeText((string)range.Low!))];

        var encoded = EncodedInterval(EncodedMarker.ToString(), range);
        KeyInterval unchanged;
        if (range.Prefix is { } startsWith)
        {
            if (startsWith.Length > 0 && !KeyText.IsVerbatim(startsWith))
                return [encoded];
            unchanged = new KeyInterval(startsWith, startsWith.Length == 0 ? EncodedMarker.ToString() : startsWith + KeyInterval.PrefixEnd);
        }
        else
        {
            unchanged = new KeyInterval(
                range.Low is string low ? KeyText.VerbatimBound(low, range.LowExclusive) : "",
                range.High is string high ? KeyText.VerbatimBound(high, !range.HighExclusive) : EncodedMarker.ToString());
        }

        return [unchanged.Intersect(new KeyInterval("*", EncodedMarker.ToString())), encoded];
    }

    private static KeyInterval EncodedInterval(string start, ValueRange range)
    {
        if (range.Prefix is { } startsWith)
            return KeyInterval.Prefix(start + KeyText.Encode(startsWith));

        // An equal part is followed by the separator or the end of the key, a longer one by a character above '-'.
        var low = range.Low is null ? start : start + KeyPart.Encode(range.Low) + (range.LowExclusive ? BehindSeparator : "");
        var high = range.High is null ? start + KeyInterval.PrefixEnd : start + KeyPart.Encode(range.High) + (range.HighExclusive ? "" : BehindSeparator);
        return new KeyInterval(low, high);
    }

    private string EncodePart(object value) => verbatim ? EncodeText((string)value) : KeyPart.Encode(value);

    private static string EncodeText(string text) => KeyText.IsVerbatim(text) ? text : EncodedMarker + KeyText.Encode(text);

    private static string CheckLength(string key, string what) => key.Length <= KeyText.MaxLength
        ? key
        : throw new ArgumentException($"The {what} has {key.Length} characters after encoding; {KeyText.MaxLength} are allowed.");
}
