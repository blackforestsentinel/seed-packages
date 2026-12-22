using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// The fake was sent something the real service rejects (SPEC B-2, B-3). In a test of the library this is
/// always a bug of the library: it must never send such a request.
/// </summary>
public sealed class BackendRejectedException(string reason)
    : Exception($"The storage backend rejects this request: {reason}");

/// <summary>
/// The data of one in-memory storage account. Several <see cref="FakeBackend"/>s can be connected to it, like
/// several instances of an app to one account. Knows the limits and the semantics of the service, not the
/// library.
/// </summary>
public sealed partial class FakeStorage
{
    private const int MaxRowBytes = 1024 * 1024;
    private const int MaxBatchBytes = 4 * 1024 * 1024;
    private const int MaxColumns = 252;
    private const int MaxComparisons = 15;
    private const int MaxFilterLength = 8000;
    private static readonly DateTimeOffset MinDate = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Lock gate = new();
    private readonly Dictionary<string, SortedDictionary<RowKeyPair, TableRow>> tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(string Container, string Name), byte[]> blobs = [];
    private long version;

    /// <summary>Names of all blobs, as container/name.</summary>
    public IReadOnlyList<string> BlobNames
    {
        get
        {
            lock (gate)
            {
                return [.. blobs.Keys.Select(k => $"{k.Container}/{k.Name}").Order(StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>Names of the tables with at least one row.</summary>
    public IReadOnlyList<string> TableNames
    {
        get
        {
            lock (gate)
            {
                return [.. tables.Where(t => t.Value.Count > 0).Select(t => t.Key)];
            }
        }
    }

    /// <summary>All rows of a table, in order.</summary>
    public IReadOnlyList<TableRow> Rows(string table)
    {
        lock (gate)
        {
            return [.. Table(table).Values.Select(Copy)];
        }
    }

    internal TableRow? Get(string table, string partitionKey, string rowKey)
    {
        ValidateTableName(table);
        ValidateKey(partitionKey, "PartitionKey");
        ValidateKey(rowKey, "RowKey");
        lock (gate)
        {
            return Table(table).TryGetValue(new(partitionKey, rowKey), out var row) ? Copy(row) : null;
        }
    }

    internal RowPage Query(string table, TableFilter? filter, int maxRows, string? continuation, FakePaging paging)
    {
        ValidateTableName(table);
        if (maxRows is < 1 or > 1000)
        {
            throw new BackendRejectedException($"maxRows is {maxRows}, allowed are 1 to 1000");
        }

        ValidateFilter(filter);
        if (Comparisons(filter) > MaxComparisons)
        {
            throw new BackendRejectedException($"a filter with {Comparisons(filter)} comparisons, allowed are {MaxComparisons}");
        }

        if (FilterLength(filter) > MaxFilterLength)
        {
            throw new BackendRejectedException($"a filter of at least {FilterLength(filter):N0} characters after URL encoding, allowed are {MaxFilterLength:N0} (SPEC B-3)");
        }

        var query = $"{table.ToUpperInvariant()}|{Describe(filter)}";
        var position = continuation is null ? null : ReadContinuation(continuation, query);
        lock (gate)
        {
            // Every second page is empty, the first one included.
            if (paging.EmptyPages && position is not { AfterEmptyPage: true })
            {
                return position is { End: true }
                    ? new RowPage([], null)
                    : new RowPage([], WriteContinuation(new(query, position?.PartitionKey ?? "", position?.RowKey ?? "", AfterEmptyPage: true, End: false)));
            }

            // Like the service: the continuation names the next row, and reading goes on from there even if that row is gone.
            var from = new RowKeyPair(position?.PartitionKey ?? "", position?.RowKey ?? "");
            var size = Math.Min(maxRows, paging.MaxPageSize);
            var rows = new List<TableRow>();
            foreach (var (key, row) in Table(table))
            {
                if (key.CompareTo(from) < 0 || !Matches(filter, row))
                {
                    continue;
                }

                if (rows.Count == size)
                {
                    return new RowPage(rows, WriteContinuation(new(query, key.PartitionKey, key.RowKey, AfterEmptyPage: false, End: false)));
                }

                rows.Add(Copy(row));
            }

            return new RowPage(rows, paging.EmptyPages ? WriteContinuation(new(query, "", "", AfterEmptyPage: false, End: true)) : null);
        }
    }

    internal IReadOnlyList<ETag> Execute(string table, IReadOnlyList<RowOperation> operations)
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
                var key = new RowKeyPair(operation.PartitionKey, operation.RowKey);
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

    internal void WriteBlob(string container, string name, BinaryData content)
    {
        ValidateBlob(container, name);
        lock (gate)
        {
            blobs[(container, name)] = content.ToArray();
        }
    }

    internal BinaryData? ReadBlob(string container, string name)
    {
        ValidateBlob(container, name);
        lock (gate)
        {
            return blobs.TryGetValue((container, name), out var content) ? new BinaryData(content.ToArray()) : null;
        }
    }

    internal bool DeleteBlob(string container, string name)
    {
        ValidateBlob(container, name);
        lock (gate)
        {
            return blobs.Remove((container, name));
        }
    }

    internal static IReadOnlyDictionary<string, object> CopyColumns(IReadOnlyDictionary<string, object>? columns) =>
        (columns ?? new Dictionary<string, object>()).ToDictionary(
            c => c.Key,
            c => c.Value switch
            {
                byte[] bytes => bytes.ToArray(),
                DateTimeOffset date => date.ToUniversalTime(),
                _ => c.Value,
            },
            StringComparer.Ordinal);

    private static TableRow Copy(TableRow row) => row with { Columns = CopyColumns(row.Columns) };

    private SortedDictionary<RowKeyPair, TableRow> Table(string name)
    {
        if (!tables.TryGetValue(name, out var rows))
        {
            tables[name] = rows = [];
        }

        return rows;
    }

    // Validation

    private static void ValidateBatch(IReadOnlyList<RowOperation> operations)
    {
        if (operations.Count is 0 or > 100)
        {
            throw new BackendRejectedException($"a batch of {operations.Count} operations, allowed are 1 to 100");
        }

        if (operations.Select(o => o.PartitionKey).Distinct(StringComparer.Ordinal).Count() > 1)
        {
            throw new BackendRejectedException("a batch over several partitions");
        }

        if (operations.GroupBy(o => o.RowKey, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twice)
        {
            throw new BackendRejectedException($"a batch that names row '{twice.Key}' twice");
        }

        long payload = 0;
        foreach (var operation in operations)
        {
            ValidateKey(operation.PartitionKey, "PartitionKey");
            ValidateKey(operation.RowKey, "RowKey");
            var conditional = operation.Kind is RowOperationKind.Replace or RowOperationKind.Delete;
            if (conditional && (operation.IfMatch is null || operation.IfMatch == default(ETag)))
            {
                throw new BackendRejectedException($"{operation.Kind} without IfMatch");
            }

            if (!conditional && operation.IfMatch is not null)
            {
                throw new BackendRejectedException($"{operation.Kind} with IfMatch");
            }

            if (operation.Kind != RowOperationKind.Delete)
            {
                ValidateColumns(operation);
            }

            payload += CountedBytesInBatch(operation);
        }

        if (payload > MaxBatchBytes)
        {
            throw new BackendRejectedException($"a batch of {payload:N0} bytes as SPEC B-3 counts them for a batch (6 bytes for a character that JSON escapes, 2 for the others), allowed are 4 MiB ({MaxBatchBytes:N0})");
        }
    }

    private static void ValidateColumns(RowOperation operation)
    {
        var columns = operation.Columns ?? new Dictionary<string, object>();
        if (columns.Count > MaxColumns)
        {
            throw new BackendRejectedException($"a row with {columns.Count} columns, allowed are {MaxColumns}");
        }

        foreach (var (name, value) in columns)
        {
            if (name is "PartitionKey" or "RowKey" or "Timestamp" or "ETag" || name.Length > 255 || !ColumnName().IsMatch(name))
            {
                throw new BackendRejectedException($"a column named '{name}'");
            }

            ValidateValue(value, name);
        }

        var size = CountedBytes(operation);
        if (size > MaxRowBytes)
        {
            throw new BackendRejectedException($"a row of {size:N0} bytes as SPEC B-3 counts them, allowed is 1 MiB ({MaxRowBytes:N0})");
        }
    }

    private static void ValidateValue(object? value, string column)
    {
        switch (value)
        {
            case null:
                throw new BackendRejectedException($"null in column '{column}'; a null is an absent column");
            case string { Length: > 32768 } s:
                throw new BackendRejectedException($"a string of {s.Length} characters in column '{column}', allowed are 32,768");
            case byte[] { Length: > 65536 } b:
                throw new BackendRejectedException($"{b.Length} bytes in column '{column}', allowed are 65,536");
            case DateTimeOffset date when date < MinDate:
                throw new BackendRejectedException($"the date {date:O} in column '{column}', the earliest is 1601-01-01");
            case string or bool or int or long or double or Guid or DateTimeOffset or byte[]:
                return;
            default:
                throw new BackendRejectedException($"a value of type {value.GetType().Name} in column '{column}'");
        }
    }

    private static void ValidateKey(string key, string what)
    {
        if (key is null || key.Length > 1024 || key.Any(c => c is '/' or '\\' or '#' or '?' || char.IsControl(c)))
        {
            throw new BackendRejectedException($"the {what} '{key}' ({key?.Length} characters)");
        }
    }

    private static void ValidateTableName(string table)
    {
        if (!TableName().IsMatch(table))
        {
            throw new BackendRejectedException($"the table name '{table}'");
        }
    }

    private static void ValidateBlob(string container, string name)
    {
        if (!ContainerName().IsMatch(container) || name.Length is 0 or > 1024)
        {
            throw new BackendRejectedException($"the blob '{container}/{name}'");
        }
    }

    /// <summary>
    /// The size of an operation as SPEC B-3 counts it for the limit of a row: two bytes per character of names, keys
    /// and text, 4/3 of the length of byte arrays, 16 bytes for any other value. Exactly this and nothing on top, so
    /// that a library that counts as the rule says is never rejected.
    /// </summary>
    public static long CountedBytes(RowOperation operation) => Counted(operation, static text => text.Length * 2L);

    /// <summary>
    /// The size of an operation as SPEC B-3 counts it for the limit of a batch, which is sent as JSON: like
    /// <see cref="CountedBytes"/>, but 6 bytes for every character of text, names and keys that is not an ASCII letter,
    /// digit, space or one of <c>- _ . , : ; / ( ) =</c>.
    /// </summary>
    public static long CountedBytesInBatch(RowOperation operation) => Counted(operation, static text =>
    {
        long size = 0;
        foreach (var c in text)
        {
            size += char.IsAsciiLetterOrDigit(c) || " -_.,:;/()=".Contains(c) ? 2 : 6;
        }

        return size;
    });

    private static long Counted(RowOperation operation, Func<string, long> text)
    {
        var size = text(operation.PartitionKey) + text(operation.RowKey);
        if (operation.Kind != RowOperationKind.Delete)
        {
            foreach (var (name, value) in operation.Columns ?? new Dictionary<string, object>())
            {
                size += text(name) + value switch
                {
                    string s => text(s),
                    byte[] b => b.Length * 4L / 3,
                    _ => 16,
                };
            }
        }

        return size;
    }

    // Filters

    /// <summary>The comparisons in a filter; the service allows 15 (SPEC B-3).</summary>
    public static int Comparisons(TableFilter? filter) => filter switch
    {
        TableFilter.And and => and.Filters.Sum(Comparisons),
        TableFilter.Or or => or.Filters.Sum(Comparisons),
        TableFilter.Compare => 1,
        _ => 0,
    };

    /// <summary>
    /// The least length a filter can have after URL encoding; the service allows 8,000 (SPEC B-3). The rule does not
    /// say how a filter is written and encoded, so this counts the shortest way: <c>Name eq 'text'</c> joined by
    /// <c> and </c> and <c> or </c> without parentheses, a space as one character, and three characters only for what
    /// every URL encoding must escape: each UTF-8 byte of a character outside ASCII, control characters and
    /// <c>" # % &amp; + &lt; &gt; [ \ ] ^ ` { | }</c>. A library that estimates with <c>Uri.EscapeDataString</c> counts
    /// more than this and is therefore never rejected for a filter it holds to be short enough.
    /// </summary>
    public static int FilterLength(TableFilter? filter) => filter switch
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
                foreach (var part in and.Filters)
                {
                    ValidateFilter(part);
                }

                break;
            case TableFilter.Or or:
                foreach (var part in or.Filters)
                {
                    ValidateFilter(part);
                }

                break;
            case TableFilter.Compare { Column: "PartitionKey" or "RowKey", Value: not string } key:
                throw new BackendRejectedException($"a comparison of {key.Column} with a {key.Value?.GetType().Name}");
            case TableFilter.Compare compare:
                ValidateValue(compare.Value, compare.Column);
                break;
        }
    }

    /// <summary>
    /// Whether a row matches. A comparison with a column of another type than the value has no defined answer
    /// (the port compares values of the same type; the service may leave the row out, match it or fail). It is
    /// harmless where the rest of the filter decides the row anyway, as the key range of the kind does for the rows
    /// of other kinds (SPEC Q-4); where the answer depends on it, the fake rejects the query.
    /// </summary>
    private static bool Matches(TableFilter? filter, TableRow row) => Evaluate(filter, row)
        ?? throw new BackendRejectedException($"a filter whose answer for row ({row.PartitionKey}, {row.RowKey}) depends on comparing a column with a value of another type: {Describe(filter)}. The row has {string.Join(", ", row.Columns.Select(c => $"{c.Key}: {c.Value.GetType().Name}"))}. Every filter must be restricted to the keys of the store's kind (SPEC Q-4), so that it never decides about rows of other kinds");

    private static bool? Evaluate(TableFilter? filter, TableRow row)
    {
        switch (filter)
        {
            case null:
                return true;
            case TableFilter.And and:
                var all = and.Filters.Select(f => Evaluate(f, row)).ToList();
                return all.Contains(false) ? false : all.Contains(null) ? null : true;
            case TableFilter.Or or:
                var any = or.Filters.Select(f => Evaluate(f, row)).ToList();
                return any.Contains(true) ? true : any.Contains(null) ? null : false;
            case TableFilter.Compare compare:
                var value = compare.Column switch
                {
                    "PartitionKey" => row.PartitionKey,
                    "RowKey" => row.RowKey,
                    _ => row.Columns.GetValueOrDefault(compare.Column),
                };

                // A missing column: false for every operator.
                if (value is null || value is double.NaN || compare.Value is double.NaN)
                {
                    return false;
                }

                if (value.GetType() != compare.Value.GetType())
                {
                    return null;
                }

                var order = CompareValues(value, compare.Value);
                return compare.Operator switch
                {
                    CompareOperator.Equal => order == 0,
                    CompareOperator.NotEqual => order != 0,
                    CompareOperator.GreaterThan => order > 0,
                    CompareOperator.GreaterThanOrEqual => order >= 0,
                    CompareOperator.LessThan => order < 0,
                    CompareOperator.LessThanOrEqual => order <= 0,
                    _ => throw new BackendRejectedException($"the operator {compare.Operator}"),
                };
            default:
                throw new BackendRejectedException($"the filter {filter}");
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

    private static string WriteContinuation(Position position) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(position));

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
            : throw new BackendRejectedException($"the continuation '{continuation}', which is not from a page of the same query");
    }

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9]{2,62}$")]
    private static partial Regex TableName();

    [GeneratedRegex("^[a-z0-9](?:-?[a-z0-9]){2,62}$")]
    private static partial Regex ContainerName();

    // The service requires the rules of C# identifiers.
    [GeneratedRegex(@"^[\p{L}_][\p{L}\p{Nd}_]*$")]
    private static partial Regex ColumnName();

    private sealed record Position(string Query, string PartitionKey, string RowKey, bool AfterEmptyPage, bool End);

    private readonly record struct RowKeyPair(string PartitionKey, string RowKey) : IComparable<RowKeyPair>
    {
        public int CompareTo(RowKeyPair other) =>
            string.CompareOrdinal(PartitionKey, other.PartitionKey) is var order and not 0 ? order : string.CompareOrdinal(RowKey, other.RowKey);
    }
}
