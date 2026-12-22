using System.Globalization;
using System.Text;
using Azure;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>One call to a port, for logs and faults.</summary>
public sealed record Call(int Number, string Method, string Table, string Detail, IReadOnlyList<RowOperation>? Operations = null);

/// <summary>Lets tests fail, delay or interleave calls, and tells them when the library is at rest.</summary>
public sealed class Faults
{
    private readonly Lock rest = new();
    private int count;
    private int busy;
    private TaskCompletionSource? atRest;

    public Faults() => Flow = new(Begin, End);

    /// <summary>The context of the tests that move the clock; what is posted to it counts like a call.</summary>
    public FlowContext Flow { get; }

    public List<Call> Calls { get; } = [];
    public Func<Call, Task>? Before { get; set; }
    public Func<Call, Task>? After { get; set; }
    public int RowsReturned { get; set; }

    /// <summary>Calls whose answer has not been delivered, continuations of the flow that have not run, and threads that run its code.</summary>
    public int Busy
    {
        get
        {
            lock (rest)
                return busy;
        }
    }

    public void Reset()
    {
        count = 0;
        Calls.Clear();
        Before = After = null;
        RowsReturned = 0;
    }

    /// <summary>
    /// Completes when the library is at rest: no call is under way, the library has acted on every answer, no
    /// continuation of a tracked flow (<see cref="Flow"/>) waits for a thread, and no thread runs code of it. The library
    /// then waits for the clock, for the test, or has returned. A call counts from the moment the library makes it until the answer is delivered;
    /// the code that awaits it runs inside that delivery or is posted to the flow before the delivery ends, so no moment in
    /// between looks like rest, however slow the machine is. What a timer of the fake clock starts runs inside
    /// <c>Advance</c> up to its first await, so after <c>Advance</c> this is exact too.
    /// </summary>
    public Task WhenAtRestAsync()
    {
        lock (rest)
            return busy == 0 ? Task.CompletedTask : (atRest ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    public Task<T> RunAsync<T>(string method, string table, string detail, IReadOnlyList<RowOperation>? operations, CancellationToken token, Func<T> action)
    {
        Begin();
        var answer = new TaskCompletionSource<T>();
        CallAsync(method, table, detail, operations, token, action).ContinueWith(
            call =>
            {
                // Setting the answer runs or posts the code of the library that awaits it before the call stops counting.
                try
                {
                    FlowContext.Outside(() =>
                    {
                        T result;
                        try
                        {
                            result = call.GetAwaiter().GetResult();
                        }
                        catch (Exception exception)
                        {
                            answer.SetException(exception);
                            return;
                        }

                        answer.SetResult(result);
                    });
                }
                finally
                {
                    End();
                }
            },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return answer.Task;
    }

    private void Begin()
    {
        lock (rest)
            busy++;
    }

    private void End()
    {
        TaskCompletionSource? waiting = null;
        lock (rest)
        {
            if (--busy == 0)
                (waiting, atRest) = (atRest, null);
        }

        waiting?.SetResult();
    }

    private async Task<T> CallAsync<T>(string method, string table, string detail, IReadOnlyList<RowOperation>? operations, CancellationToken token, Func<T> action)
    {
        Call call;
        lock (Calls)
        {
            call = new Call(count++, method, table, detail, operations);
            Calls.Add(call);
        }

        token.ThrowIfCancellationRequested();
        if (Before is { } before)
            await before(call);
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        var result = action();
        if (After is { } after)
            await after(call);
        return result;
    }
}

public sealed class LostException(string message) : Exception(message);

/// <summary>Table Storage in memory that rejects everything the real one would.</summary>
public sealed class FakeTables(Faults faults) : IStorageBackend
{
    private sealed record Id(string PartitionKey, string RowKey) : IComparable<Id>
    {
        public int CompareTo(Id? other) => string.CompareOrdinal(PartitionKey, other!.PartitionKey) is var order && order != 0 ? order : string.CompareOrdinal(RowKey, other.RowKey);
    }

    private readonly Dictionary<string, SortedDictionary<Id, TableRow>> tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> blobs = [];
    private long version;

    /// <summary>Pages hold at most this many rows, and every other one is empty.</summary>
    public int? ShortPages { get; set; }

    public IReadOnlyDictionary<string, byte[]> Blobs => blobs;

    public List<TableRow> Rows(string table)
    {
        lock (tables)
            return [.. Table(table).Values];
    }

    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default)
    {
        CheckKey(partitionKey);
        CheckKey(rowKey);
        return faults.RunAsync("Get", table, $"{partitionKey}|{rowKey}", null, cancellationToken, () =>
        {
            lock (tables)
            {
                var row = Table(table).GetValueOrDefault(new Id(partitionKey, rowKey));
                if (row is not null)
                    faults.RowsReturned++;
                return row;
            }
        });
    }

    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default)
    {
        Assert.InRange(maxRows, 1, 1000);
        var text = filter is null ? "" : Render(filter);
        if (filter is not null)
        {
            Assert.InRange(Comparisons(filter), 1, 15);
            Assert.InRange(Uri.EscapeDataString(text).Length, 1, 8000);
        }

        return faults.RunAsync("Query", table, text, null, cancellationToken, () =>
        {
            lock (tables)
            {
                var skipTurn = ShortPages is not null && continuation?.EndsWith('!') != true;
                var after = continuation is null or "!" ? null : Parse(continuation.TrimEnd('!'));
                if (skipTurn)
                    return new RowPage([], (after is null ? "" : Format(after)) + "!");
                var limit = Math.Min(maxRows, ShortPages ?? 1000);
                var rows = Table(table).Values
                    .Where(r => after is null || new Id(r.PartitionKey, r.RowKey).CompareTo(after) > 0)
                    .Where(r => filter is null || Matches(filter, r))
                    .Take(limit + 1).ToList();
                var page = rows.Take(limit).ToList();
                faults.RowsReturned += page.Count;
                return new RowPage(page, rows.Count > limit ? Format(new Id(page[^1].PartitionKey, page[^1].RowKey)) : null);
            }
        });
    }

    public Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
    {
        CheckBatch(operations);
        var detail = string.Join("; ", operations.Select(o => $"{o.Kind} {o.PartitionKey}|{o.RowKey}"));
        return faults.RunAsync<IReadOnlyList<ETag>>("Execute", table, detail, operations, cancellationToken, () =>
        {
            lock (tables)
            {
                var rows = Table(table);
                for (var i = 0; i < operations.Count; i++)
                {
                    var operation = operations[i];
                    var existing = rows.GetValueOrDefault(new Id(operation.PartitionKey, operation.RowKey));
                    var status = operation.Kind switch
                    {
                        RowOperationKind.Insert => existing is null ? 0 : 409,
                        RowOperationKind.Upsert => 0,
                        _ => existing is null ? 404 : operation.IfMatch == ETag.All || operation.IfMatch == existing.ETag ? 0 : 412,
                    };
                    if (status != 0)
                        throw new RowOperationException(status, i);
                }

                var etags = new List<ETag>();
                foreach (var operation in operations)
                {
                    var id = new Id(operation.PartitionKey, operation.RowKey);
                    if (operation.Kind == RowOperationKind.Delete)
                    {
                        rows.Remove(id);
                        etags.Add(default);
                        continue;
                    }

                    var etag = new ETag($"W/\"{++version}\"");
                    rows[id] = new TableRow(id.PartitionKey, id.RowKey, etag, operation.Columns!.ToDictionary(c => c.Key, c => c.Value is byte[] b ? (object)b.ToArray() : c.Value));
                    etags.Add(etag);
                }

                return etags;
            }
        });
    }

    public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
        faults.RunAsync("WriteBlob", container, name, null, cancellationToken, () =>
        {
            lock (tables)
                return blobs[container + "/" + name] = content.ToArray();
        });

    public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        faults.RunAsync("ReadBlob", container, name, null, cancellationToken, () =>
        {
            lock (tables)
                return blobs.TryGetValue(container + "/" + name, out var content) ? new BinaryData(content) : null;
        });

    public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        faults.RunAsync("DeleteBlob", container, name, null, cancellationToken, () =>
        {
            lock (tables)
                return blobs.Remove(container + "/" + name);
        });

    public Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) =>
        faults.RunAsync("Probe", table, write ? "table write" : "table read", null, cancellationToken, () => true);

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        faults.RunAsync("Probe", container, write ? "container write" : "container read", null, cancellationToken, () => true);

    private SortedDictionary<Id, TableRow> Table(string name)
    {
        if (!tables.TryGetValue(name, out var table))
            tables.Add(name, table = []);
        return table;
    }

    private static string Format(Id id) => Convert.ToHexString(Encoding.UTF8.GetBytes(id.PartitionKey)) + "." + Convert.ToHexString(Encoding.UTF8.GetBytes(id.RowKey));

    private static Id Parse(string text)
    {
        var parts = text.Split('.').Select(p => Encoding.UTF8.GetString(Convert.FromHexString(p))).ToArray();
        return new Id(parts[0], parts[1]);
    }

    private static void CheckKey(string key)
    {
        Assert.InRange(key.Length, 1, 1024);
        Assert.DoesNotContain(key, c => c is '/' or '\\' or '#' or '?' || char.IsControl(c) || char.IsSurrogate(c));
    }

    private static void CheckBatch(IReadOnlyList<RowOperation> operations)
    {
        Assert.InRange(operations.Count, 1, 100);
        Assert.Single(operations.Select(o => o.PartitionKey).Distinct());
        Assert.Equal(operations.Count, operations.Select(o => o.RowKey).Distinct().Count());
        long batch = 0;
        foreach (var operation in operations)
        {
            CheckKey(operation.PartitionKey);
            CheckKey(operation.RowKey);
            if (operation.Kind is RowOperationKind.Replace or RowOperationKind.Delete)
                Assert.True(operation.IfMatch is { } etag && etag != default);
            else
                Assert.Null(operation.IfMatch);
            Assert.Equal(operation.Kind == RowOperationKind.Delete, operation.Columns is null);
            long row = 2 * (operation.PartitionKey.Length + operation.RowKey.Length);
            batch += Json(operation.PartitionKey) + Json(operation.RowKey);
            foreach (var (name, value) in operation.Columns ?? new Dictionary<string, object>())
            {
                Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", name);
                CheckValue(value);
                row += 2 * name.Length + Size(value);
                batch += Json(name) + (value is string text ? Json(text) : Size(value));
            }

            Assert.InRange(row, 1, 1024 * 1024);
        }

        Assert.InRange(batch, 1, 4 * 1024 * 1024);
    }

    private static long Size(object value) => value switch { string text => 2L * text.Length, byte[] bytes => 4L * bytes.Length / 3, _ => 16 };

    private static long Json(string text) => text.Sum(c => char.IsAsciiLetterOrDigit(c) || " -_.,:;/()=".Contains(c) ? 2L : 6L);

    private static void CheckValue(object value)
    {
        switch (value)
        {
            case string text:
                Assert.InRange(text.Length, 0, 32768);
                Assert.Equal(text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)));
                break;
            case byte[] bytes:
                Assert.InRange(bytes.Length, 0, 65536);
                break;
            case DateTimeOffset time:
                Assert.Equal(TimeSpan.Zero, time.Offset);
                Assert.True(time.Year >= 1601);
                break;
            case double number:
                Assert.True(double.IsFinite(number));
                break;
            default:
                Assert.True(value is bool or int or long or Guid, $"unsupported {value?.GetType()}");
                break;
        }
    }

    private static int Comparisons(TableFilter filter) => filter switch
    {
        TableFilter.And and => and.Filters.Sum(Comparisons),
        TableFilter.Or or => or.Filters.Sum(Comparisons),
        _ => 1,
    };

    private static string Render(TableFilter filter) => filter switch
    {
        TableFilter.And and => string.Join(" and ", and.Filters.Select(f => $"({Render(f)})")),
        TableFilter.Or or => string.Join(" or ", or.Filters.Select(f => $"({Render(f)})")),
        TableFilter.Compare compare => $"{compare.Column} {compare.Operator switch { CompareOperator.Equal => "eq", CompareOperator.NotEqual => "ne", CompareOperator.GreaterThan => "gt", CompareOperator.GreaterThanOrEqual => "ge", CompareOperator.LessThan => "lt", _ => "le" }} " + compare.Value switch
        {
            string text => $"'{text.Replace("'", "''")}'",
            DateTimeOffset time => $"datetime'{time:o}'",
            Guid guid => $"guid'{guid}'",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            var other => other.ToString(),
        },
        _ => throw new NotSupportedException(),
    };

    private static bool Matches(TableFilter filter, TableRow row)
    {
        switch (filter)
        {
            case TableFilter.And and:
                Assert.NotEmpty(and.Filters);
                return and.Filters.All(f => Matches(f, row));
            case TableFilter.Or or:
                Assert.NotEmpty(or.Filters);
                return or.Filters.Any(f => Matches(f, row));
            case TableFilter.Compare compare:
                CheckValue(compare.Value);
                var value = compare.Column switch { "PartitionKey" => row.PartitionKey, "RowKey" => row.RowKey, _ => row.Columns.GetValueOrDefault(compare.Column) };
                if (value is null)
                    return false;
                Assert.Equal(value.GetType(), compare.Value.GetType());
                var order = value is string text ? string.CompareOrdinal(text, (string)compare.Value) : ((IComparable)value).CompareTo(compare.Value);
                return compare.Operator switch
                {
                    CompareOperator.Equal => order == 0,
                    CompareOperator.NotEqual => order != 0,
                    CompareOperator.GreaterThan => order > 0,
                    CompareOperator.GreaterThanOrEqual => order >= 0,
                    CompareOperator.LessThan => order < 0,
                    _ => order <= 0,
                };
            default:
                throw new NotSupportedException();
        }
    }
}
