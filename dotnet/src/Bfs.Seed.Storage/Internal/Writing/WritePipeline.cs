namespace Bfs.Seed.Storage.Internal;

/// <summary>Commits one or several writes to one partition atomically; every write of the library goes through here.</summary>
internal sealed class WritePipeline(StorageCore core)
{
    /// <summary>W-3, W-5, U-7.</summary>
    public const int MaxAttempts = 5;

    /// <summary>E-3: expired records a write removes before it gives up; only writers that keep adding expired records get there.</summary>
    private const int MaxExpiredInTheWay = 10;

    public async Task<WriteResult> CommitAsync(WriteRequest request, CancellationToken cancellationToken) =>
        (await CommitAsync(request.Model.Table, request.PartitionKey, [request], isUnitOfWork: false, cancellationToken))[0];

    public async Task<IReadOnlyList<WriteResult>> CommitAsync(
        string table, string partitionKey, IReadOnlyList<WriteRequest> requests, bool isUnitOfWork, CancellationToken cancellationToken, Outbox? outbox = null)
    {
        var token = Guid.NewGuid().ToString("N");
        var checkIndexRows = false;
        var purged = 0;
        var gate = core.Units.Guards(table, partitionKey) ? GateMode.Check : GateMode.None;

        // U-9: more requests than a batch holds need no attempt to find out.
        var capacity = RowSize.MaxOperations - LargeUnits.ReservedOperations;
        var isLarge = gate != GateMode.None && isUnitOfWork && requests.Count + (outbox?.Operations.Count ?? 0) > capacity;

        GateWait? wait = null;
        for (var number = 1; ; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var attempt = new WriteAttempt(core, table, partitionKey, requests, token, isUnitOfWork, outbox)
            {
                ChecksIndexRows = checkIndexRows,
                IsLast = number > MaxAttempts,
                ReadsAgain = purged > 0,
                Gate = gate,
            };
            IReadOnlyList<WriteResult>? written;
            try
            {
                if (isLarge)
                    return await CommitLargeAsync(table, partitionKey, requests, token, purged > 0, cancellationToken, outbox);
                written = await attempt.RunAsync(cancellationToken);
            }
            catch (UnitOfWorkTooLargeException) when (gate != GateMode.None && isUnitOfWork && !isLarge)
            {
                // More row operations than one batch holds: a large unit of work (U-8).
                isLarge = true;
                number--;
                continue;
            }
            catch (ExpiredRecordException expired)
            {
                // E-3: the expired record goes first, as purging would remove it; then the write tries again, without counting.
                // A large unit has given its lock back by now (U-10), so the purge gets through the gate.
                if (++purged > MaxExpiredInTheWay)
                    throw new ConcurrencyException(expired.Record.Model.Table, expired.Record.PartitionKey, expired.Record.RowKey, deleted: false, expired);
                await ExpiryRows.PurgeAsync(core, expired.Record, expired.Version, cancellationToken);
                number--;
                continue;
            }

            if (written is { } results)
                return results;
            if (attempt.GateWasClosed)
            {
                // U-16: a large unit of work is under way, or the partition is new. That is no attempt.
                gate = await core.Units.ResolveAsync(table, partitionKey, wait ??= new GateWait(core, table, partitionKey), cancellationToken);
                number--;
                continue;
            }

            checkIndexRows |= attempt.IndexRowsWereWrong;
            var lost = attempt.Conflict!;
            // Without dependent rows nothing has to match the old state, so the write can be forced after some attempts (W-5).
            if (number > MaxAttempts || number == MaxAttempts && (lost.Write.Model.HasDependents || attempt.IndexRowsWereWrong))
                throw lost.ToException();
        }
    }

    /// <summary>U-10 to U-14: lock the partition, check and prepare everything, commit the journal, apply it.</summary>
    private async Task<IReadOnlyList<WriteResult>> CommitLargeAsync(
        string table, string partitionKey, IReadOnlyList<WriteRequest> requests, string token, bool readsAgain, CancellationToken cancellationToken, Outbox? outbox)
    {
        var held = await core.Units.LockAsync(table, partitionKey, cancellationToken);
        try
        {
            var attempt = new WriteAttempt(core, table, partitionKey, requests, token, isUnitOfWork: true, outbox) { Large = held, ReadsAgain = readsAgain };
            return (await attempt.RunAsync(cancellationToken))!;
        }
        finally
        {
            if (held.Outcome == UnitOutcome.NotCommitted)
                await core.Units.AbortAsync(held);
        }
    }
}

/// <summary>A write that lost against a concurrent one.</summary>
internal sealed record WriteConflict(RecordWrite Write, bool Deleted, Exception? Cause)
{
    public ConcurrencyException ToException() =>
        new(Write.Model.Table, Write.Request.PartitionKey, Write.Request.RowKey, Deleted, Cause);
}
