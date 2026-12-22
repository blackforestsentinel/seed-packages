using System.Globalization;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The repository as the library uses it: every call is repeated on failure with a growing delay (BK-42), and a write whose
/// outcome is unknown is looked up before it counts as failed or is repeated (BK-43). Cancellation is never repeated.
/// </summary>
internal sealed class RepositoryAccess(IBackupRepository repository, BackupOptions options, TimeProvider time)
{
    public IBackupRepository Repository => repository;

    public async Task<List<BackupObject>> ListAsync(string prefix, CancellationToken cancellationToken) =>
        await RetryAsync(async () =>
        {
            var objects = new List<BackupObject>();
            await foreach (var item in repository.ListAsync(prefix, cancellationToken))
                objects.Add(item);
            return objects;
        }, cancellationToken);

    /// <summary>The whole object; null when it does not exist.</summary>
    public async Task<byte[]?> ReadAsync(string name, CancellationToken cancellationToken) =>
        await RetryAsync(async () =>
        {
            await using var stream = await repository.OpenReadAsync(name, cancellationToken);
            if (stream is null)
                return null;
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, cancellationToken);
            return buffer.ToArray();
        }, cancellationToken);

    public Task<Stream?> OpenAsync(string name, CancellationToken cancellationToken) =>
        RetryAsync(() => repository.OpenReadAsync(name, cancellationToken), cancellationToken);

    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken) =>
        RetryAsync(() => repository.DeleteAsync(name, cancellationToken), cancellationToken);

    public Task WriteAsync(string name, byte[] content, CancellationToken cancellationToken) =>
        WriteAsync(name, content.Length, _ => Task.FromResult<Stream?>(new MemoryStream(content, writable: false)), cancellationToken);

    /// <summary>
    /// Creates an object that must not exist yet. After a failure the object is looked up: with the expected size it counts
    /// as written (the answer was lost); otherwise what is there is removed and the write repeated. False when
    /// <paramref name="open"/> returned null: the source is gone, and nothing was written.
    /// </summary>
    public async Task<bool> WriteAsync(string name, long size, Func<CancellationToken, Task<Stream?>> open, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var content = await open(cancellationToken);
                if (content is null)
                    return false;
                await repository.WriteAsync(name, content, cancellationToken);
                return true;
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                var found = await FindAsync(name, cancellationToken);
                if (found?.Size == size)
                    return true;
                if (found is not null)
                    await DeleteAsync(name, cancellationToken);
                if (attempt >= Math.Max(1, options.RepositoryAttempts))
                    throw;
                await DelayAsync(attempt, cancellationToken);
            }
        }
    }

    /// <summary>One object by its listing; null when it does not exist.</summary>
    public async Task<BackupObject?> FindAsync(string name, CancellationToken cancellationToken) =>
        (await ListAsync(Layout.Folder(name), cancellationToken)).FirstOrDefault(item => item.Name == name);

    private async Task<T> RetryAsync<T>(Func<Task<T>> call, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (Exception exception) when (exception is not OperationCanceledException && attempt < Math.Max(1, options.RepositoryAttempts))
            {
                await DelayAsync(attempt, cancellationToken);
            }
        }
    }

    private async Task DelayAsync(int attempt, CancellationToken cancellationToken)
    {
        if (options.RepositoryRetryDelay <= TimeSpan.Zero)
            return;

        // Jitter keeps instances that failed together from trying together again.
        var delay = options.RepositoryRetryDelay * Math.Pow(2, attempt - 1) * (0.8 + (0.4 * Random.Shared.NextDouble()));
        await Task.Delay(delay, time, cancellationToken);
    }
}

/// <summary>
/// The lock of a repository (BK-24) on a store that can only create, list and delete: a holder writes an object of its own
/// whose name carries its expiry, then lists the locks. If it sees another one that has not expired, it removes its own
/// and has lost; a listing shows every completed write, so two holders cannot both see only themselves. Renewing writes a
/// new object and deletes the old one. Time is the library's, not the store's.
/// </summary>
internal sealed class RepositoryLock
{
    private readonly RepositoryAccess access;
    private readonly TimeProvider time;
    private readonly TimeSpan lease;
    private readonly string holder = Guid.NewGuid().ToString("N");
    private string name = "";
    private DateTimeOffset expiresAt;
    private DateTimeOffset renewedAt;

    private RepositoryLock(RepositoryAccess access, TimeProvider time, TimeSpan lease)
    {
        this.access = access;
        this.time = time;
        this.lease = lease;
    }

    private DateTimeOffset Now => time.GetUtcNow();

    /// <summary>Null when another holder has the lock.</summary>
    public static async Task<RepositoryLock?> TryAcquireAsync(RepositoryAccess access, TimeProvider time, TimeSpan lease, CancellationToken cancellationToken)
    {
        var taken = new RepositoryLock(access, time, lease);
        await taken.WriteAsync(cancellationToken);
        if (await taken.OthersAsync(cancellationToken))
        {
            await taken.ReleaseAsync();
            return null;
        }

        return taken;
    }

    /// <summary>Renews the lock when a third of its lease has passed. Called between the steps of a run.</summary>
    /// <exception cref="BackupRepositoryException">the lease ran out: another run may hold the repository</exception>
    public async Task KeepAsync(CancellationToken cancellationToken)
    {
        if (Now >= expiresAt)
            throw Lost();
        if (Now - renewedAt >= lease / 3)
            await RenewAsync(cancellationToken);
    }

    /// <summary>Before a commit: renews and makes sure nobody else holds the repository.</summary>
    public async Task ConfirmAsync(CancellationToken cancellationToken)
    {
        if (Now >= expiresAt)
            throw Lost();
        await RenewAsync(cancellationToken);
        if (await OthersAsync(cancellationToken))
            throw Lost();
    }

    /// <summary>Never throws; a lock that could not be removed expires.</summary>
    public Task ReleaseAsync() => Quietly.RunAsync(() => access.Repository.DeleteAsync(name, CancellationToken.None));

    private async Task RenewAsync(CancellationToken cancellationToken)
    {
        var old = name;
        await WriteAsync(cancellationToken);
        if (old != name)
            await Quietly.RunAsync(() => access.Repository.DeleteAsync(old, CancellationToken.None));
    }

    private async Task WriteAsync(CancellationToken cancellationToken)
    {
        var now = Now;
        var expiry = now + lease;
        var next = $"{Layout.Locks}{expiry.ToUnixTimeMilliseconds().ToString("D15", CultureInfo.InvariantCulture)}-{holder}";
        if (next != name)
            await access.WriteAsync(next, Encoding.UTF8.GetBytes($"{{\"holder\":\"{holder}\",\"expiresAt\":\"{expiry:O}\"}}"), cancellationToken);
        (name, expiresAt, renewedAt) = (next, expiry, now);
    }

    /// <summary>True when another holder's lock has not expired. Expired ones are removed on the way.</summary>
    private async Task<bool> OthersAsync(CancellationToken cancellationToken)
    {
        var others = false;
        foreach (var item in await access.ListAsync(Layout.Locks, cancellationToken))
        {
            var text = item.Name[Layout.Locks.Length..];
            if (text.EndsWith(holder, StringComparison.Ordinal))
                continue;
            if (text.Length <= 15 || !long.TryParse(text.AsSpan(0, 15), NumberStyles.None, CultureInfo.InvariantCulture, out var expiry))
                continue;
            if (DateTimeOffset.FromUnixTimeMilliseconds(expiry) <= Now)
                await Quietly.RunAsync(() => access.Repository.DeleteAsync(item.Name, CancellationToken.None));
            else
                others = true;
        }

        return others;
    }

    private static BackupRepositoryException Lost() => new("The lock of the repository was lost; another run may hold it. Nothing was committed.");
}
