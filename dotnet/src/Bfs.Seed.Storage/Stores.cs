using System.Linq.Expressions;
using Azure;

namespace Bfs.Seed.Storage;

/// <summary>A value as stored, with the ETag of its row.</summary>
public sealed record Stored<T>(T Value, ETag ETag) where T : class
{
    /// <summary>When the record was created, if the store uses <see cref="StoreBuilder{T}.TrackAdded"/> and knows it; otherwise null.</summary>
    public DateTimeOffset? AddedAt { get; init; }
}

/// <summary>Typed access to all records of one kind in one table. Thread-safe singleton.</summary>
public interface IStore<T> where T : class
{
    /// <summary>The table.</summary>
    string TableName { get; }

    /// <summary>One partition; reads, queries and units of work start here.</summary>
    IPartition<T> In(Key partition);

    /// <summary>Creates a record. Its partition and key come from the value.</summary>
    /// <exception cref="DuplicateKeyException">the key exists</exception>
    /// <exception cref="UniqueConstraintException">a unique index has the value</exception>
    Task<Stored<T>> AddAsync(T value, CancellationToken cancellationToken = default);

    /// <summary>Replaces a record if <paramref name="etag"/> is still current (<see cref="ETag.All"/>: whatever its state, but it must exist).</summary>
    /// <exception cref="ConcurrencyException">changed or deleted since</exception>
    Task<Stored<T>> ReplaceAsync(T value, ETag etag, CancellationToken cancellationToken = default);

    /// <summary>Creates or replaces a record unconditionally.</summary>
    Task<Stored<T>> UpsertAsync(T value, CancellationToken cancellationToken = default);

    /// <summary>Finds a record by an index declared with <see cref="IndexScope.Global"/>.</summary>
    Task<Stored<T>?> FindByUniqueAsync(string indexName, object value, CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of the records added last in the whole table, newest first. Needs
    /// <see cref="StoreBuilder{T}.TrackAdded"/> with acrossPartitions. Short for QueryAllPartitions().NewestFirst().PageAsync().
    /// </summary>
    Task<Page<T>> LatestAsync(int count, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary>A query over every partition. Running it needs <see cref="IStoreQuery{T}.AllowScan"/>.</summary>
    IStoreQuery<T> QueryAllPartitions();
}

/// <summary>One partition of a store.</summary>
public interface IPartition<T> where T : class
{
    /// <summary>Reads one record; null when it does not exist.</summary>
    Task<Stored<T>?> GetAsync(Key key, CancellationToken cancellationToken = default);

    /// <summary>Reads several records; missing ones are left out, duplicates count once, the order is that of <paramref name="keys"/>.</summary>
    Task<IReadOnlyList<Stored<T>>> GetManyAsync(IEnumerable<Key> keys, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads, changes and conditionally writes, again with fresh data after a conflict. <paramref name="change"/>
    /// returns the new value, or null to write nothing. Null when the record does not exist.
    /// </summary>
    Task<Stored<T>?> ModifyAsync(Key key, Func<T, T?> change, CancellationToken cancellationToken = default);

    /// <summary>Deletes a record; false when it did not exist, with an ETag too. Without <paramref name="etag"/> unconditional.</summary>
    /// <exception cref="ConcurrencyException">changed since <paramref name="etag"/></exception>
    Task<bool> DeleteAsync(Key key, ETag? etag = null, CancellationToken cancellationToken = default);

    /// <summary>Finds a record by a unique index of either scope; only records of this partition.</summary>
    Task<Stored<T>?> FindByUniqueAsync(string indexName, object value, CancellationToken cancellationToken = default);

    /// <summary>
    /// One page of the records added last in this partition, newest first. Needs
    /// <see cref="StoreBuilder{T}.TrackAdded"/>. Short for Query().NewestFirst().PageAsync().
    /// </summary>
    Task<Page<T>> LatestAsync(int count, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary>A query over this partition.</summary>
    IStoreQuery<T> Query();

    /// <summary>Starts a unit of work on this table and partition.</summary>
    IUnitOfWork BeginUnitOfWork();
}

/// <summary>
/// Collects writes on one table and partition and commits them atomically. Any kind stored in the same
/// table can take part. Not thread-safe.
/// </summary>
public interface IUnitOfWork
{
    /// <summary>Creates a record on commit.</summary>
    IUnitOfWork Add<T>(T value) where T : class;

    /// <summary>Replaces a record on commit if the ETag is still current.</summary>
    IUnitOfWork Replace<T>(T value, ETag etag) where T : class;

    /// <summary>Creates or replaces a record on commit.</summary>
    IUnitOfWork Upsert<T>(T value) where T : class;

    /// <summary>Deletes a record on commit. With an ETag it must exist unchanged; without one a missing record is fine.</summary>
    IUnitOfWork Delete<T>(Key key, ETag? etag = null) where T : class;

    /// <summary>
    /// Sends a job after the commit, and only if the commit succeeds (SPEC J-8 to J-10). The job type must be declared with
    /// <see cref="SentinelStorageExtensions.AddJobQueue"/>. The check message of J-9 goes to the queue of the job, or for
    /// <see cref="JobWireFormat.Additive"/> to <see cref="SentinelStorageOptions.OutboxCheckQueue"/> if that is set (SPEC J-21).
    /// </summary>
    /// <exception cref="ArgumentException">the job or the options are invalid, as for <see cref="IJobQueue.EnqueueAsync"/></exception>
    IUnitOfWork Enqueue<TJob>(TJob job, JobOptions? options = null) where TJob : class;

    /// <summary>
    /// Sends a text as it is after the commit, and only if the commit succeeds, with the outbox of J-8 to J-10 (SPEC J-15). The
    /// check message goes to <paramref name="queue"/> if it is declared with <see cref="SentinelStorageExtensions.AddJobQueue"/>,
    /// otherwise, and for <see cref="JobWireFormat.Additive"/> if it is set, to <see cref="SentinelStorageOptions.OutboxCheckQueue"/>.
    /// </summary>
    /// <exception cref="ArgumentException">the queue name, text or options are invalid, as for <see cref="IJobQueue.SendRawAsync"/></exception>
    /// <exception cref="InvalidOperationException">the queue is not declared and <see cref="SentinelStorageOptions.OutboxCheckQueue"/> is not set</exception>
    IUnitOfWork EnqueueRaw(string queue, string message, JobOptions? options = null) =>
        throw new NotSupportedException($"{GetType().Name} cannot send raw messages.");

    /// <summary>Writes everything or nothing.</summary>
    Task CommitAsync(CancellationToken cancellationToken = default);
}

/// <summary>An immutable query: every method returns a new one.</summary>
public interface IStoreQuery<T> where T : class
{
    /// <summary>Adds a condition; several are combined with and.</summary>
    IStoreQuery<T> Where(Expression<Func<T, bool>> predicate);

    /// <summary>Orders ascending by the record key or by an ascending index.</summary>
    IStoreQuery<T> OrderBy<TProperty>(Expression<Func<T, TProperty>> property);

    /// <summary>Orders descending by a descending index.</summary>
    IStoreQuery<T> OrderByDescending<TProperty>(Expression<Func<T, TProperty>> property);

    /// <summary>Orders by creation, newest first. Needs <see cref="StoreBuilder{T}.TrackAdded"/>; across partitions with acrossPartitions.</summary>
    IStoreQuery<T> NewestFirst();

    /// <summary>Permits reading the whole table.</summary>
    IStoreQuery<T> AllowScan();

    /// <summary>Permits conditions the server cannot evaluate, such as substring search; matching rows are filtered after reading.</summary>
    IStoreQuery<T> AllowClientEvaluation();

    /// <summary>
    /// Limits how many records one call examines, so that a search whose conditions are checked after reading cannot read a whole
    /// partition or table in one call (SPEC Q-29 to Q-31). Every record the query reads to decide whether it matches counts,
    /// matching or not, expired or not; rows the server has filtered out do not. <see cref="PageAsync"/> then returns what it
    /// found, possibly less than a page or nothing, with a cursor behind the last record examined and
    /// <see cref="Page{T}.ScanBudgetEnded"/>; <see cref="DeleteAllAsync"/> stops with a cursor. The calls that cannot return a
    /// cursor (<see cref="ToListAsync"/>, <see cref="AsAsyncEnumerable"/>, <see cref="FirstOrDefaultAsync"/>,
    /// <see cref="CountAsync"/>, <see cref="NumberedPaging.PageAtAsync{T}(IStoreQuery{T}, int, int, bool, int, CancellationToken)"/>)
    /// throw <see cref="ScanBudgetExceededException"/> instead of returning an incomplete result. A later call replaces an
    /// earlier one. It does not replace <see cref="AllowScan"/>.
    /// </summary>
    /// <param name="count">At least 1.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is below 1</exception>
    IStoreQuery<T> MaxScanned(int count) =>
        throw new NotSupportedException($"{GetType().Name} has no scan budget.");

    /// <summary>
    /// Reads only the properties that <paramref name="selector"/> uses, e.g. <c>Select(x =&gt; new { x.Id, x.Title })</c>: the
    /// other columns are not transferred and their long values not fetched (SPEC Q-26 to Q-28). The selector may only read stored
    /// properties of the record; it is applied to their stored values, and the record itself is not constructed. Conditions and
    /// order are those of this query; what the conditions need is read too. Call it last.
    /// </summary>
    /// <typeparam name="TResult">
    /// A class, e.g. an anonymous type, a record or a string; wrap a single number as <c>new { x.Count }</c>. If the selector
    /// returns null, <see cref="Stored{T}.Value"/> is null.
    /// </typeparam>
    /// <exception cref="NotSupportedException">the selector uses the record other than by reading its stored properties</exception>
    IProjectedQuery<TResult> Select<TResult>(Expression<Func<T, TResult>> selector) where TResult : class =>
        throw new NotSupportedException($"{GetType().Name} cannot select properties.");

    /// <summary>How the query would run. Never throws for missing permissions and never touches storage.</summary>
    QueryPlan Explain();

    /// <summary>Streams all matches.</summary>
    IAsyncEnumerable<Stored<T>> AsAsyncEnumerable(CancellationToken cancellationToken = default);

    /// <summary>All matches.</summary>
    Task<IReadOnlyList<Stored<T>>> ToListAsync(CancellationToken cancellationToken = default);

    /// <summary>First match in query order, or null.</summary>
    Task<Stored<T>?> FirstOrDefaultAsync(CancellationToken cancellationToken = default);

    /// <summary>Number of matches.</summary>
    Task<int> CountAsync(CancellationToken cancellationToken = default);

    /// <summary>One page of matches, starting after <paramref name="cursor"/> of the page before.</summary>
    Task<Page<T>> PageAsync(int size, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes every record that matches, e.g. all records of a tenant with <c>QueryAllPartitions().Where(x =&gt; x.TenantId == id)</c>,
    /// with their index rows, unique values, overflow, newest-first rows and files, as <see cref="IPartition{T}.DeleteAsync"/> does
    /// (SPEC Q-23 to Q-25). Works in batches of one partition each, so memory stays bounded; a crash or cancellation leaves the
    /// batches committed so far, and calling again (with the last cursor, or without) continues. A record changed meanwhile is
    /// deleted only if it still matches; records added while it runs may stay, so stop writing first or call again until it
    /// deletes nothing. Needs <see cref="AllowScan"/> where reading would.
    /// </summary>
    /// <returns>The number of records deleted by this call, and a cursor if <see cref="DeleteAllOptions.MaxRecords"/> stopped it.</returns>
    /// <exception cref="ScanNotAllowedException">the query would read the whole table and <see cref="AllowScan"/> was not called</exception>
    Task<DeleteAllResult> DeleteAllAsync(DeleteAllOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot delete what a query matches.");
}

/// <summary>Options of <see cref="IStoreQuery{T}.DeleteAllAsync"/>.</summary>
public sealed record DeleteAllOptions
{
    /// <summary>Continues behind this position: a cursor of <see cref="DeleteAllResult"/> or <see cref="Page{T}"/> of the same query.</summary>
    public string? Cursor { get; init; }

    /// <summary>Stops after this many matches (at least 1), e.g. to stay within the time of a function; null: until none is left.</summary>
    public int? MaxRecords { get; init; }

    /// <summary>Gets the running total and the cursor after every batch, e.g. to save the cursor for a restart.</summary>
    public IProgress<DeleteAllResult>? Progress { get; init; }
}

/// <summary>Progress or result of <see cref="IStoreQuery{T}.DeleteAllAsync"/>.</summary>
/// <param name="Deleted">Records deleted so far by this call.</param>
/// <param name="Cursor">Where to continue; null in the result when nothing matched any more.</param>
public sealed record DeleteAllResult(int Deleted, string? Cursor);

/// <summary>
/// A query that returns a part of each record, made by <see cref="IStoreQuery{T}.Select"/>. Matches, order, cursors and the
/// scan budget are those of the query it was made from; a cursor of either works for the other (SPEC Q-28).
/// </summary>
/// <typeparam name="TResult">What the selector returns.</typeparam>
public interface IProjectedQuery<TResult> where TResult : class
{
    /// <summary>Streams all matches.</summary>
    IAsyncEnumerable<Stored<TResult>> AsAsyncEnumerable(CancellationToken cancellationToken = default);

    /// <summary>All matches.</summary>
    Task<IReadOnlyList<Stored<TResult>>> ToListAsync(CancellationToken cancellationToken = default);

    /// <summary>First match in query order, or null.</summary>
    Task<Stored<TResult>?> FirstOrDefaultAsync(CancellationToken cancellationToken = default);

    /// <summary>One page of matches, starting after <paramref name="cursor"/> of the page before.</summary>
    Task<Page<TResult>> PageAsync(int size, string? cursor = null, CancellationToken cancellationToken = default);
}

/// <summary>One page; <paramref name="Cursor"/> is null on the last one.</summary>
public sealed record Page<T>(IReadOnlyList<Stored<T>> Items, string? Cursor) where T : class
{
    /// <summary>
    /// True when <see cref="IStoreQuery{T}.MaxScanned"/> stopped the query before it reached the end or filled the page: there are
    /// records it has not examined. <see cref="Items"/> can then hold fewer than asked for, even none, and <see cref="Cursor"/>
    /// continues behind the last record examined (SPEC Q-30).
    /// </summary>
    public bool ScanBudgetEnded { get; init; }
}

/// <summary>How a query reads its rows.</summary>
public enum AccessPath
{
    /// <summary>One record by its full key.</summary>
    PointRead,

    /// <summary>A range of record keys.</summary>
    KeyRange,

    /// <summary>A range of an index, then the records it names.</summary>
    Index,

    /// <summary>Every record of the partition.</summary>
    PartitionScan,

    /// <summary>Every record of the table.</summary>
    TableScan,

    /// <summary>
    /// A query over all partitions that reads only the partitions its conditions on the leading partition parts allow, e.g. all
    /// partitions of one tenant (SPEC Q-21).
    /// </summary>
    PartitionRange,
}

/// <summary>Result of <see cref="IStoreQuery{T}.Explain"/>.</summary>
/// <param name="Path">How the rows are read.</param>
/// <param name="IndexName">The index for <see cref="AccessPath.Index"/>, otherwise null.</param>
/// <param name="RequiresClientEvaluation">A condition needs <see cref="IStoreQuery{T}.AllowClientEvaluation"/>.</param>
public sealed record QueryPlan(AccessPath Path, string? IndexName, bool RequiresClientEvaluation);
