using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// One attempt to commit a batch. The order is what makes it safe to die at any point:
/// <list type="number">
/// <item>Read the records and check everything that can be checked without writing.</item>
/// <item>Claim global unique values and files, write blobs and the rows of N-7. None of this is visible through a store;
/// claims run out, listed records that do not exist are skipped, and the cleanup settles files by looking at the record.</item>
/// <item>Commit records and index rows in one batch.</item>
/// <item>Settle: compare everything from step 2, and whatever the old record used, with the record as it is now. What it
/// uses stays, the rest goes. The same code runs after a success, a rejection and a lost answer; only the source of
/// "as it is now" differs.</item>
/// </list>
/// </summary>
internal sealed class WriteAttempt(
    StorageCore core, string table, string partitionKey, IReadOnlyList<WriteRequest> requests, string token, bool isUnitOfWork, Outbox? outbox = null)
{
    private const int ParallelReads = 16;

    private readonly List<RecordWrite> writes = [.. requests.Select(r => new RecordWrite(r))];

    /// <summary>Read index rows before changing them instead of relying on the record.</summary>
    public bool ChecksIndexRows { get; init; }

    /// <summary>Write unconditionally where that is allowed.</summary>
    public bool IsLast { get; init; }

    /// <summary>An expired record has been purged (E-3): what the caller has read of it is no longer there.</summary>
    public bool ReadsAgain { get; init; }

    /// <summary>How the batch proves that no large unit of work is under way in the partition (U-16).</summary>
    public GateMode Gate { get; init; }

    /// <summary>Set for a large unit of work: the partition is locked, so everything is checked by reading and then written through the journal.</summary>
    public UnitLock? Large { get; init; }

    /// <summary>The batch was rejected at the gate; nothing was written and the attempt does not count.</summary>
    public bool GateWasClosed { get; private set; }

    /// <summary>Set if the attempt lost and can be repeated.</summary>
    public WriteConflict? Conflict { get; private set; }

    /// <summary>The batch failed at an index row although the record was unchanged: the record is older than the index.</summary>
    public bool IndexRowsWereWrong { get; private set; }

    /// <summary>The results in the order of the requests; null after a conflict that allows another attempt.</summary>
    public async Task<IReadOnlyList<WriteResult>?> RunAsync(CancellationToken cancellationToken)
    {
        if (Large is null)
        {
            foreach (var write in writes)
                await ReadCurrentAsync(write, cancellationToken);
        }
        else
        {
            foreach (var chunk in writes.Chunk(ParallelReads))
                await Task.WhenAll(chunk.Select(write => ReadCurrentAsync(write, cancellationToken)));
        }

        CheckFilesAreDistinct();

        // In the order of the calls (N-2).
        foreach (var write in writes)
        {
            // N-11: from the property, if there is one; a move gets a row of N-7 of its own, like a creation (N-13).
            write.AddedAt = write.Model.Newest is null ? null
                : write.Model.AddedAtProperty is not null && write.Request.Values is { } values ? write.Model.AddedAtOf(values)
                : write.Creates ? core.Clock.Next() : write.Current?.AddedAt;
            write.Creation = !write.Model.TracksCreation ? null
                : write.Creates || write.Moves ? token
                : write.Current is { } current ? RecordMapper.Creation(current.Row) : null;
            write.Expires = write.Model.Expiry is { } expiry && write.Request.Values is { } written ? expiry.Compute(write.Model, written, core.Now) : null;
        }

        Batch batch;
        try
        {
            var plan = await PlanAsync(cancellationToken);
            batch = BuildBatch(plan);
            if (Large is not null)
                await core.Units.KeepAsync(Large, cancellationToken);
            await PrepareAsync(cancellationToken);
            if (await ListNewRecordsAsync(cancellationToken))
                batch = BuildBatch(await PlanAsync(cancellationToken));
            await ListExpiriesAsync(cancellationToken);
            await RenewClaimsAsync(cancellationToken);
            if (Large is not null)
                await core.Units.KeepAsync(Large, cancellationToken);

            // J-9: check messages right before the batch; if they cannot be sent, nothing is committed.
            if (outbox is not null)
                await outbox.BeforeBatchAsync(cancellationToken);
        }
        catch (UniqueConstraintException exception)
        {
            await SettleAllAsync(certainlyFailed: true);
            if (await FindDuplicateAsync(exception) is { } duplicate)
                throw duplicate;
            if (await FindExpiredHolderAsync(exception) is { } expired)
                throw expired;
            throw;
        }
        catch
        {
            await SettleAllAsync(certainlyFailed: true);
            throw;
        }

        if (batch.Operations.Count == 0)
            return [.. writes.Select(_ => new WriteResult(false, default, null))];

        if (Large is not null)
            return await CommitLargeAsync(batch, cancellationToken);

        // The gate comes first, so that a batch that meets a large unit of work fails there and not at one of its rows.
        var gate = LargeUnits.GateOperations(partitionKey, Gate);
        IReadOnlyList<ETag> etags;
        try
        {
            etags = await core.Backend.ExecuteAsync(table, gate.Count == 0 ? batch.Operations : [.. gate, .. batch.Operations], cancellationToken);
            if (gate.Count > 0)
                etags = [.. etags.Skip(gate.Count)];
        }
        catch (RowOperationException exception) when (exception.FailedIndex >= 0 && exception.FailedIndex < gate.Count)
        {
            await SettleAllAsync(certainlyFailed: true);
            GateWasClosed = true;
            return null;
        }
        catch (RowOperationException exception) when (exception.FailedIndex >= gate.Count && exception.FailedIndex - gate.Count < batch.Sources.Count)
        {
            await SettleAllAsync(certainlyFailed: true);
            var failed = exception.FailedIndex - gate.Count;
            return await ExplainRejectionAsync(batch.Sources[failed], batch.Operations[failed], exception);
        }
        catch (Exception exception)
        {
            await SettleAllAsync(certainlyFailed: exception is RowOperationException);
            throw;
        }

        var results = new List<WriteResult>();
        foreach (var write in writes)
        {
            var index = batch.Sources.FindIndex(s => s.Write == write && s.Index is null);
            if (index < 0)
            {
                results.Add(new WriteResult(false, default, null));
                continue;
            }

            var isDelete = write.Request.Kind == WriteKind.Delete;
            results.Add(new WriteResult(true, isDelete ? default : etags[index], write.AddedAt));
            if (write.HasTraces || write.Current is not null)
            {
                var written = isDelete
                    ? null
                    : new LoadedRecord(new TableRow(partitionKey, write.Request.RowKey, etags[index], write.Draft!.Columns), write.Request.Values!);
                await SettleAsync(write, written, certainlyFailed: false, succeeded: true);
            }
        }

        return results;
    }

    private async Task ReadCurrentAsync(RecordWrite write, CancellationToken cancellationToken)
    {
        var request = write.Request;
        var model = request.Model;
        if (request.Kind == WriteKind.Add)
        {
            write.NewFiles = core.FileTracker.FilesOf(model, request.Values!);

            // U-10: the journal is applied unconditionally, so a taken key has to show now. An expired record goes first (E-3).
            if (Large is not null && await core.Backend.GetRowAsync(table, partitionKey, request.RowKey, cancellationToken) is { } taken)
            {
                throw model.IsLive(taken, core.Now)
                    ? new DuplicateKeyException(table, partitionKey, request.RowKey)
                    : new ExpiredRecordException(request.Id, taken.ETag);
            }

            return;
        }

        // In a unit of work a missing record would make the whole batch fail, so a delete has to look. So does a write that
        // has to treat an expired record as absent (E-3).
        if (Large is null && !model.HasDependents && !model.CanOverflow && model.Expiry is null && !(isUnitOfWork && request is { Kind: WriteKind.Delete, MissingIsFine: true }))
        {
            write.IsBlind = true;
            return;
        }

        // U-10: a large unit applies its operations unconditionally, so what it checks them against is read inside the lock.
        // A record the caller has read before (Q-25) may have changed since, by a unit that this one had to complete first.
        write.Current = ReadsAgain || Large is not null ? null : request.Known;
        if (write.Current is null && await core.Backend.GetRowAsync(table, partitionKey, request.RowKey, cancellationToken) is { } row)
            write.Current = await core.Mapper.LoadAsync(model, row, model.IsDependency, cancellationToken);
        if (write.Current is { } current && !request.IgnoresExpiry && !model.IsLive(current.Row, core.Now))
            throw new ExpiredRecordException(request.Id, current.Row.ETag);

        if (write.Current is null)
        {
            if (request.Kind == WriteKind.Delete && request.MissingIsFine)
                write.IsNoOp = true;
            else if (request.Kind != WriteKind.Upsert)
                throw Concurrency(write, deleted: true);
        }
        else
        {
            if (request.Expected is { } expected && expected != write.Current.Row.ETag)
                throw Concurrency(write, deleted: false);
            write.OldFiles = core.FileTracker.FilesOf(model, write.Current.Values);
        }

        if (request.Values is not null)
            write.NewFiles = core.FileTracker.FilesOf(model, request.Values);
    }

    private void CheckFilesAreDistinct()
    {
        var owners = new Dictionary<FileId, RecordWrite>();
        foreach (var write in writes)
        {
            foreach (var file in write.OldFiles.Union(write.NewFiles))
            {
                if (!owners.TryAdd(file, write))
                    throw new FileInUseException(file.Name);
            }
        }
    }

    private async Task<IndexPlan> PlanAsync(CancellationToken cancellationToken)
    {
        var plan = IndexPlan.Create(writes);
        await plan.CheckRowsAsync(core, table, partitionKey, ChecksIndexRows || Large is not null, cancellationToken);
        return plan;
    }

    private Batch BuildBatch(IndexPlan plan)
    {
        var batch = new Batch();
        foreach (var write in writes.Where(w => !w.IsNoOp))
        {
            if (write.Request.Kind != WriteKind.Delete)
            {
                write.Draft ??= new RecordDraft(write.Model, partitionKey, write.Request.RowKey, new Dictionary<string, object>(write.Request.Columns!));
                write.Draft.SetCreation(write.AddedAt, write.Creation, write.Expires);
            }

            batch.Add(RecordOperation(write), write, null);
        }

        // Behind the records, so that a taken key is reported before a taken value (I-7).
        foreach (var (operation, write, index) in plan.Operations(partitionKey))
            batch.Add(operation, write, index);

        // J-8: outbox rows come last and belong to no write, so they have no source.
        if (outbox is not null)
            batch.Operations.AddRange(outbox.Operations);

        if (Large is not null)
        {
            CheckFitsJournal(batch);
            return batch;
        }

        // U-9: gate and journal take two operations of every batch of a table with large units of work.
        if (batch.Operations.Count > RowSize.MaxOperations - (Gate == GateMode.None ? 0 : LargeUnits.ReservedOperations))
            throw new UnitOfWorkTooLargeException(batch.Operations.Count);
        FitIntoBatch(batch);
        return batch;
    }

    /// <summary>U-12.</summary>
    private static void CheckFitsJournal(Batch batch)
    {
        var count = batch.Operations.Count;
        if (count > LargeUnits.MaxOperations)
            throw new UnitOfWorkTooLargeException(count, $"The unit of work needs {count} row operations; a large unit of work holds {LargeUnits.MaxOperations}.");
        var size = batch.Operations.Sum(RowSize.OfOperation);
        if (size > LargeUnits.MaxJournalBytes)
            throw new UnitOfWorkTooLargeException(count, $"The unit of work takes about {size} bytes; a large unit of work holds {LargeUnits.MaxJournalBytes}.");
    }

    /// <summary>
    /// The batches of a large unit of work. A record and its index rows stay in one batch (I-1) where that is possible; all
    /// operations are unconditional, because everything was checked while the partition is locked.
    /// </summary>
    private static List<List<RowOperation>> Chunks(Batch batch)
    {
        var groups = new List<List<RowOperation>>();
        var byWrite = new Dictionary<RecordWrite, List<RowOperation>>();
        for (var i = 0; i < batch.Operations.Count; i++)
        {
            var operation = batch.Operations[i];
            var unconditional = operation.Kind == RowOperationKind.Delete
                ? operation with { IfMatch = ETag.All }
                : new RowOperation(RowOperationKind.Upsert, operation.PartitionKey, operation.RowKey, operation.Columns);
            List<RowOperation>? group = null;
            if (i < batch.Sources.Count && !byWrite.TryGetValue(batch.Sources[i].Write, out group))
                byWrite.Add(batch.Sources[i].Write, group = []);
            if (group is null || group.Count == 0)
                groups.Add(group ??= []);
            group.Add(unconditional);
        }

        const long MaxSize = RowSize.MaxBatch - 10_000;
        var chunks = new List<List<RowOperation>>();
        var current = new List<RowOperation>();
        long size = 0;
        foreach (var group in groups)
        {
            var groupSize = group.Sum(RowSize.OfOperation);
            var fitsAlone = group.Count <= LargeUnits.ChunkOperations && groupSize <= MaxSize;
            if (fitsAlone && (current.Count + group.Count > LargeUnits.ChunkOperations || size + groupSize > MaxSize))
                Close();
            foreach (var operation in group)
            {
                var operationSize = RowSize.OfOperation(operation);
                if (current.Count > 0 && (current.Count == LargeUnits.ChunkOperations || size + operationSize > MaxSize))
                    Close();
                current.Add(operation);
                size += operationSize;
            }
        }

        Close();
        return chunks;

        void Close()
        {
            if (current.Count == 0)
                return;
            chunks.Add(current);
            current = [];
            size = 0;
        }
    }

    /// <summary>Commits through the journal. Afterwards the unit is applied completely, or the exception tells that it is not known.</summary>
    private async Task<IReadOnlyList<WriteResult>> CommitLargeAsync(Batch batch, CancellationToken cancellationToken)
    {
        try
        {
            await core.Units.CommitAsync(Large!, Chunks(batch), cancellationToken);
        }
        catch (Exception) when (Large!.Outcome == UnitOutcome.NotCommitted)
        {
            await SettleAllAsync(certainlyFailed: true);
            throw;
        }

        // Any other exception passes through without settling: the unit is or may be committed, and whoever completes it
        // needs the claims, blobs and files in place (B-8). Claims then run out and the cleanup settles the files.
        var results = new List<WriteResult>();
        foreach (var write in writes)
        {
            if (!batch.Sources.Exists(s => s.Write == write && s.Index is null))
            {
                results.Add(new WriteResult(false, default, null));
                continue;
            }

            var isDelete = write.Request.Kind == WriteKind.Delete;
            results.Add(new WriteResult(true, default, write.AddedAt));
            if (write.HasTraces || write.Current is not null)
            {
                var written = isDelete
                    ? null
                    : new LoadedRecord(new TableRow(partitionKey, write.Request.RowKey, default, write.Draft!.Columns), write.Request.Values!);
                await SettleAsync(write, written, certainlyFailed: false, succeeded: true);
            }
        }

        return results;
    }

    private RowOperation RecordOperation(RecordWrite write)
    {
        var request = write.Request;
        var force = write.IsBlind || IsLast && request.Retries && !write.Model.HasDependents;
        var etag = request.Expected ?? (force ? ETag.All : write.Current?.Row.ETag ?? ETag.All);
        var columns = write.Draft?.Columns;
        return request.Kind switch
        {
            WriteKind.Delete => new RowOperation(RowOperationKind.Delete, partitionKey, request.RowKey, IfMatch: etag),
            WriteKind.Replace => new RowOperation(RowOperationKind.Replace, partitionKey, request.RowKey, columns, etag),
            WriteKind.Upsert when force => new RowOperation(RowOperationKind.Upsert, partitionKey, request.RowKey, columns),
            WriteKind.Upsert when write.Current is not null => new RowOperation(RowOperationKind.Replace, partitionKey, request.RowKey, columns, etag),
            _ => new RowOperation(RowOperationKind.Insert, partitionKey, request.RowKey, columns),
        };
    }

    /// <summary>
    /// Moves values of all records to blobs, largest first, until the batch is small enough (U-3). Every value that can
    /// overflow and takes more room in the batch than the note that names its blob is a candidate, however small.
    /// </summary>
    private void FitIntoBatch(Batch batch)
    {
        var size = batch.Operations.Sum(RowSize.OfOperation);
        if (size <= RowSize.MaxBatch)
            return;

        var candidates = batch.Sources
            .Select((source, position) => (Position: position, Draft: source.Index is null ? source.Write.Draft : null))
            .Where(c => c.Draft is not null)
            .SelectMany(c => c.Draft!.MovableInBatch().Select(v => (c.Position, v.Column, v.Size)))
            .OrderByDescending(c => c.Size)
            .ToList();
        foreach (var (position, column, _) in candidates)
        {
            var write = batch.Sources[position].Write;
            if (write.Draft!.GainInBatch(column) <= 0)
                continue;

            size -= RowSize.OfOperation(batch.Operations[position]);
            write.Draft.Overflow(column);
            batch.Operations[position] = RecordOperation(write);
            size += RowSize.OfOperation(batch.Operations[position]);
            if (size <= RowSize.MaxBatch)
                return;
        }

        // What is left are keys, key columns, values that cannot overflow, index rows and messages of jobs.
        throw new InvalidOperationException(
            $"The batch takes {size} bytes even with every value in a blob that can be moved to one; Table Storage allows 4 MiB. Commit fewer records at once.");
    }

    private async Task PrepareAsync(CancellationToken cancellationToken)
    {
        await ClaimValuesAsync(cancellationToken);
        foreach (var write in writes.Where(w => w.Model.GlobalIndexes.Any()))
            await core.GlobalRows.PrepareAsync(write, cancellationToken);
        foreach (var write in writes)
        {
            foreach (var file in write.NewFiles.Except(write.OldFiles))
                await core.FileTracker.ClaimNewAsync(file, write.FileOwner, token, write.FileClaims, cancellationToken);
            foreach (var file in write.OldFiles.Except(write.NewFiles))
                await core.FileTracker.ClaimDroppedAsync(file, write.FileOwner, token, write.FileClaims, cancellationToken);
        }

        foreach (var write in writes.Where(w => w.Draft is { Blobs.Count: > 0 }))
        {
            write.BlobsWritten = true;
            foreach (var blob in write.Draft!.Blobs)
                await core.Backend.WriteBlobAsync(core.Options.OverflowContainer, blob.Name, blob.Content, cancellationToken);
        }
    }

    private async Task ClaimValuesAsync(CancellationToken cancellationToken)
    {
        var wanted = new List<(RecordWrite Write, IndexModel Index, object Value)>();
        var partitions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var write in writes)
        {
            foreach (var index in write.Model.Indexes.Where(i => i.Kind == IndexKind.UniqueInTable))
            {
                var old = write.OldValue(index);
                var value = write.NewValue(index);
                if (old is not null && value is not null && KeyPart.Encode(old) == KeyPart.Encode(value))
                    continue;
                if (old is not null && !IndexModel.IsTooLong(old) && await core.Claims.FindOwnAsync(write.Request.Id, write.Current!.Row.ETag, index, old, cancellationToken) is { } claim)
                    write.OldClaims.Add(claim);
                if (value is null)
                    continue;
                if (!partitions.Add(index.ClaimPartition(value)))
                    throw IndexPlan.Violation(index, write);
                wanted.Add((write, index, value));
            }
        }

        foreach (var (write, index, value) in wanted)
            await core.Claims.AcquireAsync(write.Request.Id, index, value, token, write.NewClaims, cancellationToken);
    }

    /// <summary>Writes the rows of N-7. True if the creation times had to change because another record has the same.</summary>
    private async Task<bool> ListNewRecordsAsync(CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var group in writes.Where(w => (w.Creates || w.Moves) && w.Model.NewestAcrossPartitions is not null).GroupBy(w => w.Model))
        {
            var created = group.ToList();
            if (group.Key.AddedAtProperty is not null)
            {
                // N-11: the time is given, so another write of the same record at the same time has the same row. Taking it over is
                // safe: the creation each row names lets the settling of either write make it agree with the record (N-7).
                created.ForEach(w => w.IsListed = true);
                foreach (var chunk in created.Chunk(RowSize.MaxOperations))
                {
                    await core.Backend.ExecuteAsync(
                        table, [.. chunk.Select(w => NewestRows.Insert(w.Model, partitionKey, w.Request.RowKey, w.AddedAt, w.Creation) with { Kind = RowOperationKind.Upsert })], cancellationToken);
                }

                continue;
            }

            while (true)
            {
                created.ForEach(w => w.IsListed = true);
                var listed = new List<RowOperation>();
                try
                {
                    // A large unit of work can create more records than a batch holds.
                    foreach (var chunk in created.Chunk(RowSize.MaxOperations))
                    {
                        RowOperation[] inserts = [.. chunk.Select(w => NewestRows.Insert(w.Model, partitionKey, w.Request.RowKey, w.AddedAt, w.Creation))];
                        var etags = await core.Backend.ExecuteAsync(table, inserts, cancellationToken);
                        listed.AddRange(inserts.Zip(etags, (insert, etag) => new RowOperation(RowOperationKind.Delete, insert.PartitionKey, insert.RowKey, IfMatch: etag)));
                    }

                    break;
                }
                catch (RowOperationException)
                {
                    // Another instance creates the same record at the same tick. Its row must not be mistaken for ours.
                    foreach (var chunk in listed.Chunk(RowSize.MaxOperations))
                        await Quietly.RunAsync(() => core.Backend.ExecuteAsync(table, chunk, CancellationToken.None));
                    changed = true;
                    created.ForEach(w => w.IsListed = false);
                    created.ForEach(w => w.AddedAt = core.Clock.Next());
                }
            }
        }

        return changed;
    }

    /// <summary>
    /// E-4: lists records under their new expiry before they get it. Rows of older expiries stay: purging removes them, and only
    /// once it can tell that no write still relies on them.
    /// </summary>
    private async Task ListExpiriesAsync(CancellationToken cancellationToken)
    {
        var listed = writes.Where(w => w is { Expires: not null, IsNoOp: false, Model.Expiry.IsScanned: false } && !IsListed(w)).ToList();
        if (listed.Count == 0)
            return;
        var now = core.Now;
        foreach (var group in listed.GroupBy(w => w.Model.ExpiryPartition))
        {
            // A large unit of work can list more records than a batch holds.
            foreach (var chunk in group.Chunk(RowSize.MaxOperations))
                await core.Backend.ExecuteAsync(table, [.. chunk.Select(w => ExpiryRows.Upsert(w.Model, partitionKey, w.Request.RowKey, w.Expires!.Value, now))], cancellationToken);
        }
        listed.ForEach(w => w.ExpiryListedAt = now);

        // Only where column and property agree is the row certain to be there: purging drops it if the property says otherwise (E-11).
        static bool IsListed(RecordWrite write) => write.Current is { Row: var row }
            && ExpiryModel.Stored(row) == write.Expires && write.Model.Expiry!.Of(write.Model, row) == write.Expires;
    }

    /// <summary>I-11, and the same for files and expiry rows: whatever took long since they were written must not let them run out.</summary>
    private async Task RenewClaimsAsync(CancellationToken cancellationToken)
    {
        var stale = writes.Where(w => w.ExpiryListedAt is { } at && core.Now - at >= core.Options.ClaimTimeout / 2).ToList();
        if (stale.Count > 0)
        {
            foreach (var write in stale)
                write.ExpiryListedAt = null;
            await ListExpiriesAsync(cancellationToken);
        }

        foreach (var write in writes)
        {
            foreach (var claim in write.NewClaims.Where(c => core.Now - c.ClaimedAt >= core.Options.ClaimTimeout / 2).ToList())
                await core.Claims.RenewAsync(write.Request.Id, claim, token, write.NewClaims, cancellationToken);
            foreach (var claim in write.FileClaims.Where(core.FileTracker.NeedsRenewal).ToList())
                await core.FileTracker.RenewAsync(claim, write.FileOwner, token, write.FileClaims, cancellationToken);
            await core.GlobalRows.RenewAsync(write, cancellationToken);
        }
    }

    /// <summary>Turns a rejected operation into the exception of the single write, or into a conflict to try again after.</summary>
    private async Task<IReadOnlyList<WriteResult>?> ExplainRejectionAsync(Source source, RowOperation operation, RowOperationException exception)
    {
        var (write, index) = source;
        if (index is null)
        {
            if (!isUnitOfWork && exception.Status == 404 && write.Request.MissingIsFine)
                return [new WriteResult(false, default, null)];
            if (write.Request.Kind == WriteKind.Add && await ExpiredAsync(write.Model, partitionKey, write.Request.RowKey) is { } expired)
                throw expired;
            return Lost(write, exception.Status == 404, exception);
        }

        // The index row may only have been in the way because the record itself has changed.
        var row = await core.Backend.GetRowAsync(table, partitionKey, write.Request.RowKey, CancellationToken.None);
        if (row?.ETag != write.Current?.Row.ETag)
            return Lost(write, row is null, exception);
        if (exception.Status == 409 && index.IsUnique)
        {
            if (write.Model.Expiry is not null && await core.Backend.GetRowAsync(table, partitionKey, operation.RowKey, CancellationToken.None) is { } taken
                && await ExpiredAsync(write.Model, partitionKey, IndexPlan.OwnerOf(taken)) is { } holder)
                throw holder;
            throw IndexPlan.Violation(index, write, exception);
        }

        IndexRowsWereWrong = true;
        Conflict = new WriteConflict(write, false, exception);
        return null;
    }

    private IReadOnlyList<WriteResult>? Lost(RecordWrite write, bool deleted, Exception exception)
    {
        if (write.Request.Kind == WriteKind.Add)
            throw new DuplicateKeyException(table, partitionKey, write.Request.RowKey, exception);
        Conflict = new WriteConflict(write, deleted, exception);
        if (!write.Request.Retries || write.IsBlind)
            throw Conflict.ToException();
        return null;
    }

    /// <summary>I-7: an existing key matters more than a taken value; E-3: unless the record there has expired.</summary>
    private async Task<Exception?> FindDuplicateAsync(UniqueConstraintException exception)
    {
        var add = writes.FirstOrDefault(w => w.Request.Kind == WriteKind.Add && w.Request.RowKey == exception.RowKey && w.Request.PartitionKey == exception.PartitionKey);
        if (add is null || await core.Backend.GetRowAsync(table, partitionKey, exception.RowKey, CancellationToken.None) is not { } row)
            return null;
        return add.Model.IsLive(row, core.Now)
            ? new DuplicateKeyException(table, partitionKey, exception.RowKey, exception)
            : new ExpiredRecordException(add.Request.Id, row.ETag);
    }

    /// <summary>E-3: the value is held by a record that has expired.</summary>
    private async Task<ExpiredRecordException?> FindExpiredHolderAsync(UniqueConstraintException exception)
    {
        var write = writes.FirstOrDefault(w => w.Request.RowKey == exception.RowKey && w.Request.PartitionKey == exception.PartitionKey);
        if (write?.Model is not { Expiry: not null } model || model.Indexes.FirstOrDefault(i => i.Name == exception.IndexName) is not { IsUnique: true } index
            || write.NewValue(index) is not { } value || IndexModel.IsTooLong(value))
            return null;

        var global = index.Kind == IndexKind.UniqueInTable;
        if (await core.Backend.GetRowAsync(table, global ? index.ClaimPartition(value) : partitionKey, global ? LibraryKeys.ClaimRow : index.UniqueRow(value), CancellationToken.None) is not { } row)
            return null;
        var (ownerPartition, ownerRow) = global ? UniqueClaims.Owner(row) : (partitionKey, IndexPlan.OwnerOf(row));
        return await ExpiredAsync(model, ownerPartition, ownerRow);
    }

    /// <summary>The record if it exists and has expired.</summary>
    private async Task<ExpiredRecordException?> ExpiredAsync(StoreModel model, string recordPartition, string rowKey)
    {
        if (model.Expiry is null || await core.Backend.GetRowAsync(model.Table, recordPartition, rowKey, CancellationToken.None) is not { } row)
            return null;
        return model.IsLive(row, core.Now) ? null : new ExpiredRecordException(new RecordId(model, recordPartition, rowKey), row.ETag);
    }

    private async Task SettleAllAsync(bool certainlyFailed)
    {
        foreach (var write in writes.Where(w => w.HasTraces || !certainlyFailed && w.Current is not null))
        {
            // Rejected or not, the record decides (B-8): a retry inside the SDK can turn a success into a rejection.
            LoadedRecord? now;
            try
            {
                var row = await core.Backend.GetRowAsync(table, partitionKey, write.Request.RowKey, CancellationToken.None);
                now = row is null ? null : await core.Mapper.LoadAsync(write.Model, row, write.Model.IsDependency, CancellationToken.None);
            }
            catch (Exception)
            {
                // B-8: what cannot be found out stays in place. Not even a rejection tells what the record uses: an add of
                // an existing record has taken up its claims and files, and the record as read before may be out of date.
                continue;
            }

            await SettleAsync(write, now, certainlyFailed);
        }
    }

    /// <summary>Keeps what the record uses as it is now and removes the rest. Failures leave rows behind that time out or get cleaned up.</summary>
    private async Task SettleAsync(RecordWrite write, LoadedRecord? now, bool certainlyFailed, bool succeeded = false)
    {
        var model = write.Model;
        await core.GlobalRows.SettleAsync(write, now, succeeded);
        var files = now is null ? new HashSet<FileId>() : core.FileTracker.FilesOf(model, now.Values);
        foreach (var claim in write.FileClaims)
            await Quietly.RunAsync(() => core.FileTracker.SettleAsync(claim, files.Contains(claim.Row.Id)));

        if (certainlyFailed)
        {
            foreach (var claim in write.NewClaims)
                await Quietly.RunAsync(() => core.Claims.LeaveAsync(table, claim));
        }

        foreach (var claim in write.NewClaims.Concat(write.OldClaims))
        {
            if (now is null || !UniqueClaims.HasValue(model, claim.Index, now, claim.Value))
                await Quietly.RunAsync(() => core.Claims.ReleaseAsync(table, claim));
            else if (core.Now - claim.ClaimedAt >= core.Options.ClaimTimeout && write.NewClaims.Contains(claim))
                // The commit itself took so long that another write may have taken the claim and, seeing the record, failed.
                await Quietly.RunAsync(() => core.Claims.RestoreAsync(write.Request.Id, claim.Index, claim.Value, token, CancellationToken.None));
        }

        var used = now is null ? [] : OverflowNote.Parse(now.Row).Select(n => n.Blob).ToHashSet();
        var blobs = (write.BlobsWritten ? write.Draft!.Blobs.Select(b => b.Name) : [])
            .Concat(write.Current is null ? [] : OverflowNote.Parse(write.Current.Row).Select(n => n.Blob));
        foreach (var blob in blobs.Where(b => !used.Contains(b)))
            await Quietly.RunAsync(() => core.Backend.DeleteBlobAsync(core.Options.OverflowContainer, blob, CancellationToken.None));

        if (model.NewestAcrossPartitions is null)
            return;
        if (write.IsListed)
            await Quietly.RunAsync(() => SettleListingAsync(write, isUsed: now is not null && write.IsSameCreation(now.Row)));
        if ((!write.IsListed || write.Moves) && write.Current is { Row: var old } && (now is null || RecordMapper.AddedAt(now.Row) != RecordMapper.AddedAt(old) || RecordMapper.Creation(now.Row) != RecordMapper.Creation(old)))
            await Quietly.RunAsync(() => ReconcileListingAsync(write, RecordMapper.AddedAt(old), RecordMapper.Creation(old)));
    }

    private async Task SettleListingAsync(RecordWrite write, bool isUsed)
    {
        // ReindexAsync may have seen the row before the record existed and removed it as a leftover.
        var key = NewestRows.RowKey(write.Model, partitionKey, write.Request.RowKey, write.AddedAt);
        if (isUsed && await core.Backend.GetRowAsync(table, write.Model.NewestPartition, key, CancellationToken.None) is { } row && RecordMapper.Creation(row) == write.Creation)
            return;
        await ReconcileListingAsync(write, write.AddedAt, write.Creation);
    }

    private Task ReconcileListingAsync(RecordWrite write, DateTimeOffset? addedAt, string? creation) =>
        NewestRows.ReconcileAsync(
            core, write.Model, partitionKey, write.Request.RowKey,
            NewestRows.RowKey(write.Model, partitionKey, write.Request.RowKey, addedAt), creation, CancellationToken.None);

    private ConcurrencyException Concurrency(RecordWrite write, bool deleted) =>
        new WriteConflict(write, deleted, null).ToException();

    private sealed class Batch
    {
        public List<RowOperation> Operations { get; } = [];

        /// <summary>For each operation the write it belongs to, and the index unless it is that of the record.</summary>
        public List<Source> Sources { get; } = [];

        public void Add(RowOperation operation, RecordWrite write, IndexModel? index)
        {
            Operations.Add(operation);
            Sources.Add(new Source(write, index));
        }
    }

    private sealed record Source(RecordWrite Write, IndexModel? Index);
}
