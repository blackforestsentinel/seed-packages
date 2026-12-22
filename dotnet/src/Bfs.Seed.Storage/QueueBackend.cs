using Bfs.Seed.Storage;
using Bfs.Seed.Storage.Internal;

namespace Bfs.Seed.Storage;

/// <summary>
/// The port to the queues of the storage account. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>
/// as <see cref="AzureQueueBackend"/> unless one is registered already. See SPEC J-1.
/// </summary>
public interface IQueueBackend
{
    /// <summary>Sends a text message and returns its id.</summary>
    /// <param name="queue">Queue name.</param>
    /// <param name="message">The text; a Functions queue trigger receives exactly this text.</param>
    /// <param name="delay">Invisible for this long first, at most 7 days; null: visible at once.</param>
    /// <param name="timeToLive">Dropped by the queue after this long; null: never.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<string> SendAsync(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive, CancellationToken cancellationToken = default);

    /// <summary>
    /// For <see cref="IStorageHealth"/>: completes if the queue exists and the identity can read its properties. Creates no queue
    /// and sends nothing. Throws what the service answers otherwise: a <see cref="Azure.RequestFailedException"/> with status 404
    /// if the queue does not exist, 401 or 403 if the identity may not. See SPEC H-3.
    /// </summary>
    /// <exception cref="NotSupportedException">this backend cannot check (the default)</exception>
    Task ProbeQueueAsync(string queue, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot probe queues.");
}

/// <summary><see cref="IQueueBackend"/> on the queues behind <see cref="SeedStorageClients"/>, Base64-encoded as the Functions trigger expects.</summary>
public sealed class AzureQueueBackend : IQueueBackend
{
    private readonly SeedStorageClients clients;

    /// <summary>Creates the backend.</summary>
    public AzureQueueBackend(SeedStorageClients clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        this.clients = clients;
    }

    /// <inheritdoc />
    public async Task<string> SendAsync(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(message);
        var client = await clients.GetQueueAsync(queue, cancellationToken);
        // The client of SeedStorageClients encodes Base64 itself, as the Functions trigger expects (J-1).
        var receipt = await client.SendMessageAsync(message, delay, timeToLive ?? NeverExpires, cancellationToken);
        return receipt.Value.MessageId;
    }

    /// <inheritdoc />
    public Task ProbeQueueAsync(string queue, CancellationToken cancellationToken = default) => Probes.QueueAsync(clients, queue, cancellationToken);

    /// <summary>A time to live of -1 seconds: the message never expires.</summary>
    private static readonly TimeSpan NeverExpires = TimeSpan.FromSeconds(-1);
}
