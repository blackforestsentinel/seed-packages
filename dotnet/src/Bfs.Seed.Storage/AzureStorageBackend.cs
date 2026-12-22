using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs.Models;
using Bfs.Seed.Storage;
using Bfs.Seed.Storage.Internal;

namespace Bfs.Seed.Storage;

/// <summary><see cref="IStorageBackend"/> on the storage account behind <see cref="SeedStorageClients"/>.</summary>
public sealed class AzureStorageBackend : IStorageBackend
{
    private readonly SeedStorageClients clients;

    /// <summary>Creates the backend.</summary>
    public AzureStorageBackend(SeedStorageClients clients)
    {
        ArgumentNullException.ThrowIfNull(clients);
        this.clients = clients;
    }

    /// <inheritdoc />
    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
        GetAsync(table, partitionKey, rowKey, null, cancellationToken);

    /// <inheritdoc />
    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        QueryAsync(table, filter, null, maxRows, continuation, cancellationToken);

    /// <summary>Sends the columns as <c>$select</c>, with the keys (SPEC B-9).</summary>
    /// <inheritdoc />
    public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return GetAsync(table, partitionKey, rowKey, TableEntities.Select(columns), cancellationToken);
    }

    /// <summary>Sends the columns as <c>$select</c>, with the keys (SPEC B-9).</summary>
    /// <inheritdoc />
    public Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return QueryAsync(table, filter, TableEntities.Select(columns), maxRows, continuation, cancellationToken);
    }

    private async Task<TableRow?> GetAsync(string table, string partitionKey, string rowKey, IEnumerable<string>? select, CancellationToken cancellationToken)
    {
        var client = await clients.GetTableAsync(table, cancellationToken);
        var response = await client.GetEntityIfExistsAsync<TableEntity>(partitionKey, rowKey, select, cancellationToken);
        return response.HasValue ? TableEntities.ToRow(response.Value!) : null;
    }

    private async Task<RowPage> QueryAsync(
        string table, TableFilter? filter, IEnumerable<string>? select, int maxRows, string? continuation, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRows, 1000);
        var client = await clients.GetTableAsync(table, cancellationToken);
        var pages = client.QueryAsync<TableEntity>(filter is null ? null : ODataFilter.Render(filter), maxRows, select, cancellationToken)
            .AsPages(continuation, maxRows);
        await foreach (var page in pages.WithCancellation(cancellationToken))
            return new RowPage([.. page.Values.Select(TableEntities.ToRow)], string.IsNullOrEmpty(page.ContinuationToken) ? null : page.ContinuationToken);
        return new RowPage([], null);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operations);
        TableEntities.CheckBatch(operations);
        var client = await clients.GetTableAsync(table, cancellationToken);
        try
        {
            var response = await client.SubmitTransactionAsync(operations.Select(TableEntities.ToAction), cancellationToken);
            return [.. response.Value.Select((r, i) => operations[i].Kind == RowOperationKind.Delete ? default : r.Headers.ETag ?? default)];
        }
        catch (RequestFailedException exception) when (TableEntities.FindRejected(exception, operations.Count) is { } index)
        {
            throw new RowOperationException(exception.Status, index, exception);
        }
    }

    /// <inheritdoc />
    public async Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default)
    {
        var client = await clients.GetContainerAsync(container, cancellationToken);
        await client.GetBlobClient(name).UploadAsync(content, overwrite: true, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default)
    {
        var client = await clients.GetContainerAsync(container, cancellationToken);
        try
        {
            return (await client.GetBlobClient(name).DownloadContentAsync(cancellationToken)).Value.Content;
        }
        catch (RequestFailedException exception) when (exception.ErrorCode == BlobErrorCode.BlobNotFound)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default)
    {
        var client = await clients.GetContainerAsync(container, cancellationToken);
        return await client.GetBlobClient(name).DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) =>
        Probes.TableAsync(clients, table, write, cancellationToken);

    /// <inheritdoc />
    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        Probes.ContainerAsync(clients, container, write, cancellationToken);
}
