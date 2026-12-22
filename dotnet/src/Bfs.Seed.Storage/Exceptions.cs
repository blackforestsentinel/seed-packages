namespace Bfs.Seed.Storage;

/// <summary>A store is declared wrongly.</summary>
public sealed class StoreConfigurationException(string message) : Exception(message);

/// <summary>A write lost against the current state of the table; nothing was written.</summary>
public abstract class StorageConflictException(string message, string table, string partitionKey, string rowKey, Exception? innerException)
    : Exception(message, innerException)
{
    /// <summary>Table.</summary>
    public string Table { get; } = table;

    /// <summary>PartitionKey of the record that could not be written.</summary>
    public string PartitionKey { get; } = partitionKey;

    /// <summary>RowKey of the record that could not be written.</summary>
    public string RowKey { get; } = rowKey;
}

/// <summary>A record with this key exists.</summary>
public sealed class DuplicateKeyException(string table, string partitionKey, string rowKey, Exception? innerException = null)
    : StorageConflictException($"{table}({partitionKey}, {rowKey}) already exists.", table, partitionKey, rowKey, innerException);

/// <summary>The record was changed or deleted since it was read.</summary>
public sealed class ConcurrencyException(string table, string partitionKey, string rowKey, bool deleted, Exception? innerException = null)
    : StorageConflictException($"{table}({partitionKey}, {rowKey}) was {(deleted ? "deleted" : "changed")} since it was read.", table, partitionKey, rowKey, innerException)
{
    /// <summary>True when the record is gone, false when it changed.</summary>
    public bool Deleted { get; } = deleted;
}

/// <summary>Another record has the value of a unique index.</summary>
public sealed class UniqueConstraintException(string indexName, string table, string partitionKey, string rowKey, Exception? innerException = null)
    : StorageConflictException($"{table}({partitionKey}, {rowKey}): the value of unique index {indexName} is taken.", table, partitionKey, rowKey, innerException)
{
    /// <summary>The index.</summary>
    public string IndexName { get; } = indexName;
}

/// <summary>A unit of work needs more than 100 row operations, index rows included; nothing was written.</summary>
public sealed class UnitOfWorkTooLargeException : Exception
{
    /// <summary>For a unit of work that must fit into one batch.</summary>
    public UnitOfWorkTooLargeException(int operationCount)
        : base($"The unit of work needs {operationCount} row operations; Table Storage allows 100.") => OperationCount = operationCount;

    /// <summary>For a unit of work that exceeds another limit, which the message names (SPEC U-12).</summary>
    public UnitOfWorkTooLargeException(int operationCount, string message)
        : base(message) => OperationCount = operationCount;

    /// <summary>Row operations needed.</summary>
    public int OperationCount { get; }
}

/// <summary>The query would read the whole table and <see cref="IStoreQuery{T}.AllowScan"/> was not called.</summary>
public sealed class ScanNotAllowedException(string table)
    : Exception($"The query reads every partition of {table}. Restrict it to a partition or call AllowScan().");

/// <summary>
/// The query would examine more records than <see cref="IStoreQuery{T}.MaxScanned"/> allows, and the call cannot return a cursor
/// to continue. Page through the query with <see cref="IStoreQuery{T}.PageAsync"/>, or raise the budget.
/// </summary>
public sealed class ScanBudgetExceededException(string table, int maxScanned)
    : Exception($"The query on {table} would examine more than {maxScanned} record(s), the budget of MaxScanned. Page through it with PageAsync, or raise the budget.")
{
    /// <summary>The budget.</summary>
    public int MaxScanned { get; } = maxScanned;
}

/// <summary>A migration threw; later ones did not run.</summary>
public sealed class MigrationFailedException(string migrationId, Exception innerException)
    : Exception($"Migration {migrationId} failed: {innerException.Message}", innerException)
{
    /// <summary>The migration.</summary>
    public string MigrationId { get; } = migrationId;
}

/// <summary>Another instance is still migrating after <see cref="SentinelStorageOptions.MigrationWait"/>.</summary>
public sealed class MigrationLockedException() : Exception("Another instance is running the migrations.");

/// <summary>Another holder still has the lock after the wait.</summary>
public sealed class LockUnavailableException(string name) : Exception($"The lock {name} is held by another instance.")
{
    /// <summary>The lock.</summary>
    public string Name { get; } = name;
}

/// <summary>A lock is no longer held: it expired and was taken over, or it was released.</summary>
public sealed class LockLostException(string name) : Exception($"The lock {name} is no longer held.")
{
    /// <summary>The lock.</summary>
    public string Name { get; } = name;
}

/// <summary>A counter was changed by others too often in a row; nothing was added.</summary>
public sealed class CounterBusyException(CounterKey key) : Exception($"The counter {key.Name} ({key.Scope}) is too busy.")
{
    /// <summary>The counter.</summary>
    public CounterKey Key { get; } = key;
}

/// <summary>Thrown by a job handler when another attempt cannot succeed; the job is recorded as failed at once.</summary>
public sealed class PermanentJobException(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>A record with more distinct elements than an index over elements (<c>IndexEach</c>) allows.</summary>
/// <param name="IndexName">The index.</param>
/// <param name="PartitionKey">The stored PartitionKey of the record.</param>
/// <param name="RowKey">The stored RowKey of the record.</param>
/// <param name="ElementCount">Its number of distinct elements.</param>
public sealed record IndexElementLimitViolation(string IndexName, string PartitionKey, string RowKey, int ElementCount);

/// <summary>
/// <c>ReindexAsync</c> found records with more distinct elements than an index over elements allows (SPEC G-11). The reindex
/// has finished: all indexes are complete, also for these records. Every later write to one of them fails until its
/// collection is within the limit, so shorten or delete them and run the migration again.
/// </summary>
public sealed class IndexElementLimitException(string table, int limit, int recordCount, IReadOnlyList<IndexElementLimitViolation> records)
    : Exception($"{recordCount} record(s) of {table} have more than {limit} distinct elements in an index over elements: "
        + string.Join(", ", records.Select(r => $"{r.IndexName} of ({r.PartitionKey}, {r.RowKey}) has {r.ElementCount}"))
        + (recordCount > records.Count ? $", and {recordCount - records.Count} more" : "")
        + ". The indexes are complete; writes to these records fail until they are within the limit.")
{
    /// <summary>Most records listed in <see cref="Records"/>.</summary>
    public const int MaxListed = 20;

    /// <summary>The table of the store.</summary>
    public string Table { get; } = table;

    /// <summary>The most distinct elements a record may have.</summary>
    public int Limit { get; } = limit;

    /// <summary>The number of records over the limit, counted once per index.</summary>
    public int RecordCount { get; } = recordCount;

    /// <summary>The first <see cref="MaxListed"/> of them.</summary>
    public IReadOnlyList<IndexElementLimitViolation> Records { get; } = records;
}
