using Azure;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Passes the calls of an app instance to tables and small blobs through a <see cref="FakeConnection"/>, so that a test can
/// log them, run something at a call and let the process die there on any backend, also on Azurite.
/// </summary>
public sealed class HookedBackend(IStorageBackend inner, FakeConnection connection) : IStorageBackend
{
    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
        connection.RunAsync(new BackendCall { Kind = CallKind.Get, Target = table, PartitionKey = partitionKey, Name = rowKey }, () => inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken), cancellationToken);

    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        connection.RunAsync(new BackendCall { Kind = CallKind.Query, Target = table, MaxRows = maxRows }, () => inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken), cancellationToken);

    public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        connection.RunAsync(
            new BackendCall { Kind = CallKind.Get, Target = table, PartitionKey = partitionKey, Name = rowKey, Columns = columns },
            () => inner.GetColumnsAsync(table, partitionKey, rowKey, columns, cancellationToken), cancellationToken);

    public Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        connection.RunAsync(
            new BackendCall { Kind = CallKind.Query, Target = table, Columns = columns, MaxRows = maxRows },
            () => inner.QueryColumnsAsync(table, filter, columns, maxRows, continuation, cancellationToken), cancellationToken);

    public Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
    {
        RowOperation[] copy = [.. operations];
        var call = new BackendCall { Kind = CallKind.Execute, Target = table, PartitionKey = copy.FirstOrDefault()?.PartitionKey ?? "", Operations = copy };
        return connection.RunAsync(call, () => inner.ExecuteAsync(table, copy, cancellationToken), cancellationToken);
    }

    public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
        connection.RunAsync(new BackendCall { Kind = CallKind.WriteBlob, Target = container, Name = name }, async () =>
        {
            await inner.WriteBlobAsync(container, name, content, cancellationToken);
            return true;
        }, cancellationToken);

    public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        connection.RunAsync(new BackendCall { Kind = CallKind.ReadBlob, Target = container, Name = name }, () => inner.ReadBlobAsync(container, name, cancellationToken), cancellationToken);

    public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        connection.RunAsync(new BackendCall { Kind = CallKind.DeleteBlob, Target = container, Name = name }, () => inner.DeleteBlobAsync(container, name, cancellationToken), cancellationToken);
}
