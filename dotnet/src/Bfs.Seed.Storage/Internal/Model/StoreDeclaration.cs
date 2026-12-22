using System.Linq.Expressions;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Collects what a <see cref="StoreBuilder{T}"/> is told and checks it (M-9).</summary>
internal sealed partial class StoreDeclaration(Type type)
{
    private const int MaxColumnNameLength = 255;

    private static readonly string[] SystemColumns = ["PartitionKey", "RowKey", "Timestamp", "ETag"];

    private static readonly Type[] NativeColumnTypes =
        [typeof(string), typeof(bool), typeof(int), typeof(long), typeof(double), typeof(Guid), typeof(DateTime), typeof(DateTimeOffset), typeof(byte[])];

    private readonly List<IndexDeclaration> indexes = [];
    private readonly Dictionary<string, string> columns = [];
    private readonly HashSet<string> ignored = [];
    private readonly Dictionary<string, ColumnSpec> encodings = [];
    private string? kind;
    private string? fixedPartition;
    private IReadOnlyList<string>? partition;
    private IReadOnlyList<string>? key;
    private bool tracksAdded;
    private bool tracksAddedAcrossPartitions;
    private string? fixedPartitionText;
    private string? fixedPartitionProblem;
    private bool rawKeys;
    private string? partitionFormat;
    private string? keyFormat;
    private bool isConfined;
    private string? confinedPrefix;
    private bool usesLargeUnits;

    public void SetKind(string value)
    {
        if (kind is not null)
            throw Invalid("the kind is declared twice");
        if (value is null || !KindPattern().IsMatch(value))
            throw Invalid($"the kind '{value}' is not 1 to 50 letters and digits");
        kind = value;
    }

    public void SetPartition(IReadOnlyList<LambdaExpression> properties)
    {
        if (partition is not null || fixedPartition is not null)
            throw Invalid("the partition is declared twice");
        if (properties is not { Count: > 0 })
            throw Invalid("the partition needs at least one property");
        partition = [.. properties.Select(PropertyName)];
    }

    public void SetFixedPartition(string partitionKey)
    {
        if (partition is not null || fixedPartition is not null)
            throw Invalid("the partition is declared twice");
        if (string.IsNullOrWhiteSpace(partitionKey))
            throw Invalid("the partition key is empty");
        fixedPartitionText = partitionKey;
        try
        {
            fixedPartition = KeyLayout.EncodeFixedPartition(partitionKey);
        }
        catch (ArgumentException exception)
        {
            // Reported by Build: with RawKeys() the key is not encoded and may be fine.
            (fixedPartition, fixedPartitionProblem) = (partitionKey, exception.Message);
        }
    }

    public void SetRawKeys()
    {
        if (rawKeys)
            throw Invalid("RawKeys is declared twice");
        rawKeys = true;
    }

    public void SetPartitionFormat(string format, IReadOnlyList<LambdaExpression> properties)
    {
        SetPartition(properties);
        partitionFormat = format ?? throw Invalid("the partition format is null");
    }

    public void SetKeyFormat(string format, IReadOnlyList<LambdaExpression> properties)
    {
        SetKey(properties);
        keyFormat = format ?? throw Invalid("the key format is null");
    }

    public void Confine(string? partitionPrefix)
    {
        if (isConfined)
            throw Invalid("ConfineToPartitions is declared twice");
        if (partitionPrefix is not null && RawKeyText.KeyProblem(partitionPrefix) is { } problem)
            throw Invalid($"the partition prefix '{partitionPrefix}' {problem}");
        (isConfined, confinedPrefix) = (true, partitionPrefix);
    }

    public void SetKey(IReadOnlyList<LambdaExpression> properties)
    {
        if (key is not null)
            throw Invalid("the key is declared twice");
        if (properties is not { Count: > 0 })
            throw Invalid("the key needs at least one property");
        key = [.. properties.Select(PropertyName)];
    }

    public void AddIndex(
        LambdaExpression property, IndexKind indexKind, bool descending, Func<string, string?>? normalize, string? name, bool keysDescending = false, bool isEach = false)
    {
        // One property, or several as "x => new { x.A, x.B }" (I-17).
        var names = isEach ? [PropertyName(property)] : PropertyNames(property);
        name ??= string.Join('_', names);
        if (string.IsNullOrWhiteSpace(name) || name.StartsWith('$'))
            throw Invalid($"'{name}' is no valid index name; it must not be empty or start with $");
        if (indexes.Any(i => i.Name == name))
            throw Invalid($"two indexes are named {name}");
        if (names.Distinct().Count() != names.Count)
            throw Invalid($"index {name} names a property twice");
        indexes.Add(new IndexDeclaration(name, names, indexKind, descending, normalize, keysDescending, isEach));
    }

    public void AddIndex(LambdaExpression property, IndexOptions options, bool isEach)
    {
        if (options is null)
            throw Invalid("the options of an index are null");
        if (isEach && (options.Descending || options.KeysDescending))
            throw Invalid($"the index over the elements of '{property.Body}' has no order, so it cannot be descending");
        if (isEach && options.Normalize is not null)
            throw Invalid($"the index over the elements of '{property.Body}' cannot have Normalize");
        AddIndex(
            property, options.Scope == IndexScope.Global ? IndexKind.OrderedInTable : IndexKind.Ordered, options.Descending, options.Normalize, options.Name,
            options.KeysDescending, isEach);
    }

    public void TrackAdded(bool acrossPartitions)
    {
        tracksAdded = true;
        tracksAddedAcrossPartitions |= acrossPartitions;
    }

    public void UseLargeUnits() => usesLargeUnits = true;

    public void SetColumn(LambdaExpression property, string columnName)
    {
        var name = PropertyName(property);
        if (columnName is null || !columns.TryAdd(name, columnName))
            throw Invalid($"the column of {name} is {(columnName is null ? "null" : "declared twice")}");
    }

    public void Ignore(LambdaExpression property) => ignored.Add(PropertyName(property));

    /// <summary>An encoding, codec or JSON options for one property (M-11).</summary>
    public void SetEncoding(LambdaExpression property, ColumnSpec spec)
    {
        var name = PropertyName(property);
        if (spec.Problem is { } problem)
            throw Invalid($"{problem} for {name}");
        if (!encodings.TryAdd(name, spec))
            throw Invalid($"the encoding of {name} is declared twice");
    }

    public StoreModel Build(string table)
    {
        if (table is null || !TablePattern().IsMatch(table))
            throw Invalid($"'{table}' is no valid table name: 3 to 63 letters and digits, starting with a letter");
        if (partition is null && fixedPartition is null)
            throw Invalid("no partition is declared");
        if (key is null)
            throw Invalid("no key is declared");
        if (!rawKeys && (partitionFormat ?? keyFormat) is not null)
            throw Invalid($"{(partitionFormat is not null ? "PartitionFormat" : "KeyFormat")} needs RawKeys(); without it the library encodes keys itself");
        if (rawKeys && kind is not null)
            throw Invalid($"RawKeys cannot be combined with the kind '{kind}', which would be a prefix of every RowKey");
        if (rawKeys && fixedPartition is not null)
            (fixedPartition, fixedPartitionProblem) = (fixedPartitionText, RawKeyText.KeyProblem(fixedPartitionText!) is { } problem ? $"The partition '{fixedPartitionText}' {problem}." : null);
        if (fixedPartitionProblem is not null)
            throw Invalid(fixedPartitionProblem);

        var constructor = TypeAccess.FindConstructor(type)
            ?? throw Invalid("it cannot be constructed: it needs a public constructor whose parameters match its properties");
        var parameterNames = constructor.GetParameters().Select(p => p.Name!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var properties = BuildProperties(parameterNames);

        var keyProperties = key.Select(name => Required(properties, name, "key", allowNullable: false)).ToList();
        var partitionProperties = (partition ?? []).Select(name => Required(properties, name, "partition", allowNullable: false)).ToList();
        foreach (var property in keyProperties.Concat(partitionProperties))
        {
            property.IsKey = true;
            if (encodings.ContainsKey(property.Name))
                throw Invalid($"{property.Name} is part of the key or partition, whose stored form the key defines; it cannot have an encoding of its own");
        }

        var indexModels = new List<IndexModel>();
        foreach (var index in indexes)
        {
            var parts = index.IsEach
                ? [Elements(properties, index.Properties[0], index.Name)]
                : index.Properties.Select(name => Required(properties, name, $"index {index.Name}", allowNullable: true)).ToList();
            if (index.Normalize is not null && parts.All(p => p.ValueType != typeof(string)))
                throw Invalid($"normalize of index {index.Name} needs a string property");
            indexModels.Add(new IndexModel(index.Name, parts, index.Kind, index.Descending, index.Normalize, kind, index.KeysDescending, index.IsEach));
        }

        var rawPartition = rawKeys && partition is not null ? ParseFormat(partitionFormat, partitionProperties, "partition") : null;
        var rawKey = rawKeys ? ParseFormat(keyFormat, keyProperties, "key") : null;
        var scope = BuildScope(rawPartition);

        var parameters = constructor.GetParameters()
            .Select(p => new ConstructorParameter(
                properties.FirstOrDefault(m => string.Equals(m.Name, p.Name, StringComparison.OrdinalIgnoreCase)), TypeAccess.DefaultOf(p)))
            .ToList();
        return BuildTimes(new StoreModel(
            type, table, kind, properties, fixedPartition, partitionProperties, keyProperties, indexModels, tracksAdded, tracksAddedAcrossPartitions,
            TypeAccess.CompileConstructor(constructor), parameters, rawKeys, rawPartition, rawKey, scope) { UsesLargeUnits = usesLargeUnits }, properties);
    }

    private RawKeyFormat ParseFormat(string? format, IReadOnlyList<PropertyModel> parts, string what)
    {
        try
        {
            return RawKeyFormat.Parse(format, parts);
        }
        catch (FormatException exception)
        {
            throw Invalid($"the format of the raw {what} {exception.Message}");
        }
    }

    /// <summary>The partitions the store is confined to (K-10).</summary>
    private PartitionScope BuildScope(RawKeyFormat? rawPartition)
    {
        if (!isConfined)
            return PartitionScope.All;
        if (confinedPrefix is null)
        {
            return fixedPartition is not null ? PartitionScope.Exactly(fixedPartition)
                : rawPartition is { LeadingText.Length: > 0 } ? PartitionScope.StartingWith(rawPartition.LeadingText)
                : throw Invalid("ConfineToPartitions() needs SinglePartition, a PartitionFormat that starts with fixed text, or a prefix");
        }

        if (!rawKeys)
            throw Invalid("ConfineToPartitions with a prefix needs RawKeys(); without it the library encodes partition keys itself");
        if (fixedPartition is not null)
            throw Invalid("ConfineToPartitions takes no prefix with SinglePartition, which is one partition already");
        var leading = rawPartition!.LeadingText;
        if (!leading.StartsWith(confinedPrefix, StringComparison.Ordinal) && !confinedPrefix.StartsWith(leading, StringComparison.Ordinal))
            throw Invalid($"no partition of the format, which starts with '{leading}', starts with the prefix '{confinedPrefix}' of ConfineToPartitions");
        return PartitionScope.StartingWith(confinedPrefix);
    }

    private List<PropertyModel> BuildProperties(HashSet<string> parameterNames)
    {
        var result = new List<PropertyModel>();
        var stored = TypeAccess.ReadableProperties(type).Where(p => TypeAccess.HasSetter(p) || parameterNames.Contains(p.Name)).ToList();
        if (columns.Keys.FirstOrDefault(name => ignored.Contains(name) || stored.All(p => p.Name != name)) is { } unused)
            throw Invalid($"{unused} has a column but is not stored");
        if (encodings.Keys.FirstOrDefault(name => ignored.Contains(name) || stored.All(p => p.Name != name)) is { } unencoded)
            throw Invalid($"{unencoded} has an encoding but is not stored");

        foreach (var property in stored.Where(p => !ignored.Contains(p.Name)))
        {
            var column = columns.GetValueOrDefault(property.Name, property.Name);
            if (SystemColumns.Contains(column))
                throw Invalid($"the column name {column} of {property.Name} belongs to Table Storage");
            if (!ColumnPattern().IsMatch(column) || column.Length > MaxColumnNameLength)
                throw Invalid($"the column name {column} of {property.Name} is not made of ASCII letters, digits and _ starting with a letter; choose another with Column()");
            if (result.FirstOrDefault(p => p.Column == column) is { } other)
                throw Invalid($"{other.Name} and {property.Name} share the column {column}");

            var valueType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            var files = FileReferences.For(property.PropertyType, $"{type.Name}.{property.Name}");
            var spec = encodings.GetValueOrDefault(property.Name);
            if (spec is not null)
                CheckEncoding(property.Name, valueType, spec, files is not null);
            result.Add(new PropertyModel(
                result.Count, property.Name, column, property.PropertyType, new ColumnCodec(valueType, spec),
                files,
                TypeAccess.CompileGetter(property), TypeAccess.CompileSetter(property)));
        }

        return result;
    }

    /// <summary>M-11 to M-14: whether the encoding fits the type of the property.</summary>
    private void CheckEncoding(string name, Type valueType, ColumnSpec spec, bool holdsFiles)
    {
        if (holdsFiles)
            throw Invalid($"{name} holds file references, which are stored as JSON with the library's options only (F-7)");
        if (spec.Custom is { } custom)
        {
            if (custom.ValueType != valueType)
                throw Invalid($"the codec {custom.Name} of {name} is for {custom.ValueType.Name}, not {valueType.Name}");
            if (!NativeColumnTypes.Contains(custom.ColumnType))
                throw Invalid($"the codec {custom.Name} of {name} writes {custom.ColumnType.Name}, which is no column type; use string, bool, int, long, double, Guid, DateTime, DateTimeOffset or byte[]");
            if (custom.Comparisons != ColumnComparisons.None && custom.ColumnType == typeof(byte[])
                || custom.Comparisons == ColumnComparisons.Order && (custom.ColumnType == typeof(bool) || custom.ColumnType == typeof(Guid)))
                throw Invalid($"the codec {custom.Name} of {name} declares {custom.Comparisons}, which the server does not have for {custom.ColumnType.Name} columns");
            if (custom.Comparisons == ColumnComparisons.Order && !typeof(IComparable).IsAssignableFrom(valueType))
                throw Invalid($"the codec {custom.Name} of {name} declares Order, but {valueType.Name} does not implement IComparable");
            return;
        }

        var fits = spec switch
        {
            { Json: not null } => new ColumnCodec(valueType).Kind == ColumnKind.Json,
            { Encoding: ColumnEncoding.EnumAsInt } => valueType.IsEnum && Enum.GetUnderlyingType(valueType) != typeof(ulong),
            { Encoding: ColumnEncoding.DecimalAsDouble } => valueType == typeof(decimal),
            _ => true,
        };
        if (!fits)
        {
            throw Invalid(spec.Json is not null
                ? $"{name} of type {valueType.Name} is not stored as JSON, so JSON options do not apply to it"
                : $"{spec.Encoding} does not fit {name} of type {valueType.Name}");
        }
    }

    private PropertyModel Required(List<PropertyModel> properties, string name, string use, bool allowNullable)
    {
        var property = properties.FirstOrDefault(p => p.Name == name)
            ?? throw Invalid($"{name} is used by the {use} but is not stored");
        if (!KeyPart.IsSupported(property.ValueType) || !allowNullable && property.DeclaredType != property.ValueType)
            throw Invalid($"{name} of type {property.DeclaredType.Name} cannot be used by the {use}");
        return property;
    }

    /// <summary>The collection property of an index over elements (I-22).</summary>
    private PropertyModel Elements(List<PropertyModel> properties, string name, string index)
    {
        var property = properties.FirstOrDefault(p => p.Name == name)
            ?? throw Invalid($"{name} is used by the index {index} but is not stored");
        var element = property.ValueType == typeof(string) || property.Files is not null ? null : new[] { property.ValueType }.Concat(property.ValueType.GetInterfaces())
            .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            .Select(t => t.GetGenericArguments()[0])
            .FirstOrDefault();
        if (element is null || !KeyPart.IsSupported(Nullable.GetUnderlyingType(element) ?? element))
            throw Invalid($"{name} of type {property.DeclaredType.Name} cannot be used by the index {index}: IndexEach needs a collection of a type that keys allow");
        if (property.IsKey)
            throw Invalid($"{name} is part of a key and cannot be used by the index {index}");
        return property;
    }

    private string PropertyName(LambdaExpression expression) =>
        TypeAccess.PropertyOf(expression)?.Name ?? throw Invalid($"'{expression}' is not a plain property");

    private IReadOnlyList<string> PropertyNames(LambdaExpression expression) =>
        TypeAccess.PropertiesOf(expression)?.Select(p => p.Name).ToList() ?? throw Invalid($"'{expression}' is not a plain property");

    private StoreConfigurationException Invalid(string problem) => new($"The store of {type.Name} is declared wrongly: {problem}.");

    [GeneratedRegex("^[A-Za-z0-9]{1,50}\\z")]
    private static partial Regex KindPattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{2,62}\\z")]
    private static partial Regex TablePattern();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]*\\z")]
    private static partial Regex ColumnPattern();

    private sealed record IndexDeclaration(
        string Name, IReadOnlyList<string> Properties, IndexKind Kind, bool Descending, Func<string, string?>? Normalize, bool KeysDescending, bool IsEach);
}
