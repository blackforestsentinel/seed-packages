using System.Text;
using System.Text.RegularExpressions;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A message in a <see cref="FakeQueues"/>, as it is at the moment it was looked at.</summary>
/// <param name="Queue">The queue.</param>
/// <param name="Id">Its id, as SendAsync returned it.</param>
/// <param name="Text">The text, as a Functions queue trigger receives it.</param>
/// <param name="InsertedAt">When it was sent.</param>
/// <param name="VisibleFrom">From when it can be received: after its delay, or after the visibility timeout of a receive.</param>
/// <param name="ExpiresAt">When the queue drops it; null: never.</param>
/// <param name="DequeueCount">How often it was received.</param>
public sealed record QueuedMessage(string Queue, string Id, string Text, DateTimeOffset InsertedAt, DateTimeOffset VisibleFrom, DateTimeOffset? ExpiresAt, long DequeueCount);

/// <summary>
/// The queues of one in-memory storage account, with the limits of the service (SPEC J-1): queue names, 64 KiB after
/// Base64, a delay of 0 to 7 days that is shorter than the time to live, a positive time to live, both in whole seconds
/// (the service takes no fractions; the library rounds up, SPEC J-4). Time comes from the clock of the test.
/// </summary>
public sealed partial class FakeQueues(TimeProvider time)
{
    /// <summary>Largest message after Base64 encoding.</summary>
    public const int MaxEncodedBytes = 64 * 1024;

    private readonly Lock gate = new();
    private readonly Dictionary<string, List<Entry>> queues = new(StringComparer.Ordinal);
    private long sequence;

    /// <summary>All messages of a queue that have not expired, visible or not, in the order they were sent.</summary>
    public IReadOnlyList<QueuedMessage> Messages(string queue)
    {
        lock (gate)
        {
            return [.. Live(queue).Select(e => e.Snapshot(queue))];
        }
    }

    /// <summary>Names of the queues that were sent to.</summary>
    public IReadOnlyList<string> QueueNames
    {
        get
        {
            lock (gate)
            {
                return [.. queues.Keys.Order(StringComparer.Ordinal)];
            }
        }
    }

    internal static void Validate(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive)
    {
        if (queue is null || !QueueName().IsMatch(queue))
        {
            throw new BackendRejectedException($"the queue name '{queue}' (3 to 63 lower-case letters, digits and single hyphens, starting and ending with a letter or digit)");
        }

        ArgumentNullException.ThrowIfNull(message);
        var encoded = (Encoding.UTF8.GetByteCount(message) + 2) / 3 * 4;
        if (encoded > MaxEncodedBytes)
        {
            throw new BackendRejectedException($"a message of {encoded:N0} bytes after Base64 encoding, allowed are {MaxEncodedBytes:N0} (SPEC J-1)");
        }

        if (delay is { } d && (d < TimeSpan.Zero || d > TimeSpan.FromDays(7)))
        {
            throw new BackendRejectedException($"a delay of {d}, allowed are 0 to 7 days");
        }

        if (timeToLive is { } ttl && ttl <= TimeSpan.Zero)
        {
            throw new BackendRejectedException($"a time to live of {ttl}; it must be positive, or null for never");
        }

        if (delay is { } part && part.Ticks % TimeSpan.TicksPerSecond != 0 || timeToLive is { } rest && rest.Ticks % TimeSpan.TicksPerSecond != 0)
        {
            throw new BackendRejectedException($"a delay of {delay?.ToString() ?? "null"} with a time to live of {timeToLive?.ToString() ?? "null"}: the queue takes whole seconds only (SPEC J-4)");
        }

        if (delay is { } wait && timeToLive is { } live && wait >= live)
        {
            throw new BackendRejectedException($"a delay of {wait} with a time to live of {live}: the message would expire before it becomes visible");
        }
    }

    internal string Send(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive)
    {
        Validate(queue, message, delay, timeToLive);
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (!queues.TryGetValue(queue, out var entries))
            {
                queues[queue] = entries = [];
            }

            var entry = new Entry($"m{++sequence:D8}-{Guid.NewGuid():N}", message, now, now + (delay ?? TimeSpan.Zero), timeToLive is { } ttl ? now + ttl : null);
            entries.Add(entry);
            return entry.Id;
        }
    }

    /// <summary>Receives the visible message sent first and hides it for <paramref name="visibilityTimeout"/>; null when none is visible.</summary>
    public QueuedMessage? Receive(string queue, TimeSpan visibilityTimeout)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            var entry = Live(queue).Where(e => e.VisibleFrom <= now).MinBy(e => e.VisibleFrom);
            if (entry is null)
            {
                return null;
            }

            entry.DequeueCount++;
            entry.VisibleFrom = now + visibilityTimeout;
            return entry.Snapshot(queue);
        }
    }

    /// <summary>Deletes a message; false when it is gone.</summary>
    public bool Delete(string queue, string id)
    {
        lock (gate)
        {
            return queues.TryGetValue(queue, out var entries) && entries.RemoveAll(e => e.Id == id) > 0;
        }
    }

    /// <summary>Makes a received message visible again after <paramref name="delay"/>, as a failed trigger does.</summary>
    public void Release(string queue, string id, TimeSpan delay)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (queues.TryGetValue(queue, out var entries) && entries.Find(e => e.Id == id) is { } entry)
            {
                entry.VisibleFrom = now + delay;
            }
        }
    }

    /// <summary>When the next message becomes visible: now if one is; null when the queue is empty.</summary>
    public DateTimeOffset? NextVisible(string queue)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            var next = Live(queue).Select(e => (DateTimeOffset?)e.VisibleFrom).Min();
            return next is null ? null : next < now ? now : next;
        }
    }

    private IEnumerable<Entry> Live(string queue)
    {
        var now = time.GetUtcNow();
        if (!queues.TryGetValue(queue, out var entries))
        {
            return [];
        }

        entries.RemoveAll(e => e.ExpiresAt <= now);
        return entries;
    }

    [GeneratedRegex(@"^(?=.{3,63}\z)[a-z0-9](?:-?[a-z0-9])*\z")]
    private static partial Regex QueueName();

    private sealed class Entry(string id, string text, DateTimeOffset insertedAt, DateTimeOffset visibleFrom, DateTimeOffset? expiresAt)
    {
        public string Id { get; } = id;

        public DateTimeOffset VisibleFrom { get; set; } = visibleFrom;

        public DateTimeOffset? ExpiresAt { get; } = expiresAt;

        public long DequeueCount { get; set; }

        public QueuedMessage Snapshot(string queue) => new(queue, Id, text, insertedAt, VisibleFrom, ExpiresAt, DequeueCount);
    }
}

/// <summary>The connection of one app instance to <see cref="FakeQueues"/>. Shares log and faults with its <see cref="FakeBackend"/>.</summary>
public sealed class FakeQueueBackend(FakeQueues queues, FakeConnection connection) : IQueueBackend
{
    public Task<string> SendAsync(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive, CancellationToken cancellationToken = default)
    {
        var call = new BackendCall { Kind = CallKind.QueueSend, Target = queue, Message = message, Delay = delay, TimeToLive = timeToLive };
        return connection.RunAsync(call, () => Task.FromResult(queues.Send(queue, message, delay, timeToLive)), cancellationToken);
    }

    public Task ProbeQueueAsync(string queue, CancellationToken cancellationToken = default) =>
        connection.RunAsync(new BackendCall { Kind = CallKind.Probe, Target = queue, Resource = StorageResourceKind.Queue }, () => Task.FromResult(true), cancellationToken);
}
