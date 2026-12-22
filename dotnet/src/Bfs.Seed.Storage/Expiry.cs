namespace Bfs.Seed.Storage;

/// <summary>
/// Removes records that have expired (declared with <c>ExpiresAt</c> or <see cref="StoreBuilder{T}.ExpireAfter"/>) for good,
/// with their index rows, unique values, long values and files. Expired records are invisible already; purging frees the space.
/// It reads only what is due, never a whole table, unless the store declares <see cref="ExpiryOptions.PurgeByScan"/>. Call it from a timer, e.g. nightly; it can run on several instances at once
/// and alongside writes. A record it cannot remove does not stop the others: the first failure is thrown at the end, and the
/// next purge tries again.
/// Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>. See SPEC section E.
/// </summary>
public interface IExpiredRecords
{
    /// <summary>Purges the expired records of every store that declares an expiry; returns the number removed.</summary>
    Task<int> PurgeAsync(CancellationToken cancellationToken = default);

    /// <summary>Purges the expired records of one store; returns the number removed.</summary>
    /// <exception cref="InvalidOperationException">the type is not registered or does not expire</exception>
    Task<int> PurgeAsync<T>(CancellationToken cancellationToken = default) where T : class;
}

/// <summary>
/// Runs before an expired record is deleted, e.g. to delete blobs the record owns and the library does not track. Registered with
/// <see cref="SentinelStorageExtensions.AddExpiryHandler{T, THandler}"/> and resolved in a service scope of its own per record.
/// It runs for every removal of an expired record: by <see cref="IExpiredRecords"/>, and by a write that finds the record in its
/// way, which then waits for it. It does not run when the app deletes a record that has not expired. See SPEC E-9.
/// </summary>
/// <remarks>
/// It can run more than once for the same record - after a failure, or in two purges at once - so it must be repeatable: treat what is
/// gone already as done. Work with what the record names, not with its key alone: by the time a slow handler is done, another
/// instance may have removed the record and added a new one under the same key.
/// </remarks>
public interface IExpiryHandler<T> where T : class
{
    /// <summary>
    /// Runs before the record is deleted. If it throws, the record stays and the next purge tries again; a write that wanted to
    /// remove the record fails with the exception and changes nothing.
    /// </summary>
    /// <param name="record">The whole record as stored, long values included.</param>
    /// <param name="cancellationToken">That of the purge or the write.</param>
    Task BeforePurgeAsync(T record, CancellationToken cancellationToken);
}

/// <summary>Choices for <see cref="StoreBuilder{T}.ExpiresAt(System.Linq.Expressions.Expression{Func{T, object}}, Action{ExpiryOptions})"/>.</summary>
public sealed class ExpiryOptions
{
    internal ExpiryOptions()
    {
    }

    internal bool IsPurgedByScan { get; private set; }

    /// <summary>
    /// Purging looks through the partitions of the store for records whose property is due, with a filter on the server, instead of
    /// reading rows that list the records by expiry. Writes save the call that lists a record, and purging also finds records that a
    /// release without the expiry wrote or changed. The price: each purge makes the service read all records of the store, so it
    /// suits small tables. Not together with <see cref="StoreBuilder{T}.ExpireAfter"/> (SPEC E-10).
    /// </summary>
    public ExpiryOptions PurgeByScan()
    {
        IsPurgedByScan = true;
        return this;
    }
}
