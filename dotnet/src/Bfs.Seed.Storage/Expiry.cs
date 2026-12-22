namespace Bfs.Seed.Storage;

/// <summary>
/// Removes records that have expired (<see cref="StoreBuilder{T}.ExpiresAt"/>, <see cref="StoreBuilder{T}.ExpireAfter"/>) for good,
/// with their index rows, unique values, long values and files. Expired records are invisible already; purging frees the space.
/// It reads only what is due, never a whole table. Call it from a timer, e.g. nightly; it can run on several instances at once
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
