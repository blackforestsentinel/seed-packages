using Azure.Storage.Queues;
using Bfs.Seed.Storage;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A message as a queue trigger receives it.</summary>
/// <param name="Queue">The queue.</param>
/// <param name="Id">Its id.</param>
/// <param name="Text">The text.</param>
/// <param name="DequeueCount">1 for the first delivery.</param>
/// <param name="Receipt">What the queue needs to delete or release it.</param>
public sealed record ReceivedMessage(string Queue, string Id, string Text, long DequeueCount, string Receipt);

/// <summary>One delivery of a message to <see cref="IJobDispatcher"/>: its outcome, or the exception it threw.</summary>
public sealed record Delivery(ReceivedMessage Message, JobOutcome? Outcome, Exception? Error)
{
    public override string ToString() => $"{Message.Id} #{Message.DequeueCount}: {Outcome?.ToString() ?? Error?.GetType().Name}";
}

/// <summary>
/// What the Functions host does with a queue: receives visible messages, gives them to the dispatcher with their
/// delivery count, deletes them when it returns and delivers them again when it throws, up to
/// <see cref="MaxDequeueCount"/> deliveries; after that the message goes to <see cref="Poisoned"/>.
/// </summary>
public abstract class QueueDriver
{
    private readonly List<ReceivedMessage> poisoned = [];

    /// <summary>maxDequeueCount of host.json.</summary>
    public int MaxDequeueCount { get; set; } = 10;

    /// <summary>Messages the host gave up on after <see cref="MaxDequeueCount"/> failed deliveries.</summary>
    public IReadOnlyList<ReceivedMessage> Poisoned
    {
        get
        {
            lock (poisoned)
            {
                return [.. poisoned];
            }
        }
    }

    /// <summary>Receives the visible message sent first and hides it while it is processed; null when none is visible.</summary>
    public abstract Task<ReceivedMessage?> ReceiveAsync(string queue);

    /// <summary>Deletes a received message.</summary>
    public abstract Task DeleteAsync(ReceivedMessage message);

    /// <summary>Makes a received message visible again at once.</summary>
    public abstract Task ReleaseAsync(ReceivedMessage message);

    /// <summary>Messages in the queue, visible or not.</summary>
    public abstract Task<int> CountAsync(string queue);

    /// <summary>
    /// Waits until a message of the queue is visible: the fake advances the clock of the test to it, Azurite takes real
    /// time. False when the queue is empty.
    /// </summary>
    public abstract Task<bool> WaitForMessageAsync(string queue);

    /// <summary>Delivers the next visible message once, as the trigger does; null when none is visible.</summary>
    public async Task<Delivery?> DeliverNextAsync(IJobDispatcher dispatcher, string queue, CancellationToken cancellationToken = default)
    {
        var message = await ReceiveAsync(queue);
        if (message is null)
        {
            return null;
        }

        try
        {
            var outcome = await dispatcher.DispatchAsync(message.Text, message.DequeueCount, cancellationToken);
            await DeleteAsync(message);
            return new(message, outcome, null);
        }
        catch (Exception e) when (e is not NotImplementedException)
        {
            if (message.DequeueCount >= MaxDequeueCount)
            {
                lock (poisoned)
                {
                    poisoned.Add(message);
                }

                await DeleteAsync(message);
            }
            else
            {
                await ReleaseAsync(message);
            }

            return new(message, null, e);
        }
    }

    /// <summary>
    /// Delivers messages, also delayed ones and those delivered again, until the queue is empty. On the fake the clock
    /// of the test moves on to each delayed message.
    /// </summary>
    public async Task<IReadOnlyList<Delivery>> RunUntilIdleAsync(IJobDispatcher dispatcher, string queue, int maxDeliveries = 200)
    {
        var deliveries = new List<Delivery>();
        while (await WaitForMessageAsync(queue))
        {
            if (await DeliverNextAsync(dispatcher, queue) is { } delivery)
            {
                deliveries.Add(delivery);
                Assert.True(deliveries.Count <= maxDeliveries, $"More than {maxDeliveries} deliveries from queue {queue}; does a message come back forever? Last ones: {string.Join(", ", deliveries.TakeLast(10))}");
            }
        }

        return deliveries;
    }
}

/// <summary>The host on <see cref="FakeQueues"/>, with the clock of the test.</summary>
public sealed class FakeQueueDriver(FakeQueues queues, FakeTimeProvider time) : QueueDriver
{
    /// <summary>visibilityTimeout of a receive: a message that is being processed is hidden this long.</summary>
    public static TimeSpan VisibilityTimeout { get; } = TimeSpan.FromMinutes(1);

    public override Task<ReceivedMessage?> ReceiveAsync(string queue) =>
        Task.FromResult(queues.Receive(queue, VisibilityTimeout) is { } m ? new ReceivedMessage(queue, m.Id, m.Text, m.DequeueCount, m.Id) : null);

    public override Task DeleteAsync(ReceivedMessage message)
    {
        queues.Delete(message.Queue, message.Id);
        return Task.CompletedTask;
    }

    public override Task ReleaseAsync(ReceivedMessage message)
    {
        queues.Release(message.Queue, message.Id, TimeSpan.Zero);
        return Task.CompletedTask;
    }

    public override Task<int> CountAsync(string queue) => Task.FromResult(queues.Messages(queue).Count);

    public override Task<bool> WaitForMessageAsync(string queue)
    {
        if (queues.NextVisible(queue) is not { } next)
        {
            return Task.FromResult(false);
        }

        if (next > time.GetUtcNow())
        {
            time.Advance(next - time.GetUtcNow());
        }

        return Task.FromResult(true);
    }
}

/// <summary>The host on the queues of Azurite, Base64-encoded as the Functions trigger expects. Delays take real time.</summary>
public sealed class AzureQueueDriver(SeedStorageClients clients) : QueueDriver
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(30);

    public override async Task<ReceivedMessage?> ReceiveAsync(string queue)
    {
        var client = await clients.GetQueueAsync(queue);
        var message = (await client.ReceiveMessageAsync(TimeSpan.FromMinutes(1))).Value;
        return message is null ? null : new ReceivedMessage(queue, message.MessageId, message.Body.ToString(), message.DequeueCount, message.PopReceipt);
    }

    public override async Task DeleteAsync(ReceivedMessage message) =>
        await (await clients.GetQueueAsync(message.Queue)).DeleteMessageAsync(message.Id, message.Receipt);

    public override async Task ReleaseAsync(ReceivedMessage message) =>
        await (await clients.GetQueueAsync(message.Queue)).UpdateMessageAsync(message.Id, message.Receipt, visibilityTimeout: TimeSpan.Zero);

    public override async Task<int> CountAsync(string queue) =>
        (await (await clients.GetQueueAsync(queue)).GetPropertiesAsync()).Value.ApproximateMessagesCount;

    public override async Task<bool> WaitForMessageAsync(string queue)
    {
        var client = await clients.GetQueueAsync(queue);
        var deadline = DateTime.UtcNow + MaxWait;
        while (true)
        {
            if ((await client.PeekMessageAsync()).Value is not null)
            {
                return true;
            }

            if ((await client.GetPropertiesAsync()).Value.ApproximateMessagesCount == 0)
            {
                return false;
            }

            Assert.True(DateTime.UtcNow < deadline, $"Queue {queue} still holds invisible messages after {MaxWait.TotalSeconds} seconds of real time.");
            await Task.Delay(200);
        }
    }

    /// <summary>A client that does not decode, to see the messages as they are stored.</summary>
    public static QueueClient RawClient(string queue) => new(AzuriteEnvironment.ConnectionString, queue);
}
