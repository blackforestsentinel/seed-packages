using Bfs.Seed.Storage.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// The shipped <see cref="InMemoryStorage"/> of Bfs.Seed.Storage.Testing as an environment of the library's tests.
/// It has no <see cref="FakeConnection"/>: tests take the path they take on Azurite, so every suite that runs on Azurite
/// can run on it unchanged.
/// </summary>
public sealed class InMemoryEnvironment : StorageEnvironment
{
    public InMemoryEnvironment(InMemoryPaging? paging = null)
    {
        Storage = new InMemoryStorage(Time, paging);
        QueueHost = new InMemoryQueueDriver(Storage);
    }

    public InMemoryStorage Storage { get; }

    /// <summary>The connections made so far, for their faults.</summary>
    public List<InMemoryConnection> Connections { get; } = [];

    public override QueueDriver QueueHost { get; }

    public override FakeTimeProvider Time { get; } = new TestClock(new DateTimeOffset(2026, 1, 15, 12, 0, 0, TimeSpan.Zero));

    public override StorageConnection Connect()
    {
        var connection = Storage.Connect();
        Connections.Add(connection);
        return new(new TrackedBackend(connection.Tables, Activity), connection.Files, null, new TrackedQueueBackend(connection.Queues, Activity));
    }

    public override Task<LinkResponse> GetLinkAsync(Uri link) => Task.FromResult(Convert(Storage.GetLink(link)));

    public override async Task<LinkResponse> PutLinkAsync(Uri link, IReadOnlyDictionary<string, string> headers, byte[] content) =>
        Convert(await Storage.PutLinkAsync(link, headers, content));

    public override ValueTask DisposeAsync()
    {
        Storage.Dispose();
        return ValueTask.CompletedTask;
    }

    private static LinkResponse Convert(Testing.LinkResponse response) => new(response.Status, response.Body, response.ContentType, response.ContentDisposition);
}

/// <summary>The queue host of the tests on the queues of an <see cref="InMemoryStorage"/>, with its clock.</summary>
public sealed class InMemoryQueueDriver(InMemoryStorage storage) : QueueDriver
{
    public override Task<ReceivedMessage?> ReceiveAsync(string queue) =>
        Task.FromResult(storage.Receive(queue, TimeSpan.FromMinutes(1)) is { } m ? new ReceivedMessage(queue, m.Id, m.Text, m.DequeueCount, m.Id) : null);

    public override Task DeleteAsync(ReceivedMessage message)
    {
        storage.DeleteMessage(message.Queue, message.Id);
        return Task.CompletedTask;
    }

    public override Task ReleaseAsync(ReceivedMessage message)
    {
        storage.ReleaseMessage(message.Queue, message.Id, TimeSpan.Zero);
        return Task.CompletedTask;
    }

    public override Task<int> CountAsync(string queue) => Task.FromResult(storage.Messages(queue).Count);

    public override Task<bool> WaitForMessageAsync(string queue)
    {
        if (storage.NextVisible(queue) is not { } next)
        {
            return Task.FromResult(false);
        }

        var now = storage.Clock.GetUtcNow();
        if (next > now)
        {
            storage.Clock.Advance(next - now);
        }

        return Task.FromResult(true);
    }
}
