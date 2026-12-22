namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The part of a condition that the server can evaluate. It lets through every row that fulfils the condition and possibly
/// more. <see cref="Everything"/> stands for conditions it cannot help with, <see cref="Nothing"/> for ones no key fulfils.
/// </summary>
internal sealed class ServerFilter
{
    public static readonly ServerFilter Everything = new(null);
    public static readonly ServerFilter Nothing = new(null);

    private ServerFilter(TableFilter? filter) => Filter = filter;

    public TableFilter? Filter { get; }

    public static ServerFilter For(StoreModel model, Condition condition)
    {
        switch (condition)
        {
            case CombinedCondition { IsAnd: true } and:
                var all = and.Operands.Select(o => For(model, o)).ToList();
                if (all.Contains(Nothing))
                    return Nothing;
                var useful = all.Where(f => f != Everything).Select(f => f.Filter!).ToList();
                return useful.Count == 0 ? Everything : Of(useful.Count == 1 ? useful[0] : new TableFilter.And(useful));

            case CombinedCondition or:
                var any = or.Operands.Select(o => For(model, o)).Where(f => f != Nothing).ToList();
                return any.Contains(Everything) ? Everything : Any(any.Select(f => f.Filter!));

            case PropertyCondition property:
                return ForProperty(model, property);

            default:
                return Everything;
        }
    }

    /// <summary>
    /// E-10: the rows whose date property is at or before <paramref name="now"/>, and those where only the library can tell; null if
    /// the server cannot compare the property. Rows without the column are left out: they do not expire.
    /// </summary>
    public static TableFilter? NotAfter(StoreModel model, PropertyModel property, DateTimeOffset now)
    {
        // Rows of other code need not have the column of a part of a raw key (M-8, K-8).
        if (model.RawKeys && property.IsKey)
            return null;
        object value = property.ValueType == typeof(DateTime) ? now.UtcDateTime : now;
        if (ForValue(property, Comparison.LessOrEqual, value) is not { } filter)
            return null;
        return property.Codec.CanOverflow && !property.IsKey
            ? new TableFilter.Or([filter, new TableFilter.Compare(RecordMapper.OverflowColumn, CompareOperator.GreaterThanOrEqual, "")])
            : filter;
    }

    private static ServerFilter Of(TableFilter filter) => new(filter);

    private static ServerFilter Any(IEnumerable<TableFilter> filters)
    {
        var parts = filters.SelectMany(f => f is TableFilter.Or or ? or.Filters : [f]).Distinct().ToList();
        return parts.Count switch { 0 => Nothing, 1 => Of(parts[0]), _ => Of(new TableFilter.Or(parts)) };
    }

    private static ServerFilter ForProperty(StoreModel model, PropertyCondition condition)
    {
        // The only part of a key is compared as the key: its column can be missing on rows from before this library (M-8).
        if (model.KeyLayout.Parts is [var key] && key == condition.Property)
            return ForKey(model.KeyLayout, "RowKey", condition);
        if (model.PartitionLayout.Parts is [var partition] && partition == condition.Property)
            return ForKey(model.PartitionLayout, "PartitionKey", condition);

        // A part of a raw key of several: rows of other code need not have its column, and the key is read instead (M-8, K-8).
        if (model.RawKeys && condition.Property.IsKey)
            return Everything;

        // A row without the column does not fulfil any comparison of the server (Q-4).
        var missing = model.DefaultOf(condition.Property);
        if (ReferenceEquals(missing, StoreModel.Missing) || condition.MatchesValue(missing) || condition.Property.IsNullable && condition.MatchesNull)
            return Everything;

        var filter = condition switch
        {
            CompareCondition compare => ForValue(compare.Property, compare.Comparison, compare.Value),
            StartsWithCondition { IsNegated: false } startsWith when !startsWith.Property.Codec.IsEncoded => ForPrefix(startsWith.Property.Column, startsWith.Prefix),
            OneOfCondition { IsNegated: false } oneOf => ForValues(oneOf),
            _ => null,
        };
        if (filter is null)
            return Everything;

        // The value may be in a blob, where the server does not see it.
        return condition.Property.Codec.CanOverflow && !condition.Property.IsKey
            ? Any([filter, new TableFilter.Compare(RecordMapper.OverflowColumn, CompareOperator.GreaterThanOrEqual, "")])
            : Of(filter);
    }

    private static ServerFilter ForKey(KeyLayout layout, string column, PropertyCondition condition)
    {
        if (condition.Ranges is not { } ranges)
            return Everything;
        return Any(layout.IntervalsOfSinglePart(ranges).Select(i => i.ToFilter(column)));
    }

    private static TableFilter? ForValues(OneOfCondition condition)
    {
        var filters = condition.Values.Select(value => ForValue(condition.Property, Comparison.Equal, value)).ToList();
        return filters.Contains(null) ? null : Any(filters!).Filter;
    }

    private static TableFilter? ForValue(PropertyModel property, Comparison comparison, object? value)
    {
        var isEquality = comparison is Comparison.Equal or Comparison.NotEqual;
        var kind = property.Codec.Kind;
        if (property.Codec.IsEncoded)
        {
            // The column holds the encoded value (M-12, M-13); compare that, if the encoding keeps the comparison.
            if (value is null || !property.Codec.TryEncodeForFilter(value, isEquality, out value))
                return null;
            kind = property.Codec.StoredKind;
        }

        object? column = (kind, value) switch
        {
            (ColumnKind.String, string text) => IsSendable(text) ? text : null,
            (ColumnKind.Bool or ColumnKind.Guid, { }) => isEquality ? value : null,
            (ColumnKind.Int or ColumnKind.Long, { }) => value,
            (ColumnKind.Double, double number) => double.IsFinite(number) ? number : null,
            (ColumnKind.DateTime, DateTime time) => Utc.From(time) is var utc && utc >= Utc.Minimum ? utc : null,
            (ColumnKind.DateTimeOffset, DateTimeOffset time) => time >= Utc.Minimum ? time.ToUniversalTime() : null,
            (ColumnKind.DateOnly, DateOnly date) => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            (ColumnKind.TimeSpan, TimeSpan time) => time.Ticks,
            (ColumnKind.Enum, { }) => isEquality ? value.ToString() : null,
            _ => null,
        };
        if (kind == ColumnKind.Decimal && comparison == Comparison.Equal && value is decimal exact)
            return ForDecimal(property.Column, exact);
        return column is null ? null : new TableFilter.Compare(property.Column, Operator(comparison), column);
    }

    /// <summary>The text of a decimal keeps its scale: 1.5, 1.50 and 1.500 are equal, and so are 2 and 2.0.</summary>
    private static TableFilter ForDecimal(string column, decimal value)
    {
        var shortest = ColumnCodec.DecimalText(value / 1.0000000000000000000000000000m);
        return Between(column, shortest, shortest.Contains('.') ? shortest + "1" : shortest + ".1");
    }

    private static TableFilter? ForPrefix(string column, string prefix)
    {
        if (!IsSendable(prefix))
            return null;
        // The smallest text behind all that start with the prefix; not every character has a successor that can be sent.
        for (var length = prefix.Length; length > 0; length--)
        {
            if (prefix[length - 1] == char.MaxValue)
                continue;
            var end = prefix[..(length - 1)] + (char)(prefix[length - 1] + 1);
            if (IsSendable(end))
                return Between(column, prefix, end);
        }

        return new TableFilter.Compare(column, CompareOperator.GreaterThanOrEqual, prefix);
    }

    private static TableFilter.And Between(string column, string low, string high) => new([
        new TableFilter.Compare(column, CompareOperator.GreaterThanOrEqual, low),
        new TableFilter.Compare(column, CompareOperator.LessThan, high)]);

    private static bool IsSendable(string text) => text.Length <= RowSize.MaxTextLength && RecordDraft.IsWellFormed(text);

    private static CompareOperator Operator(Comparison comparison) => comparison switch
    {
        Comparison.Equal => CompareOperator.Equal,
        Comparison.NotEqual => CompareOperator.NotEqual,
        Comparison.Less => CompareOperator.LessThan,
        Comparison.LessOrEqual => CompareOperator.LessThanOrEqual,
        Comparison.Greater => CompareOperator.GreaterThan,
        _ => CompareOperator.GreaterThanOrEqual,
    };
}
