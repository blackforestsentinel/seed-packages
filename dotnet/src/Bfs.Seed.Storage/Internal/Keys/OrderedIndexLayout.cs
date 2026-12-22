namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// RowKeys of a non-unique index: prefix, value, record key. The value ends with a terminator that sorts below all encoded
/// characters, so that "a" precedes "ab". A descending index maps every character to its counterpart from the other end of
/// the alphabet and uses a terminator above all of them. Null is '}', behind every value in both directions.
/// Values and record keys too long for the row key are cut and marked with ';'. Rows that share a cut part are only in
/// order after comparing the full values, which is up to the reader (<see cref="GroupOf"/>).
/// An index over several properties puts their values one after another, each with its terminator (I-18). With
/// <paramref name="keysDescending"/> the record keys are mapped like the values of a descending index (Q-18).
/// </summary>
internal sealed class OrderedIndexLayout(string prefix, bool descending, int parts = 1, bool keysDescending = false, int maxValueLength = 200)
{
    /// <summary>Marks a value or key that was cut.</summary>
    public const char Cut = ';';

    private const string Null = "}";
    private const char BehindCut = '<';
    private const char BehindAscendingEnd = '-';
    private const char KeySeparator = ')';

    // Azurite takes keys of at most 512 characters, so index rows stay below that.
    private const int MaxKeyLength = 100;
    private const int CreationLength = 16;

    // All characters of the keys the library writes in ordinal order, and '=' for escapes of others.
    private const string KeyAlphabet = "(),-.0123456789:=@ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz{|";
    private const char KeyEscape = '=';
    private const char InvertedKeyEnd = '}';

    // All characters of KeyText.Encode in ordinal order.
    private const string Alphabet = ".0123456789:ABCDEFGHIJKLMNOPQRSTUVWXYZ_abcdefghijklmnopqrstuvwxyz{";

    private char End => descending ? '|' : ',';

    public KeyInterval Whole => KeyInterval.Prefix(prefix) with { High = prefix + "~" };

    /// <summary>The position of a value: compares ordinally like the values in index order, at full length.</summary>
    public string Position(object? value) =>
        value is CompositeValue composite ? string.Concat(composite.Parts.Select(PartPosition)) : PartPosition(value);

    /// <summary>The position of the value of one part; those of all parts in a row make the position.</summary>
    public string PartPosition(object? value) => value is null ? Null : Order(KeyPart.Encode(value)) + End;

    /// <summary>A key as it stands in row keys and positions: unchanged, or mapped so that it orders backwards.</summary>
    public string KeyOrder(string key)
    {
        if (!keysDescending)
            return key;
        if (key.AsSpan().ContainsAnyExcept(KeyAlphabet) || key.Contains(KeyEscape))
            key = string.Concat(key.Select(c => KeyAlphabet.Contains(c) && c != KeyEscape ? c.ToString() : KeyEscape + ((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture)));
        return string.Create(key.Length + 1, key, static (target, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                target[i] = KeyAlphabet[^(KeyAlphabet.IndexOf(source[i]) + 1)];
            target[^1] = InvertedKeyEnd;
        });
    }

    public string RowKey(object? value, string recordKey) => prefix + CutPosition(value) + CutKey(KeyOrder(recordKey));

    /// <summary>Row key of the index across partitions.</summary>
    public string RowKey(object? value, string partitionKey, string recordKey) =>
        prefix + CutPosition(value) + CutKey(KeyOrder(partitionKey)) + KeySeparator + CutKey(KeyOrder(recordKey));

    /// <summary>Row key across partitions that also names the creation of the record, so that rows of two creations never meet (I-26).</summary>
    public string RowKey(object? value, string partitionKey, string recordKey, string? creation) =>
        RowKey(value, partitionKey, recordKey) + KeySeparator + (creation is null ? "" : creation.Length > CreationLength ? creation[..CreationLength] : creation);

    /// <summary>The value part of a row key. Ends with <see cref="Cut"/> if it is not the full position.</summary>
    public string PositionOf(string rowKey)
    {
        var rest = rowKey.AsSpan(prefix.Length);
        var length = 0;
        for (var i = 0; i < parts && length < rest.Length; i++)
        {
            if (rest[length] == Null[0])
            {
                length++;
                continue;
            }

            var end = rest[length..].IndexOfAny(End, Cut);
            if (end < 0)
                return rest.ToString();
            length += end + 1;
            if (rest[length - 1] == Cut)
                break;
        }

        return rest[..length].ToString();
    }

    /// <summary>The beginning that rows in undetermined order have in common; the whole key if its place is certain.</summary>
    public string GroupOf(string rowKey, bool ignoreValue = false)
    {
        var cut = rowKey.IndexOf(Cut, ignoreValue ? prefix.Length + PositionOf(rowKey).Length : prefix.Length);
        return cut < 0 ? rowKey : rowKey[..(cut + 1)];
    }

    /// <summary>
    /// The part of a range behind a position. If the value or a key was cut, that starts with the rows in undetermined order
    /// around the position, and the reader has to drop those before it.
    /// </summary>
    public KeyInterval Behind(KeyInterval range, string position, string? partitionKey, string recordKey)
    {
        var first = FirstAt(position, partitionKey, recordKey);
        return range.Intersect(new KeyInterval(first, range.High, LowExclusive: first.IndexOf(Cut, prefix.Length) < 0));
    }

    /// <summary>The part behind a record key of a range for which <see cref="HasOneValue"/> holds.</summary>
    public KeyInterval Behind(KeyInterval range, string recordKey) => Behind(range, range.Low[prefix.Length..], null, recordKey);

    /// <summary>The first row key that can hold this position, or one behind it.</summary>
    private string FirstAt(string position, string? partitionKey, string recordKey)
    {
        if (position.Length > maxValueLength + 1)
            return prefix + position[..maxValueLength] + Cut;
        if (position.EndsWith(Cut))
            return prefix + position;

        var start = prefix + position;
        if (partitionKey is not null)
        {
            if (partitionKey.Length > MaxKeyLength)
                return start + partitionKey[..MaxKeyLength] + Cut;
            start += partitionKey + KeySeparator;
        }

        return recordKey.Length > MaxKeyLength ? start + recordKey[..MaxKeyLength] + Cut : start + recordKey;
    }

    /// <summary>
    /// The rows whose values lie in one of the ranges; a superset for values that were cut. With <paramref name="lead"/>, the
    /// positions of the parts before, only rows that begin with it, and the ranges are those of the part that follows.
    /// </summary>
    public IReadOnlyList<KeyInterval> Restrict(IReadOnlyList<ValueRange> ranges, bool includeNull, string lead = "")
    {
        var result = ranges.Select(range => Interval(range, lead)).Where(i => !i.IsEmpty);
        var nulls = new KeyInterval(prefix + CutLow(lead + Null), prefix + (lead.Length > maxValueLength ? lead[..maxValueLength] + BehindCut : lead + "~"));
        return [.. (includeNull ? result.Append(nulls) : result).OrderBy(i => i.Low, StringComparer.Ordinal)];
    }

    /// <summary>
    /// True if the intervals of <see cref="Restrict"/> hold exactly the rows of matching values, as far as their values were
    /// not cut: no boundary had to be shortened.
    /// </summary>
    public bool IsExact(IReadOnlyList<ValueRange> ranges, string lead) => ranges.All(range =>
        range.IsPoint || lead.Length < maxValueLength
        && (range.Prefix is null || lead.Length + KeyText.Encode(range.Prefix).Length < maxValueLength)
        && (range.Low is null || lead.Length + KeyPart.Encode(range.Low).Length < maxValueLength)
        && (range.High is null || lead.Length + KeyPart.Encode(range.High).Length < maxValueLength));

    /// <summary>All rows whose position begins with the positions of some leading parts.</summary>
    public KeyInterval Leading(string lead)
    {
        var low = CutPositionText(lead);
        return new KeyInterval(prefix + low, prefix + low[..^1] + (char)(low[^1] + 1));
    }

    /// <summary>True if every row of the interval has the same value, so that they are in key order.</summary>
    public bool HasOneValue(KeyInterval interval) =>
        !keysDescending && interval.High.Length == interval.Low.Length && interval.Low.Length > prefix.Length
        && (interval.Low[^1] == End || interval.Low[^1] == Null[0])
        && interval.High.AsSpan(0, interval.High.Length - 1).SequenceEqual(interval.Low.AsSpan(0, interval.Low.Length - 1))
        && interval.High[^1] == interval.Low[^1] + 1
        && IsWholePosition(interval.Low.AsSpan(prefix.Length));

    /// <summary>True if the text is the position of all parts, none cut.</summary>
    private bool IsWholePosition(ReadOnlySpan<char> text)
    {
        var length = 0;
        for (var i = 0; i < parts; i++)
        {
            if (length >= text.Length)
                return false;
            if (text[length] == Null[0])
            {
                length++;
                continue;
            }

            var end = text[length..].IndexOfAny(End, Cut);
            if (end < 0 || text[length + end] == Cut)
                return false;
            length += end + 1;
        }

        return length == text.Length;
    }

    private KeyInterval Interval(ValueRange range, string lead)
    {
        if (range.Prefix is { } startsWith)
        {
            var encoded = lead + Order(KeyText.Encode(startsWith));
            return KeyInterval.Prefix(prefix + (encoded.Length > maxValueLength ? encoded[..maxValueLength] : encoded));
        }

        if (range.IsPoint)
            return Leading(lead + PartPosition(range.Low));

        var (first, firstExclusive, last, lastExclusive) = descending
            ? (range.High, range.HighExclusive, range.Low, range.LowExclusive)
            : (range.Low, range.LowExclusive, range.High, range.HighExclusive);
        return new KeyInterval(
            first is null ? prefix + CutLow(lead) : prefix + Edge(lead, first, behind: firstExclusive, ifCut: Cut),
            last is null ? prefix + (lead.Length > maxValueLength ? lead[..maxValueLength] + BehindCut : lead + Null) : prefix + Edge(lead, last, behind: !lastExclusive, ifCut: BehindCut));
    }

    /// <summary>The boundary before or behind the rows with exactly this value. Rows with the same cut value stay inside.</summary>
    private string Edge(string lead, object value, bool behind, char ifCut)
    {
        var encoded = lead + Order(KeyPart.Encode(value));
        if (encoded.Length > maxValueLength)
            return encoded[..maxValueLength] + ifCut;
        if (descending)
            return encoded + (behind ? Null[0] : End);
        return encoded + (behind ? BehindAscendingEnd : "");
    }

    private string CutLow(string lead) => lead.Length > maxValueLength ? lead[..maxValueLength] + Cut : lead;

    private string CutPosition(object? value) => CutPositionText(Position(value));

    private string CutPositionText(string position) =>
        position.Length > maxValueLength + 1 ? position[..maxValueLength] + Cut : position;

    private static string CutKey(string key) =>
        key.Length <= MaxKeyLength ? key : key[..MaxKeyLength] + Cut + KeyText.Hash(key);

    private string Order(string encoded) => descending
        ? string.Create(encoded.Length, encoded, static (target, source) =>
        {
            for (var i = 0; i < target.Length; i++)
                target[i] = Alphabet[^(Alphabet.IndexOf(source[i]) + 1)];
        })
        : encoded;
}
