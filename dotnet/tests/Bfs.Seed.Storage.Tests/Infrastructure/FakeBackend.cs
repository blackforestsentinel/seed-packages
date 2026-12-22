using System.Text;
using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>The kind of a <see cref="BackendCall"/>.</summary>
public enum CallKind
{
    Get,
    Query,
    Execute,
    WriteBlob,
    ReadBlob,
    DeleteBlob,
    FileUpload,
    FileSize,
    FileRead,
    FileDelete,
    FileReadUrl,
    FileUploadUrl,
    FileList,
    QueueSend,

    /// <summary>A raw file written with overwrite.</summary>
    FileReplace,

    /// <summary>A part of one version of a raw file.</summary>
    FileReadPart,

    /// <summary>A link to a raw file.</summary>
    FileUrl,

    /// <summary>A probe of the health check: Target is the table, container or queue.</summary>
    Probe,
}

/// <summary>How a fake splits query results. SPEC B-4: pages may be short or empty although a continuation follows.</summary>
/// <param name="MaxPageSize">Pages have at most this many rows, whatever maxRows says.</param>
/// <param name="EmptyPages">Every second page is empty, including the first and the last.</param>
public sealed record FakePaging(int MaxPageSize = 1000, bool EmptyPages = false)
{
    public static FakePaging Full { get; } = new();

    public static FakePaging ShortAndEmpty { get; } = new(3, true);
}

/// <summary>One call in the log of a <see cref="FakeConnection"/>.</summary>
public sealed class BackendCall
{
    public required CallKind Kind { get; init; }

    /// <summary>Table or container.</summary>
    public required string Target { get; init; }

    /// <summary>For Get and Execute.</summary>
    public string? PartitionKey { get; init; }

    /// <summary>For Get, and the blob name.</summary>
    public string? Name { get; init; }

    public IReadOnlyList<RowOperation> Operations { get; init; } = [];

    /// <summary>Rows a Get or Query returned.</summary>
    public int RowsReturned { get; set; }

    /// <summary>The columns a Get or Query asked for (SPEC B-9); null: whole rows.</summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>The most rows a Query asked for.</summary>
    public int MaxRows { get; init; }

    /// <summary>Position of a FileRead.</summary>
    public long Offset { get; init; }

    /// <summary>Bytes requested by a FileRead.</summary>
    public int Count { get; init; }

    /// <summary>Bytes a FileRead returned or a FileUpload stored.</summary>
    public long Bytes { get; set; }

    /// <summary>Text of a QueueSend.</summary>
    public string? Message { get; init; }

    /// <summary>Delay of a QueueSend.</summary>
    public TimeSpan? Delay { get; init; }

    /// <summary>Time to live of a QueueSend.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>What a Probe checks.</summary>
    public StorageResourceKind? Resource { get; init; }

    /// <summary>True for a Probe that also asks whether the app may write.</summary>
    public bool Writes { get; init; }

    /// <summary>The call took effect, even if its answer was lost.</summary>
    public bool TookEffect { get; set; }

    public bool IsRead => Kind is CallKind.Get or CallKind.Query;

    /// <summary>A write to a reserved partition, i.e. of claims (SPEC I-10).</summary>
    public bool IsClaimWrite => Kind == CallKind.Execute && PartitionKey!.StartsWith('~');

    /// <summary>A write to an ordinary partition.</summary>
    public bool IsRecordWrite => Kind == CallKind.Execute && !PartitionKey!.StartsWith('~');

    public override string ToString()
    {
        var text = new StringBuilder($"{Kind} {Target}");
        if (PartitionKey is not null)
        {
            text.Append($" [{PartitionKey}]");
        }

        if (Name is not null)
        {
            text.Append($" {Name}");
        }

        if (Kind == CallKind.FileRead)
        {
            text.Append($" {Offset}+{Count}");
        }

        if (Kind == CallKind.Probe)
        {
            text.Append($" {Resource} {(Writes ? "read and write" : "read")}");
        }

        if (Kind == CallKind.QueueSend)
        {
            text.Append($" delay {Delay?.ToString() ?? "none"}, ttl {TimeToLive?.ToString() ?? "none"}");
        }

        text.AppendJoin("", Operations.Select(o => $" {o.Kind}({o.RowKey})"));
        return IsRead ? $"{text} -> {RowsReturned} row(s)" : text.ToString();
    }
}

/// <summary>Thrown by every call of a <see cref="FakeConnection"/> after its simulated crash.</summary>
public sealed class SimulatedCrashException() : Exception("The process crashed (simulated).");

/// <summary>
/// What an app instance does on both ports: a log of its calls in order, and faults. It can be told to fail, to
/// crash, or to run something at a certain call.
/// </summary>
public sealed class FakeConnection(BackendActivity? activity = null)
{
    private const int MaxCalls = 100_000;

    private readonly Lock gate = new();
    private readonly List<BackendCall> calls = [];
    private readonly List<Trigger> triggers = [];
    private bool crashed;

    public IReadOnlyList<BackendCall> Calls
    {
        get
        {
            lock (gate)
            {
                return [.. calls];
            }
        }
    }

    /// <summary>The log, for failure messages.</summary>
    public string Log => Calls.Count == 0 ? "(no backend calls)" : string.Join(Environment.NewLine, Calls.Select((c, i) => $"  {i + 1}. {c}"));

    public void ClearLog()
    {
        lock (gate)
        {
            calls.Clear();
        }
    }

    /// <summary>Fails matching calls from the <paramref name="nth"/> on, before they take effect.</summary>
    public void FailBefore(Func<BackendCall, bool> match, Exception exception, int nth = 1, int times = 1) =>
        Add(new(match, nth, times, After: false, () => throw exception));

    /// <summary>Fails matching calls from the <paramref name="nth"/> on after they took effect: the answer is lost.</summary>
    public void FailAfter(Func<BackendCall, bool> match, Exception exception, int nth = 1, int times = 1) =>
        Add(new(match, nth, times, After: true, () => throw exception));

    /// <summary>The process dies before the n-th matching call: it and all later calls fail.</summary>
    public void CrashBefore(Func<BackendCall, bool> match, int nth = 1) => Add(new(match, nth, 1, After: false, Crash));

    /// <summary>The process dies after the n-th matching call took effect.</summary>
    public void CrashAfter(Func<BackendCall, bool> match, int nth = 1) => Add(new(match, nth, 1, After: true, Crash));

    /// <summary>Runs something just before matching calls take effect. Use another instance in it, not this one.</summary>
    public void RunBefore(Func<BackendCall, bool> match, Func<Task> action, int nth = 1, int times = 1) =>
        Add(new(match, nth, times, After: false, action));

    /// <summary>Runs something just after matching calls took effect, before the library gets the answer.</summary>
    public void RunAfter(Func<BackendCall, bool> match, Func<Task> action, int nth = 1, int times = 1) =>
        Add(new(match, nth, times, After: true, action));

    internal Task<TResult> RunAsync<TResult>(BackendCall call, Func<Task<TResult>> body, CancellationToken cancellationToken) =>
        activity is null ? RunCoreAsync(call, body, cancellationToken) : activity.TrackAsync(() => RunCoreAsync(call, body, cancellationToken));

    private async Task<TResult> RunCoreAsync<TResult>(BackendCall call, Func<Task<TResult>> body, CancellationToken cancellationToken)
    {
        // A real call never completes synchronously; this also lets concurrent tests interleave.
        await Task.Yield();
        lock (gate)
        {
            calls.Add(call);
            if (calls.Count > MaxCalls)
            {
                throw new InvalidOperationException($"More than {MaxCalls} backend calls in one test: endless loop?");
            }

            if (crashed)
            {
                throw new SimulatedCrashException();
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        await FireAsync(call, after: false);
        cancellationToken.ThrowIfCancellationRequested();
        var result = await body();
        call.TookEffect = true;
        await FireAsync(call, after: true);
        await Task.Yield();
        return result;
    }

    private Task Crash()
    {
        lock (gate)
        {
            crashed = true;
        }

        throw new SimulatedCrashException();
    }

    private void Add(Trigger trigger)
    {
        lock (gate)
        {
            triggers.Add(trigger);
        }
    }

    private async Task FireAsync(BackendCall call, bool after)
    {
        List<Trigger> due = [];
        lock (gate)
        {
            foreach (var trigger in triggers.Where(t => t.After == after && t.Match(call)))
            {
                trigger.Seen++;
                if (trigger.Seen >= trigger.Nth && trigger.Seen - trigger.Nth < trigger.Times)
                {
                    due.Add(trigger);
                }
            }
        }

        foreach (var trigger in due)
        {
            await trigger.Action();
        }
    }

    private sealed record Trigger(Func<BackendCall, bool> Match, int Nth, int Times, bool After, Func<Task> Action)
    {
        public int Seen { get; set; }
    }
}

/// <summary>The connection of one app instance to the tables and small blobs of a <see cref="FakeStorage"/>.</summary>
public sealed class FakeBackend(FakeStorage storage, FakeConnection connection, FakePaging? paging = null) : IStorageBackend
{
    public FakeStorage Storage { get; } = storage;

    public FakePaging Paging { get; set; } = paging ?? FakePaging.Full;

    public IReadOnlyList<BackendCall> Calls => connection.Calls;

    public int RowsReturned => Calls.Sum(c => c.RowsReturned);

    public string Log => connection.Log;

    public void ClearLog() => connection.ClearLog();

    public void FailBefore(Func<BackendCall, bool> match, Exception exception, int nth = 1, int times = 1) => connection.FailBefore(match, exception, nth, times);

    public void FailAfter(Func<BackendCall, bool> match, Exception exception, int nth = 1, int times = 1) => connection.FailAfter(match, exception, nth, times);

    public void CrashBefore(Func<BackendCall, bool> match, int nth = 1) => connection.CrashBefore(match, nth);

    public void CrashAfter(Func<BackendCall, bool> match, int nth = 1) => connection.CrashAfter(match, nth);

    public void RunBefore(Func<BackendCall, bool> match, Func<Task> action, int nth = 1, int times = 1) => connection.RunBefore(match, action, nth, times);

    public void RunAfter(Func<BackendCall, bool> match, Func<Task> action, int nth = 1, int times = 1) => connection.RunAfter(match, action, nth, times);

    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
        GetAsync(table, partitionKey, rowKey, null, cancellationToken);

    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        QueryAsync(table, filter, null, maxRows, continuation, cancellationToken);

    /// <summary>SPEC B-9: only the named columns come back, as from the service, so that a test notices code that reads others.</summary>
    public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        GetAsync(table, partitionKey, rowKey, [.. columns], cancellationToken);

    public Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        QueryAsync(table, filter, [.. columns], maxRows, continuation, cancellationToken);

    private Task<TableRow?> GetAsync(string table, string partitionKey, string rowKey, string[]? columns, CancellationToken cancellationToken)
    {
        var call = new BackendCall { Kind = CallKind.Get, Target = table, PartitionKey = partitionKey, Name = rowKey, Columns = columns };
        return RunAsync(call, () =>
        {
            var row = Storage.Get(table, partitionKey, rowKey);
            call.RowsReturned = row is null ? 0 : 1;
            return row is null ? null : Only(row, columns);
        }, cancellationToken);
    }

    private Task<RowPage> QueryAsync(string table, TableFilter? filter, string[]? columns, int maxRows, string? continuation, CancellationToken cancellationToken)
    {
        var call = new BackendCall { Kind = CallKind.Query, Target = table, Columns = columns, MaxRows = maxRows };
        return RunAsync(call, () =>
        {
            var page = Storage.Query(table, filter, maxRows, continuation, Paging);
            call.RowsReturned = page.Rows.Count;
            return columns is null ? page : page with { Rows = [.. page.Rows.Select(row => Only(row, columns))] };
        }, cancellationToken);
    }

    private static TableRow Only(TableRow row, string[]? columns) =>
        columns is null ? row : row with { Columns = row.Columns.Where(c => columns.Contains(c.Key, StringComparer.Ordinal)).ToDictionary() };

    public Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
    {
        // Copied at once: later changes by the caller to its list or arrays have no effect.
        RowOperation[] copy = [.. operations.Select(o => o with { Columns = o.Columns is null ? null : FakeStorage.CopyColumns(o.Columns) })];
        var call = new BackendCall { Kind = CallKind.Execute, Target = table, PartitionKey = copy.FirstOrDefault()?.PartitionKey ?? "", Operations = copy };
        return RunAsync(call, () => Storage.Execute(table, copy), cancellationToken);
    }

    public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.WriteBlob, Target = container, Name = name }, () =>
        {
            Storage.WriteBlob(container, name, content);
            return true;
        }, cancellationToken);

    public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.ReadBlob, Target = container, Name = name }, () => Storage.ReadBlob(container, name), cancellationToken);

    public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.DeleteBlob, Target = container, Name = name }, () => Storage.DeleteBlob(container, name), cancellationToken);

    // The fake has every table and container; a test makes one missing or forbidden with FailBefore.
    public Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.Probe, Target = table, Resource = StorageResourceKind.Table, Writes = write }, () => true, cancellationToken);

    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        RunAsync(new BackendCall { Kind = CallKind.Probe, Target = container, Resource = StorageResourceKind.Container, Writes = write }, () => true, cancellationToken);

    private Task<TResult> RunAsync<TResult>(BackendCall call, Func<TResult> body, CancellationToken cancellationToken) =>
        connection.RunAsync(call, () => Task.FromResult(body()), cancellationToken);
}
