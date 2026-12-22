using Azure;

namespace Bfs.Seed.Storage.Internal;

internal sealed class Partition<T>(StorageCore core, StoreModel model, string partitionKey) : IPartition<T> where T : class
{
    private const int ParallelReads = 16;

    public async Task<Stored<T>?> GetAsync(Key key, CancellationToken cancellationToken = default)
    {
        var rowKey = model.RowKeyOf(key);
        cancellationToken.ThrowIfCancellationRequested();
        var record = await core.Units.ReadAsync(model.Table, partitionKey, () => core.Mapper.GetAsync(model, partitionKey, rowKey, cancellationToken), cancellationToken);
        return record is not null && model.IsLive(record.Row, core.Now) ? record.ToStored<T>(model) : null;
    }

    public async Task<IReadOnlyList<Stored<T>>> GetManyAsync(IEnumerable<Key> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var rowKeys = keys.Select(model.RowKeyOf).Distinct(StringComparer.Ordinal).ToList();
        cancellationToken.ThrowIfCancellationRequested();
        return await core.Units.ReadAsync<IReadOnlyList<Stored<T>>>(model.Table, partitionKey, async () =>
        {
            var result = new List<Stored<T>>();
            foreach (var chunk in rowKeys.Chunk(ParallelReads))
            {
                var records = await Task.WhenAll(chunk.Select(rowKey => core.Mapper.GetAsync(model, partitionKey, rowKey, cancellationToken)));
                result.AddRange(records.OfType<LoadedRecord>().Where(r => model.IsLive(r.Row, core.Now)).Select(r => r.ToStored<T>(model)));
            }

            return result;
        }, cancellationToken);
    }

    public async Task<Stored<T>?> ModifyAsync(Key key, Func<T, T?> change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        var rowKey = model.RowKeyOf(key);
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await core.Units.ReadAsync(model.Table, partitionKey, () => core.Mapper.GetAsync(model, partitionKey, rowKey, cancellationToken), cancellationToken) is not { } read)
                return null;
            if (!model.IsLive(read.Row, core.Now))
            {
                // E-3: as absent; like every write that meets an expired record, it removes it.
                await ExpiryRows.PurgeAsync(core, new RecordId(model, partitionKey, rowKey), read.Row.ETag, cancellationToken);
                return null;
            }

            // The callback may change lists inside the record, so the old state needs values of its own.
            var known = await core.Mapper.LoadAsync(model, read.Row, model.IsDependency, cancellationToken);
            if (known is null)
                return null;

            ConcurrencyException? conflict = null;
            if (known.Row.ETag == read.Row.ETag)
            {
                if (change((T)model.Create(read.Values)) is not { } changed)
                    return (await core.Mapper.LoadAsync(model, read.Row, null, cancellationToken))?.ToStored<T>(model);

                var values = model.GetValues(changed);
                CheckKeys(values, rowKey);
                try
                {
                    var result = await core.Writes.CommitAsync(WriteRequest.Modify(core, model, values, known), cancellationToken);
                    return new Stored<T>(changed, result.ETag) { AddedAt = result.AddedAt };
                }
                catch (ConcurrencyException exception) when (exception.Deleted)
                {
                    return null;
                }
                catch (ConcurrencyException exception)
                {
                    conflict = exception;
                }
            }

            if (attempt == WritePipeline.MaxAttempts)
                throw conflict ?? new ConcurrencyException(model.Table, partitionKey, rowKey, deleted: false);
        }
    }

    public async Task<bool> DeleteAsync(Key key, ETag? etag = null, CancellationToken cancellationToken = default)
    {
        var expected = etag is { } given ? ETags.Expected(given) : null;
        var request = WriteRequest.Delete(model, partitionKey, model.RowKeyOf(key), expected, missingIsFine: true);
        return (await core.Writes.CommitAsync(request, cancellationToken)).Existed;
    }

    public async Task<Stored<T>?> FindByUniqueAsync(string indexName, object value, CancellationToken cancellationToken = default)
    {
        var index = UniqueLookup.Require(model, indexName, IndexKind.UniqueInPartition, IndexKind.UniqueInTable);
        var record = await core.Units.ReadAsync(
            model.Table, partitionKey, () => UniqueLookup.FindAsync(core, model, index, value, partitionKey, cancellationToken), cancellationToken);
        return record?.ToStored<T>(model);
    }

    public Task<Page<T>> LatestAsync(int count, string? cursor = null, CancellationToken cancellationToken = default) =>
        Query().NewestFirst().PageAsync(count, cursor, cancellationToken);

    public IStoreQuery<T> Query() => new StoreQuery<T>(core, new QueryDefinition(model, partitionKey));

    public IUnitOfWork BeginUnitOfWork() => new UnitOfWork(core, model.Table, partitionKey);

    private void CheckKeys(object?[] values, string rowKey)
    {
        bool isSame;
        try
        {
            isSame = model.RowKeyOf(values) == rowKey && model.PartitionKeyOf(values) == partitionKey;
        }
        catch (ArgumentException)
        {
            isSame = false;
        }

        if (!isSame)
            throw new InvalidOperationException($"ModifyAsync cannot change the key or partition of {model.Table}({partitionKey}, {rowKey}).");
    }
}
