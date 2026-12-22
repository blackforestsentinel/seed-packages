using Microsoft.Extensions.Logging;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Which snapshots a prune removes (BK-21 to BK-23).</summary>
internal static class Retention
{
    /// <param name="snapshots">Newest first.</param>
    /// <param name="retention">The rules.</param>
    /// <param name="now">The time ages count to.</param>
    public static (List<Manifest> Remove, List<BackupWarning> Warnings) Decide(IReadOnlyList<Manifest> snapshots, BackupRetention retention, DateTimeOffset now)
    {
        var remove = new List<Manifest>();
        var warnings = new List<BackupWarning>();
        var newestConsistent = snapshots.FirstOrDefault(s => s.Consistency == SnapshotConsistency.Consistent);
        for (var i = 0; i < snapshots.Count; i++)
        {
            var snapshot = snapshots[i];

            // BK-23: when backups stop working, these are the only restorable states.
            var isProtected = i == 0 || snapshot == newestConsistent;
            if (retention.MaxAge is { } maxAge && now - snapshot.CapturedAt > maxAge)
            {
                if (isProtected && retention.KeepNewestBeyondMaxAge)
                {
                    warnings.Add(new(
                        BackupWarningCode.RetentionExceeded,
                        $"Captured {snapshot.CapturedAt:u}, older than the maximum age of {maxAge}, but kept: it is the newest{(i == 0 ? "" : " consistent")} snapshot. Backups seem to have stopped; a person decides.",
                        snapshot.SnapshotId));
                }
                else
                {
                    remove.Add(snapshot);
                }
            }
            else if (i >= retention.KeepLast && !isProtected)
            {
                remove.Add(snapshot);
            }
        }

        return (remove, warnings);
    }
}

/// <summary>Pruning (BK-24 to BK-30).</summary>
internal sealed partial class BackupService
{
    public async Task<PruneResult> PruneAsync(PruneOptions? options = null, CancellationToken cancellationToken = default)
    {
        var dryRun = (options ?? new PruneOptions()).DryRun;
        var started = Now;
        var access = Open();
        var held = await RepositoryLock.TryAcquireAsync(access, time, this.options.RepositoryLockLease, cancellationToken);
        if (held is null)
            return new PruneResult(BackupStatus.Busy, dryRun, [], 0, 0, 0, []);
        try
        {
            var result = await PruneAsync(access, held, dryRun, cancellationToken);
            Log("Prune", null, result.Warnings);
            logger.LogInformation(
                "Prune{DryRun} removed {Snapshots} snapshot(s) and {Objects} object(s) of {Bytes} bytes; {Kept} unreferenced object(s) stay for now",
                dryRun ? " (dry run)" : "", result.RemovedSnapshots.Count, result.ObjectsDeleted, result.BytesDeleted, result.ObjectsKept);
            if (!dryRun)
            {
                var counts = $"{result.RemovedSnapshots.Count} snapshot(s) and {result.ObjectsDeleted} object(s) of {result.BytesDeleted} bytes removed";
                await state.RecordAsync(BackupStateStore.Prune, new(Now, result.Status.ToString(), null, Now - started, Summarize(counts, result.Warnings)));
            }

            return result;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Prune failed after {Duration}", Now - started);
            if (!dryRun)
                await state.RecordAsync(BackupStateStore.Prune, new(Now, "Failed", null, Now - started, $"{exception.GetType().Name}: {exception.Message}"));
            throw;
        }
        finally
        {
            await held.ReleaseAsync();
        }
    }

    private async Task<PruneResult> PruneAsync(RepositoryAccess access, RepositoryLock held, bool dryRun, CancellationToken cancellationToken)
    {
        await CheckRepositoryAsync(access, create: false, cancellationToken);
        var snapshots = await LoadSnapshotsAsync(access, cancellationToken);

        // BK-26: a snapshot that cannot be read may need any object; nothing is deleted until a person has looked.
        if (snapshots.Damaged.Count > 0)
            throw new BackupRepositoryException($"The manifest of snapshot {snapshots.Damaged[0]} is damaged. Nothing was deleted; restore the manifest or remove its folder.");

        var (remove, warnings) = Retention.Decide(snapshots.Valid, options.Retention, Now);
        warnings.AddRange(snapshots.Incomplete.Select(id => new BackupWarning(BackupWarningCode.IncompleteManifest, "The manifest was never completed; it is swept after the grace period.", id)));

        var needed = new HashSet<string>(StringComparer.Ordinal);
        var listings = new Dictionary<string, List<(BlobEntry Entry, string ObjectName)>>(StringComparer.Ordinal);
        foreach (var manifest in snapshots.Valid.Except(remove))
        {
            await held.KeepAsync(cancellationToken);
            needed.UnionWith((await ObjectsOfAsync(access, manifest, listings, cancellationToken)).Keys);
        }

        var valid = snapshots.Valid.Select(m => Layout.Snapshots + m.SnapshotId + "/").ToList();
        var garbage = (await access.ListAsync(Layout.Segments, cancellationToken)).Concat(await access.ListAsync(Layout.Blobs, cancellationToken))
            .Where(o => !needed.Contains(o.Name))
            .Concat((await access.ListAsync(Layout.Snapshots, cancellationToken)).Where(o => !valid.Any(folder => o.Name.StartsWith(folder, StringComparison.Ordinal))))
            .ToList();

        // BK-70: before the first snapshot, segments and blobs are the work of runs that go on where the last one ended. They
        // stay until a snapshot names them, but not beyond the time a deletion promise allows (BK-27).
        var hasSnapshot = snapshots.Valid.Count > 0;
        bool IsDue(BackupObject item) => item.LastModified is { } written && Now - written >= options.SweepGrace
            && (hasSnapshot || item.Name.StartsWith(Layout.Snapshots, StringComparison.Ordinal) || (options.Retention.MaxAge is { } maxAge && Now - written >= maxAge));
        var sweep = garbage.Where(IsDue).ToList();
        if (garbage.Count(o => o.LastModified is null) is > 0 and var ageless)
            warnings.Add(new(BackupWarningCode.NotSwept, $"{ageless} unreferenced object(s) stay because the repository does not tell their age."));

        long deleted = 0, bytes = 0;
        if (dryRun)
        {
            (deleted, bytes) = (sweep.Count, sweep.Sum(o => o.Size));
        }
        else
        {
            // BK-26: manifests first. From then on the snapshots do not exist, wherever the prune stops.
            foreach (var manifest in remove)
            {
                await held.KeepAsync(cancellationToken);
                await access.DeleteAsync(Layout.Manifest(manifest.SnapshotId), cancellationToken);
                logger.LogInformation("Prune removed snapshot {SnapshotId} captured {CapturedAt}", manifest.SnapshotId, manifest.CapturedAt);
            }

            foreach (var item in sweep)
            {
                await held.KeepAsync(cancellationToken);
                await access.DeleteAsync(item.Name, cancellationToken);
                deleted++;
                bytes += item.Size;
            }
        }

        var status = warnings.Count == 0 ? BackupStatus.Succeeded : BackupStatus.SucceededWithWarnings;
        return new PruneResult(status, dryRun, [.. remove.Select(m => m.ToInfo())], deleted, bytes, garbage.Count - sweep.Count, warnings);
    }
}
