namespace Bfs.Seed.Storage.Internal;

internal sealed class MigrationContext(StorageCore core, MigrationState state, string id, string? checkpoint) : IMigrationContext
{
    public IStorageBackend Backend => core.Backend;

    public string? Checkpoint { get; private set; } = checkpoint;

    public IStore<T> Store<T>() where T : class => new Store<T>(core);

    public async Task SaveCheckpointAsync(string checkpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(checkpoint);
        await state.SaveCheckpointAsync(id, checkpoint, cancellationToken);
        Checkpoint = checkpoint;
    }

    public Task<int> ReindexAsync<T>(CancellationToken cancellationToken = default) where T : class =>
        new Reindexer(core, core.Require(typeof(T)), KeepLockAsync).RunAsync(cancellationToken);

    /// <summary>The migration cannot save checkpoints while the library works for it.</summary>
    private Task KeepLockAsync(CancellationToken cancellationToken) => state.RenewAsync(cancellationToken);
}
