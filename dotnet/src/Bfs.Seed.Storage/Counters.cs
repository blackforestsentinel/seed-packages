namespace Bfs.Seed.Storage;

/// <summary>The period a counter counts in. Windows are aligned in UTC: hours, days, ISO weeks from Monday, calendar months and years.</summary>
public enum CounterWindow
{
    /// <summary>One counter for all time.</summary>
    Total,

    /// <summary>A new counter every minute.</summary>
    Minute,

    /// <summary>A new counter every hour.</summary>
    Hour,

    /// <summary>A new counter every day.</summary>
    Day,

    /// <summary>A new counter every week, from Monday.</summary>
    Week,

    /// <summary>A new counter every month.</summary>
    Month,

    /// <summary>A new counter every year.</summary>
    Year,
}

/// <summary>Names a counter, e.g. ("images", tenantId, Day).</summary>
/// <param name="Name">What is counted; 1 to 100 characters.</param>
/// <param name="Scope">For whom, e.g. a tenant or "tenant/user"; 0 to 400 characters.</param>
/// <param name="Window">The period.</param>
public sealed record CounterKey(string Name, string Scope, CounterWindow Window = CounterWindow.Total);

/// <summary>The value of a counter in one window.</summary>
/// <param name="WindowStart">Start of the window; null for <see cref="CounterWindow.Total"/>.</param>
/// <param name="WindowEnd">End of the window, exclusive; null for <see cref="CounterWindow.Total"/>.</param>
/// <param name="Value">The value; 0 for a counter never written.</param>
public sealed record CounterValue(DateTimeOffset? WindowStart, DateTimeOffset? WindowEnd, long Value);

/// <summary>Result of a limited add.</summary>
/// <param name="Accepted">The amount was added.</param>
/// <param name="Value">The value after the add if accepted, otherwise the current value.</param>
/// <param name="Limit">The limit checked.</param>
/// <param name="WindowEnd">When the window ends and a refused add may succeed; null for <see cref="CounterWindow.Total"/>.</param>
public sealed record LimitResult(bool Accepted, long Value, long Limit, DateTimeOffset? WindowEnd);

/// <summary>A counter together with its limit.</summary>
public sealed record CounterLimit(CounterKey Key, long Limit);

/// <summary>Result of <see cref="ICounters.TryAddAllAsync"/>.</summary>
/// <param name="Accepted">All limits accepted the amount.</param>
/// <param name="Results">One per limit checked, in order. When refused, the last one is the refusal and the amount was given back to those before it.</param>
public sealed record LimitsResult(bool Accepted, IReadOnlyList<LimitResult> Results)
{
    /// <summary>When the refusing window ends; null when accepted or refused by a <see cref="CounterWindow.Total"/> counter.</summary>
    public DateTimeOffset? RetryAt => Accepted ? null : Results[^1].WindowEnd;
}

/// <summary>
/// Counters and limits in <see cref="SentinelStorageOptions.CountersTable"/>, safe across instances: no add is lost and no
/// limit is exceeded. Values never go below zero. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>. See SPEC section C.
/// </summary>
public interface ICounters
{
    /// <summary>
    /// Adds <paramref name="amount"/>, which may be negative, to the window that contains <paramref name="at"/> (null: now)
    /// and returns the new value.
    /// </summary>
    /// <param name="key">The counter.</param>
    /// <param name="amount">The change; a negative one stops at zero.</param>
    /// <param name="at">Selects the window, for example the time of a reservation that is given back.</param>
    /// <param name="operationId">With an id, repeating the call in the same window changes nothing and returns the current value. 1 to 100 characters.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="CounterBusyException">too much contention; nothing was added</exception>
    Task<long> AddAsync(CounterKey key, long amount = 1, DateTimeOffset? at = null, string? operationId = null, CancellationToken cancellationToken = default);

    /// <summary>The value in the window that contains <paramref name="at"/> (null: now).</summary>
    Task<long> GetAsync(CounterKey key, DateTimeOffset? at = null, CancellationToken cancellationToken = default);

    /// <summary>Adds <paramref name="amount"/> to the current window only if the value stays at or below <paramref name="limit"/>.</summary>
    /// <param name="key">The counter.</param>
    /// <param name="amount">At least 1.</param>
    /// <param name="limit">At least 0.</param>
    /// <param name="operationId">With an id, repeating an accepted call in the same window adds nothing and is accepted again.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="CounterBusyException">too much contention; nothing was added</exception>
    Task<LimitResult> TryAddAsync(CounterKey key, long amount, long limit, string? operationId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds <paramref name="amount"/> to several counters only if each stays within its limit, e.g. per user and hour and
    /// per tenant and day. They are tried in order; on a refusal the amount is given back to those before.
    /// </summary>
    /// <exception cref="CounterBusyException">too much contention; nothing was added</exception>
    Task<LimitsResult> TryAddAllAsync(IReadOnlyList<CounterLimit> limits, long amount, string? operationId = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The values of all windows that overlap [<paramref name="from"/>, <paramref name="to"/>), oldest first, zeros
    /// included. At most 1,000 windows. For <see cref="CounterWindow.Total"/> one value.
    /// </summary>
    Task<IReadOnlyList<CounterValue>> GetHistoryAsync(CounterKey key, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the windows of counters with this name, of every scope and window kind, that ended at or before
    /// <paramref name="endedBefore"/>. <see cref="CounterWindow.Total"/> counters stay. Returns the number of windows removed.
    /// Call it from a timer, e.g. nightly.
    /// </summary>
    Task<int> PurgeAsync(string name, DateTimeOffset endedBefore, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes one counter scope: every window of every kind, <see cref="CounterWindow.Total"/> included, with the recorded
    /// operation ids, so that a repeated id counts again. Returns the number of windows removed. After a failure, call it
    /// again. Adds running alongside start again from zero. See SPEC C-11.
    /// </summary>
    /// <param name="name">The counter name; 1 to 100 characters.</param>
    /// <param name="scope">The scope; 0 to 400 characters.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<int> DeleteAsync(string name, string scope, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This implementation of ICounters cannot delete counters.");

    /// <summary>
    /// Like <see cref="DeleteAsync"/> for every scope of the name that starts with <paramref name="scopePrefix"/>, compared
    /// ordinally, e.g. "tenant-42|" for all users of a tenant. Limit: a scope so long that its key is hashed (only possible
    /// with characters other than ASCII letters and digits) is found only if one of its rows
    /// was written by a release that has this method; delete an older one by its exact scope. See SPEC C-12.
    /// </summary>
    /// <param name="name">The counter name; 1 to 100 characters.</param>
    /// <param name="scopePrefix">The start of the scopes; 1 to 400 characters.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<int> DeleteByScopePrefixAsync(string name, string scopePrefix, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This implementation of ICounters cannot delete counters.");
}
