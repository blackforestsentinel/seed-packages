using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;

namespace Bfs.Seed.Storage.Testing;

/// <summary>
/// The tables and small blobs of one in-memory account: the semantics and limits of Azure Table Storage (SPEC B-2, B-3,
/// B-4). Adapted from the fake of the library's own tests, with one difference: a comparison of a column with a value of
/// another type matches nothing, as on Azure.
/// </summary>
internal sealed partial class TableData
{
    private const int MaxRowBytes = 1024 * 1024;
    private const int MaxBatchBytes = 4 * 1024 * 1024;
    private const int MaxColumns = 252;
    private const int MaxComparisons = 15;
    private const int MaxFilterLength = 8000;
    private static readonly DateTimeOffset MinDate = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Lock gate = new();
    private readonly Dictionary<string, SortedDictionary<RowId, TableRow>> tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Container, string Name), byte[]> blobs = [];
    private long version;

    public IReadOnlyList<string> BlobNames
    {
        get
        {
            lock (gate)
                return [.. blobs.Keys.Select(k => $"{k.Container}/{k.Name}").Order(StringComparer.Ordinal)];
        }
    }

    public IReadOnlyList<string> TableNames
    {
        get
        {
            lock (gate)
                return [.. tables.Where(t => t.Value.Count > 0).Select(t => t.Key).Order(StringComparer.Ordinal)];
        }
    }

    public IReadOnlyList<TableRow> Rows(string table)
    {
        lock (gate)
            return [.. Table(table).Values.Select(Copy)];
    }

    public TableRow? Get(string table, string partitionKey, string rowKey)
    {
        ValidateTableName(table);
        ValidateKey(partitionKey, "PartitionKey");
        ValidateKey(rowKey, "RowKey");
        lock (gate)
            return Table(table).TryGetValue(new(partitionKey, rowKey), out var row) ? Copy(row) : null;
    }

    public RowPage Query(string table, TableFilter? filter, int maxRows, string? continuation, InMemoryPaging paging)
    {
        ValidateTableName(table);
        if (maxRows is < 1 or > 1000)
            throw Rejected($"maxRows is {maxRows}, allowed are 1 to 1000");
        ValidateFilter(filter);
        if (Comparisons(filter) > MaxComparisons)
            throw Rejected($"a filter with {Comparisons(filter)} comparisons, allowed are {MaxComparisons}");
        if (FilterLength(filter) > MaxFilterLength)
            throw Rejected($"a filter of at least {FilterLength(filter):N0} characters after URL encoding, allowed are {MaxFilterLength:N0}");

        var query = $"{table.ToUpperInvariant()}|{Describe(filter)}";
        var position = continuation is null ? null : ReadContinuation(continuation, query);
        lock (gate)
        {
            if (paging.EmptyPages && position is not { AfterEmptyPage: true })
            {
                return position is { End: true }
                    ? new RowPage([], null)
                    : new RowPage([], WriteContinuation(new(query, position?.PartitionKey ?? "", position?.RowKey ?? "", AfterEmptyPage: true, End: false)));
            }

            // Like the service: the continuation names the next row, and reading goes on from there even if that row is gone.
            var from = new RowId(position?.PartitionKey ?? "", position?.RowKey ?? "");
            var size = Math.Min(maxRows, paging.MaxPageSize);
            var rows = new List<TableRow>();
            foreach (var (key, row) in Table(table))
            {
                if (key.CompareTo(from) < 0 || !Matches(filter, row))
                    continue;
                if (rows.Count == size)
                    return new RowPage(rows, WriteContinuation(new(query, key.PartitionKey, key.RowKey, AfterEmptyPage: false, End: false)));
                rows.Add(Copy(row));
            }

            return new RowPage(rows, paging.EmptyPages ? WriteContinuation(new(query, "", "", AfterEmptyPage: false, End: true)) : null);
        }
    }

    public IReadOnlyList<ETag> Execute(string table, IReadOnlyList<RowOperation> operations)
    {
        ValidateTableName(table);
        ValidateBatch(operations);
        lock (gate)
        {
            var rows = Table(table);
            for (var i = 0; i < operations.Count; i++)
            {
                var operation = operations[i];
                var exists = rows.TryGetValue(new(operation.PartitionKey, operation.RowKey), out var current);
                switch (operation.Kind)
                {
                    case RowOperationKind.Insert when exists:
                        throw new RowOperationException(409, i);
                    case RowOperationKind.Replace or RowOperationKind.Delete when !exists:
                        throw new RowOperationException(404, i);
                    case RowOperationKind.Replace or RowOperationKind.Delete when operation.IfMatch != ETag.All && operation.IfMatch != current!.ETag:
                        throw new RowOperationException(412, i);
                }
            }

            var etags = new List<ETag>(operations.Count);
            foreach (var operation in operations)
            {
                var key = new RowId(operation.PartitionKey, operation.RowKey);
                if (operation.Kind == RowOperationKind.Delete)
                {
                    rows.Remove(key);
                    etags.Add(default);
                    continue;
                }

                var etag = new ETag($"W/\"datetime'{++version:D12}'\"");
                rows[key] = new TableRow(operation.PartitionKey, operation.RowKey, etag, CopyColumns(operation.Columns));
                etags.Add(etag);
            }

            return etags;
        }
    }

    public void WriteBlob(string container, string name, BinaryData content)
    {
        ValidateBlob(container, name);
        lock (gate)
            blobs[(container, name)] = content.ToArray();
    }

    public BinaryData? ReadBlob(string container, string name)
    {
        ValidateBlob(container, name);
        lock (gate)
            return blobs.TryGetValue((container, name), out var content) ? new BinaryData(content.ToArray()) : null;
    }

    public bool DeleteBlob(string container, string name)
    {
        ValidateBlob(container, name);
        lock (gate)
            return blobs.Remove((container, name));
    }

    public static IReadOnlyDictionary<string, object> CopyColumns(IReadOnlyDictionary<string, object>? columns) =>
        (columns ?? new Dictionary<string, object>()).ToDictionary(
            c => c.Key,
            c => c.Value switch
            {
                byte[] bytes => bytes.ToArray(),
                DateTimeOffset date => date.ToUniversalTime(),
                _ => c.Value,
            },
            StringComparer.Ordinal);

    internal static StorageRequestRejectedException Rejected(string reason) => new(reason);

    private static TableRow Copy(TableRow row) => row with { Columns = CopyColumns(row.Columns) };

    private SortedDictionary<RowId, TableRow> Table(string name)
    {
        if (!tables.TryGetValue(name, out var rows))
            tables[name] = rows = [];
        return rows;
    }

    // Validation (SPEC B-2, B-3)

    private static void ValidateBatch(IReadOnlyList<RowOperation> operations)
    {
        if (operations is null || operations.Count is 0 or > 100)
            throw Rejected($"a batch of {operations?.Count} operations, allowed are 1 to 100");
        if (operations.Select(o => o.PartitionKey).Distinct(StringComparer.Ordinal).Count() > 1)
            throw Rejected("a batch over several partitions");
        if (operations.GroupBy(o => o.RowKey, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
            throw Rejected($"a batch that names row '{twice.Key}' twice");

        long payload = 0;
        foreach (var operation in operations)
        {
            ValidateKey(operation.PartitionKey, "PartitionKey");
            ValidateKey(operation.RowKey, "RowKey");
            var conditional = operation.Kind is RowOperationKind.Replace or RowOperationKind.Delete;
            if (conditional && (operation.IfMatch is null || operation.IfMatch == default(ETag)))
                throw Rejected($"{operation.Kind} without IfMatch");
            if (!conditional && operation.IfMatch is not null)
                throw Rejected($"{operation.Kind} with IfMatch");
            if (operation.Kind != RowOperationKind.Delete)
                ValidateColumns(operation);
            payload += CountedBytesInBatch(operation);
        }

        if (payload > MaxBatchBytes)
            throw Rejected($"a batch of {payload:N0} bytes as SPEC B-3 counts them for a batch, allowed are 4 MiB ({MaxBatchBytes:N0})");
    }

    private static void ValidateColumns(RowOperation operation)
    {
        var columns = operation.Columns ?? new Dictionary<string, object>();
        if (columns.Count > MaxColumns)
            throw Rejected($"a row with {columns.Count} columns, allowed are {MaxColumns}");
        foreach (var (name, value) in columns)
        {
            if (name is "PartitionKey" or "RowKey" or "Timestamp" or "ETag" || name.Length > 255 || !ColumnName().IsMatch(name))
                throw Rejected($"a column named '{name}'");
            ValidateValue(value, name);
        }

        var size = CountedBytes(operation);
        if (size > MaxRowBytes)
            throw Rejected($"a row of {size:N0} bytes as SPEC B-3 counts them, allowed is 1 MiB ({MaxRowBytes:N0})");
    }

    private static void ValidateValue(object? value, string column)
    {
        switch (value)
        {
            case null:
                throw Rejected($"null in column '{column}'; a null is an absent column");
            case string { Length: > 32768 } s:
                throw Rejected($"a string of {s.Length} characters in column '{column}', allowed are 32,768");
            case byte[] { Length: > 65536 } b:
                throw Rejected($"{b.Length} bytes in column '{column}', allowed are 65,536");
            case DateTimeOffset date when date < MinDate:
                throw Rejected($"the date {date:O} in column '{column}', the earliest is 1601-01-01");
            case string or bool or int or long or double or Guid or DateTimeOffset or byte[]:
                return;
            default:
                throw Rejected($"a value of type {value.GetType().Name} in column '{column}'");
        }
    }

    private static void ValidateKey(string key, string what)
    {
        if (key is null || key.Length > 1024 || key.Any(c => c is '/' or '\\' or '#' or '?' || char.IsControl(c)))
            throw Rejected($"the {what} '{key}' ({key?.Length} characters)");
    }

    private static void ValidateTableName(string table)
    {
        if (table is null || !TableName().IsMatch(table))
            throw Rejected($"the table name '{table}'");
    }

    internal static void ValidateBlob(string container, string name)
    {
        if (container is null || name is null || !ContainerName().IsMatch(container) || name.Length is 0 or > 1024 || name.Any(char.IsControl))
            throw Rejected($"the blob '{container}/{name}'");
    }

    /// <summary>The size of a row as SPEC B-3 counts it.</summary>
    private static long CountedBytes(RowOperation operation) => Counted(operation, static text => text.Length * 2L);

    /// <summary>The size of an operation in a batch as SPEC B-3 counts it: 6 bytes for characters that JSON escapes.</summary>
    private static long CountedBytesInBatch(RowOperation operation) => Counted(operation, static text =>
    {
        long size = 0;
        foreach (var c in text)
            size += char.IsAsciiLetterOrDigit(c) || " -_.,:;/()=".Contains(c) ? 2 : 6;
        return size;
    });

    private static long Counted(RowOperation operation, Func<string, long> text)
    {
        var size = text(operation.PartitionKey) + text(operation.RowKey);
        if (operation.Kind != RowOperationKind.Delete)
        {
            foreach (var (name, value) in operation.Columns ?? new Dictionary<string, object>())
                size += text(name) + value switch { string s => text(s), byte[] b => b.Length * 4L / 3, _ => 16 };
        }

        return size;
    }

    // Filters

    private static int Comparisons(TableFilter? filter) => filter switch
    {
        TableFilter.And and => and.Filters.Sum(Comparisons),
        TableFilter.Or or => or.Filters.Sum(Comparisons),
        TableFilter.Compare => 1,
        _ => 0,
    };

    /// <summary>The least length of a filter after URL encoding (see the fake of the library's tests for how it is counted).</summary>
    private static int FilterLength(TableFilter? filter) => filter switch
    {
        TableFilter.And and => and.Filters.Sum(FilterLength) + (Math.Max(and.Filters.Count - 1, 0) * " and ".Length),
        TableFilter.Or or => or.Filters.Sum(FilterLength) + (Math.Max(or.Filters.Count - 1, 0) * " or ".Length),
        TableFilter.Compare compare => compare.Column.Length + " eq ".Length + compare.Value switch
        {
            string text => 2 + text.Sum(c => c == '\'' ? 2 : 0) + EncodedLength(text.Replace("'", "", StringComparison.Ordinal)),
            bool flag => flag ? 4 : 5,
            int or long or double => Convert.ToString(compare.Value, CultureInfo.InvariantCulture)!.Length,
            Guid => "guid''".Length + 36,
            DateTimeOffset => "datetime''".Length + "2000-01-01T00:00:00Z".Length,
            byte[] bytes => "X''".Length + (bytes.Length * 4 / 3),
            _ => 0,
        },
        _ => 0,
    };

    private static int EncodedLength(string text)
    {
        var length = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            length += rune.Value switch
            {
                > 0x7F => 3 * rune.Utf8SequenceLength,
                < 0x20 or 0x7F => 3,
                '"' or '#' or '%' or '&' or '+' or '<' or '>' or '[' or '\\' or ']' or '^' or '`' or '{' or '|' or '}' => 3,
                _ => 1,
            };
        }

        return length;
    }

    private static void ValidateFilter(TableFilter? filter)
    {
        switch (filter)
        {
            case TableFilter.And and:
                if (and.Filters is not { Count: > 0 })
                    throw Rejected("an And without filters");
                foreach (var part in and.Filters)
                    ValidateFilter(part);
                break;
            case TableFilter.Or or:
                if (or.Filters is not { Count: > 0 })
                    throw Rejected("an Or without filters");
                foreach (var part in or.Filters)
                    ValidateFilter(part);
                break;
            case TableFilter.Compare { Column: "PartitionKey" or "RowKey", Value: not string } key:
                throw Rejected($"a comparison of {key.Column} with a {key.Value?.GetType().Name}");
            case TableFilter.Compare compare:
                ValidateValue(compare.Value, compare.Column);
                break;
        }
    }

    /// <summary>
    /// Whether a row matches. A comparison with a missing column, or with a column of another type than the value, is
    /// false for every operator, as on Azure (an int filter does not find a row whose column holds the same number as text).
    /// </summary>
    private static bool Matches(TableFilter? filter, TableRow row)
    {
        switch (filter)
        {
            case null:
                return true;
            case TableFilter.And and:
                return and.Filters.All(f => Matches(f, row));
            case TableFilter.Or or:
                return or.Filters.Any(f => Matches(f, row));
            case TableFilter.Compare compare:
                var value = compare.Column switch
                {
                    "PartitionKey" => row.PartitionKey,
                    "RowKey" => row.RowKey,
                    _ => row.Columns.GetValueOrDefault(compare.Column),
                };
                if (value is null || value.GetType() != compare.Value.GetType())
                    return false;
                var order = CompareValues(value, compare.Value);
                return compare.Operator switch
                {
                    CompareOperator.Equal => order == 0,
                    CompareOperator.NotEqual => order != 0,
                    CompareOperator.GreaterThan => order > 0,
                    CompareOperator.GreaterThanOrEqual => order >= 0,
                    CompareOperator.LessThan => order < 0,
                    CompareOperator.LessThanOrEqual => order <= 0,
                    _ => throw Rejected($"the operator {compare.Operator}"),
                };
            default:
                throw Rejected($"the filter {filter}");
        }
    }

    private static int CompareValues(object a, object b) => (a, b) switch
    {
        (string x, string y) => string.CompareOrdinal(x, y),
        (Guid x, Guid y) => string.CompareOrdinal(x.ToString("N"), y.ToString("N")),
        (byte[] x, byte[] y) => x.AsSpan().SequenceCompareTo(y),
        _ => ((IComparable)a).CompareTo(b),
    };

    private static string Describe(TableFilter? filter) => filter switch
    {
        null => "all",
        TableFilter.And and => $"and({string.Join(",", and.Filters.Select(Describe))})",
        TableFilter.Or or => $"or({string.Join(",", or.Filters.Select(Describe))})",
        TableFilter.Compare c => $"{c.Column} {c.Operator} {c.Value.GetType().Name}:{DescribeValue(c.Value)}",
        _ => filter.ToString(),
    };

    private static string DescribeValue(object value) => value switch
    {
        byte[] bytes => Convert.ToHexString(bytes),
        string text => JsonSerializer.Serialize(text),
        DateTimeOffset date => date.UtcTicks.ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "",
    };

    private static string WriteContinuation(Position position) => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(position));

    private static Position ReadContinuation(string continuation, string query)
    {
        Position? position = null;
        try
        {
            position = JsonSerializer.Deserialize<Position>(Convert.FromBase64String(continuation));
        }
        catch (Exception e) when (e is FormatException or JsonException)
        {
        }

        return position is not null && position.Query == query
            ? position
            : throw Rejected($"the continuation '{continuation}', which is not from a page of the same query");
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{2,62}$")]
    private static partial Regex TableName();

    [GeneratedRegex("^[a-z0-9](?:-?[a-z0-9]){2,62}$")]
    private static partial Regex ContainerName();

    [GeneratedRegex(@"^[\p{L}_][\p{L}\p{Nd}_]*$")]
    private static partial Regex ColumnName();

    private sealed record Position(string Query, string PartitionKey, string RowKey, bool AfterEmptyPage, bool End);

    private readonly record struct RowId(string PartitionKey, string RowKey) : IComparable<RowId>
    {
        public int CompareTo(RowId other) =>
            string.CompareOrdinal(PartitionKey, other.PartitionKey) is var order and not 0 ? order : string.CompareOrdinal(RowKey, other.RowKey);
    }
}
