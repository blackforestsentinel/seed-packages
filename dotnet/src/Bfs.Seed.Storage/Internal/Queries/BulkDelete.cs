namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// <see cref="IStoreQuery{T}.DeleteAllAsync"/> (Q-23 to Q-25): reads up to <see cref="ChunkSize"/> matches, deletes them in
/// batches of one partition through the write pipeline, which removes everything that belongs to a record, then reads on behind
/// the last one. Each delete expects the ETag it read; a record changed meanwhile is read again and deleted if it still matches.
/// </summary>
internal sealed class BulkDelete(StorageCore core, QueryPlanner plan)
{
    /// <summary>Matches held at once.</summary>
    public const int ChunkSize = 100;

    private const int Attempts = 5;

    private readonly StoreModel model = plan.Model;

    public async Task<DeleteAllResult> RunAsync(DeleteAllOptions? options, CancellationToken cancellationToken)
    {
        if (options?.MaxRecords is < 1)
            throw new ArgumentOutOfRangeException(nameof(options), options.MaxRecords, "MaxRecords is at least 1.");
        var executor = new QueryExecutor(core, plan);
        var after = options?.Cursor is { } cursor ? Cursor.Decode(plan, cursor, executor.PositionLength) : null;
        var max = options?.MaxRecords ?? int.MaxValue;
        cancellationToken.ThrowIfCancellationRequested();

        var deleted = 0;
        var processed = 0;
        while (true)
        {
            var take = Math.Min(ChunkSize, max - processed);
            var chunk = new List<Match>(take);
            await foreach (var match in executor.RunAsync(after, take, cancellationToken))
            {
                chunk.Add(match);
                if (chunk.Count == take)
                    break;
            }

            // Q-31: the scan budget ended before the chunk was full. All matches up to the last record examined are in the chunk.
            var stopped = chunk.Count < take && executor.BudgetEnded ? executor.StoppedAt ?? after : null;
            if (chunk.Count == 0)
                return new DeleteAllResult(deleted, stopped is null ? null : Cursor.Encode(plan, stopped));

            // Runs of one partition in query order, so that the cursor after a batch has nothing undone before it.
            for (var start = 0; start < chunk.Count;)
            {
                var partitionKey = chunk[start].Record.Row.PartitionKey;
                var end = start;
                while (end < chunk.Count && chunk[end].Record.Row.PartitionKey == partitionKey)
                    end++;
                await DeletePartitionAsync(partitionKey, chunk.GetRange(start, end - start), Report, cancellationToken);
                start = end;
            }

            processed += chunk.Count;
            if (stopped is not null)
                return new DeleteAllResult(deleted, Cursor.Encode(plan, stopped));
            after = chunk[^1].Position;
            if (chunk.Count < take)
                return new DeleteAllResult(deleted, null);
            if (processed >= max)
                return new DeleteAllResult(deleted, Cursor.Encode(plan, after));
        }

        void Report(int count, Position last)
        {
            deleted += count;
            options?.Progress?.Report(new DeleteAllResult(deleted, Cursor.Encode(plan, last)));
        }
    }

    /// <summary>
    /// Records per batch: each brings its index rows and newest-first rows; a batch that is too large is halved. In a table with
    /// large units of work a batch keeps two operations free for gate and journal (U-9), so that it never has to commit as a large unit
    /// when its records fit into one normal batch.
    /// </summary>
    private int BatchSize => Math.Max(1, (RowSize.MaxOperations - (core.Registry.UsesLargeUnits(model.Table) ? LargeUnits.ReservedOperations : 0)) / (1 + model.Indexes.Count + (model.Newest is null ? 0 : 1) + (model.NewestAcrossPartitions is null ? 0 : 1)));

    private async Task DeletePartitionAsync(string partitionKey, List<Match> matches, Action<int, Position> report, CancellationToken cancellationToken)
    {
        var size = BatchSize;
        for (var start = 0; start < matches.Count;)
        {
            var batch = matches.GetRange(start, Math.Min(size, matches.Count - start));
            var deleted = 0;
            try
            {
                var requests = batch.Select(m => Request(partitionKey, m.Record)).ToList();
                var results = await core.Writes.CommitAsync(model.Table, partitionKey, requests, isUnitOfWork: true, cancellationToken);
                deleted = results.Count(r => r.Existed);
            }
            catch (UnitOfWorkTooLargeException) when (batch.Count > 1)
            {
                size = Math.Max(1, batch.Count / 2);
                continue;
            }
            catch (ConcurrencyException)
            {
                // Q-25: one of them has changed; each is decided on its own now.
                foreach (var match in batch)
                {
                    if (await DeleteOneAsync(partitionKey, match.Record.Row.RowKey, cancellationToken))
                        deleted++;
                }
            }

            start += batch.Count;
            report(deleted, batch[^1].Position);
        }
    }

    /// <summary>Deletes the record as it is now if it still matches; false if it is gone or no longer matches.</summary>
    private async Task<bool> DeleteOneAsync(string partitionKey, string rowKey, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            if (await core.Backend.GetRowAsync(model.Table, partitionKey, rowKey, cancellationToken) is not { } row
                || await core.Mapper.LoadAsync(model, row, null, cancellationToken) is not { } record)
                return false;
            var value = model.Create(record.Values);
            if (!plan.Conditions.All(c => c.Matches(value)))
                return false;
            try
            {
                var results = await core.Writes.CommitAsync(model.Table, partitionKey, [Request(partitionKey, record)], isUnitOfWork: true, cancellationToken);
                return results[0].Existed;
            }
            catch (ConcurrencyException) when (attempt < Attempts)
            {
                // Changed again: read it once more.
            }
        }
    }

    private WriteRequest Request(string partitionKey, LoadedRecord record) =>
        WriteRequest.Delete(model, partitionKey, record.Row.RowKey, ETags.Expected(record.Row.ETag), missingIsFine: true, record);
}
