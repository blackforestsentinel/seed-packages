using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// A held lock (L-4 to L-6). Renews itself on a timer of the <see cref="TimeProvider"/> every third of the lease and is lost at
/// the latest when <see cref="ExpiresAt"/> passes without a renewal. Backend calls on the lock row are serialized by a gate, so
/// that the ETag of our last write is always the one sent next. Timer callbacks never throw.
/// </summary>
internal sealed class LockHandle : ILockHandle
{
    private readonly LockService service;
    private readonly string partition;
    private readonly string holder;
    private readonly object sync = new();
    private readonly SemaphoreSlim gate = new(1);
    private readonly CancellationTokenSource lost = new();
    private readonly ITimer renewTimer;
    private readonly ITimer expiryTimer;
    private ETag etag;
    private DateTimeOffset expiresAt;
    private State state = State.Held;
    private bool isTakenOver;
    private bool isDisposed;

    public LockHandle(LockService service, string partition, string name, string holder, long token, ETag etag, DateTimeOffset expiresAt)
    {
        this.service = service;
        this.partition = partition;
        this.holder = holder;
        this.etag = etag;
        this.expiresAt = expiresAt;
        Name = name;
        FencingToken = token;
        Lost = lost.Token;

        var time = service.Core.Time;
        var period = service.Lease / 3;
        if (period < TimeSpan.FromMilliseconds(1))
            period = TimeSpan.FromMilliseconds(1);
        expiryTimer = time.CreateTimer(_ => OnExpiryTick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        ArmExpiry();
        renewTimer = time.CreateTimer(_ => OnRenewTick(), null, period, period);
    }

    private enum State
    {
        Held,
        Lost,
        Released,
    }

    public string Name { get; }

    public long FencingToken { get; }

    public DateTimeOffset ExpiresAt
    {
        get
        {
            lock (sync)
                return expiresAt;
        }
    }

    public CancellationToken Lost { get; }

    public async Task RenewAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfNotHeld();
        await gate.WaitAsync(cancellationToken);
        try
        {
            await RenewCoreAsync(fromCaller: true, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        bool release;
        lock (sync)
        {
            if (isDisposed)
                return;
            isDisposed = true;
            release = state != State.Released && !isTakenOver;
            state = State.Released;
        }

        StopTimers();
        CancelLost();
        if (!release)
            return;

        // Waits for a renewal in flight, so that the release carries the ETag of our last write.
        await gate.WaitAsync(CancellationToken.None);
        try
        {
            try
            {
                await service.Core.Backend.ExecuteAsync(service.Table, [LockService.FreeOperation(partition, FencingToken, etag)], CancellationToken.None);
            }
            catch (RowOperationException)
            {
                if (await AdoptIfOursAsync() is { } adopted)
                    await service.ReleaseQuietlyAsync(partition, FencingToken, adopted);
            }
            catch (Exception)
            {
                // L-6: otherwise the lease runs out.
            }
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// L-10: marks the id of <see cref="ILocks.RunOnceAsync"/> done in one batch with a conditional write of the lock row, which
    /// releases it at the same time.
    /// </summary>
    internal async Task CompleteOnceAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            // The conditional write decides, not the clock: a lease that ran out without a takeover still counts (L-10).
            lock (sync)
            {
                if (state == State.Released || isTakenOver)
                    throw new LockLostException(Name);
            }

            var done = new Dictionary<string, object> { [LockService.Holder] = holder, [LockService.DoneAt] = service.Core.Now };
            RowOperation[] operations =
            [
                LockService.FreeOperation(partition, FencingToken, etag),
                new(RowOperationKind.Insert, partition, LockService.DoneRow, done),
            ];
            try
            {
                await service.Core.Backend.ExecuteAsync(service.Table, operations, cancellationToken);
            }
            catch (RowOperationException exception)
            {
                // The lock row changed (taken over) or someone else has marked the id: either way we lost the lock in between.
                // Only an earlier write of ours with a lost answer can have changed the ETag without a takeover.
                var adopted = exception.FailedIndex == 0 ? await AdoptIfOursAsync() : null;
                if (adopted is null)
                {
                    MarkLost(takenOver: exception.FailedIndex == 0);
                    throw new LockLostException(Name);
                }

                operations[0] = LockService.FreeOperation(partition, FencingToken, adopted.Value);
                try
                {
                    await service.Core.Backend.ExecuteAsync(service.Table, operations, cancellationToken);
                }
                catch (RowOperationException again)
                {
                    MarkLost(takenOver: again.FailedIndex == 0);
                    throw new LockLostException(Name);
                }
            }
            catch (Exception)
            {
                // B-8: the mark decides. If reading fails too, that exception passes through.
                var mark = await service.Core.Backend.GetRowAsync(service.Table, partition, LockService.DoneRow, CancellationToken.None);
                if (mark is null || LockService.HolderOf(mark) != holder)
                    throw;
                MarkReleased();
                cancellationToken.ThrowIfCancellationRequested();
                return;
            }

            MarkReleased();
        }
        finally
        {
            gate.Release();
        }
    }

    private void OnRenewTick() => _ = RenewInBackgroundAsync();

    private async Task RenewInBackgroundAsync()
    {
        try
        {
            if (!gate.Wait(0))
                return;
            try
            {
                await RenewCoreAsync(fromCaller: false, CancellationToken.None);
            }
            finally
            {
                gate.Release();
            }
        }
        catch (Exception)
        {
            // L-4: tried again on the next tick; L-5 makes the handle lost when the lease runs out first.
        }
    }

    private void OnExpiryTick()
    {
        try
        {
            lock (sync)
            {
                if (state != State.Held)
                    return;
                if (service.Core.Now < expiresAt)
                {
                    ArmExpiry();
                    return;
                }
            }

            MarkLost(takenOver: false);
        }
        catch (Exception)
        {
            // A timer callback must never throw.
        }
    }

    /// <summary>Runs inside the gate.</summary>
    private async Task RenewCoreAsync(bool fromCaller, CancellationToken cancellationToken)
    {
        DateTimeOffset renewed;
        ETag current;
        bool isTooLate;
        lock (sync)
        {
            if (state != State.Held)
            {
                if (fromCaller)
                    throw new LockLostException(Name);
                return;
            }

            var now = service.Core.Now;
            isTooLate = now >= expiresAt;
            renewed = now + service.Lease;
            current = etag;
        }

        if (isTooLate)
        {
            // Another instance may have taken the lock already (L-5).
            MarkLost(takenOver: false);
            if (fromCaller)
                throw new LockLostException(Name);
            return;
        }

        var columns = new Dictionary<string, object> { [LockService.Holder] = holder, [LockService.Token] = FencingToken, [LockService.ExpiresAt] = renewed };
        try
        {
            ETag? written;
            try
            {
                written = (await service.Core.Backend.ExecuteAsync(service.Table, [new RowOperation(RowOperationKind.Replace, partition, LockService.LockRow, columns, current)], cancellationToken))[0];
            }
            catch (RowOperationException)
            {
                // An earlier write of ours with a lost answer may have changed the ETag without a takeover.
                written = null;
            }

            if (written is null)
            {
                current = await AdoptIfOursAsync() ?? throw new RowOperationException(412, 0);
                written = (await service.Core.Backend.ExecuteAsync(service.Table, [new RowOperation(RowOperationKind.Replace, partition, LockService.LockRow, columns, current)], cancellationToken))[0];
            }

            Renewed(written.Value, renewed);
        }
        catch (RowOperationException)
        {
            MarkLost(takenOver: true);
            if (fromCaller)
                throw new LockLostException(Name);
        }
        catch (Exception)
        {
            // L-11: only a row with our holder and the new expiry counts as renewed. Otherwise the exception of the write passes
            // through (B-6), also when reading again fails; the handle keeps its lease unless the lock was taken over.
            var again = await Quietly.GetAsync(() => service.Core.Backend.GetRowAsync(service.Table, partition, LockService.LockRow, CancellationToken.None));
            if (again is not null && LockService.HolderOf(again) == holder && again.Columns.GetValueOrDefault(LockService.ExpiresAt) is DateTimeOffset stored)
            {
                if (stored == renewed)
                {
                    Renewed(again.ETag, renewed);
                    cancellationToken.ThrowIfCancellationRequested();
                    return;
                }

                // Still ours, but this renewal did not arrive. A changed ETag proves nothing: an earlier renewal whose answer
                // got lost changes it too. The handle takes what the row says, never more.
                Renewed(again.ETag, stored);
            }
            else if (again is not null && LockService.HolderOf(again) != holder)
            {
                MarkLost(takenOver: true);
            }

            throw;
        }
    }

    /// <summary>
    /// After a conflict: the row still has our holder and token when only an earlier write of ours, whose answer got lost,
    /// changed it. Then its ETag is ours; null when the lock was taken over or reading fails.
    /// </summary>
    private async Task<ETag?> AdoptIfOursAsync()
    {
        var row = await Quietly.GetAsync(() => service.Core.Backend.GetRowAsync(service.Table, partition, LockService.LockRow, CancellationToken.None));
        if (row is null || LockService.HolderOf(row) != holder || LockService.TokenOf(row) != FencingToken)
            return null;
        lock (sync)
            etag = row.ETag;
        return row.ETag;
    }

    private void Renewed(ETag written, DateTimeOffset renewed)
    {
        lock (sync)
        {
            etag = written;
            if (state != State.Held)
                return;
            if (renewed > expiresAt)
                expiresAt = renewed;
            ArmExpiry();
        }
    }

    /// <summary>Inside <see cref="sync"/> or before the handle is shared.</summary>
    private void ArmExpiry()
    {
        var due = expiresAt - service.Core.Now;
        expiryTimer.Change(due > TimeSpan.Zero ? due : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
    }

    private void MarkLost(bool takenOver)
    {
        lock (sync)
        {
            isTakenOver |= takenOver;
            if (state != State.Held)
                return;
            state = State.Lost;
        }

        StopTimers();
        CancelLost();
    }

    private void MarkReleased()
    {
        lock (sync)
            state = State.Released;
        StopTimers();
    }

    private void ThrowIfNotHeld()
    {
        lock (sync)
        {
            if (state != State.Held)
                throw new LockLostException(Name);
        }
    }

    private void StopTimers()
    {
        try
        {
            renewTimer.Dispose();
            expiryTimer.Dispose();
        }
        catch (Exception)
        {
            // Disposing a timer twice is fine; nothing else can go wrong that matters here.
        }
    }

    private void CancelLost()
    {
        try
        {
            lost.Cancel();
        }
        catch (Exception)
        {
            // Callbacks of the caller on Lost must not break renewal or release.
        }
    }
}
