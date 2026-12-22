using System.Globalization;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Counters in <see cref="SentinelStorageOptions.CountersTable"/>. A partition holds one window of one name and window kind,
/// "name,kind time", so that the windows of a name lie together in key order by window kind and time (C-9); its rows are the
/// counters of the scopes ("c,scope") and the operation ids recorded with their adds ("o,scope,id"), which change in the same
/// batch as their counter (C-6). Every write is conditional and repeated after a conflict (C-3).
/// </summary>
internal sealed class CounterService(StorageCore core) : ICounters
{
    /// <summary>C-3: a call that loses more than this many times in a row gives up.</summary>
    public const int MaxConflicts = 20;

    private const string Value = "Value";
    private const string Amount = "Amount";
    private const int MaxNameLength = 100;
    private const int MaxScopeLength = 400;
    private const int MaxOperationIdLength = 100;
    private const int MaxHistory = 1000;
    private const string TimeFormat = "yyyyMMddHHmm";

    private static readonly CounterWindow[] Windowed =
        [CounterWindow.Minute, CounterWindow.Hour, CounterWindow.Day, CounterWindow.Week, CounterWindow.Month, CounterWindow.Year];

    internal StorageCore Core => core;

    private string Table => core.Options.CountersTable;

    public async Task<long> AddAsync(CounterKey key, long amount = 1, DateTimeOffset? at = null, string? operationId = null, CancellationToken cancellationToken = default)
    {
        Validate(key);
        ValidateOperationId(operationId);
        var window = Window.Of(key.Window, at ?? core.Now);
        if (amount == 0)
            return await ReadAsync(key, window, cancellationToken);
        return (await ChangeAsync(key, window, amount, null, operationId, cancellationToken)).Value;
    }

    public Task<long> GetAsync(CounterKey key, DateTimeOffset? at = null, CancellationToken cancellationToken = default)
    {
        Validate(key);
        return ReadAsync(key, Window.Of(key.Window, at ?? core.Now), cancellationToken);
    }

    public async Task<LimitResult> TryAddAsync(CounterKey key, long amount, long limit, string? operationId = null, CancellationToken cancellationToken = default)
    {
        Validate(key);
        ValidateOperationId(operationId);
        ValidateLimit(amount, limit);
        var window = Window.Of(key.Window, core.Now);
        var outcome = await ChangeAsync(key, window, amount, limit, operationId, cancellationToken);
        return new LimitResult(outcome.Accepted, outcome.Value, limit, window.End);
    }

    public async Task<LimitsResult> TryAddAllAsync(IReadOnlyList<CounterLimit> limits, long amount, string? operationId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (limits.Count == 0)
            throw new ArgumentException("At least one limit is needed.", nameof(limits));
        ValidateOperationId(operationId);
        var seen = new HashSet<CounterKey>();
        foreach (var limit in limits)
        {
            if (limit is null)
                throw new ArgumentException("A limit is null.", nameof(limits));
            Validate(limit.Key);
            ValidateLimit(amount, limit.Limit);
            if (!seen.Add(limit.Key))
                throw new ArgumentException($"The counter {limit.Key.Name} ({limit.Key.Scope}, {limit.Key.Window}) is in the list twice.", nameof(limits));
        }

        var now = core.Now;
        var results = new List<LimitResult>();
        var accepted = new List<(CounterKey Key, Window Window)>();
        try
        {
            foreach (var limit in limits)
            {
                var window = Window.Of(limit.Key.Window, now);
                var outcome = await ChangeAsync(limit.Key, window, amount, limit.Limit, operationId, cancellationToken);
                results.Add(new LimitResult(outcome.Accepted, outcome.Value, limit.Limit, window.End));
                if (!outcome.Accepted)
                {
                    await GiveBackAsync(accepted, amount, operationId);
                    return new LimitsResult(false, results);
                }

                accepted.Add((limit.Key, window));
            }
        }
        catch (Exception)
        {
            await GiveBackAsync(accepted, amount, operationId);
            throw;
        }

        return new LimitsResult(true, results);
    }

    public async Task<IReadOnlyList<CounterValue>> GetHistoryAsync(CounterKey key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default)
    {
        Validate(key);
        if (from >= to)
            throw new ArgumentException("The range is empty or reversed.", nameof(to));
        if (key.Window == CounterWindow.Total)
            return [new CounterValue(null, null, await ReadAsync(key, Window.Of(CounterWindow.Total, from), cancellationToken))];

        var windows = new List<Window>();
        for (var window = Window.Of(key.Window, from); window.Start < to; window = window.Next())
        {
            if (windows.Count == MaxHistory)
                throw new ArgumentException($"The range spans more than {MaxHistory} windows.", nameof(to));
            windows.Add(window);
            if (window.End is not { } end || end == DateTimeOffset.MaxValue)
                break;
        }

        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        var rowKey = CounterRow(key.Scope);
        var filter = new TableFilter.And([
            new TableFilter.Compare("PartitionKey", CompareOperator.GreaterThanOrEqual, Partition(key.Name, windows[0])),
            new TableFilter.Compare("PartitionKey", CompareOperator.LessThanOrEqual, Partition(key.Name, windows[^1])),
            new TableFilter.Compare("RowKey", CompareOperator.Equal, rowKey)]);
        string? continuation = null;
        do
        {
            var page = await core.Backend.QueryRowsAsync(Table, filter, 1000, continuation, cancellationToken);
            foreach (var row in page.Rows.Where(r => r.RowKey == rowKey))
                values[row.PartitionKey] = ValueOf(row);
            continuation = page.Continuation;
        }
        while (continuation is not null);

        return [.. windows.Select(w => new CounterValue(w.Start, w.End, values.GetValueOrDefault(Partition(key.Name, w))))];
    }

    public async Task<int> PurgeAsync(string name, DateTimeOffset endedBefore, CancellationToken cancellationToken = default)
    {
        ValidateName(name);
        var count = 0;
        foreach (var kind in Windowed)
        {
            // Ended at or before the time: every window that starts before the one containing it.
            var bound = Window.Of(kind, endedBefore);
            var filter = new TableFilter.And([
                new TableFilter.Compare("PartitionKey", CompareOperator.GreaterThanOrEqual, KindPrefix(name, kind)),
                new TableFilter.Compare("PartitionKey", CompareOperator.LessThan, Partition(name, bound))]);
            var pending = new List<TableRow>();
            string? continuation = null;
            do
            {
                var page = await core.Backend.QueryRowsAsync(Table, filter, 1000, continuation, cancellationToken);
                foreach (var row in page.Rows)
                {
                    if (pending.Count == RowSize.MaxOperations || pending.Count > 0 && pending[0].PartitionKey != row.PartitionKey)
                        count += await DeleteAsync(pending, cancellationToken);
                    pending.Add(row);
                }

                continuation = page.Continuation;
            }
            while (continuation is not null);

            count += await DeleteAsync(pending, cancellationToken);
        }

        return count;
    }

    /// <summary>Deletes rows of one partition and empties the list; returns the number of counters among the deleted rows.</summary>
    private async Task<int> DeleteAsync(List<TableRow> rows, CancellationToken cancellationToken)
    {
        var remaining = rows.ToList();
        rows.Clear();
        while (remaining.Count > 0)
        {
            try
            {
                await core.Backend.ExecuteAsync(
                    Table, [.. remaining.Select(r => new RowOperation(RowOperationKind.Delete, r.PartitionKey, r.RowKey, IfMatch: ETag.All))], cancellationToken);
                return remaining.Count(r => IsCounterRow(r.RowKey));
            }
            catch (RowOperationException exception) when (exception.FailedIndex >= 0 && exception.FailedIndex < remaining.Count)
            {
                // Gone already, by a parallel purge: the rest still has to go.
                remaining.RemoveAt(exception.FailedIndex);
            }
        }

        return 0;
    }

    private async Task<long> ReadAsync(CounterKey key, Window window, CancellationToken cancellationToken) =>
        await core.Backend.GetRowAsync(Table, Partition(key.Name, window), CounterRow(key.Scope), cancellationToken) is { } row ? ValueOf(row) : 0;

    /// <summary>
    /// Adds with optimistic concurrency. With a limit only if the value stays within it. An operation id recorded before
    /// makes the call accepted without a change (C-6). Without contention one read and one write (C-10).
    /// </summary>
    private async Task<(bool Accepted, long Value)> ChangeAsync(
        CounterKey key, Window window, long amount, long? limit, string? operationId, CancellationToken cancellationToken)
    {
        var partition = Partition(key.Name, window);
        var counterRow = CounterRow(key.Scope);
        var operationRow = operationId is null ? null : OperationRow(key.Scope, operationId);
        for (var conflicts = 0; conflicts <= MaxConflicts; conflicts++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The id before the counter: a repetition that has just won reports the value after its add, never an older one (C-6).
            var isRepetition = operationRow is not null && await core.Backend.GetRowAsync(Table, partition, operationRow, cancellationToken) is not null;
            var row = await core.Backend.GetRowAsync(Table, partition, counterRow, cancellationToken);
            var current = row is null ? 0 : ValueOf(row);
            if (isRepetition)
                return (true, current);
            if (limit is { } maximum && (current > maximum || amount > maximum - current))
                return (false, current);

            // C-4: a change to nothing writes nothing and records no id.
            var value = Math.Max(0, Add(current, amount));
            if (value == current)
                return (true, current);

            var columns = new Dictionary<string, object> { [Value] = value };
            var operations = new List<RowOperation>
            {
                row is null
                    ? new RowOperation(RowOperationKind.Insert, partition, counterRow, columns)
                    : new RowOperation(RowOperationKind.Replace, partition, counterRow, columns, row.ETag),
            };
            if (operationRow is not null)
                operations.Add(new RowOperation(RowOperationKind.Insert, partition, operationRow, new Dictionary<string, object> { [Amount] = amount }));

            try
            {
                await core.Backend.ExecuteAsync(Table, operations, cancellationToken);
                return (true, value);
            }
            catch (RowOperationException)
            {
                // Another call has changed the counter or recorded the id; read again.
            }
        }

        throw new CounterBusyException(key);
    }

    /// <summary>C-7: best effort, without the caller's token; removes the operation ids recorded with the adds.</summary>
    private async Task GiveBackAsync(List<(CounterKey Key, Window Window)> accepted, long amount, string? operationId)
    {
        foreach (var (key, window) in accepted)
            await Quietly.RunAsync(() => GiveBackAsync(key, window, amount, operationId));
    }

    private async Task GiveBackAsync(CounterKey key, Window window, long amount, string? operationId)
    {
        var partition = Partition(key.Name, window);
        var counterRow = CounterRow(key.Scope);
        var operationRow = operationId is null ? null : OperationRow(key.Scope, operationId);
        for (var conflicts = 0; conflicts <= MaxConflicts; conflicts++)
        {
            TableRow? recorded = null;
            if (operationRow is not null && (recorded = await core.Backend.GetRowAsync(Table, partition, operationRow, CancellationToken.None)) is null)
                return;
            var row = await core.Backend.GetRowAsync(Table, partition, counterRow, CancellationToken.None);

            var operations = new List<RowOperation>();
            if (row is not null)
            {
                var columns = new Dictionary<string, object> { [Value] = Math.Max(0, ValueOf(row) - amount) };
                operations.Add(new RowOperation(RowOperationKind.Replace, partition, counterRow, columns, row.ETag));
            }

            if (recorded is not null)
                operations.Add(new RowOperation(RowOperationKind.Delete, partition, operationRow!, IfMatch: recorded.ETag));
            if (operations.Count == 0)
                return;

            try
            {
                await core.Backend.ExecuteAsync(Table, operations, CancellationToken.None);
                return;
            }
            catch (RowOperationException)
            {
            }
        }
    }

    private static long Add(long value, long amount)
    {
        var sum = unchecked(value + amount);
        return amount > 0 && sum < value ? long.MaxValue : amount < 0 && sum > value ? long.MinValue : sum;
    }

    private static long ValueOf(TableRow row) => row.Columns.GetValueOrDefault(Value) switch
    {
        long value => value,
        int value => value,
        _ => 0,
    };

    private static string NamePrefix(string name) => KeyText.Shorten(KeyText.Encode(name), MaxScopeLength) + ",";

    private static string KindPrefix(string name, CounterWindow kind) => NamePrefix(name) + (char)('0' + (int)kind);

    /// <summary>At most 400 + 2 + 12 characters (L-1).</summary>
    private static string Partition(string name, Window window) =>
        KindPrefix(name, window.Kind) + (window.Kind == CounterWindow.Total ? "" : window.Start.ToString(TimeFormat, CultureInfo.InvariantCulture));

    private static string Scope(string scope) => KeyText.Shorten(KeyText.Encode(scope), MaxScopeLength);

    private static string CounterRow(string scope) => "c," + Scope(scope);

    /// <summary>At most 2 + 400 + 1 + 100 characters (L-1).</summary>
    private static string OperationRow(string scope, string operationId) =>
        "o," + Scope(scope) + "," + KeyText.Shorten(KeyText.Encode(operationId), MaxOperationIdLength);

    private static bool IsCounterRow(string rowKey) => rowKey.StartsWith("c,", StringComparison.Ordinal);

    private static void Validate(CounterKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        ValidateName(key.Name);
        if (key.Scope is null || key.Scope.Length > MaxScopeLength)
            throw new ArgumentException($"A counter scope has 0 to {MaxScopeLength} characters.", nameof(key));
        if (!Enum.IsDefined(key.Window))
            throw new ArgumentException($"{key.Window} is not a window.", nameof(key));
    }

    private static void ValidateName(string name)
    {
        if (name is null || name.Length is 0 or > MaxNameLength)
            throw new ArgumentException($"A counter name has 1 to {MaxNameLength} characters.", nameof(name));
    }

    private static void ValidateOperationId(string? operationId)
    {
        if (operationId is { Length: 0 or > MaxOperationIdLength })
            throw new ArgumentException($"An operation id has 1 to {MaxOperationIdLength} characters.", nameof(operationId));
    }

    private static void ValidateLimit(long amount, long limit)
    {
        if (amount < 1)
            throw new ArgumentException("The amount of a limited add is at least 1.", nameof(amount));
        if (limit < 0)
            throw new ArgumentException("A limit is at least 0.", nameof(limit));
    }

    /// <summary>A window in UTC (C-2); <see cref="CounterWindow.Total"/> has neither start nor end.</summary>
    private readonly record struct Window(CounterWindow Kind, DateTimeOffset Start, DateTimeOffset? End)
    {
        public static Window Of(CounterWindow kind, DateTimeOffset at)
        {
            var t = at.ToUniversalTime();
            var start = kind switch
            {
                CounterWindow.Minute => new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, TimeSpan.Zero),
                CounterWindow.Hour => new DateTimeOffset(t.Year, t.Month, t.Day, t.Hour, 0, 0, TimeSpan.Zero),
                CounterWindow.Day => new DateTimeOffset(t.Year, t.Month, t.Day, 0, 0, 0, TimeSpan.Zero),
                CounterWindow.Week => new DateTimeOffset(t.Year, t.Month, t.Day, 0, 0, 0, TimeSpan.Zero).AddDays(-(((int)t.DayOfWeek + 6) % 7)),
                CounterWindow.Month => new DateTimeOffset(t.Year, t.Month, 1, 0, 0, 0, TimeSpan.Zero),
                CounterWindow.Year => new DateTimeOffset(t.Year, 1, 1, 0, 0, 0, TimeSpan.Zero),
                _ => default,
            };
            return kind == CounterWindow.Total ? new Window(kind, default, null) : new Window(kind, start, EndOf(kind, start));
        }

        public Window Next() => End is { } end ? Of(Kind, end) : this;

        private static DateTimeOffset EndOf(CounterWindow kind, DateTimeOffset start)
        {
            try
            {
                return kind switch
                {
                    CounterWindow.Minute => start.AddMinutes(1),
                    CounterWindow.Hour => start.AddHours(1),
                    CounterWindow.Day => start.AddDays(1),
                    CounterWindow.Week => start.AddDays(7),
                    CounterWindow.Month => start.AddMonths(1),
                    _ => start.AddYears(1),
                };
            }
            catch (ArgumentOutOfRangeException)
            {
                return DateTimeOffset.MaxValue;
            }
        }
    }
}
