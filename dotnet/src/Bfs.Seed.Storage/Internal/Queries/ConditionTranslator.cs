using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Turns the predicates of a query into conditions, with the captured variables as they are now (Q-1, Q-3, Q-14).</summary>
internal sealed class ConditionTranslator
{
    private readonly StoreModel model;
    private readonly ParameterExpression parameter;

    private ConditionTranslator(StoreModel model, ParameterExpression parameter)
    {
        this.model = model;
        this.parameter = parameter;
    }

    /// <summary>The conditions that all have to match: every predicate, split at the &amp;&amp; on its top level.</summary>
    public static IReadOnlyList<Condition> Translate(StoreModel model, IReadOnlyList<LambdaExpression> predicates)
    {
        var result = new List<Condition>();
        foreach (var predicate in predicates)
        {
            var translator = new ConditionTranslator(model, predicate.Parameters[0]);
            if (!translator.AddConjuncts(predicate.Body, result))
                return [ConstantCondition.False];
        }

        return result;
    }

    /// <summary>False if the predicate can never match. What follows a false condition is not evaluated, as in C#.</summary>
    private bool AddConjuncts(Expression expression, List<Condition> result)
    {
        if (expression is BinaryExpression { NodeType: ExpressionType.AndAlso } and)
            return AddConjuncts(and.Left, result) && AddConjuncts(and.Right, result);

        var condition = Translate(expression, negate: false);
        if (condition is ConstantCondition constant)
            return constant.Value;
        result.Add(condition);
        return true;
    }

    private Condition Translate(Expression expression, bool negate)
    {
        if (ExpressionTools.IsIndependent(expression) && expression.Type == typeof(bool))
            return ConstantCondition.Of((bool)ExpressionTools.Evaluate(expression)! != negate);

        return expression switch
        {
            BinaryExpression { NodeType: ExpressionType.AndAlso or ExpressionType.OrElse } combined =>
                Combine(combined, isAnd: combined.NodeType == ExpressionType.AndAlso != negate, negate),
            UnaryExpression { NodeType: ExpressionType.Not } not when not.Operand.Type == typeof(bool) => Translate(not.Operand, !negate),
            BinaryExpression binary when ComparisonOf(binary.NodeType) is { } comparison => TranslateComparison(binary, comparison, negate),
            MemberExpression member => TranslateMember(member, negate),
            MethodCallExpression call => TranslateCall(call, negate),
            _ => Compile(expression, negate, needsPermission: true),
        };
    }

    private Condition Combine(BinaryExpression expression, bool isAnd, bool negate)
    {
        var left = Translate(expression.Left, negate);
        if (left is ConstantCondition first)
            return first.Value == isAnd ? Translate(expression.Right, negate) : first;
        var right = Translate(expression.Right, negate);
        if (right is ConstantCondition second)
            return second.Value == isAnd ? left : second;
        return new CombinedCondition(isAnd, [.. Operands(left, isAnd), .. Operands(right, isAnd)]);
    }

    private static IReadOnlyList<Condition> Operands(Condition condition, bool isAnd) =>
        condition is CombinedCondition combined && combined.IsAnd == isAnd ? combined.Operands : [condition];

    private Condition TranslateMember(MemberExpression member, bool negate)
    {
        if (member.Type == typeof(bool) && PropertyOf(member) is { } flag)
            return new CompareCondition(flag, Comparison.Equal, !negate, ordersNull: false);
        if (member.Member.Name == nameof(Nullable<int>.HasValue) && member.Expression is { } nullable && PropertyOf(nullable) is { IsNullable: true } property)
            return new CompareCondition(property, negate ? Comparison.Equal : Comparison.NotEqual, null, ordersNull: false);
        return Compile(member, negate, needsPermission: true);
    }

    private Condition TranslateComparison(BinaryExpression binary, Comparison comparison, bool negate)
    {
        var (dependent, other) = (binary.Left, binary.Right);
        if (ExpressionTools.IsIndependent(dependent))
        {
            (dependent, other) = (other, dependent);
            comparison = Mirror(comparison);
        }

        if (!ExpressionTools.IsIndependent(other))
            return Compile(binary, negate, needsPermission: true);

        // Q-32: normalize(x.Property) == value, with the function of an index.
        if (NormalizedOf(dependent) is var (normalizing, normalized) && comparison is Comparison.Equal or Comparison.NotEqual
            && ExpressionTools.Evaluate(other) is var text and (null or string))
            return new NormalizedCondition(normalizing, Compare(normalized, comparison, text, ordersNull: false, negate));

        if (PropertyOf(dependent) is { } property)
        {
            // A codec decides whether the library may compare values of its type itself (M-13); otherwise C# does, as written.
            return TryConvert(ExpressionTools.Evaluate(WithoutOffset(other)), property, out var value)
                && property.Codec.Supports(comparison is Comparison.Equal or Comparison.NotEqual)
                ? Compare(property, comparison, value, ordersNull: false, negate)
                : Compile(binary, negate, needsPermission: false);
        }

        if (StripConversions(dependent) is MethodCallExpression call && TextComparison(call) is var (compared, index, operand, isMirrored)
            && ExpressionTools.Evaluate(other) is 0)
        {
            var condition = Compare(compared, isMirrored ? Mirror(comparison) : comparison, operand, ordersNull: true, negate);
            return index is null ? condition : new NormalizedCondition(index, condition);
        }

        // x.Property.HasValue == true, (x.A == 1) == false and the like.
        if (dependent.Type == typeof(bool) && comparison is Comparison.Equal or Comparison.NotEqual
            && dependent is MemberExpression && ExpressionTools.Evaluate(other) is bool expected)
            return Translate(dependent, negate != (expected != (comparison == Comparison.Equal)));

        return Compile(binary, negate, needsPermission: true);
    }

    /// <summary>
    /// The DateTime that the compiler converts to compare it with a DateTimeOffset. That conversion takes an unspecified time
    /// for a local one, unlike M-3.
    /// </summary>
    private static Expression WithoutOffset(Expression value)
    {
        var inner = value;
        while (inner is UnaryExpression { NodeType: ExpressionType.Convert } conversion)
        {
            inner = conversion.Operand;
            if ((Nullable.GetUnderlyingType(inner.Type) ?? inner.Type) == typeof(DateTime))
                return inner;
        }

        return value;
    }

    private static CompareCondition Compare(PropertyModel property, Comparison comparison, object? value, bool ordersNull, bool negate)
    {
        // For null the negation of "less" is not "greater or equal", nor is it for NaN.
        var keepsNegation = comparison is not (Comparison.Equal or Comparison.NotEqual) && !ordersNull && (property.IsNullable || value is null or double.NaN);
        if (negate && !keepsNegation)
            comparison = CompareCondition.Opposite(comparison);
        if (comparison == Comparison.NotEqual && value is bool flag && !property.IsNullable)
            return new CompareCondition(property, Comparison.Equal, !flag, ordersNull);
        return new CompareCondition(property, comparison, value, ordersNull, negate && keepsNegation);
    }

    /// <summary>
    /// string.Compare, string.CompareOrdinal and string.CompareTo between a property and a value. With an index, the property
    /// stands in the call as normalize(x.Property) (Q-32).
    /// </summary>
    private (PropertyModel Property, IndexModel? Normalizing, string? Value, bool IsMirrored)? TextComparison(MethodCallExpression call)
    {
        if (call.Method.DeclaringType != typeof(string))
            return null;

        Expression left, right;
        switch (call.Method.Name)
        {
            case nameof(string.CompareTo) when call.Method.GetParameters() is [{ } parameter] && parameter.ParameterType == typeof(string):
                (left, right) = (call.Object!, call.Arguments[0]);
                break;
            case nameof(string.CompareOrdinal) when call.Arguments.Count == 2:
            case nameof(string.Compare) when call.Arguments.Count == 2 || call.Arguments.Count == 3 && IsOrdinal(call.Arguments[2]):
                (left, right) = (call.Arguments[0], call.Arguments[1]);
                break;
            default:
                return null;
        }

        if (ExpressionTools.IsIndependent(right) && TextOf(left) is var (property, index))
            return (property, index, (string?)ExpressionTools.Evaluate(right), false);
        return ExpressionTools.IsIndependent(left) && TextOf(right) is var (mirrored, mirroredIndex)
            ? (mirrored, mirroredIndex, (string?)ExpressionTools.Evaluate(left), true)
            : null;
    }

    /// <summary>A property, or the normalized value of one with the index that normalizes it.</summary>
    private (PropertyModel Property, IndexModel? Normalizing)? TextOf(Expression expression)
    {
        if (NormalizedOf(expression) is var (index, normalized))
            return (normalized, index);
        return PropertyOf(expression) is { } property ? (property, null) : null;
    }

    private Condition TranslateCall(MethodCallExpression call, bool negate)
    {
        var method = call.Method;
        if (method.DeclaringType == typeof(string))
        {
            var isSupported = method.Name == nameof(string.StartsWith)
                && call.Arguments[0].Type == typeof(string)
                && (call.Arguments.Count == 1 || call.Arguments.Count == 2 && IsOrdinal(call.Arguments[1]));
            if (isSupported && ExpressionTools.IsIndependent(call.Arguments[0]) && TextOf(call.Object!) is var (text, index))
            {
                var prefix = (string?)ExpressionTools.Evaluate(call.Arguments[0]) ?? throw new ArgumentNullException("value", $"StartsWith on {text.Name} got null.");
                var condition = new StartsWithCondition(text, prefix, negate);
                return index is null ? condition : new NormalizedCondition(index, condition);
            }
        }
        else if (method.Name == nameof(Enumerable.Contains) && CollectionAndItem(call) is var (texts, normalizedItem)
            && ExpressionTools.IsIndependent(texts) && NormalizedOf(normalizedItem) is var (normalizing, normalized))
        {
            // Q-32: collection.Contains(normalize(x.Property)).
            var contains = TranslateContains(call, texts, normalized, negate);
            return contains is PropertyCondition oneOf ? new NormalizedCondition(normalizing, oneOf) : contains;
        }
        else if (method.Name == nameof(Enumerable.Contains) && CollectionAndItem(call) is var (collection, item)
            && ExpressionTools.IsIndependent(collection) && PropertyOf(item) is { } property)
        {
            return TranslateContains(call, collection, property, negate);
        }
        else if (method.Name == nameof(Enumerable.Contains) && CollectionAndItem(call) is var (elements, element)
            && ExpressionTools.IsIndependent(element) && PropertyOf(elements) is { } list
            && model.Indexes.FirstOrDefault(i => i.IsEach && i.Parts[0] == list) is not null
            && ExpressionTools.Evaluate(element) is { } wanted && ElementType(list) is { } type && KeyPart.Fit(wanted, type) is { } fitting)
        {
            // Q-19: the index over the elements finds the records; without one this stays a condition for AllowClientEvaluation.
            return new ElementCondition(list, Utc.AsStored(fitting)!, negate);
        }

        return Compile(call, negate, needsPermission: true);
    }

    private Condition TranslateContains(MethodCallExpression call, Expression collection, PropertyModel property, bool negate)
    {
        var values = ExpressionTools.Evaluate(collection) as IEnumerable
            ?? throw new ArgumentNullException("source", $"The collection compared with {property.Name} is null.");
        if (IgnoresCase(values))
            return Compile(call, negate, needsPermission: false);

        var converted = new HashSet<object>();
        var containsNull = false;
        foreach (var value in values)
        {
            if (value is null)
                containsNull = true;
            else if (TryConvert(value, property, out var fitting))
                converted.Add(fitting!);
            else
                return Compile(call, negate, needsPermission: false);
        }

        return converted.Count == 0 && !containsNull
            ? ConstantCondition.Of(negate)
            : new OneOfCondition(property, converted, containsNull, negate);
    }

    private static Type? ElementType(PropertyModel property) => new[] { property.ValueType }.Concat(property.ValueType.GetInterfaces())
        .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>))
        .Select(t => Nullable.GetUnderlyingType(t.GetGenericArguments()[0]) ?? t.GetGenericArguments()[0])
        .FirstOrDefault();

    /// <summary>The parts of Contains for collections, Enumerable and, since C# 14, spans made from arrays.</summary>
    private static (Expression Collection, Expression Item)? CollectionAndItem(MethodCallExpression call)
    {
        if (call.Object is not null)
            return call.Arguments.Count == 1 && call.Object.Type.IsAssignableTo(typeof(IEnumerable)) ? (call.Object, call.Arguments[0]) : null;

        var isPlain = call.Arguments.Count == 2
            || call.Arguments.Count == 3 && ExpressionTools.IsIndependent(call.Arguments[2]) && ExpressionTools.Evaluate(call.Arguments[2]) is null;
        if (!isPlain)
            return null;
        if (call.Method.DeclaringType == typeof(Enumerable))
            return (call.Arguments[0], call.Arguments[1]);
        return call.Method.DeclaringType == typeof(MemoryExtensions) && ArrayBehindSpan(call.Arguments[0]) is { } array ? (array, call.Arguments[1]) : null;
    }

    private static Expression? ArrayBehindSpan(Expression expression) => expression switch
    {
        { Type.IsByRefLike: false } => expression,
        MethodCallExpression { Arguments: [var source], Method.Name: "op_Implicit" or nameof(MemoryExtensions.AsSpan) } => ArrayBehindSpan(source),
        UnaryExpression { NodeType: ExpressionType.Convert } conversion => ArrayBehindSpan(conversion.Operand),
        _ => null,
    };

    /// <summary>True for sets that find texts in another case. They have to be asked themselves.</summary>
    private static bool IgnoresCase(IEnumerable values)
    {
        var type = values.GetType();
        var comparer = type.GetProperty("Comparer")?.GetValue(values) ?? type.GetProperty("KeyComparer")?.GetValue(values);
        return comparer is IEqualityComparer<string> texts && texts.Equals("a", "A");
    }

    private Condition Compile(Expression expression, bool negate, bool needsPermission)
    {
        var record = Expression.Parameter(typeof(object), "record");
        var typed = Expression.Parameter(parameter.Type, "x");
        var (folded, values) = ExpressionTools.Fold(expression, parameter, typed);
        var body = Expression.Block([typed], Expression.Assign(typed, Expression.Convert(record, parameter.Type)), negate ? Expression.Not(folded) : folded);
        var matches = new Lazy<Func<object, bool>>(() => Expression.Lambda<Func<object, bool>>(body, record).Compile());

        // Q-27: the same expression on the values of a row, for a query with Select, if all it does with the record is read stored properties.
        var matchesValues = new Lazy<Func<RowValues, bool>?>(() =>
        {
            var row = Expression.Parameter(typeof(RowValues), "row");
            var reads = new StoredReads(model, typed, row, RowValues.ReadMethod);
            var onValues = reads.Visit(negate ? Expression.Not(folded) : folded);
            return reads.Other is null ? Expression.Lambda<Func<RowValues, bool>>(onValues, row).Compile() : null;
        });
        return new CompiledCondition(r => matches.Value(r), matchesValues, (negate ? "!" : "") + folded, values, needsPermission);
    }

    /// <summary>
    /// The string property behind normalize(x.Property) and the first non-unique index that normalizes it with that very function
    /// (I-29, Q-32): a call of the method the index was declared with, or an invocation of that delegate. Null for anything else,
    /// also for a function that no such index has.
    /// </summary>
    private (IndexModel Index, PropertyModel Property)? NormalizedOf(Expression expression)
    {
        if (NormalizedAccess.Of(StripConversions(expression), PropertyOf) is not var (property, isSame))
            return null;
        var index = model.Indexes.FirstOrDefault(i => !i.IsUnique && i.IsNormalized(property) && isSame(i.Normalizer!));
        return index is null ? null : (index, property);
    }

    /// <summary>The stored property behind x.Property, x.Property.Value and conversions of them.</summary>
    private PropertyModel? PropertyOf(Expression expression)
    {
        expression = StripConversions(expression);
        if (expression is not MemberExpression member)
            return null;
        if (member.Expression == parameter)
            return model.FindProperty(member.Member);
        return member.Member.Name == nameof(Nullable<int>.Value) && member.Expression is { } nullable && Nullable.GetUnderlyingType(nullable.Type) is not null
            ? PropertyOf(nullable)
            : null;
    }

    /// <summary>Removes the conversions the compiler adds to compare two types. Casts that change the value stay.</summary>
    private static Expression StripConversions(Expression expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion && KeepsValue(conversion))
            expression = conversion.Operand;
        return expression;
    }

    private static bool KeepsValue(UnaryExpression conversion)
    {
        var from = Underlying(conversion.Operand.Type);
        var to = Underlying(conversion.Type);
        if (to.IsAssignableFrom(from) || from == typeof(DateTime) && to == typeof(DateTimeOffset))
            return true;
        return Type.GetTypeCode(from) switch
        {
            TypeCode.SByte => to == typeof(short) || to == typeof(int) || IsWide(to),
            TypeCode.Byte => to == typeof(short) || to == typeof(ushort) || to == typeof(int) || to == typeof(uint) || IsWide(to),
            TypeCode.Int16 => to == typeof(int) || IsWide(to),
            TypeCode.UInt16 or TypeCode.Char => to == typeof(int) || to == typeof(uint) || IsWide(to),
            TypeCode.Int32 or TypeCode.UInt32 or TypeCode.Int64 or TypeCode.UInt64 => IsWide(to) && !(from == typeof(ulong) && to == typeof(long)),
            TypeCode.Single => to == typeof(double),
            _ => false,
        };

        static bool IsWide(Type type) => type == typeof(long) || type == typeof(float) || type == typeof(double) || type == typeof(decimal);

        static Type Underlying(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            return type.IsEnum ? Enum.GetUnderlyingType(type) : type;
        }
    }

    /// <summary>The value as the type of the property, if comparing the two then gives the same result as C#.</summary>
    private static bool TryConvert(object? value, PropertyModel property, out object? converted)
    {
        var type = property.ValueType;
        converted = value;
        switch (value)
        {
            case null:
                return true;
            case DateTime time when type == typeof(DateTime):
                // C# would compare the ticks whatever the kind; Q-2 wants the instant.
                converted = Utc.AsStored(time);
                return true;
            case DateTime time when type == typeof(DateTimeOffset):
                converted = Utc.From(time);
                return true;
            case DateTimeOffset time when type == typeof(DateTime):
                converted = time.UtcDateTime;
                return true;
        }

        if (value.GetType() == type)
            return property.Codec.Kind is not (ColumnKind.Json or ColumnKind.Bytes) || property.Codec.Custom is not null;
        if (type.IsEnum && value is IConvertible)
        {
            try
            {
                converted = Enum.ToObject(type, value);
                return Convert.ToDecimal(converted, CultureInfo.InvariantCulture) == Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            }
            catch (Exception exception) when (exception is ArgumentException or OverflowException or FormatException or InvalidCastException)
            {
                return false;
            }
        }

        // Every int is exactly representable in these types, and every long as decimal.
        if (type == typeof(int) && value is long or double or decimal or short or byte or sbyte or ushort or uint
            || type == typeof(long) && value is int or decimal or short or byte or sbyte or ushort or uint)
        {
            if (value is double number && !double.IsInteger(number))
                return false;
            try
            {
                var exact = Convert.ToDecimal(value, CultureInfo.InvariantCulture);
                converted = type == typeof(int) ? (object)decimal.ToInt32(exact) : decimal.ToInt64(exact);
                return Convert.ToDecimal(converted, CultureInfo.InvariantCulture) == exact;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsOrdinal(Expression expression) =>
        expression.Type == typeof(StringComparison) && ExpressionTools.IsIndependent(expression) && ExpressionTools.Evaluate(expression) is StringComparison.Ordinal;

    private static Comparison? ComparisonOf(ExpressionType type) => type switch
    {
        ExpressionType.Equal => Comparison.Equal,
        ExpressionType.NotEqual => Comparison.NotEqual,
        ExpressionType.LessThan => Comparison.Less,
        ExpressionType.LessThanOrEqual => Comparison.LessOrEqual,
        ExpressionType.GreaterThan => Comparison.Greater,
        ExpressionType.GreaterThanOrEqual => Comparison.GreaterOrEqual,
        _ => null,
    };

    private static Comparison Mirror(Comparison comparison) => comparison switch
    {
        Comparison.Less => Comparison.Greater,
        Comparison.LessOrEqual => Comparison.GreaterOrEqual,
        Comparison.Greater => Comparison.Less,
        Comparison.GreaterOrEqual => Comparison.LessOrEqual,
        _ => comparison,
    };
}

/// <summary>Recognizes <c>normalize(x.Property)</c> in conditions and orderings (Q-32).</summary>
internal static class NormalizedAccess
{
    /// <summary>
    /// The string property a function is applied to, and a test for whether a normalizer is that very function: a call of the
    /// method the index was declared with (a static one, or one of an object that does not depend on the record), or an
    /// invocation of that delegate. Null for any other expression.
    /// </summary>
    public static (PropertyModel Property, Func<Delegate, bool> IsSame)? Of(Expression expression, Func<Expression, PropertyModel?> propertyOf)
    {
        Expression argument;
        Func<Delegate, bool> isSame;
        switch (expression)
        {
            case MethodCallExpression { Arguments: [var single] } call when call.Object is null || ExpressionTools.IsIndependent(call.Object):
                argument = single;
                isSame = normalize => normalize.Method == call.Method && (call.Object is null || ReferenceEquals(normalize.Target, ExpressionTools.Evaluate(call.Object)));
                break;
            case InvocationExpression { Arguments: [var single] } invocation when ExpressionTools.IsIndependent(invocation.Expression):
                argument = single;
                isSame = normalize => normalize.Equals(ExpressionTools.Evaluate(invocation.Expression));
                break;
            default:
                return null;
        }

        return propertyOf(argument) is { } property && property.ValueType == typeof(string) ? (property, isSame) : null;
    }
}
