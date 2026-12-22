using Microsoft.Extensions.Hosting;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Runs the migrations before any other hosted service starts (G-7).</summary>
internal sealed class MigrationStartup(IMigrationRunner runner) : IHostedLifecycleService
{
    private bool hasRun;

    public Task StartingAsync(CancellationToken cancellationToken) => RunOnceAsync(cancellationToken);

    /// <summary>For hosts that only know IHostedService.</summary>
    public Task StartAsync(CancellationToken cancellationToken) => RunOnceAsync(cancellationToken);

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (hasRun)
            return;
        await runner.RunAsync(cancellationToken);
        hasRun = true;
    }
}
