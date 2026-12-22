namespace Bfs.Seed.Storage;

/// <summary>A change to stored data that runs once per storage account. Must tolerate being run again after a failure.</summary>
public interface IMigration
{
    /// <summary>Unique and permanent; migrations run in ordinal order of their ids, e.g. 2026-12-16-user-index.</summary>
    string Id { get; }

    /// <summary>Does the work.</summary>
    Task UpAsync(IMigrationContext context, CancellationToken cancellationToken);
}

/// <summary>What a running migration works with.</summary>
public interface IMigrationContext
{
    /// <summary>Raw rows and blobs.</summary>
    IStorageBackend Backend { get; }

    /// <summary>The last saved checkpoint of this migration, from an earlier failed run too; null when there is none.</summary>
    string? Checkpoint { get; }

    /// <summary>A registered store.</summary>
    IStore<T> Store<T>() where T : class;

    /// <summary>Persists progress and extends the lock.</summary>
    Task SaveCheckpointAsync(string checkpoint, CancellationToken cancellationToken = default);

    /// <summary>
    /// Makes the index rows of a store match its records: adds missing ones, removes orphans. For an index
    /// declared after records existed. Returns the number of records read.
    /// </summary>
    /// <exception cref="UniqueConstraintException">existing records share a unique value</exception>
    Task<int> ReindexAsync<T>(CancellationToken cancellationToken = default) where T : class;
}

/// <summary>Runs the registered migrations.</summary>
public interface IMigrationRunner
{
    /// <summary>Runs all migrations that have not completed yet and returns their ids in the order they ran.</summary>
    /// <exception cref="MigrationFailedException">a migration threw</exception>
    /// <exception cref="MigrationLockedException">another instance holds the lock</exception>
    Task<IReadOnlyList<string>> RunAsync(CancellationToken cancellationToken = default);
}
