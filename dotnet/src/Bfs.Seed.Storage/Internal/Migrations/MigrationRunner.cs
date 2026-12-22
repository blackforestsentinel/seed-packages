using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Internal;

internal sealed class MigrationRunner(StorageCore core, IServiceScopeFactory scopes) : IMigrationRunner
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public async Task<IReadOnlyList<string>> RunAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var scope = scopes.CreateAsyncScope();
        var migrations = scope.ServiceProvider.GetServices<IMigration>().OrderBy(m => m.Id, StringComparer.Ordinal).ToList();
        if (migrations.Any(m => string.IsNullOrWhiteSpace(m.Id)))
            throw new InvalidOperationException("A migration has no id.");
        if (migrations.GroupBy(m => m.Id, StringComparer.Ordinal).FirstOrDefault(g => g.Count() > 1) is { } twins)
            throw new InvalidOperationException($"Several migrations have the id {twins.Key}.");
        if (migrations.Count == 0)
            return [];

        var state = new MigrationState(core);
        if (!await HasPendingAsync(state, migrations, cancellationToken))
            return [];
        try
        {
            return await WaitForLockAsync(state, migrations, cancellationToken)
                ? await RunPendingAsync(state, migrations, cancellationToken)
                : [];
        }
        finally
        {
            await state.ReleaseAsync();
        }
    }

    private static async Task<bool> HasPendingAsync(MigrationState state, List<IMigration> migrations, CancellationToken cancellationToken)
    {
        var history = await state.ReadHistoryAsync(cancellationToken);
        return migrations.Any(m => !IsCompleted(history, m));
    }

    private static bool IsCompleted(Dictionary<string, MigrationRecord> history, IMigration migration) =>
        history.GetValueOrDefault(migration.Id) is { IsCompleted: true };

    /// <summary>False if another instance has done everything in the meantime.</summary>
    private async Task<bool> WaitForLockAsync(MigrationState state, List<IMigration> migrations, CancellationToken cancellationToken)
    {
        var deadline = core.Now + core.Options.MigrationWait;
        while (!await state.TryLockAsync(cancellationToken))
        {
            var remaining = deadline - core.Now;
            if (remaining <= TimeSpan.Zero)
                throw new MigrationLockedException();
            await Task.Delay(remaining < PollInterval ? remaining : PollInterval, core.Time, cancellationToken);
            if (!await HasPendingAsync(state, migrations, cancellationToken))
                return false;
        }

        return true;
    }

    private async Task<IReadOnlyList<string>> RunPendingAsync(MigrationState state, List<IMigration> migrations, CancellationToken cancellationToken)
    {
        // Read again: another instance may have finished some before it gave up the lock.
        var history = await state.ReadHistoryAsync(cancellationToken);
        var completed = new List<string>();
        foreach (var migration in migrations.Where(m => !IsCompleted(history, m)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completed.Count > 0)
                await state.RenewAsync(cancellationToken);
            var context = new MigrationContext(core, state, migration.Id, history.GetValueOrDefault(migration.Id)?.Checkpoint);
            try
            {
                await migration.UpAsync(context, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                throw new MigrationFailedException(migration.Id, exception);
            }

            // The work is done, so a cancellation now must not make it run again.
            await state.CompleteAsync(migration.Id, CancellationToken.None);
            completed.Add(migration.Id);
        }

        return completed;
    }
}
