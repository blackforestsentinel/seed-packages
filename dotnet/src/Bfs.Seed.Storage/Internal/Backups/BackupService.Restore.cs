using System.Globalization;
using System.Runtime.CompilerServices;
using Azure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Restore (BK-31 to BK-38, BK-66).</summary>
internal sealed partial class BackupService
{
    public async Task<RestoreResult> RestoreAsync(string snapshotId, RestoreOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshotId);
        var started = Now;
        var access = Open();
        try
        {
            await CheckRepositoryAsync(access, create: false, cancellationToken);
            var manifest = await FindManifestAsync(access, snapshotId, cancellationToken)
                ?? throw new BackupRepositoryException($"Snapshot {snapshotId} does not exist in the repository.");

            var marker = await state.GetMarkerAsync(cancellationToken);
            if (marker is { IsCompleted: false } && marker.SnapshotId != snapshotId)
                throw new RestoreInProgressException(marker.SnapshotId);
            if (marker is { IsCompleted: true } && marker.SnapshotId == snapshotId && BackupStateStore.FromJson<RestoreResult>(marker.Report) is { } done)
                return done;

            await CheckMigrationsAsync(manifest, options ?? new RestoreOptions());
            if (marker is not { IsCompleted: false })
            {
                // BK-31: nothing is written into storage that holds data.
                await EnsureEmptyAsync(manifest, cancellationToken);
                LogOtherNames(manifest);
                marker = new RestoreMarkerRow(snapshotId, false, Now, null, null, null);
                await state.WriteMarkerAsync(marker, cancellationToken);
                logger.LogInformation("Restore of snapshot {SnapshotId} captured {CapturedAt} begins", snapshotId, manifest.CapturedAt);
            }
            else
            {
                logger.LogInformation(
                    "Restore of snapshot {SnapshotId} continues {Where}", snapshotId,
                    marker.Progress is null ? $"at checkpoint {marker.Checkpoint ?? "start"}" : "behind the comparison with the snapshot");
            }

            var result = await new Restore(this, access, manifest, options ?? new RestoreOptions(), marker).ExecuteAsync(started, cancellationToken);
            var stored = result with { Warnings = [.. result.Warnings.Take(20)], Integrity = result.Integrity with { Errors = [.. result.Integrity.Errors.Take(20)] } };
            await state.WriteMarkerAsync(marker with { IsCompleted = true, CompletedAt = Now, Report = BackupStateStore.ToJson(stored) }, cancellationToken);

            Log("Restore", snapshotId, result.Warnings);
            foreach (var error in result.Integrity.Errors)
                logger.LogError("Restore {SnapshotId}: {Error}", snapshotId, error);
            logger.LogInformation(
                "Restore of snapshot {SnapshotId} done after {Duration}: {Rows} rows, {Blobs} blobs, {Outbox} outbox row(s) dropped",
                snapshotId, result.Duration, result.RowsRestored, result.BlobsRestored, result.OutboxRowsDropped);
            var counts = $"{result.RowsRestored} rows, {result.BlobsRestored} blobs, {result.OutboxRowsDropped} outbox row(s) dropped, {result.Integrity.Errors.Count} integrity error(s)";
            await state.RecordAsync(BackupStateStore.Restore, new(Now, "Restored", snapshotId, result.Duration, Summarize(counts, result.Warnings)));
            return result;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Restore of snapshot {SnapshotId} failed after {Duration}", snapshotId, Now - started);
            await state.RecordAsync(BackupStateStore.Restore, new(Now, "Failed", snapshotId, Now - started, $"{exception.GetType().Name}: {exception.Message}"));
            throw;
        }
    }

    /// <summary>BK-36: data newer than the code is refused; migrations the snapshot lacks run at the next start.</summary>
    private async Task CheckMigrationsAsync(Manifest manifest, RestoreOptions restoreOptions)
    {
        if (restoreOptions.AllowNewerData || manifest.CompletedMigrations.Count == 0)
            return;
        await using var scope = services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var known = scope.ServiceProvider.GetServices<IMigration>().Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        if (manifest.CompletedMigrations.Where(id => !known.Contains(id)).ToList() is { Count: > 0 } unknown)
        {
            throw new RestoreIncompatibleException(
                $"Snapshot {manifest.SnapshotId} holds data of migrations this app does not know: {string.Join(", ", unknown)}. Restore with a newer version of the app, or set AllowNewerData.");
        }
    }

    private async Task EnsureEmptyAsync(Manifest manifest, CancellationToken cancellationToken)
    {
        foreach (var table in manifest.Tables)
        {
            string? continuation = null;
            do
            {
                var page = await Backend.QueryRowsAsync(table.Name, null, 1, continuation, cancellationToken);
                if (page.Rows.Count > 0)
                    throw new RestoreTargetNotEmptyException($"Table {names.Table(table.Name)}");
                continuation = page.Continuation;
            }
            while (continuation is not null);
        }

        foreach (var container in manifest.Containers)
        {
            await foreach (var _ in source.ListBlobsAsync(container.Name, cancellationToken))
                throw new RestoreTargetNotEmptyException($"Container {names.Container(container.Name)}");
        }
    }

    /// <summary>BK-59: tells where the tables and containers go that had other names in the storage of the snapshot.</summary>
    private void LogOtherNames(Manifest manifest)
    {
        foreach (var table in manifest.Tables.Where(t => t.StorageName is not null && !StoreRegistry.IsSameTable(t.StorageName, names.Table(t.Name))))
            logger.LogInformation("Restore {SnapshotId}: table {Name} was {From} in the storage of the snapshot and is restored as {To}", manifest.SnapshotId, table.Name, table.StorageName, names.Table(table.Name));
        foreach (var container in manifest.Containers.Where(c => c.StorageName is not null && c.StorageName != names.Container(c.Name)))
            logger.LogInformation("Restore {SnapshotId}: container {Name} was {From} in the storage of the snapshot and is restored as {To}", manifest.SnapshotId, container.Name, container.StorageName, names.Container(container.Name));
    }

    /// <summary>
    /// Counts what the reindexer writes, by where it writes (BK-38). Not counted: gate and journal, which every batch to a
    /// partition of a table with large units carries (SPEC U-9) and which are no repair.
    /// </summary>
    private sealed class CountingBackend(IStorageBackend inner) : IStorageBackend
    {
        public long InRecordPartitions { get; private set; }

        public long InReservedPartitions { get; private set; }

        public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
            inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken);

        public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken);

        public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            inner.GetColumnsAsync(table, partitionKey, rowKey, columns, cancellationToken);

        public Task<RowPage> QueryColumnsAsync(
            string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            inner.QueryColumnsAsync(table, filter, columns, maxRows, continuation, cancellationToken);

        public async Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
        {
            var etags = await inner.ExecuteAsync(table, operations, cancellationToken);
            if (operations[0].PartitionKey.StartsWith(LibraryKeys.Reserved, StringComparison.Ordinal))
                InReservedPartitions += operations.Count;
            else
                InRecordPartitions += operations.Count(o => o.RowKey is not (LargeUnits.GateRow or LargeUnits.JournalRow));
            return etags;
        }

        public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
            inner.WriteBlobAsync(container, name, content, cancellationToken);

        public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            inner.ReadBlobAsync(container, name, cancellationToken);

        public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            inner.DeleteBlobAsync(container, name, cancellationToken);
    }

    private sealed class Restore(BackupService service, RepositoryAccess access, Manifest manifest, RestoreOptions restoreOptions, RestoreMarkerRow marker)
    {
        private const int MaxProblems = 50;

        /// <summary>The marker is one row of a table: it keeps this many errors of the comparison and tells how many more there were.</summary>
        private const int MaxErrorsKept = 20;

        private readonly List<string> problems = [];
        private readonly List<BackupWarning> warnings = [];
        private readonly HashSet<string> overflow = new(StringComparer.Ordinal);
        private readonly HashSet<(string Container, string Name)> files = [];
        private readonly List<BackupWarning> interruptions = [];
        private long outboxDropped;
        private long locksReleased;

        public async Task<RestoreResult> ExecuteAsync(DateTimeOffset started, CancellationToken cancellationToken)
        {
            // BK-66: the storage is compared with the snapshot once, when it holds what the restore wrote and nothing else.
            // The steps behind the comparison change it, so a restore that is called again after it goes on with these
            // steps and neither writes nor compares rows and blobs again.
            var progress = marker.Progress is null
                ? await WriteAndCompareAsync(cancellationToken)
                : BackupStateStore.FromJson<RestoreProgress>(marker.Progress) ?? throw new InvalidOperationException(
                    $"The marker of the restore of snapshot {manifest.SnapshotId} in table {service.state.Table} cannot be read, so the restore cannot go on. "
                    + "Empty the storage and the marker, and restore again.");
            var integrity = await CompleteAsync(progress, cancellationToken);

            if (progress.OutboxDropped > 0)
                warnings.Add(new(BackupWarningCode.Restore, $"{progress.OutboxDropped} job(s) were committed but not sent when the snapshot was captured. They were not restored and are not sent."));
            if (integrity.IndexRowsRepaired + integrity.OtherRowsRepaired > 0)
                warnings.Add(new(BackupWarningCode.Restore, $"{integrity.IndexRowsRepaired} index row(s) and {integrity.OtherRowsRepaired} claim or newest-first row(s) were repaired."));
            warnings.AddRange(interruptions);
            return new RestoreResult(
                manifest.SnapshotId, manifest.Consistency, progress.Rows, progress.Blobs, progress.OutboxDropped, progress.LocksReleased, integrity, service.Now - started, warnings);
        }

        /// <summary>
        /// BK-32, BK-33, BK-37: writes blobs and rows, as far as an earlier attempt has not, and compares the storage with the
        /// snapshot. Returns after the marker says that they are equal (BK-66); nothing else has changed the storage until then.
        /// </summary>
        private async Task<RestoreProgress> WriteAndCompareAsync(CancellationToken cancellationToken)
        {
            // BK-32: blobs before rows, as a write stores a blob before the row that names it (SPEC M-6).
            var blobs = await RestoreBlobsAsync(cancellationToken);
            await RestoreRowsAsync(cancellationToken);

            var rows = 0L;
            foreach (var table in manifest.Tables.Where(t => !t.IsMissing))
                rows += await VerifyTableAsync(table, cancellationToken);

            var errors = new List<string>();
            foreach (var blob in await VerifyBlobsAsync(cancellationToken))
            {
                var text = $"A restored row names the blob {blob}, which the snapshot does not hold.";
                if (manifest.Consistency == SnapshotConsistency.Consistent)
                    problems.Add(text);
                else
                    errors.Add(text);
            }

            // Before anything completes or repairs: what differs from the snapshot stays as it is, for a person to look at.
            if (problems.Count > 0)
                throw new RestoreVerificationException(problems);

            if (errors.Count > MaxErrorsKept)
                errors = [.. errors.Take(MaxErrorsKept), $"{errors.Count - MaxErrorsKept} more blob(s) that restored rows name are not in the snapshot."];
            var progress = new RestoreProgress(rows, blobs, outboxDropped, locksReleased, errors, new Dictionary<string, StoreRepairs>());
            await SaveAsync(progress, cancellationToken);
            return progress;
        }

        private Task SaveAsync(RestoreProgress progress, CancellationToken cancellationToken)
        {
            marker = marker with { Progress = BackupStateStore.ToJson(progress) };
            return service.state.WriteMarkerAsync(marker, cancellationToken);
        }

        private async Task<long> RestoreBlobsAsync(CancellationToken cancellationToken)
        {
            var listings = new Dictionary<string, List<(BlobEntry Entry, string ObjectName)>>(StringComparer.Ordinal);
            var count = 0L;
            foreach (var container in manifest.Containers)
            {
                var entries = new List<(BlobEntry Entry, string ObjectName)>();
                foreach (var segment in container.Segments)
                    entries.AddRange(await ReadListingAsync(access, segment, listings, cancellationToken));
                count += entries.Count;
                if (entries.Count == 0)
                    continue;

                // BK-33: what an earlier attempt put in place stays.
                var present = await TargetBlobsAsync(container.Name, cancellationToken);
                var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, service.options.MaxParallelism), CancellationToken = cancellationToken };
                await Parallel.ForEachAsync(entries.Where(e => present.GetValueOrDefault(e.Entry.Name, -1) != e.Entry.Size), parallel, async (item, token) =>
                {
                    await using var content = await access.OpenAsync(item.ObjectName, token)
                        ?? throw new BackupRepositoryException($"{item.ObjectName}, the blob {container.Name}/{item.Entry.Name} of snapshot {manifest.SnapshotId}, is missing in the repository.");
                    await service.source.WriteBlobAsync(container.Name, item.Entry, content, token);
                });
            }

            return count;
        }

        private async Task RestoreRowsAsync(CancellationToken cancellationToken)
        {
            var (fromTable, fromSegment) = marker.Checkpoint?.Split(':') is [var t, var s]
                ? (int.Parse(t, CultureInfo.InvariantCulture), int.Parse(s, CultureInfo.InvariantCulture))
                : (0, 0);
            for (var tableIndex = fromTable; tableIndex < manifest.Tables.Count; tableIndex++)
            {
                var table = manifest.Tables[tableIndex];
                for (var segmentIndex = tableIndex == fromTable ? fromSegment : 0; segmentIndex < table.Segments.Count; segmentIndex++)
                {
                    var batch = new List<RowOperation>();
                    var size = 0L;
                    foreach (var line in await ReadSegmentAsync(access, table.Segments[segmentIndex], cancellationToken))
                    {
                        if (Transform(table, SegmentCodec.ReadRow(line), count: false) is not { } row)
                            continue;
                        var operation = new RowOperation(RowOperationKind.Upsert, row.PartitionKey, row.RowKey, row.Columns);
                        var operationSize = RowSize.OfOperation(operation);

                        // SPEC B-2, B-3: one partition, at most 100 operations and 4 MiB.
                        if (batch.Count > 0 && (batch[0].PartitionKey != row.PartitionKey || batch.Count == RowSize.MaxOperations || size + operationSize > RowSize.MaxBatch))
                        {
                            await service.Backend.ExecuteAsync(table.Name, batch, cancellationToken);
                            (batch, size) = ([], 0);
                        }

                        batch.Add(operation);
                        size += operationSize;
                    }

                    if (batch.Count > 0)
                        await service.Backend.ExecuteAsync(table.Name, batch, cancellationToken);

                    // BK-33: upserts can be repeated, so a restore continues at the segment after the last one saved.
                    marker = marker with { Checkpoint = $"{tableIndex}:{segmentIndex + 1}" };
                    await service.state.WriteMarkerAsync(marker, cancellationToken);
                }
            }

            marker = marker with { Checkpoint = $"{manifest.Tables.Count}:0" };
            await service.state.WriteMarkerAsync(marker, cancellationToken);
        }

        /// <summary>
        /// What a restore writes for a captured row; null: nothing (BK-34, BK-35). Outbox rows are dropped: a kept row would be
        /// sent by a check message that is still in a queue (SPEC J-9), and the owner decided that no job is sent again. The
        /// journal of a committed large unit of work says that the unit is applied without its jobs (SPEC U-14), from the
        /// first moment the row is in the table: whoever completes the unit, the restore or a check message, writes no outbox
        /// row. The lock of the migrations is dropped. Locks come back free, with a token beyond any given out since the
        /// snapshot (SPEC L-7).
        /// </summary>
        private TableRow? Transform(ManifestTable table, TableRow row, bool count)
        {
            switch (table.Role)
            {
                case RoleStore when Outbox.IsJob(row.RowKey, row.Columns) && service.IsOfAStore(table.Name, row.PartitionKey):
                    if (count)
                        outboxDropped++;
                    return null;
                case RoleStore when LargeUnits.JournalBlobOf(row) is not null && service.IsOfAStore(table.Name, row.PartitionKey):
                    return row with { Columns = new Dictionary<string, object>(row.Columns) { [LargeUnits.NoJobsColumn] = true } };
                case RoleMigrations when row is { PartitionKey: "migrations", RowKey: "lock" }:
                    return null;
                case RoleCounters when restoreOptions.SequenceJump > 0 && row.RowKey == SequenceService.ValueRow
                    && row.PartitionKey.StartsWith(SequenceService.PartitionPrefix, StringComparison.Ordinal) && row.Columns.GetValueOrDefault(SequenceService.Value) is long value:
                    // BK-63: beyond what was handed out after the snapshot; never beyond the end.
                    var jumped = value > long.MaxValue - restoreOptions.SequenceJump ? long.MaxValue : value + restoreOptions.SequenceJump;
                    return row with { Columns = new Dictionary<string, object>(row.Columns) { [SequenceService.Value] = jumped } };
                case RoleLocks when row.RowKey == LockService.LockRow && row.Columns.ContainsKey(LockService.Token):
                    if (count && LockService.HolderOf(row) is not null)
                        locksReleased++;
                    return row with { Columns = new Dictionary<string, object> { [LockService.Token] = LockService.TokenOf(row) + restoreOptions.FencingTokenJump } };
                default:
                    return row;
            }
        }

        /// <summary>BK-37: the table is read back and compared row by row with what the snapshot says it must hold. Returns its rows.</summary>
        private async Task<long> VerifyTableAsync(ManifestTable table, CancellationToken cancellationToken)
        {
            var rows = 0L;
            var differences = 0;
            await using var expected = ExpectedAsync(table, cancellationToken).GetAsyncEnumerator(cancellationToken);
            await using var actual = ActualAsync(table.Name, cancellationToken).GetAsyncEnumerator(cancellationToken);
            var (hasExpected, hasActual) = (await expected.MoveNextAsync(), await actual.MoveNextAsync());
            while (hasExpected || hasActual)
            {
                var order = !hasExpected ? 1 : !hasActual ? -1 : Compare(expected.Current, actual.Current);
                if (order == 0)
                {
                    rows++;
                    if (SegmentCodec.Describe(expected.Current) != SegmentCodec.Describe(actual.Current))
                        Differs($"has other content than in the snapshot", actual.Current);
                    (hasExpected, hasActual) = (await expected.MoveNextAsync(), await actual.MoveNextAsync());
                }
                else if (order < 0)
                {
                    Differs("is in the snapshot but was not restored", expected.Current);
                    hasExpected = await expected.MoveNextAsync();
                }
                else
                {
                    Differs("is in the table but not in the snapshot", actual.Current);
                    hasActual = await actual.MoveNextAsync();
                }
            }

            if (differences > 3)
                problems.Add($"Table {table.Name}: {differences} rows differ in all.");
            return rows;

            void Differs(string what, TableRow row)
            {
                if (++differences <= 3 && problems.Count < MaxProblems)
                    problems.Add($"Table {table.Name}: the row ({row.PartitionKey}, {row.RowKey}) {what}.");
            }
        }

        private static int Compare(TableRow left, TableRow right) =>
            string.CompareOrdinal(left.PartitionKey, right.PartitionKey) is not 0 and var byPartition ? byPartition : string.CompareOrdinal(left.RowKey, right.RowKey);

        private async IAsyncEnumerable<TableRow> ExpectedAsync(ManifestTable table, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var segment in table.Segments)
            {
                foreach (var line in await ReadSegmentAsync(access, segment, cancellationToken))
                {
                    if (Transform(table, SegmentCodec.ReadRow(line), count: true) is not { } row)
                        continue;
                    if (table.Role == RoleStore)
                    {
                        overflow.UnionWith(OverflowNote.Parse(row).Select(n => n.Blob));
                        if (LargeUnits.JournalBlobOf(row) is { } journal)
                        {
                            overflow.Add(journal);

                            // BK-35: the jobs that the unit has not written as rows yet are dropped with it. The blob is the
                            // one of the snapshot: blobs are restored before rows, and nothing completes the unit before
                            // the comparison is over (BK-66).
                            if (row.Columns.ContainsKey(LargeUnits.NoJobsColumn))
                                outboxDropped += await LargeUnits.JobsLeftInJournalAsync(service.Backend, service.Storage.OverflowContainer, row, cancellationToken);
                        }
                    }
                    else if (table.Role == RoleFiles && row.Columns.GetValueOrDefault("Name") is string name
                        && row.Columns.GetValueOrDefault("State") is nameof(FileState.Attached) or nameof(FileState.Claimed))
                        files.Add((service.ContainerOf(row), name));
                    yield return row;
                }
            }
        }

        private async IAsyncEnumerable<TableRow> ActualAsync(string table, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            string? continuation = null;
            do
            {
                var page = await service.Backend.QueryRowsAsync(table, null, 1000, continuation, cancellationToken);
                foreach (var row in page.Rows)
                    yield return row;
                continuation = page.Continuation;
            }
            while (continuation is not null);
        }

        /// <summary>BK-37 for blobs, and the references of BK-38. Returns the blobs that restored rows name but the snapshot does not hold.</summary>
        private async Task<List<string>> VerifyBlobsAsync(CancellationToken cancellationToken)
        {
            var listings = new Dictionary<string, List<(BlobEntry Entry, string ObjectName)>>(StringComparer.Ordinal);
            var missing = new List<string>();
            foreach (var container in manifest.Containers)
            {
                var present = await TargetBlobsAsync(container.Name, cancellationToken);
                foreach (var segment in container.Segments)
                {
                    foreach (var (entry, _) in await ReadListingAsync(access, segment, listings, cancellationToken))
                    {
                        if (present.GetValueOrDefault(entry.Name, -1) != entry.Size && problems.Count < MaxProblems)
                            problems.Add($"Container {container.Name}: the blob {entry.Name} {(present.ContainsKey(entry.Name) ? "has another size than in the snapshot" : "was not restored")}.");
                    }
                }

                IEnumerable<string> referenced = container.Role switch
                {
                    RoleOverflow => overflow,
                    RoleFiles => files.Where(f => f.Container == container.Name).Select(f => f.Name),
                    _ => [],
                };
                missing.AddRange(referenced.Where(name => !present.ContainsKey(name)).Order(StringComparer.Ordinal).Select(name => $"{container.Name}/{name}"));
            }

            return missing;
        }

        private async Task<Dictionary<string, long>> TargetBlobsAsync(string container, CancellationToken cancellationToken)
        {
            var present = new Dictionary<string, long>(StringComparer.Ordinal);
            await foreach (var entry in service.source.ListBlobsAsync(container, cancellationToken))
                present[entry.Name] = entry.Size;
            return present;
        }

        /// <summary>
        /// The steps behind the comparison with the snapshot (BK-66). Each of them can be repeated by a restore that is called
        /// again: a batch of a unit is applied once whoever applies it (SPEC U-11), and the repair writes nothing where index
        /// rows fit their records. BK-38: the library's own repair compares every registered store with its index rows,
        /// claims and newest-first rows, as after a crash. A consistent snapshot must need no repair in the partitions of
        /// records, where index rows are written in one batch with their record; claims and newest-first rows may be left
        /// over or missing as after a crash.
        /// </summary>
        private async Task<IntegrityReport> CompleteAsync(RestoreProgress progress, CancellationToken cancellationToken)
        {
            var errors = new List<string>(progress.Errors);
            var isConsistent = manifest.Consistency == SnapshotConsistency.Consistent;

            // U-19: a large unit of work that was committed and not applied at T is completed first. That is the write going on,
            // not a repair, so it is not counted below.
            try
            {
                var recovering = new StorageCore(service.Backend, service.ports.Files, service.storageOptions, service.time, service.registry, service.jobs, service.services);
                await recovering.Units.RecoverAsync(table => manifest.Tables.Any(t => !t.IsMissing && StoreRegistry.IsSameTable(t.Name, table)), cancellationToken);
            }
            catch (Exception exception) when (exception is UnreadableRecordException or PartitionBusyException)
            {
                problems.Add($"A unit of work that was under way in the snapshot cannot be completed: {exception.Message}");
            }

            // Every attempt compares every store, so the restore that completes has seen them all sound. What earlier
            // attempts repaired comes from the marker.
            var records = 0L;
            var stores = new Dictionary<string, StoreRepairs>(progress.Stores, StringComparer.Ordinal);
            var models = service.registry.All.Where(m => manifest.Tables.Any(t => !t.IsMissing && StoreRegistry.IsSameTable(t.Name, m.Table))).ToList();
            foreach (var model in models)
            {
                // An attempt that dies while it compares a store takes its counts along. Noted before it writes, the next
                // attempt knows that the counts of this store are not complete.
                var key = StoreKey(model);
                var before = stores.GetValueOrDefault(key) ?? new StoreRepairs(0, 0, false, false);
                stores[key] = before with { IsOpen = true, WasInterrupted = before.WasInterrupted || before.IsOpen };
                await SaveAsync(progress with { Stores = stores }, cancellationToken);

                // The core applies the names of the storage account itself.
                var counting = new CountingBackend(service.ports.Backend);
                var core = new StorageCore(counting, service.ports.Files, service.storageOptions, service.time, service.registry, service.jobs, service.services);
                try
                {
                    records += await new Reindexer(core, model, _ => Task.CompletedTask).RunAsync(cancellationToken);
                }
                catch (Exception exception) when (exception is UniqueConstraintException or ArgumentException or UnreadableRecordException)
                {
                    // A fuzzy snapshot can hold what no repair makes sound (BK-14); a person decides, and calls again.
                    problems.Add($"Store {model.Type.Name} in table {model.Table} cannot be made sound: {exception.Message}");
                }

                stores[key] = stores[key] with
                {
                    IsOpen = false,
                    InRecordPartitions = before.InRecordPartitions + counting.InRecordPartitions,
                    InReservedPartitions = before.InReservedPartitions + counting.InReservedPartitions,
                };
            }

            await SaveAsync(progress with { Stores = stores }, cancellationToken);
            if (problems.Count > 0)
                throw new RestoreVerificationException(problems);

            var declarations = service.DeclarationDigests();
            foreach (var model in models)
            {
                var repairs = stores[StoreKey(model)];
                var isSameDeclaration = manifest.Stores.GetValueOrDefault(StoreKey(model)) == declarations[StoreKey(model)];
                if (isConsistent && isSameDeclaration && repairs.InRecordPartitions > 0)
                    errors.Add($"Store {model.Type.Name} in table {model.Table}: {repairs.InRecordPartitions} index row(s) did not match their records although the snapshot is consistent. They were repaired; the backup that wrote the snapshot should be looked at.");
                if (repairs.WasInterrupted)
                {
                    interruptions.Add(new(
                        BackupWarningCode.RestoreInterrupted,
                        $"An earlier attempt of this restore ended while it compared store {model.Type.Name} with its index rows. Rows it repaired there are not counted; the store was compared again and is sound.",
                        model.Table));
                }
            }

            return new IntegrityReport(records, stores.Values.Sum(r => r.InRecordPartitions), stores.Values.Sum(r => r.InReservedPartitions), errors);
        }
    }
}
