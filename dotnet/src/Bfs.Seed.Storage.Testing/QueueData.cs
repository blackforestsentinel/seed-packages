using System.Text;
using System.Text.RegularExpressions;

namespace Bfs.Seed.Storage.Testing;

/// <summary>One message as an in-memory queue holds it.</summary>
/// <param name="Queue">Queue name.</param>
/// <param name="Id">Message id, as SendAsync returned it.</param>
/// <param name="Text">The text, as a Functions queue trigger receives it.</param>
/// <param name="InsertedAt">When it was sent.</param>
/// <param name="VisibleFrom">From when it can be received.</param>
/// <param name="ExpiresAt">When the queue drops it; null: never.</param>
/// <param name="DequeueCount">How often it was received.</param>
public sealed record InMemoryQueueMessage(string Queue, string Id, string Text, DateTimeOffset InsertedAt, DateTimeOffset VisibleFrom, DateTimeOffset? ExpiresAt, long DequeueCount);

/// <summary>The queues of an in-memory account, with the limits of Azure Queue Storage (SPEC J-1) and the clock of the account.</summary>
internal sealed partial class QueueData(TimeProvider time)
{
    public const int MaxEncodedBytes = 64 * 1024;

    private readonly Lock gate = new();
    private readonly Dictionary<string, List<Entry>> queues = new(StringComparer.Ordinal);
    private long sequence;

    public IReadOnlyList<InMemoryQueueMessage> Messages(string queue)
    {
        lock (gate)
            return [.. Live(queue).OrderBy(e => e.VisibleFrom).ThenBy(e => e.Sequence).Select(e => e.Snapshot(queue))];
    }

    public IReadOnlyList<string> QueueNames
    {
        get
        {
            lock (gate)
                return [.. queues.Where(q => q.Value.Count > 0).Select(q => q.Key).Order(StringComparer.Ordinal)];
        }
    }

    public static void Validate(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive)
    {
        if (queue is null || !QueueName().IsMatch(queue))
            throw TableData.Rejected($"the queue name '{queue}' (3 to 63 lower-case letters, digits and single hyphens, starting and ending with a letter or digit)");
        ArgumentNullException.ThrowIfNull(message);
        var encoded = (Encoding.UTF8.GetByteCount(message) + 2) / 3 * 4;
        if (encoded > MaxEncodedBytes)
            throw TableData.Rejected($"a message of {encoded:N0} bytes after Base64 encoding, allowed are {MaxEncodedBytes:N0}");
        if (delay is { } d && (d < TimeSpan.Zero || d > TimeSpan.FromDays(7)))
            throw TableData.Rejected($"a delay of {d}, allowed are 0 to 7 days");
        if (timeToLive is { } ttl && ttl <= TimeSpan.Zero)
            throw TableData.Rejected($"a time to live of {ttl}; it must be positive, or null for never");
        if (delay is { } part && part.Ticks % TimeSpan.TicksPerSecond != 0 || timeToLive is { } rest && rest.Ticks % TimeSpan.TicksPerSecond != 0)
            throw TableData.Rejected($"a delay of {delay?.ToString() ?? "null"} with a time to live of {timeToLive?.ToString() ?? "null"}: the queue takes whole seconds only");
        if (delay is { } wait && timeToLive is { } live && wait >= live)
            throw TableData.Rejected($"a delay of {wait} with a time to live of {live}: the message would expire before it becomes visible");
    }

    public string Send(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive)
    {
        Validate(queue, message, delay, timeToLive);
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (!queues.TryGetValue(queue, out var entries))
                queues[queue] = entries = [];
            var number = ++sequence;
            var entry = new Entry($"m{number:D8}", number, message, now, now + (delay ?? TimeSpan.Zero), timeToLive is { } ttl ? now + ttl : null);
            entries.Add(entry);
            return entry.Id;
        }
    }

    public InMemoryQueueMessage? Receive(string queue, TimeSpan visibilityTimeout)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            var entry = Live(queue).Where(e => e.VisibleFrom <= now).OrderBy(e => e.VisibleFrom).ThenBy(e => e.Sequence).FirstOrDefault();
            if (entry is null)
                return null;
            entry.DequeueCount++;
            entry.VisibleFrom = now + visibilityTimeout;
            return entry.Snapshot(queue);
        }
    }

    public bool Delete(string queue, string id)
    {
        lock (gate)
            return queues.TryGetValue(queue, out var entries) && entries.RemoveAll(e => e.Id == id) > 0;
    }

    public void Release(string queue, string id, TimeSpan delay)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (queues.TryGetValue(queue, out var entries) && entries.Find(e => e.Id == id) is { } entry)
                entry.VisibleFrom = now + delay;
        }
    }

    public DateTimeOffset? NextVisible(string queue)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            var next = Live(queue).Select(e => (DateTimeOffset?)e.VisibleFrom).Min();
            return next is null ? null : next < now ? now : next;
        }
    }

    public void Clear(string queue)
    {
        lock (gate)
            queues.Remove(queue);
    }

    private List<Entry> Live(string queue)
    {
        var now = time.GetUtcNow();
        if (!queues.TryGetValue(queue, out var entries))
            return [];
        entries.RemoveAll(e => e.ExpiresAt <= now);
        return entries;
    }

    [GeneratedRegex(@"^(?=.{3,63}\z)[a-z0-9](?:-?[a-z0-9])*\z")]
    private static partial Regex QueueName();

    private sealed class Entry(string id, long number, string text, DateTimeOffset insertedAt, DateTimeOffset visibleFrom, DateTimeOffset? expiresAt)
    {
        public string Id { get; } = id;

        public long Sequence { get; } = number;

        public DateTimeOffset VisibleFrom { get; set; } = visibleFrom;

        public DateTimeOffset? ExpiresAt { get; } = expiresAt;

        public long DequeueCount { get; set; }

        public InMemoryQueueMessage Snapshot(string queue) => new(queue, Id, text, insertedAt, VisibleFrom, ExpiresAt, DequeueCount);
    }
}
