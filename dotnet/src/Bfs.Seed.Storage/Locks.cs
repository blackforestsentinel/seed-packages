namespace Bfs.Seed.Storage;

/// <summary>
/// Locks across instances, kept in <see cref="SentinelStorageOptions.LocksTable"/>. A lock is held for
/// <see cref="SentinelStorageOptions.LockLease"/> and renewed automatically while its handle is open, so a crashed holder
/// blocks others for at most one lease. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>. See SPEC section L.
/// </summary>
public interface ILocks
{
    /// <summary>Takes the lock if it is free, without waiting; null when another holder has it.</summary>
    /// <param name="name">1 to 400 characters, any characters, case-sensitive.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<ILockHandle?> TryAcquireAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Takes the lock, waiting up to <paramref name="wait"/> (null: <see cref="SentinelStorageOptions.LockWait"/>) for it to become free.</summary>
    /// <exception cref="LockUnavailableException">still held by another after the wait</exception>
    Task<ILockHandle> AcquireAsync(string name, TimeSpan? wait = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="work"/> while holding the lock and releases it afterwards, also when the work throws. The token
    /// passed to the work is cancelled when <paramref name="cancellationToken"/> is or when the lock is lost.
    /// False, without running the work, when the lock is still held by another after <paramref name="wait"/> (null: do not wait).
    /// </summary>
    Task<bool> RunExclusiveAsync(string name, Func<ILockHandle, CancellationToken, Task> work, TimeSpan? wait = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs <paramref name="work"/> once per storage account and id, for example a backfill at startup. Version the id to run
    /// it again, e.g. 2026-12-18-backfill-v2. A failed run is not marked done, so the next call runs it again; the work
    /// must tolerate that.
    /// </summary>
    /// <param name="id">1 to 400 characters.</param>
    /// <param name="work">The work; its token is cancelled when the lock is lost.</param>
    /// <param name="wait">How long to wait for another instance that is running it; null: <see cref="SentinelStorageOptions.LockWait"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="LockLostException">the lock was lost before the run could be marked done; it counts as not done</exception>
    Task<OnceResult> RunOnceAsync(string id, Func<CancellationToken, Task> work, TimeSpan? wait = null, CancellationToken cancellationToken = default);
}

/// <summary>A held lock. Disposing releases it; that never throws and can be repeated. Not reentrant: the same name cannot be taken twice, also not by the same instance.</summary>
public interface ILockHandle : IAsyncDisposable
{
    /// <summary>The name of the lock.</summary>
    string Name { get; }

    /// <summary>Grows with every acquisition of this name and is never used twice for it. Store it with writes to reject those of an earlier holder.</summary>
    long FencingToken { get; }

    /// <summary>Until when the lock is held for certain unless it is renewed.</summary>
    DateTimeOffset ExpiresAt { get; }

    /// <summary>Cancelled as soon as the lock may no longer be held: released, taken over, or not renewed in time.</summary>
    CancellationToken Lost { get; }

    /// <summary>Extends the lock by a lease now. Not needed normally: an open handle renews itself.</summary>
    /// <exception cref="LockLostException">the lock is no longer held</exception>
    Task RenewAsync(CancellationToken cancellationToken = default);
}

/// <summary>What <see cref="ILocks.RunOnceAsync"/> did.</summary>
public enum OnceResult
{
    /// <summary>The work ran and completed now.</summary>
    Ran,

    /// <summary>It had completed before; the work did not run.</summary>
    AlreadyDone,

    /// <summary>Another instance is running it and did not finish within the wait; the work did not run.</summary>
    Busy,
}
