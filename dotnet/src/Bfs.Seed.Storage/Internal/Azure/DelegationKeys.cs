using Azure.Storage.Blobs.Models;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// User delegation keys for links to raw files (F-38). A window has one key as long as it is among the
/// <see cref="MaxWindows"/> used last: a second key would change the links. Links without a window share a key.
/// </summary>
/// <param name="fetch">Asks the service for a key with this start and expiry.</param>
/// <param name="time">The time by which a key without a window starts.</param>
internal sealed class DelegationKeys(Func<DateTimeOffset, DateTimeOffset, CancellationToken, Task<UserDelegationKey>> fetch, TimeProvider time)
{
    public const int MaxWindows = 16;

    /// <summary>Start and expiry of a key must be within 7 days of the current time, and a key lives at most 7 days.</summary>
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(7);

    /// <summary>How far the clocks of the app and of the service may be apart.</summary>
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(15);

    private readonly SemaphoreSlim gate = new(1);

    /// <summary>Most recently used last.</summary>
    private readonly List<((DateTimeOffset, DateTimeOffset) Interval, UserDelegationKey Key)> windows = [];
    private UserDelegationKey? shared;

    /// <summary>The key for a link that expires at <paramref name="expiresAt"/>.</summary>
    public async Task<UserDelegationKey> GetAsync(DateTimeOffset? windowStart, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (windowStart is not { } from)
            {
                if (shared is null || shared.SignedExpiresOn < expiresAt)
                {
                    var (start, expiry) = Interval(time.GetUtcNow().ToUniversalTime(), expiresAt);
                    shared = await fetch(start, expiry, cancellationToken);
                }

                return shared;
            }

            var interval = Interval(from, expiresAt);
            var index = windows.FindIndex(w => w.Interval == interval);
            var entry = index >= 0 ? windows[index] : (interval, await fetch(interval.Start, interval.Expiry, cancellationToken));
            if (index >= 0)
                windows.RemoveAt(index);
            else if (windows.Count == MaxWindows)
                windows.RemoveAt(0);
            windows.Add(entry);
            return entry.Item2;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The life of a key, from the window alone, so that every instance asks for the same: 7 days that begin a little before the
    /// window. Only links that need the last minutes of the 7 days move it, down to a start at the window itself.
    /// </summary>
    internal static (DateTimeOffset Start, DateTimeOffset Expiry) Interval(DateTimeOffset from, DateTimeOffset expiresAt)
    {
        var start = from - Skew;
        start = start.AddTicks(-(start.UtcTicks % TimeSpan.TicksPerSecond));
        return start + MaxLifetime >= expiresAt ? (start, start + MaxLifetime) : (expiresAt - MaxLifetime, expiresAt);
    }
}
