namespace Bfs.Seed.Storage.Testing;

/// <summary>One delivery of a queue message to <see cref="IJobDispatcher"/>: its outcome, or the exception the dispatcher threw.</summary>
/// <param name="Message">The message as delivered; <see cref="InMemoryQueueMessage.DequeueCount"/> is 1 for the first delivery.</param>
/// <param name="Outcome">What the dispatcher returned; null when it threw.</param>
/// <param name="Error">What the dispatcher threw; null when it returned.</param>
public sealed record JobDelivery(InMemoryQueueMessage Message, JobOutcome? Outcome, Exception? Error)
{
    /// <inheritdoc />
    public override string ToString() => $"{Message.Id} #{Message.DequeueCount}: {Outcome?.ToString() ?? Error?.GetType().Name}";
}

/// <summary>More deliveries than allowed in one run of <see cref="InMemoryJobHost.RunUntilIdleAsync"/>: a message seems to come back forever.</summary>
public sealed class JobHostLoopException(string message) : Exception(message);

/// <summary>
/// Does deterministically what the Azure Functions host does with a queue: receives the next visible message, gives it
/// to <see cref="IJobDispatcher"/> with its delivery count, deletes it when the dispatcher returns and makes it visible
/// again when it throws, until <see cref="MaxDequeueCount"/> deliveries; after that the message is moved to
/// <see cref="Poisoned"/>. Delays are reached by advancing <see cref="InMemoryStorage.Clock"/>, never by waiting.
/// </summary>
public sealed class InMemoryJobHost
{
    private readonly InMemoryStorage storage;
    private readonly IJobDispatcher dispatcher;
    private readonly List<InMemoryQueueMessage> poisoned = [];

    /// <summary>A host for the queues of <paramref name="storage"/> that delivers to <paramref name="dispatcher"/>.</summary>
    public InMemoryJobHost(InMemoryStorage storage, IJobDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(storage);
        ArgumentNullException.ThrowIfNull(dispatcher);
        this.storage = storage;
        this.dispatcher = dispatcher;
    }

    /// <summary>maxDequeueCount of host.json; default 10 as in Azure Functions.</summary>
    public int MaxDequeueCount { get; set; } = 10;

    /// <summary>How long a delivered message stays hidden, visibilityTimeout of the trigger; default 1 minute.</summary>
    public TimeSpan VisibilityTimeout { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>Messages given up on after <see cref="MaxDequeueCount"/> failed deliveries, as the host moves them to the poison queue.</summary>
    public IReadOnlyList<InMemoryQueueMessage> Poisoned
    {
        get
        {
            lock (poisoned)
                return [.. poisoned];
        }
    }

    /// <summary>Delivers the next visible message once; null when none is visible now. Does not move the clock.</summary>
    public async Task<JobDelivery?> DeliverNextAsync(string queue, CancellationToken cancellationToken = default)
    {
        if (storage.Receive(queue, VisibilityTimeout) is not { } message)
            return null;

        try
        {
            var outcome = await dispatcher.DispatchAsync(message.Text, message.DequeueCount, cancellationToken);
            storage.DeleteMessage(queue, message.Id);
            return new(message, outcome, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            if (message.DequeueCount >= MaxDequeueCount)
            {
                lock (poisoned)
                    poisoned.Add(message);
                storage.DeleteMessage(queue, message.Id);
            }
            else
            {
                storage.ReleaseMessage(queue, message.Id, TimeSpan.Zero);
            }

            return new(message, null, e);
        }
    }

    /// <summary>
    /// Delivers messages until the queue is empty, delayed ones and retries included: when no message is visible, the
    /// clock is advanced to the next one. A run that has done <paramref name="maxDeliveries"/> deliveries and still finds
    /// messages throws <see cref="JobHostLoopException"/>.
    /// </summary>
    public async Task<IReadOnlyList<JobDelivery>> RunUntilIdleAsync(string queue, int maxDeliveries = 1000, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDeliveries, 1);
        var deliveries = new List<JobDelivery>();
        while (storage.NextVisible(queue) is { } next)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (deliveries.Count == maxDeliveries)
                throw new JobHostLoopException($"More than {maxDeliveries} deliveries from queue {queue}; does a message come back forever? Last ones: {string.Join(", ", deliveries.TakeLast(10))}");

            var now = storage.Clock.GetUtcNow();
            if (next > now)
                storage.Clock.Advance(next - now);
            if (await DeliverNextAsync(queue, cancellationToken) is { } delivery)
                deliveries.Add(delivery);
        }

        return deliveries;
    }
}
