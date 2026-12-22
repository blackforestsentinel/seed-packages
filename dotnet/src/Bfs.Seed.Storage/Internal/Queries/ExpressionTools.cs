using System.Linq.Expressions;
using System.Reflection;

namespace Bfs.Seed.Storage.Internal;

internal static class ExpressionTools
{
    /// <summary>True if the value of the expression is known before any record is read.</summary>
    public static bool IsIndependent(Expression expression)
    {
        var finder = new ParameterFinder();
        finder.Visit(expression);
        return !finder.Found;
    }

    public static object? Evaluate(Expression expression)
    {
        switch (expression)
        {
            case ConstantExpression constant:
                return constant.Value;
            case MemberExpression { Member: FieldInfo field } member:
                // The common case, a captured variable, does not need a compiler.
                var target = member.Expression is null ? null : Evaluate(member.Expression);
                if (target is null && !field.IsStatic)
                    throw new NullReferenceException($"'{member.Expression}' is null in a condition.");
                return field.GetValue(target);
            default:
                return Expression.Lambda<Func<object?>>(Expression.Convert(expression, typeof(object))).Compile(preferInterpretation: true)();
        }
    }

    /// <summary>Replaces everything that does not depend on a parameter by its value.</summary>
    public static (Expression Expression, IReadOnlyList<object?> Values) Fold(Expression expression, ParameterExpression parameter, ParameterExpression replacement)
    {
        var folder = new Folder(parameter, replacement);
        return (folder.Visit(expression)!, folder.Values);
    }

    private sealed class ParameterFinder : ExpressionVisitor
    {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node)
        {
            Found = true;
            return node;
        }

        protected override Expression VisitLambda<T>(Expression<T> node)
        {
            Found = true;
            return node;
        }
    }

    private sealed class Folder(ParameterExpression parameter, ParameterExpression replacement) : ExpressionVisitor
    {
        public List<object?> Values { get; } = [];

        public override Expression? Visit(Expression? node)
        {
            if (node is null or ConstantExpression or DefaultExpression || node.Type == typeof(void) || node.Type.IsByRefLike || !IsIndependent(node))
            {
                if (node is ConstantExpression constant)
                    Values.Add(constant.Value);
                return base.Visit(node);
            }

            var value = Evaluate(node);
            Values.Add(value);
            return Expression.Constant(value, node.Type);
        }

        protected override Expression VisitParameter(ParameterExpression node) => node == parameter ? replacement : node;
    }
}
