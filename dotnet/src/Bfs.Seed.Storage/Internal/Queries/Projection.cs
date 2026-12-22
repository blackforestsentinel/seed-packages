using System.Linq.Expressions;
using System.Reflection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The part of each record a query returns (Q-26): the stored properties its selector reads, and the selector compiled to read
/// them from the values of a row, so that no record has to be constructed from some of its columns.
/// </summary>
internal sealed class Projection
{
    private readonly Func<RowValues, object?> select;

    private Projection(IReadOnlySet<PropertyModel> properties, Func<RowValues, object?> select)
    {
        Properties = properties;
        this.select = select;
    }

    /// <summary>The properties the selector reads.</summary>
    public IReadOnlySet<PropertyModel> Properties { get; }

    /// <exception cref="NotSupportedException">the selector uses the record other than by reading stored properties</exception>
    public static Projection Of(StoreModel model, LambdaExpression selector)
    {
        var row = Expression.Parameter(typeof(RowValues), "row");
        var reads = new StoredReads(model, selector.Parameters[0], row, RowValues.ReadFreshMethod);
        var body = reads.Visit(selector.Body);
        if (reads.Other is { } other)
        {
            throw new NotSupportedException(
                $"Select can only read stored properties of {model.Type.Name}, and '{other}' in '{selector.Body}' is not one. "
                + "Read the whole record instead, or select the properties and compute from the result.");
        }

        var compiled = Expression.Lambda<Func<RowValues, object?>>(Expression.Convert(body, typeof(object)), row).Compile();
        return new Projection(reads.Properties, compiled);
    }

    /// <summary>
    /// The stored properties a predicate reads; null if it uses the record in any other way (a computed property, the record as
    /// an argument), so that all of it is needed.
    /// </summary>
    public static IReadOnlySet<PropertyModel>? ReadsOf(StoreModel model, LambdaExpression predicate)
    {
        var reads = new StoredReads(model, predicate.Parameters[0], null, null);
        reads.Visit(predicate.Body);
        return reads.Other is null ? reads.Properties : null;
    }

    /// <summary>The result for a row.</summary>
    public object? Apply(RowValues row) => select(row);
}

/// <summary>
/// The values of the stored properties of one row as a full read restores them (M-5, M-8), for a selector and for conditions
/// that are decided without a record (Q-26, Q-27).
/// </summary>
internal sealed class RowValues(StoreModel model, RecordMapper mapper, object?[] values)
{
    public static readonly MethodInfo ReadMethod = typeof(RowValues).GetMethod(nameof(Read))!;
    public static readonly MethodInfo ReadFreshMethod = typeof(RowValues).GetMethod(nameof(ReadFresh))!;

    private object? record;

    /// <summary>The value of the property; for a missing column what M-5 says. A default can be an object that all rows share.</summary>
    public object? Get(PropertyModel property)
    {
        var value = values[property.Ordinal];
        if (!ReferenceEquals(value, StoreModel.Missing))
            return value;
        var known = model.DefaultOf(property);

        // The constructor rejected every attempt to learn the defaults of the type in advance: only a record made of the
        // columns of this row can tell what the missing column stands for. The query has read those of the constructor for it.
        return ReferenceEquals(known, StoreModel.Missing) ? property.Get(record ??= model.Create(values)) : known;
    }

    /// <summary>
    /// As <see cref="Get"/>, for values handed to the caller: a default that can be changed, such as the list of an
    /// initializer, is a copy of its own, as it is in every record that is constructed.
    /// </summary>
    public object? GetFresh(PropertyModel property)
    {
        var value = Get(property);
        var isSharedDefault = value is not (null or string) && !value.GetType().IsValueType
            && ReferenceEquals(values[property.Ordinal], StoreModel.Missing) && ReferenceEquals(value, model.DefaultOf(property));
        return isSharedDefault ? mapper.CopyOf(property, value!) : value;
    }

    /// <summary>For compiled conditions. Null becomes the default of a value type.</summary>
    public T Read<T>(PropertyModel property) => Get(property) is { } value ? (T)value : default!;

    /// <summary>For compiled selectors. Null becomes the default of a value type.</summary>
    public T ReadFresh<T>(PropertyModel property) => GetFresh(property) is { } value ? (T)value : default!;
}

/// <summary>
/// Finds the reads of stored properties of the record in an expression and, with <paramref name="row"/>, replaces them by
/// reads of the values of a row.
/// </summary>
internal sealed class StoredReads(StoreModel model, ParameterExpression record, ParameterExpression? row, MethodInfo? read) : ExpressionVisitor
{
    public HashSet<PropertyModel> Properties { get; } = [];

    /// <summary>The first use of the record that is not a read of a stored property.</summary>
    public Expression? Other { get; private set; }

    protected override Expression VisitMember(MemberExpression node)
    {
        if (node.Expression != record)
            return base.VisitMember(node);
        if (model.FindProperty(node.Member) is not { } property)
        {
            Other ??= node;
            return node;
        }

        Properties.Add(property);
        return row is null ? node : Expression.Call(row, read!.MakeGenericMethod(node.Type), Expression.Constant(property));
    }

    protected override Expression VisitParameter(ParameterExpression node)
    {
        if (node == record)
            Other ??= node;
        return node;
    }
}
