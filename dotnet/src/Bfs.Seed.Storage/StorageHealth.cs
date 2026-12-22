namespace Bfs.Seed.Storage;

/// <summary>
/// Tells whether the tables, blob containers and queues the app needs are there and can be used with the identity of the app
/// (SPEC section H). Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>. A check reads nothing of the
/// app's data, changes nothing and creates nothing. Use it for an endpoint that monitoring calls, not for the liveness probe
/// of a load balancer: a storage outage would take every instance out of service at once.
/// </summary>
public interface IStorageHealth
{
    /// <summary>
    /// Checks every resource of <see cref="IStorageManifest"/> that the registration shows the app needs, in parallel and within
    /// <see cref="SentinelStorageOptions.HealthTimeout"/>. A resource that fails is in the report; the call itself only throws
    /// for a cancelled token and for an invalid configuration.
    /// </summary>
    /// <exception cref="OperationCanceledException">the token was cancelled</exception>
    /// <exception cref="StoreConfigurationException">a name of the configuration is not valid (SPEC S-3)</exception>
    Task<StorageHealthReport> CheckAsync(CancellationToken cancellationToken = default);
}

/// <summary>What a check found for one table, container or queue.</summary>
public enum StorageHealthStatus
{
    /// <summary>It exists and the app can use it.</summary>
    Healthy,

    /// <summary>It does not exist (status 404). The check did not create it.</summary>
    Missing,

    /// <summary>The identity of the app may not read it, or not write to it (status 401 or 403).</summary>
    Forbidden,

    /// <summary>The check failed in another way: the account is not reachable, the service answered with an error.</summary>
    Failed,

    /// <summary>No answer within <see cref="SentinelStorageOptions.HealthTimeout"/>.</summary>
    TimedOut,

    /// <summary>The backend cannot check it (a backend from before the health check). Does not make a report unhealthy.</summary>
    NotChecked,
}

/// <summary>The result of <see cref="IStorageHealth.CheckAsync"/>.</summary>
/// <param name="Resources">One entry per checked table, container and queue: tables first, then containers, then queues, each by name.</param>
/// <param name="Duration">How long the check took.</param>
public sealed record StorageHealthReport(IReadOnlyList<StorageResourceHealth> Resources, TimeSpan Duration)
{
    /// <summary>True if no resource is missing, forbidden, failed or timed out.</summary>
    public bool IsHealthy => Resources.All(r => r.IsHealthy);

    /// <summary>The resources that are not healthy.</summary>
    public IEnumerable<StorageResourceHealth> Failures => Resources.Where(r => !r.IsHealthy);

    /// <summary>
    /// One line for a health endpoint or a log: what failed, by kind, name and status, without the error texts of the service,
    /// e.g. <c>2 of 9 storage resources failed: table orders Missing; queue mail Forbidden</c>.
    /// </summary>
    public string Description => IsHealthy
        ? $"{Resources.Count} storage resources are healthy"
        : $"{Failures.Count()} of {Resources.Count} storage resources failed: {string.Join("; ", Failures.Select(f => f.ToString()))}";
}

/// <summary>The state of one table, container or queue.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Name">Its name in the storage account, with prefix and suffix (SPEC S-1), as in <see cref="StorageResource.Name"/>.</param>
/// <param name="Status">What the check found.</param>
/// <param name="Duration">How long the check of this resource took.</param>
public sealed record StorageResourceHealth(StorageResourceKind Kind, string Name, StorageHealthStatus Status, TimeSpan Duration)
{
    /// <summary>True for <see cref="StorageHealthStatus.Healthy"/> and <see cref="StorageHealthStatus.NotChecked"/>.</summary>
    public bool IsHealthy => Status is StorageHealthStatus.Healthy or StorageHealthStatus.NotChecked;

    /// <summary>
    /// What went wrong, in one line: the status and error code of the service and the start of its message. For operators; it
    /// can name the storage account, so do not show it to anonymous callers. Null for a healthy resource.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>The exception of the failed check; null for a healthy resource and for a timeout.</summary>
    public Exception? Exception { get; init; }

    /// <summary>Kind, name and status, e.g. <c>table orders Missing</c>.</summary>
    public override string ToString() => $"{Kind.ToString().ToLowerInvariant()} {Name} {Status}";
}
