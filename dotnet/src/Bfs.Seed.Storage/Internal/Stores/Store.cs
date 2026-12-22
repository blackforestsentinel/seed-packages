using Azure;

namespace Bfs.Seed.Storage.Internal;

internal sealed class Store<T> : IStore<T> where T : class
{
    private readonly StorageCore core;
    private readonly StoreModel model;

    public Store(StorageCore core)
    {
        this.core = core;
        model = core.Require(typeof(T));
    }

    public string TableName => model.Table;

    public IPartition<T> In(Key partition) => new Partition<T>(core, model, model.PartitionKeyOf(partition));

    public Task<Stored<T>> AddAsync(T value, CancellationToken cancellationToken = default) =>
        WriteAsync(WriteKind.Add, value, null, cancellationToken);

    public async Task<Stored<T>> ReplaceAsync(T value, ETag etag, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(value);
        return await WriteAsync(WriteKind.Replace, value, ETags.Expected(etag), cancellationToken);
    }

    public Task<Stored<T>> UpsertAsync(T value, CancellationToken cancellationToken = default) =>
        WriteAsync(WriteKind.Upsert, value, null, cancellationToken);

    public async Task<Stored<T>?> FindByUniqueAsync(string indexName, object value, CancellationToken cancellationToken = default)
    {
        var index = UniqueLookup.Require(model, indexName, IndexKind.UniqueInTable);
        return (await UniqueLookup.FindAsync(core, model, index, value, null, cancellationToken))?.ToStored<T>(model);
    }

    public Task<Page<T>> LatestAsync(int count, string? cursor = null, CancellationToken cancellationToken = default) =>
        QueryAllPartitions().NewestFirst().PageAsync(count, cursor, cancellationToken);

    public IStoreQuery<T> QueryAllPartitions() => new StoreQuery<T>(core, new QueryDefinition(model, null));

    private async Task<Stored<T>> WriteAsync(WriteKind kind, T value, ETag? expected, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        cancellationToken.ThrowIfCancellationRequested();
        var result = await core.Writes.CommitAsync(WriteRequest.Put(core, model, kind, value, expected), cancellationToken);
        return new Stored<T>(value, result.ETag) { AddedAt = result.AddedAt };
    }
}

internal static class ETags
{
    /// <summary>The ETag a record must have; null for <see cref="ETag.All"/>.</summary>
    public static ETag? Expected(ETag etag)
    {
        if (etag == default)
            throw new ArgumentException("The ETag is empty. Pass the one of the record as read, or ETag.All.", nameof(etag));
        return etag == ETag.All ? null : etag;
    }
}

internal static class LoadedRecordExtensions
{
    public static Stored<T> ToStored<T>(this LoadedRecord record, StoreModel model) where T : class =>
        new((T)model.Create(record.Values), record.Row.ETag) { AddedAt = model.Newest is null ? null : record.AddedAt };
}
