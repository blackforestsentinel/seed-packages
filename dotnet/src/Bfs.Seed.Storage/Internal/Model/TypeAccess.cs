using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Reflection over a record type at registration, and the delegates compiled from it.</summary>
internal static class TypeAccess
{
    // A delegate depends on its member alone, so every registration of a type shares it: compiling is by far the most
    // expensive step of AddStore, and an app, or a test run, that builds many service providers would repeat it for each.
    private static readonly ConcurrentDictionary<PropertyInfo, Func<object, object?>> Getters = new();
    private static readonly ConcurrentDictionary<PropertyInfo, Action<object, object?>?> Setters = new();
    private static readonly ConcurrentDictionary<ConstructorInfo, Func<object?[], object>> Constructors = new();

    public static IReadOnlyList<PropertyInfo> ReadableProperties(Type type) =>
        [.. type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0 && !p.PropertyType.IsByRef)
            .GroupBy(p => p.Name)
            .Select(MostDerived)];

    public static bool HasSetter(PropertyInfo property) => SetterOf(property) is not null;

    /// <summary>The public constructor with the most parameters among those whose parameters all match a property.</summary>
    public static ConstructorInfo? FindConstructor(Type type)
    {
        if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
            return null;
        var properties = ReadableProperties(type);
        return type.GetConstructors()
            .Where(c => c.GetParameters().All(parameter => properties.Any(p => Matches(parameter, p))))
            .MaxBy(c => c.GetParameters().Length);
    }

    /// <summary>The property of "x => x.Property"; null for any other expression.</summary>
    public static PropertyInfo? PropertyOf(LambdaExpression? expression)
    {
        var body = expression?.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
            body = conversion.Operand;
        return body is MemberExpression { Member: PropertyInfo property } member && member.Expression == expression!.Parameters[0] ? property : null;
    }

    /// <summary>
    /// The properties of "x => x.Property" (one) or "x => new { x.A, x.B }" (several, in order); null for any other expression.
    /// </summary>
    public static IReadOnlyList<PropertyInfo>? PropertiesOf(LambdaExpression? expression)
    {
        if (PropertyOf(expression) is { } single)
            return [single];
        if (Unconverted(expression?.Body) is not NewExpression { Arguments.Count: > 0 } created || !created.Type.Name.Contains("AnonymousType", StringComparison.Ordinal))
            return null;

        var result = new List<PropertyInfo>();
        foreach (var argument in created.Arguments)
        {
            if (Unconverted(argument) is MemberExpression { Member: PropertyInfo property } member && member.Expression == expression!.Parameters[0])
                result.Add(property);
            else
                return null;
        }

        return result;
    }

    private static Expression? Unconverted(Expression? expression)
    {
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } conversion)
            expression = conversion.Operand;
        return expression;
    }

    /// <summary>The declared default, or that of the type.</summary>
    public static object? DefaultOf(ParameterInfo parameter)
    {
        var type = parameter.ParameterType;
        var valueType = Nullable.GetUnderlyingType(type) ?? type;
        if (parameter.HasDefaultValue && parameter.DefaultValue is { } declared)
            return valueType.IsEnum ? Enum.ToObject(valueType, declared) : declared;
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    public static Func<object, object?> CompileGetter(PropertyInfo property) => Getters.GetOrAdd(property, static member =>
    {
        var instance = Expression.Parameter(typeof(object));
        var value = Expression.Property(Expression.Convert(instance, member.DeclaringType!), member);
        return Expression.Lambda<Func<object, object?>>(Expression.Convert(value, typeof(object)), instance).Compile();
    });

    public static Action<object, object?>? CompileSetter(PropertyInfo property) => Setters.GetOrAdd(property, static member =>
    {
        if (SetterOf(member) is not { } setter)
            return null;
        var instance = Expression.Parameter(typeof(object));
        var value = Expression.Parameter(typeof(object));
        var call = Expression.Call(Expression.Convert(instance, setter.DeclaringType!), setter, Unbox(value, member.PropertyType));
        return Expression.Lambda<Action<object, object?>>(call, instance, value).Compile();
    });

    public static Func<object?[], object> CompileConstructor(ConstructorInfo constructor) => Constructors.GetOrAdd(constructor, static member =>
    {
        var arguments = Expression.Parameter(typeof(object?[]));
        var values = member.GetParameters().Select((p, i) => Unbox(Expression.ArrayIndex(arguments, Expression.Constant(i)), p.ParameterType));
        return Expression.Lambda<Func<object?[], object>>(Expression.Convert(Expression.New(member, values), typeof(object)), arguments).Compile();
    });

    /// <summary>Null becomes the default of a value type.</summary>
    public static Expression Unbox(Expression value, Type type) => type.IsValueType
        ? Expression.Condition(Expression.ReferenceEqual(value, Expression.Constant(null)), Expression.Default(type), Expression.Convert(value, type))
        : Expression.Convert(value, type);

    private static bool Matches(ParameterInfo parameter, PropertyInfo property) =>
        string.Equals(parameter.Name, property.Name, StringComparison.OrdinalIgnoreCase)
        && (Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType) is var target
        && target.IsAssignableFrom(Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType);

    /// <summary>The setter, also a private one; those of a base class are only visible on the declaring type.</summary>
    private static MethodInfo? SetterOf(PropertyInfo property) =>
        property.SetMethod
        ?? property.DeclaringType!.GetProperty(property.Name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)?.SetMethod;

    private static PropertyInfo MostDerived(IEnumerable<PropertyInfo> properties) =>
        properties.Aggregate((a, b) => a.DeclaringType!.IsSubclassOf(b.DeclaringType!) ? a : b);
}
