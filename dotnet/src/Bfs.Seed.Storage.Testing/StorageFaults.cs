using System.Text;
using Azure;

namespace Bfs.Seed.Storage.Testing;

/// <summary>The in-memory account rejects a request as Azure Storage would (status 400): a value, key, name or size beyond the limits of SPEC B-2, B-3 or J-1.</summary>
public sealed class StorageRequestRejectedException(string reason)
    : RequestFailedException(400, $"The storage service rejects this request: {reason}.");

/// <summary>The process of a connection died (<see cref="StorageFaults.CrashBefore"/>); every later call of the connection throws this too.</summary>
public sealed class SimulatedCrashException() : Exception("The process crashed (simulated).");

/// <summary>What a call does.</summary>
public enum StorageCallKind
{
    /// <summary><see cref="IStorageBackend.GetRowAsync"/>.</summary>
    GetRow,

    /// <summary><see cref="IStorageBackend.QueryRowsAsync"/>.</summary>
    QueryRows,

    /// <summary><see cref="IStorageBackend.ExecuteAsync"/>, a batch of row operations.</summary>
    Execute,

    /// <summary><see cref="IStorageBackend.WriteBlobAsync"/> (overflow values).</summary>
    WriteBlob,

    /// <summary><see cref="IStorageBackend.ReadBlobAsync"/>.</summary>
    ReadBlob,

    /// <summary><see cref="IStorageBackend.DeleteBlobAsync"/>.</summary>
    DeleteBlob,

    /// <summary><see cref="IFileBackend.UploadAsync"/>.</summary>
    UploadFile,

    /// <summary><see cref="IFileBackend.GetSizeAsync"/>.</summary>
    FileSize,

    /// <summary><see cref="IFileBackend.ReadRangeAsync"/>.</summary>
    ReadFile,

    /// <summary><see cref="IFileBackend.DeleteAsync"/>.</summary>
    DeleteFile,

    /// <summary><see cref="IFileBackend.CreateReadUrlAsync"/>.</summary>
    ReadUrl,

    /// <summary><see cref="IFileBackend.CreateUploadUrlAsync"/>.</summary>
    UploadUrl,

    /// <summary><see cref="IQueueBackend.SendAsync"/>.</summary>
    SendMessage,

    /// <summary><see cref="IFileBackend.ListAsync"/>; <see cref="StorageCall.Name"/> is the prefix.</summary>
    ListFiles,

    /// <summary>
    /// A probe of <see cref="IStorageHealth"/> (<see cref="IStorageBackend.ProbeTableAsync"/> and the like):
    /// <see cref="StorageCall.Target"/> is the table, container or queue, <see cref="StorageCall.Resource"/> says which, and
    /// <see cref="StorageCall.Writes"/> whether it also asks for writing.
    /// </summary>
    Probe,

    /// <summary><see cref="IFileBackend.ReplaceAsync"/>: a raw file written with overwrite (SPEC F-35).</summary>
    ReplaceFile,

    /// <summary><see cref="IFileBackend.ReadPartAsync"/>: a read of a raw file.</summary>
    ReadFilePart,

    /// <summary><see cref="IFileBackend.CreateFileUrlAsync"/>: a link to a raw file. Not a request to the service.</summary>
    FileUrl,
}

/// <summary>One call of a connection to the account, for the log and to choose faults.</summary>
public sealed class StorageCall
{
    internal StorageCall(StorageCallKind kind, string target)
    {
        Kind = kind;
        Target = target;
    }

    /// <summary>What the call does.</summary>
    public StorageCallKind Kind { get; }

    /// <summary>Table, container or queue.</summary>
    public string Target { get; }

    /// <summary>PartitionKey of a GetRow or of the batch of an Execute.</summary>
    public string? PartitionKey { get; init; }

    /// <summary>RowKey of a GetRow, or the name of a blob or file.</summary>
    public string? Name { get; init; }

    /// <summary>What a <see cref="StorageCallKind.Probe"/> checks; null for other calls.</summary>
    public StorageResourceKind? Resource { get; init; }

    /// <summary>True for a <see cref="StorageCallKind.Probe"/> that also asks whether the app may write.</summary>
    public bool Writes { get; init; }

    /// <summary>The operations of an Execute.</summary>
    public IReadOnlyList<RowOperation> Operations { get; init; } = [];

    /// <summary>The filter of a QueryRows.</summary>
    public TableFilter? Filter { get; init; }

    /// <summary>
    /// The columns a GetRow or QueryRows asked for through <see cref="IStorageBackend.GetColumnsAsync"/> or
    /// <see cref="IStorageBackend.QueryColumnsAsync"/>; null: whole rows.
    /// </summary>
    public IReadOnlyList<string>? Columns { get; init; }

    /// <summary>Text of a SendMessage.</summary>
    public string? Message { get; init; }

    /// <summary>Delay of a SendMessage.</summary>
    public TimeSpan? Delay { get; init; }

    /// <summary>Rows a GetRow or QueryRows returned.</summary>
    public int RowsReturned { get; internal set; }

    /// <summary>The call took effect, even if its answer was lost afterwards.</summary>
    public bool TookEffect { get; internal set; }

    /// <summary>A write to a reserved partition of the library (PartitionKey starting with ~): unique claims and the like.</summary>
    public bool IsLibraryRowWrite => Kind == StorageCallKind.Execute && PartitionKey?.StartsWith('~') == true;

    /// <summary>A write of a batch to an ordinary partition: records, with their index rows.</summary>
    public bool IsRecordWrite => Kind == StorageCallKind.Execute && PartitionKey?.StartsWith('~') == false;

    /// <inheritdoc />
    public override string ToString()
    {
        var text = new StringBuilder($"{Kind} {Target}");
        if (PartitionKey is not null)
            text.Append($" [{PartitionKey}]");
        if (Name is not null)
            text.Append($" {Name}");
        text.AppendJoin("", Operations.Select(o => $" {o.Kind}({o.RowKey})"));
        return Kind is StorageCallKind.GetRow or StorageCallKind.QueryRows ? $"{text} -> {RowsReturned} row(s)" : text.ToString();
    }
}

/// <summary>
/// The log and the faults of one connection (one app instance). Faults are matched against each call; nth and times count
/// matching calls. All calls complete asynchronously, so concurrent work interleaves as against the real service.
/// </summary>
public sealed class StorageFaults
{
    private readonly Lock gate = new();
    private readonly List<StorageCall> calls = [];
    private readonly List<Trigger> triggers = [];
    private bool crashed;

    /// <summary>Every call so far, in order.</summary>
    public IReadOnlyList<StorageCall> Calls
    {
        get
        {
            lock (gate)
                return [.. calls];
        }
    }

    /// <summary>The log as text, for assertion messages.</summary>
    public string Log => Calls.Count == 0 ? "(no calls)" : string.Join(Environment.NewLine, Calls.Select((c, i) => $"  {i + 1}. {c}"));

    /// <summary>Forgets the calls so far; faults stay.</summary>
    public void ClearLog()
    {
        lock (gate)
            calls.Clear();
    }

    /// <summary>Removes all faults that have not fired yet.</summary>
    public void ClearFaults()
    {
        lock (gate)
            triggers.Clear();
    }

    /// <summary>Fails matching calls with the exception before they take effect: nothing happened (SPEC B-8 "certain").</summary>
    public void FailBefore(Func<StorageCall, bool> match, Exception exception, int nth = 1, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Add(new(match, nth, times, After: false, () => throw exception));
    }

    /// <summary>Lets matching calls take effect, then throws the exception: the answer is lost (SPEC B-8).</summary>
    public void FailAfter(Func<StorageCall, bool> match, Exception exception, int nth = 1, int times = 1)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Add(new(match, nth, times, After: true, () => throw exception));
    }

    /// <summary>Cancels matching calls before they take effect, as a cancelled token does (SPEC B-7).</summary>
    public void CancelBefore(Func<StorageCall, bool> match, int nth = 1, int times = 1) =>
        Add(new(match, nth, times, After: false, () => throw new OperationCanceledException("Cancelled (simulated).")));

    /// <summary>The process dies before the n-th matching call: it and every later call of this connection throw <see cref="SimulatedCrashException"/>.</summary>
    public void CrashBefore(Func<StorageCall, bool> match, int nth = 1) => Add(new(match, nth, 1, After: false, Crash));

    /// <summary>The process dies right after the n-th matching call took effect.</summary>
    public void CrashAfter(Func<StorageCall, bool> match, int nth = 1) => Add(new(match, nth, 1, After: true, Crash));

    /// <summary>Runs something just before matching calls take effect, e.g. the write of another instance. Use another connection in it.</summary>
    public void RunBefore(Func<StorageCall, bool> match, Func<Task> action, int nth = 1, int times = 1) => Add(new(match, nth, times, After: false, action));

    /// <summary>Runs something just after matching calls took effect, before the caller gets the answer.</summary>
    public void RunAfter(Func<StorageCall, bool> match, Func<Task> action, int nth = 1, int times = 1) => Add(new(match, nth, times, After: true, action));

    internal async Task<TResult> RunAsync<TResult>(StorageCall call, Func<Task<TResult>> body, CancellationToken cancellationToken)
    {
        // A real call never completes synchronously; this also lets concurrent work interleave.
        await Task.Yield();
        lock (gate)
        {
            calls.Add(call);
            if (crashed)
                throw new SimulatedCrashException();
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
            crashed = true;
        throw new SimulatedCrashException();
    }

    private void Add(Trigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger.Match);
        ArgumentOutOfRangeException.ThrowIfLessThan(trigger.Nth, 1, "nth");
        ArgumentOutOfRangeException.ThrowIfLessThan(trigger.Times, 1, "times");
        lock (gate)
            triggers.Add(trigger);
    }

    private async Task FireAsync(StorageCall call, bool after)
    {
        List<Trigger> due = [];
        lock (gate)
        {
            foreach (var trigger in triggers.Where(t => t.After == after && t.Match(call)))
            {
                trigger.Seen++;
                if (trigger.Seen >= trigger.Nth && trigger.Seen - trigger.Nth < trigger.Times)
                    due.Add(trigger);
            }
        }

        foreach (var trigger in due)
            await trigger.Action();
    }

    private sealed record Trigger(Func<StorageCall, bool> Match, int Nth, int Times, bool After, Func<Task> Action)
    {
        public int Seen { get; set; }
    }
}
