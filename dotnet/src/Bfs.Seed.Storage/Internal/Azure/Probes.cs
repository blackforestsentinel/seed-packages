using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Azure.Storage.Blobs.Models;
using Bfs.Seed.Storage;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The requests of the health check (H-3). They use the service clients directly: the Get...Async methods of
/// <see cref="SeedStorageClients"/> create what is missing when the app runs locally, and a check must not.
/// </summary>
internal static class Probes
{
    /// <summary>A partition and a folder that are reserved for the library and hold nothing.</summary>
    private const string Reserved = "~health";

    private static readonly string[] KeysOnly = ["PartitionKey"];

    /// <summary>Reads: a query that finds no row. Writes: a delete of a row that does not exist.</summary>
    public static async Task TableAsync(SeedStorageClients clients, string table, bool write, CancellationToken cancellationToken)
    {
        var client = clients.Tables.GetTableClient(table);
        await foreach (var page in client.QueryAsync<TableEntity>($"PartitionKey eq '{Reserved}'", 1, KeysOnly, cancellationToken).AsPages().WithCancellation(cancellationToken))
        {
            _ = page;
            break;
        }

        if (!write)
            return;
        try
        {
            await client.DeleteEntityAsync(Reserved, Guid.NewGuid().ToString("N"), ETag.All, cancellationToken);
        }
        catch (RequestFailedException exception) when (exception.Status == 404 && exception.ErrorCode != TableErrorCode.TableNotFound)
        {
            // The answer of a service that may delete: there is no such row.
        }
    }

    /// <summary>Reads: a listing that finds no blob. Writes: a delete of a blob that does not exist.</summary>
    public static async Task ContainerAsync(SeedStorageClients clients, string container, bool write, CancellationToken cancellationToken)
    {
        var client = clients.Blobs.GetBlobContainerClient(container);
        await foreach (var page in client.GetBlobsAsync(BlobTraits.None, BlobStates.None, Reserved + "/", cancellationToken).AsPages(null, 1).WithCancellation(cancellationToken))
        {
            _ = page;
            break;
        }

        if (write)
            await client.GetBlobClient($"{Reserved}/{Guid.NewGuid():N}").DeleteIfExistsAsync(DeleteSnapshotsOption.None, cancellationToken: cancellationToken);
    }

    /// <summary>Reads the properties of the queue. Whether the identity may send cannot be asked without sending.</summary>
    public static async Task QueueAsync(SeedStorageClients clients, string queue, CancellationToken cancellationToken) =>
        await clients.Queues.GetQueueClient(queue).GetPropertiesAsync(cancellationToken);
}
