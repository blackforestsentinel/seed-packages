using System.Collections;
using System.Collections.Immutable;
using System.Reflection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Finds file references in property types at registration and in values at run time (F-7).</summary>
internal sealed class FileReferences
{
    private static readonly FileReferences Instance = new();

    private static readonly Type[] Collections =
        [typeof(List<>), typeof(IReadOnlyList<>), typeof(IEnumerable<>), typeof(ImmutableArray<>), typeof(ImmutableList<>)];

    private FileReferences()
    {
    }

    /// <summary>The accessor for a property of this type; null if it holds no files.</summary>
    /// <exception cref="StoreConfigurationException">it holds files where the library cannot find them</exception>
    public static FileReferences? For(Type type, string property)
    {
        if (IsReference(Nullable.GetUnderlyingType(type) ?? type) || ElementOf(Nullable.GetUnderlyingType(type) ?? type) is { } element && IsReference(element))
            return Instance;

        return Contains(type, [])
            ? throw new StoreConfigurationException(
                $"{property} contains a file reference inside {type.Name}. Files must be properties of type FileRef, ImageRef or VideoRef or simple collections of them, otherwise they would be taken for orphans.")
            : null;
    }

    /// <summary>All file references in a value.</summary>
    public IEnumerable<FileRef> References(object? value) => value switch
    {
        null => [],
        FileRef file => [file],
        _ => ((IEnumerable)value).OfType<FileRef>(),
    };

    private static bool IsReference(Type type) => type == typeof(FileRef) || type == typeof(ImageRef) || type == typeof(VideoRef);

    private static Type? ElementOf(Type type) =>
        type.IsSZArray ? type.GetElementType()
        : type.IsGenericType && Collections.Contains(type.GetGenericTypeDefinition()) ? type.GetGenericArguments()[0]
        : null;

    private static bool Contains(Type type, HashSet<Type> visited)
    {
        if (typeof(FileRef).IsAssignableFrom(type))
            return true;
        if (type.IsPrimitive || type.IsEnum || type.IsPointer || !visited.Add(type))
            return false;
        if (type.HasElementType)
            return Contains(type.GetElementType()!, visited);
        if (type.IsGenericType && type.GetGenericArguments().Any(argument => Contains(argument, visited)))
            return true;

        // The base class and interfaces matter for collections such as "class Album : List<FileRef>".
        if (type.GetInterfaces().Any(i => i.IsGenericType && Contains(i, visited)))
            return true;
        if (type.Namespace is { } space && (space == "System" || space.StartsWith("System.", StringComparison.Ordinal)))
            return false;

        const BindingFlags Members = BindingFlags.Public | BindingFlags.Instance;
        return type.GetProperties(Members).Any(p => Contains(p.PropertyType, visited))
            || type.GetFields(Members).Any(f => Contains(f.FieldType, visited))
            || type.GetCustomAttributes<System.Text.Json.Serialization.JsonDerivedTypeAttribute>(inherit: false).Any(a => Contains(a.DerivedType, visited));
    }
}
