namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>One message as the queue holds it.</summary>
public sealed record SentMessage(string Id, string Queue, string Text, TimeSpan? Delay, TimeSpan? TimeToLive, DateTimeOffset SentAt)
{
    public DateTimeOffset VisibleAt => SentAt + (Delay ?? TimeSpan.Zero);
}

/// <summary>Queues in memory that check what Azure checks. Calls go through <see cref="Faults"/> as "Send".</summary>
public sealed class FakeQueues(Faults faults, TimeProvider time) : IQueueBackend
{
    private readonly List<SentMessage> messages = [];
    private int count;

    public IReadOnlyList<SentMessage> Messages
    {
        get
        {
            lock (messages)
                return [.. messages];
        }
    }

    public IReadOnlyList<SentMessage> In(string queue) => [.. Messages.Where(m => m.Queue == queue)];

    public void Clear()
    {
        lock (messages)
            messages.Clear();
    }

    /// <summary>Takes the first message that is visible at the time given.</summary>
    public SentMessage? Take(string queue, DateTimeOffset now)
    {
        lock (messages)
        {
            var message = messages.FirstOrDefault(m => m.Queue == queue && m.VisibleAt <= now);
            if (message is not null)
                messages.Remove(message);
            return message;
        }
    }

    public Task ProbeQueueAsync(string queue, CancellationToken cancellationToken = default) =>
        faults.RunAsync("Probe", queue, "queue read", null, cancellationToken, () => true);

    public Task<string> SendAsync(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive, CancellationToken cancellationToken = default)
    {
        Assert.Matches("^[a-z0-9](?!.*--)[a-z0-9-]{1,61}[a-z0-9]$", queue);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(message) * 4 / 3 + 4 <= 64 * 1024, "message too large");
        if (delay is { } d)
            Assert.InRange(d, TimeSpan.Zero, TimeSpan.FromDays(7));
        if (timeToLive is { } t)
            Assert.True(t > TimeSpan.Zero && (delay ?? TimeSpan.Zero) < t, "time to live");
        return faults.RunAsync("Send", queue, message, null, cancellationToken, () =>
        {
            lock (messages)
            {
                var sent = new SentMessage($"m{++count}", queue, message, delay, timeToLive, time.GetUtcNow());
                messages.Add(sent);
                return sent.Id;
            }
        });
    }
}
