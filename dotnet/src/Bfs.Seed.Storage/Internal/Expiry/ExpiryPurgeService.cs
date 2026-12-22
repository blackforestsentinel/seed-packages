using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The interval of <see cref="SentinelStorageExtensions.AddExpiryPurge"/>.</summary>
internal sealed record ExpiryPurgeOptions(TimeSpan Interval);

/// <summary>
/// E-8: purges expired records every interval of the registered <see cref="TimeProvider"/>, starting one interval after the host
/// has started. A failed purge is logged and tried again at the next interval.
/// </summary>
internal sealed class ExpiryPurgeService(IExpiredRecords expired, ExpiryPurgeOptions options, TimeProvider time, IServiceProvider services) : BackgroundService
{
    private readonly ILogger logger = services.GetService<ILoggerFactory>()?.CreateLogger("Bfs.Seed.Storage.Expiry") ?? NullLogger.Instance;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (true)
            {
                await Task.Delay(options.Interval, time, stoppingToken);
                try
                {
                    var count = await expired.PurgeAsync(stoppingToken);
                    if (count > 0)
                        logger.LogInformation("Purged {Count} expired record(s)", count);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Purging expired records failed; trying again in {Interval}", options.Interval);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host stops.
        }
    }
}
