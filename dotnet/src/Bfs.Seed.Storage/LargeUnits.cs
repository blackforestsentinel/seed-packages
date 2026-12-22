namespace Bfs.Seed.Storage;

/// <summary>
/// Catches up with large units of work (<see cref="StoreBuilder{T}.LargeUnitsOfWork"/>, SPEC U-8 and following) whose
/// instance died. Every access to a partition does the same for that partition, so this is only needed for partitions
/// nobody touches and for queries over all partitions. Thread-safe singleton.
/// </summary>
public interface IUnitRecovery
{
    /// <summary>
    /// Completes every committed unit of work that is not finished and reopens partitions that an instance has locked for
    /// longer than <see cref="SentinelStorageOptions.LargeUnitLease"/>. Call it from a timer trigger, e.g. every few minutes.
    /// It can run at any time and several times in parallel. Returns the number of units it completed.
    /// </summary>
    Task<int> RecoverAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// A partition is locked by a large unit of work of another instance for longer than
/// <see cref="SentinelStorageOptions.LargeUnitWait"/>, or a large unit of work took longer than
/// <see cref="SentinelStorageOptions.LargeUnitLease"/> to prepare and was abandoned. Nothing was written; try again.
/// </summary>
public sealed class PartitionBusyException(string table, string partitionKey, string message) : Exception(message)
{
    /// <summary>Table.</summary>
    public string Table { get; } = table;

    /// <summary>PartitionKey of the partition.</summary>
    public string PartitionKey { get; } = partitionKey;
}
