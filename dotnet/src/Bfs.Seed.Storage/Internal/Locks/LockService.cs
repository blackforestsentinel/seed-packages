using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Locks as rows in <see cref="SentinelStorageOptions.LocksTable"/>, one partition per name (L-1). The lock row stays when a
/// lock is released, without a holder, so that the fencing token keeps growing (L-7). The mark of
/// <see cref="ILocks.RunOnceAsync"/> lies in the partition of the id's lock, so that it is written in one batch with the
/// lock row (L-10). Ids and names have partitions of their own.
/// </summary>
internal sealed class LockService(StorageCore core) : ILocks
{
    public const string LockRow = "lock";
    public const string DoneRow = "done";
    public const string Holder = "Holder";
    public const string Token = "Token";
    public const string ExpiresAt = "ExpiresAt";
    public const string DoneAt = "DoneAt";

    private const int MaxNameLength = 400;
    private const string LockPartitionPrefix = "l,";
    private const string OncePartitionPrefix = "o,";
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);

    internal StorageCore Core => core;

    internal string Table => core.Options.LocksTable;

    internal TimeSpan Lease => core.Options.LockLease;

    public async Task<ILockHandle?> TryAcquireAsync(string name, CancellationToken cancellationToken = default) =>
        await TryTakeAsync(LockPartition(name, nameof(name)), name, cancellationToken);

    public async Task<ILockHandle> AcquireAsync(string name, TimeSpan? wait = null, CancellationToken cancellationToken = default) =>
        await AcquireCoreAsync(LockPartition(name, nameof(name)), name, wait ?? core.Options.LockWait, cancellationToken)
        ?? throw new LockUnavailableException(name);

    public async Task<bool> RunExclusiveAsync(
        string name, Func<ILockHandle, CancellationToken, Task> work, TimeSpan? wait = null, CancellationToken cancellationToken = default)
    {
        var partition = LockPartition(name, nameof(name));
        ArgumentNullException.ThrowIfNull(work);
        var handle = wait is { } given
            ? await AcquireCoreAsync(partition, name, given, cancellationToken)
            : await TryTakeAsync(partition, name, cancellationToken);
        if (handle is null)
            return false;

        await using (handle)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handle.Lost);
            await work(handle, linked.Token);
        }

        return true;
    }

    public async Task<OnceResult> RunOnceAsync(string id, Func<CancellationToken, Task> work, TimeSpan? wait = null, CancellationToken cancellationToken = default)
    {
        var partition = OncePartition(id, nameof(id));
        ArgumentNullException.ThrowIfNull(work);
        if (await IsDoneAsync(partition, cancellationToken))
            return OnceResult.AlreadyDone;

        var handle = await AcquireCoreAsync(partition, id, wait ?? core.Options.LockWait, cancellationToken);
        if (handle is null)
            return await IsDoneAsync(partition, cancellationToken) ? OnceResult.AlreadyDone : OnceResult.Busy;

        await using (handle)
        {
            if (await IsDoneAsync(partition, cancellationToken))
                return OnceResult.AlreadyDone;

            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, handle.Lost))
                await work(linked.Token);

            await handle.CompleteOnceAsync(cancellationToken);
            return OnceResult.Ran;
        }
    }

    /// <summary>One try: null when another holder has the lock (L-2) or the conditional write loses to another taker.</summary>
    internal async Task<LockHandle?> TryTakeAsync(string partition, string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = await core.Backend.GetRowAsync(Table, partition, LockRow, cancellationToken);
        var now = core.Now;
        if (current is not null && IsHeld(current, now))
            return null;

        var token = (current is null ? 0 : TokenOf(current)) + 1;
        var holder = Guid.NewGuid().ToString("N");
        var expiresAt = now + Lease;
        var columns = new Dictionary<string, object> { [Holder] = holder, [Token] = token, [ExpiresAt] = expiresAt };
        var operation = current is null
            ? new RowOperation(RowOperationKind.Insert, partition, LockRow, columns)
            : new RowOperation(RowOperationKind.Replace, partition, LockRow, columns, current.ETag);

        ETag etag;
        try
        {
            etag = (await core.Backend.ExecuteAsync(Table, [operation], cancellationToken))[0];
        }
        catch (RowOperationException)
        {
            return null;
        }
        catch (Exception)
        {
            // L-11, B-8: the row decides. Unless it shows our lock, the exception of the write passes through (B-6),
            // also when reading again fails.
            var again = await Quietly.GetAsync(() => core.Backend.GetRowAsync(Table, partition, LockRow, CancellationToken.None));
            if (again is null || HolderOf(again) != holder)
                throw;
            if (cancellationToken.IsCancellationRequested)
            {
                await ReleaseQuietlyAsync(partition, token, again.ETag);
                throw;
            }

            etag = again.ETag;
            expiresAt = again.Columns.GetValueOrDefault(ExpiresAt) is DateTimeOffset stored ? stored : expiresAt;
        }

        return new LockHandle(this, partition, name, holder, token, etag, expiresAt);
    }

    /// <summary>L-8: tries about every second until the wait is over; null then.</summary>
    internal async Task<LockHandle?> AcquireCoreAsync(string partition, string name, TimeSpan wait, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero, nameof(wait));
        var deadline = core.Now + wait;
        while (true)
        {
            if (await TryTakeAsync(partition, name, cancellationToken) is { } handle)
                return handle;
            var remaining = deadline - core.Now;
            if (remaining <= TimeSpan.Zero)
                return null;
            await Task.Delay(remaining < RetryInterval ? remaining : RetryInterval, core.Time, cancellationToken);
        }
    }

    /// <summary>Frees a lock row that is ours, keeping its token (L-7). Never throws; an unknown outcome is not repeated (L-11).</summary>
    internal Task ReleaseQuietlyAsync(string partition, long token, ETag etag) =>
        Quietly.RunAsync(() => core.Backend.ExecuteAsync(Table, [FreeOperation(partition, token, etag)], CancellationToken.None));

    internal static RowOperation FreeOperation(string partition, long token, ETag etag) =>
        new(RowOperationKind.Replace, partition, LockRow, new Dictionary<string, object> { [Token] = token }, etag);

    internal static string? HolderOf(TableRow row) => row.Columns.GetValueOrDefault(Holder) as string;

    internal static long TokenOf(TableRow row) => row.Columns.GetValueOrDefault(Token) switch
    {
        long value => value,
        int value => value,
        _ => 0,
    };

    private static bool IsHeld(TableRow row, DateTimeOffset now) =>
        HolderOf(row) is not null && row.Columns.GetValueOrDefault(ExpiresAt) is DateTimeOffset expiresAt && now < expiresAt;

    private async Task<bool> IsDoneAsync(string partition, CancellationToken cancellationToken) =>
        await core.Backend.GetRowAsync(Table, partition, DoneRow, cancellationToken) is not null;

    private static string LockPartition(string name, string parameter) => Partition(LockPartitionPrefix, name, parameter);

    private static string OncePartition(string id, string parameter) => Partition(OncePartitionPrefix, id, parameter);

    /// <summary>At most 2 + 400 characters (L-1); longer encodings become a hash, which keeps different names apart.</summary>
    private static string Partition(string prefix, string name, string parameter)
    {
        if (name is null || name.Length is 0 or > MaxNameLength)
            throw new ArgumentException($"A lock name or id has 1 to {MaxNameLength} characters.", parameter);
        return prefix + KeyText.Shorten(KeyText.Encode(name), MaxNameLength);
    }
}
