using Azure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.Internal;

/// <summary><see cref="IStorageHealth"/>: probes the resources of the manifest through the ports (section H).</summary>
internal sealed class StorageHealthService(IServiceProvider services, IOptions<SentinelStorageOptions> options, TimeProvider time) : IStorageHealth
{
    /// <summary>H-5: the most resources probed at once.</summary>
    private const int MaxParallel = 8;

    private readonly Lock gate = new();
    private readonly ILogger logger = services.GetService<ILoggerFactory>()?.CreateLogger("Bfs.Seed.Storage.Health") ?? NullLogger.Instance;
    private Task<StorageHealthReport>? running;

    public Task<StorageHealthReport> CheckAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // H-6: callers that arrive while a check runs share it. The check has its own time limit, so a caller that gives up
        // does not end it for the others.
        Task<StorageHealthReport> check;
        lock (gate)
        {
            if (running is null || running.IsCompleted)
                running = Task.Run(RunAsync, CancellationToken.None);
            check = running;
        }

        return check.WaitAsync(cancellationToken);
    }

    private async Task<StorageHealthReport> RunAsync()
    {
        var timeout = options.Value.HealthTimeout;
        if (timeout <= TimeSpan.Zero)
            throw new InvalidOperationException("SentinelStorageOptions.HealthTimeout must be positive.");

        var targets = Targets();
        var started = time.GetTimestamp();
        using var limit = new CancellationTokenSource(timeout, time);
        using var slots = new SemaphoreSlim(MaxParallel);
        var resources = await Task.WhenAll(targets.Select(t => CheckAsync(t, slots, limit.Token)));
        var report = new StorageHealthReport(resources, time.GetElapsedTime(started));
        foreach (var failure in report.Failures)
            logger.LogWarning(failure.Exception, "Storage health: {Kind} {Name} is {Status}. {Error}", failure.Kind, failure.Name, failure.Status, failure.Error);
        return report;
    }

    private async Task<StorageResourceHealth> CheckAsync(Target target, SemaphoreSlim slots, CancellationToken limit)
    {
        var started = time.GetTimestamp();
        var hasSlot = false;
        try
        {
            await slots.WaitAsync(limit);
            hasSlot = true;

            // WaitAsync: the limit holds even for a backend that does not watch the token.
            await RunAllAsync(target.Probes, limit).WaitAsync(limit);
            return Result(StorageHealthStatus.Healthy, null);
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            return Result(StorageHealthStatus.TimedOut, null) with { Error = FormattableString.Invariant($"No answer within {options.Value.HealthTimeout.TotalSeconds:0.###} s.") };
        }
        catch (RequestFailedException exception)
        {
            var status = exception.Status switch
            {
                404 => StorageHealthStatus.Missing,
                401 or 403 => StorageHealthStatus.Forbidden,
                _ => StorageHealthStatus.Failed,
            };
            return Result(status, exception) with { Error = $"{exception.Status} {exception.ErrorCode}: {FirstLine(exception.Message)}".Trim() };
        }
        catch (NotSupportedException exception)
        {
            return Result(StorageHealthStatus.NotChecked, exception);
        }
        catch (Exception exception)
        {
            return Result(StorageHealthStatus.Failed, exception);
        }
        finally
        {
            if (hasSlot)
                slots.Release();
        }

        StorageResourceHealth Result(StorageHealthStatus status, Exception? exception) => new(target.Kind, target.Name, status, time.GetElapsedTime(started))
        {
            Exception = exception,
            Error = exception is null ? null : $"{exception.GetType().Name}: {FirstLine(exception.Message)}",
        };
    }

    private static async Task RunAllAsync(IReadOnlyList<Func<CancellationToken, Task>> probes, CancellationToken cancellationToken)
    {
        foreach (var probe in probes)
            await probe(cancellationToken);
    }

    private static string FirstLine(string message) => message.Split('\r', '\n')[0];

    /// <summary>H-2: what is checked, under the names in the storage account.</summary>
    private List<Target> Targets()
    {
        var settings = options.Value;
        var write = settings.HealthChecksWrites;
        var onDemand = settings.HealthOnDemand ?? throw new InvalidOperationException("SentinelStorageOptions.HealthOnDemand is null.");
        var backend = new Lazy<IStorageBackend>(services.GetRequiredService<IStorageBackend>);
        var files = new Lazy<IFileBackend>(services.GetRequiredService<IFileBackend>);
        var queues = new Lazy<IQueueBackend>(services.GetRequiredService<IQueueBackend>);
        var targets = new List<Target>();

        void Add(StorageResourceKind kind, string name, Func<CancellationToken, Task> probe)
        {
            var comparison = kind == StorageResourceKind.Table ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (targets.Find(t => t.Kind == kind && string.Equals(t.Name, name, comparison)) is { } known)
                known.Probes.Add(probe);
            else
                targets.Add(new(kind, name, [probe]));
        }

        var manifest = services.GetRequiredService<IStorageManifest>().Describe();
        var checksFiles = false;
        foreach (var resource in manifest.Resources.Where(r => r.Uses.Any(u => !u.OnDemand || onDemand.Contains(u.Purpose))))
        {
            var name = resource.Name;
            switch (resource.Kind)
            {
                case StorageResourceKind.Table:
                    Add(resource.Kind, name, token => backend.Value.ProbeTableAsync(name, write, token));
                    break;
                case StorageResourceKind.Queue:
                    Add(resource.Kind, name, token => queues.Value.ProbeQueueAsync(name, token));
                    break;
                default:
                    // Long values go through the storage backend, files through the file backend.
                    if (resource.Uses.Any(u => u.Purpose == StoragePurpose.Overflow))
                        Add(resource.Kind, name, token => backend.Value.ProbeContainerAsync(name, write, token));
                    if (resource.Uses.Any(u => u.Purpose == StoragePurpose.Files))
                    {
                        checksFiles = true;
                        Add(resource.Kind, name, token => files.Value.ProbeContainerAsync(name, write, token));
                    }

                    // H-2: raw containers do not depend on the use of tracked files.
                    if (resource.Uses.Any(u => u.Purpose == StoragePurpose.RawFiles))
                        Add(resource.Kind, name, token => files.Value.ProbeContainerAsync(name, write, token));
                    break;
            }
        }

        // What the manifest does not list: further file containers (read only: they may belong to other code), the queue of
        // check messages, and the state table of backups.
        var layout = StorageLayout.Create(services);
        if (checksFiles)
        {
            foreach (var container in settings.FileContainers ?? [])
            {
                var name = layout.Container(container);
                Add(StorageResourceKind.Container, name, token => files.Value.ProbeContainerAsync(name, false, token));
            }
        }

        if (settings.OutboxCheckQueue is { Length: > 0 } checkQueue)
        {
            var name = layout.Queue(checkQueue);
            Add(StorageResourceKind.Queue, name, token => queues.Value.ProbeQueueAsync(name, token));
        }

        if (services.GetService<BackupGate>() is not null)
        {
            var name = BackupStateStore.TableOf(layout, services.GetRequiredService<IOptions<BackupOptions>>().Value);
            Add(StorageResourceKind.Table, name, token => backend.Value.ProbeTableAsync(name, write, token));
        }

        return [.. targets
            .OrderBy(t => t.Kind).ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase).ThenBy(t => t.Name, StringComparer.Ordinal)];
    }

    private sealed record Target(StorageResourceKind Kind, string Name, List<Func<CancellationToken, Task>> Probes);
}
