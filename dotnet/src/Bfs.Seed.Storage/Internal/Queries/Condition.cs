using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// A condition with all captured values filled in. Every condition is evaluated on the records read; filters and ranges only
/// reduce how many that are.
/// </summary>
internal abstract class Condition
{
    public abstract bool Matches(object record);

    /// <summary>As <see cref="Matches(object)"/>, decided on the values of a row without a record (Q-27). Not if <see cref="NeedsRecord"/>.</summary>
    public abstract bool Matches(RowValues row);

    /// <summary>The condition uses the record other than by reading stored properties, so it can only be decided on a record.</summary>
    public virtual bool NeedsRecord => false;

    /// <summary>Writes the condition down so that equal conditions give equal text in every process (Q-16).</summary>
    public abstract void Describe(StringBuilder text);

    public virtual bool NeedsClientEvaluation => false;

    protected static void DescribeValue(StringBuilder text, object? value) => text.Append(value switch
    {
        null => "null",
        string s => JsonSerializer.Serialize(s),
        DateTime time => time.Ticks.ToString(CultureInfo.InvariantCulture),
        DateTimeOffset time => time.UtcTicks.ToString(CultureInfo.InvariantCulture),
        double number => number.ToString("R", CultureInfo.InvariantCulture),
        decimal number => (number / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => Serialize(value),
    });

    private static string Serialize(object value)
    {
        try
        {
            return value.GetType().FullName + JsonSerializer.Serialize(value);
        }
        catch (Exception exception) when (exception is NotSupportedException or JsonException or InvalidOperationException)
        {
            return value.GetType().FullName!;
        }
    }
}

internal sealed class ConstantCondition(bool value) : Condition
{
    public static readonly ConstantCondition True = new(true);
    public static readonly ConstantCondition False = new(false);

    public bool Value => value;

    public static ConstantCondition Of(bool value) => value ? True : False;

    public override bool Matches(object record) => value;

    public override bool Matches(RowValues row) => value;

    public override void Describe(StringBuilder text) => text.Append(value ? "true" : "false");
}

/// <summary>Conditions joined by &amp;&amp; or ||, evaluated in the order they were written.</summary>
internal sealed class CombinedCondition(bool isAnd, IReadOnlyList<Condition> operands) : Condition
{
    public bool IsAnd => isAnd;

    public IReadOnlyList<Condition> Operands => operands;

    public override bool NeedsClientEvaluation => operands.Any(o => o.NeedsClientEvaluation);

    public override bool NeedsRecord => operands.Any(o => o.NeedsRecord);

    public override bool Matches(object record)
    {
        foreach (var operand in operands)
        {
            if (operand.Matches(record) != isAnd)
                return !isAnd;
        }

        return isAnd;
    }

    public override bool Matches(RowValues row)
    {
        foreach (var operand in operands)
        {
            if (operand.Matches(row) != isAnd)
                return !isAnd;
        }

        return isAnd;
    }

    public override void Describe(StringBuilder text)
    {
        text.Append('(');
        for (var i = 0; i < operands.Count; i++)
        {
            if (i > 0)
                text.Append(isAnd ? '&' : '|');
            operands[i].Describe(text);
        }

        text.Append(')');
    }
}

/// <summary>
/// A condition that only this process can evaluate: either one that needs permission (Q-3), or a comparison with a type the
/// server does not know.
/// </summary>
/// <param name="matches">The condition on a record.</param>
/// <param name="matchesValues">The condition on the values of a row; its value is null if the condition needs a record.</param>
/// <param name="description">The expression, for cursors and messages.</param>
/// <param name="values">The captured values.</param>
/// <param name="needsPermission">Q-3.</param>
internal sealed class CompiledCondition(
    Func<object, bool> matches, Lazy<Func<RowValues, bool>?> matchesValues, string description, IReadOnlyList<object?> values, bool needsPermission) : Condition
{
    public string Expression => description;

    public override bool NeedsClientEvaluation => needsPermission;

    public override bool NeedsRecord => matchesValues.Value is null;

    public override bool Matches(object record) => matches(record);

    public override bool Matches(RowValues row) => matchesValues.Value!(row);

    public override void Describe(StringBuilder text)
    {
        text.Append('{').Append(description);
        foreach (var value in values)
        {
            text.Append('#');
            DescribeValue(text, value);
        }

        text.Append('}');
    }
}

internal enum Comparison
{
    Equal,
    NotEqual,
    Less,
    LessOrEqual,
    Greater,
    GreaterOrEqual,
}

/// <summary>A condition on one property.</summary>
internal abstract class PropertyCondition(PropertyModel property) : Condition
{
    public PropertyModel Property => property;

    /// <summary>Null counts as a value here: a comparison with it has the result C# gives it.</summary>
    public abstract bool MatchesValue(object? value);

    public override bool Matches(object record) => MatchesValue(property.Get(record));

    public override bool Matches(RowValues row) => MatchesValue(row.Get(property));

    /// <summary>The values other than null that fulfil the condition, as ranges for keys and indexes; null if it has no such form.</summary>
    public virtual IReadOnlyList<ValueRange>? Ranges => null;

    public bool MatchesNull => MatchesValue(null);

    public virtual bool IsEquality => false;
}

/// <summary>Compares a property with a value of its own type.</summary>
/// <param name="property">The property.</param>
/// <param name="comparison">The operator.</param>
/// <param name="value">A value of the property's type without Nullable, or null.</param>
/// <param name="ordersNull">string.Compare puts null before every text; the operators of nullable types are false for it.</param>
/// <param name="isNegated">Turns the result around, for null too. Only needed for the ordering operators of nullable types.</param>
internal sealed class CompareCondition(PropertyModel property, Comparison comparison, object? value, bool ordersNull, bool isNegated = false)
    : PropertyCondition(property)
{
    /// <summary>The operator that holds for values other than null.</summary>
    public Comparison Comparison { get; } = isNegated ? Opposite(comparison) : comparison;

    public object? Value => value;

    public override bool IsEquality => Comparison == Comparison.Equal;

    public override IReadOnlyList<ValueRange>? Ranges => (Comparison, value) switch
    {
        (Comparison.NotEqual, _) => null,
        (Comparison.Equal, null) => [],
        (Comparison.Equal, _) => [ValueRange.Equal(value)],
        // Only equality has an order that keys share for these types.
        _ when Property.ValueType.IsEnum || value is null => null,
        (Comparison.Less, _) => [new ValueRange(High: value, HighExclusive: true)],
        (Comparison.LessOrEqual, _) => [new ValueRange(High: value)],
        (Comparison.Greater, _) => [new ValueRange(Low: value, LowExclusive: true)],
        _ => [new ValueRange(Low: value)],
    };

    public override bool MatchesValue(object? actual) => Compare(Utc.AsStored(actual)) != isNegated;

    public override void Describe(StringBuilder text)
    {
        text.Append(isNegated ? "!" : "").Append(Property.Name).Append(' ').Append(comparison).Append(' ');
        DescribeValue(text, value);
    }

    private bool Compare(object? actual)
    {
        if (comparison is Comparison.Equal or Comparison.NotEqual)
            return Equals(actual, value) == (comparison == Comparison.Equal);

        int order;
        if (actual is null || value is null)
        {
            if (!ordersNull)
                return false;
            order = (actual is null ? 0 : 1) - (value is null ? 0 : 1);
        }
        else
        {
            if (value is double.NaN)
                return false;
            order = actual is string text ? string.CompareOrdinal(text, (string)value) : ((IComparable)actual).CompareTo(value);
        }

        return comparison switch
        {
            Comparison.Less => order < 0,
            Comparison.LessOrEqual => order <= 0,
            Comparison.Greater => order > 0,
            _ => order >= 0,
        };
    }

    private static new bool Equals(object? actual, object? expected) => (actual, expected) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (_, double.NaN) => false,
        _ => actual.Equals(expected),
    };

    public static Comparison Opposite(Comparison comparison) => comparison switch
    {
        Comparison.Equal => Comparison.NotEqual,
        Comparison.NotEqual => Comparison.Equal,
        Comparison.Less => Comparison.GreaterOrEqual,
        Comparison.LessOrEqual => Comparison.Greater,
        Comparison.Greater => Comparison.LessOrEqual,
        _ => Comparison.Less,
    };
}

internal sealed class StartsWithCondition(PropertyModel property, string prefix, bool isNegated = false) : PropertyCondition(property)
{
    public string Prefix => prefix;

    public bool IsNegated => isNegated;

    public override IReadOnlyList<ValueRange>? Ranges => isNegated ? null : [ValueRange.StartingWith(prefix)];

    public override bool MatchesValue(object? value) => (value is string text && text.StartsWith(prefix, StringComparison.Ordinal)) != isNegated;

    public override void Describe(StringBuilder text)
    {
        text.Append(isNegated ? "!" : "").Append(Property.Name).Append(" startswith ");
        DescribeValue(text, prefix);
    }
}

/// <summary>collection.Contains(x.Property).</summary>
internal sealed class OneOfCondition(PropertyModel property, IReadOnlyCollection<object> values, bool containsNull, bool isNegated = false)
    : PropertyCondition(property)
{
    private readonly HashSet<object> lookup = [.. values];

    public IReadOnlyCollection<object> Values => lookup;

    public bool IsNegated => isNegated;

    public override IReadOnlyList<ValueRange>? Ranges => isNegated ? null : [.. lookup.Select(ValueRange.Equal)];

    public override bool MatchesValue(object? value) => (value is null ? containsNull : lookup.Contains(Utc.AsStored(value)!)) != isNegated;

    public override void Describe(StringBuilder text)
    {
        // Sorted, because sets enumerate in a different order in every process.
        var described = lookup.Select(value =>
        {
            var item = new StringBuilder();
            DescribeValue(item, value);
            return item.ToString();
        }).Order(StringComparer.Ordinal);
        text.Append(isNegated ? "!" : "").Append(Property.Name).Append(" in [").AppendJoin(',', described).Append(containsNull ? ",null]" : "]");
    }
}

/// <summary>x.Collection.Contains(value) on a property with an index over its elements (I-22, Q-19).</summary>
internal sealed class ElementCondition(PropertyModel property, object element, bool isNegated = false) : PropertyCondition(property)
{
    public override IReadOnlyList<ValueRange>? Ranges => isNegated ? null : [ValueRange.Equal(element)];

    public override bool MatchesValue(object? value) => (value is System.Collections.IEnumerable elements && Contains(elements)) != isNegated;

    public override void Describe(StringBuilder text)
    {
        text.Append(isNegated ? "!" : "").Append(Property.Name).Append(" has ");
        DescribeValue(text, element);
    }

    private bool Contains(System.Collections.IEnumerable elements)
    {
        foreach (var item in elements)
        {
            if (item is not null && element.Equals(Utc.AsStored(item)))
                return true;
        }

        return false;
    }
}

/// <summary>
/// A condition on the normalized value of a string property, written as <c>normalize(x.Property)</c> with the function of an
/// index (I-29, Q-32): <see cref="Inner"/> holds for the value the function returns; for null it is not called. It is no
/// <see cref="PropertyCondition"/>, so keys, filters of the server and other indexes never take it for a condition on the
/// property itself.
/// </summary>
/// <param name="index">The first index of the store that normalizes the property with this function; its name stands for the function in cursors.</param>
/// <param name="inner">The condition on the normalized value.</param>
internal sealed class NormalizedCondition(IndexModel index, PropertyCondition inner) : Condition
{
    public PropertyCondition Inner => inner;

    public Func<string, string?> Normalizer => index.Normalizer!;

    public override bool Matches(object record) => inner.MatchesValue(Normalized(inner.Property.Get(record)));

    public override bool Matches(RowValues row) => inner.MatchesValue(Normalized(row.Get(inner.Property)));

    public override void Describe(StringBuilder text)
    {
        text.Append("normalized ").Append(index.Name).Append(": ");
        inner.Describe(text);
    }

    private object? Normalized(object? value) => value is string text ? index.Normalizer!(text) : null;
}
