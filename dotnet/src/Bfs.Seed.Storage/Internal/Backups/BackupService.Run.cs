using System.Collections.Concurrent;
using Azure;
using Microsoft.Extensions.Logging;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The backup run (BK-9 to BK-19, BK-46 to BK-53).</summary>
internal sealed partial class BackupService
{
    public async Task<BackupResult> RunAsync(BackupRunOptions? options = null, CancellationToken cancellationToken = default)
    {
        var run = new Run(this, options ?? new BackupRunOptions(), Open());
        try
        {
            var result = await run.ExecuteAsync(cancellationToken);
            Log("Backup", result.Snapshot?.Id, result.Warnings);
            logger.LogInformation(
                "Backup {SnapshotId} ended {Status} after {Duration}: {Passes} pass(es), {Rows} rows read, {Segments} segment(s) and {Blobs} blob(s) written",
                result.Snapshot?.Id ?? "-", result.Status, result.Statistics.Duration, result.Statistics.Passes, result.Statistics.RowsRead,
                result.Statistics.SegmentsWritten, result.Statistics.BlobsCopied);
            var counts = $"{result.Statistics.Passes} pass(es), {result.Snapshot?.Rows ?? 0} rows, {result.Snapshot?.Blobs ?? 0} blobs, {result.Statistics.SegmentsWritten} segment(s) and {result.Statistics.BlobsCopied} blob(s) written";
            await state.RecordAsync(BackupStateStore.Backup, new(Now, result.Status.ToString(), result.Snapshot?.Id, result.Statistics.Duration, Summarize(counts, result.Warnings)));
            if (result.Snapshot is { } snapshot)
                await state.RecordNewestAsync(snapshot.Id, snapshot.Consistency == SnapshotConsistency.Consistent ? snapshot.CapturedAt : null);
            return result;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Backup failed after {Duration}", Now - run.StartedAt);
            await state.RecordAsync(BackupStateStore.Backup, new(Now, "Failed", null, Now - run.StartedAt, $"{exception.GetType().Name}: {exception.Message}"));
            throw;
        }
        finally
        {
            await run.CleanUpAsync();
        }
    }

    /// <summary>The lock row of the migrations (SPEC G-3, G-4), as <see cref="MigrationState"/> writes it.</summary>
    private async Task<bool> IsMigratingAsync(CancellationToken cancellationToken) =>
        await Backend.GetRowAsync(Storage.MigrationsTable, "migrations", "lock", cancellationToken) is { } row
        && row.Columns.GetValueOrDefault("RenewedAt") is DateTimeOffset renewedAt && Now - renewedAt <= Storage.MigrationLease;

    /// <summary>What a pass found in one table.</summary>
    private sealed record TableCapture(TableScope Scope, bool IsMissing, long Rows, List<ManifestSegment> Segments)
    {
        public ManifestTable ToManifest() => new(Scope.Name, Scope.Role, Scope.IsVolatile, IsMissing, Rows, Segments, Scope.Physical);
    }

    /// <summary>One pass over the stable tables, and what its rows refer to (BK-11).</summary>
    private sealed class Pass
    {
        public DateTimeOffset StartedAt { get; init; }

        public List<TableCapture> Tables { get; } = [];

        /// <summary>Blobs named by overflow notes.</summary>
        public HashSet<string> Overflow { get; } = new(StringComparer.Ordinal);

        /// <summary>Files with a tracking row, by declared container and name, and whether a record needs them.</summary>
        public Dictionary<(string Container, string Name), bool> Files { get; } = [];

        public List<string> CompletedMigrations { get; } = [];

        public bool IsSameAs(Pass other) => Tables.Count == other.Tables.Count && Tables.Zip(other.Tables).All(pair =>
            pair.First.IsMissing == pair.Second.IsMissing && pair.First.Segments.Select(s => s.Id).SequenceEqual(pair.Second.Segments.Select(s => s.Id)));

        public IEnumerable<string> DifferingFrom(Pass other) => Tables.Zip(other.Tables)
            .Where(pair => !pair.First.Segments.Select(s => s.Id).SequenceEqual(pair.Second.Segments.Select(s => s.Id))).Select(pair => pair.First.Scope.Name);
    }

    /// <summary>What follows the passes: volatile tables and the containers.</summary>
    private sealed record Completion(List<TableCapture> VolatileTables, List<ManifestContainer> Containers, List<BackupWarning> Missing, bool HasAppendBlobs);

    private sealed class Run(BackupService service, BackupRunOptions runOptions, RepositoryAccess access)
    {
        private readonly string runId = Guid.NewGuid().ToString("N");
        private readonly List<BackupWarning> warnings = [];
        private readonly ConcurrentDictionary<string, long> index = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, bool> written = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> trusted = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> listedBefore = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> leftOut = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim lockGate = new(1);
        private readonly BackupOptions options = service.options;
        private RepositoryLock? held;
        private GateState? announced;
        private DateTimeOffset? gateReleasedAt;
        private bool windowExceeded;
        private bool stopLastedUntilRelease;
        private int passes;
        private long rowsRead;
        private long bytesWritten;
        private long blobsByService;

        public DateTimeOffset StartedAt { get; } = service.Now;

        private DateTimeOffset Now => service.Now;

        private bool IsGateActive => announced is not null && gateReleasedAt is null && Now >= announced.From && Now < announced.Until;

        public async Task<BackupResult> ExecuteAsync(CancellationToken cancellationToken)
        {
            held = await RepositoryLock.TryAcquireAsync(access, service.time, options.RepositoryLockLease, cancellationToken);
            if (held is null)
                return Result(BackupStatus.Busy, null);
            await service.CheckRepositoryAsync(access, create: true, cancellationToken);
            if (await service.IsMigratingAsync(cancellationToken))
                return Result(BackupStatus.Skipped, null);

            var (tables, containers) = service.Scope();
            var existingContainers = await CheckScopeAsync(tables, containers, cancellationToken);
            await LoadRepositoryAsync(cancellationToken);

            // BK-46: what takes long happens before the capture, and its work survives a run that ends early.
            if (!await PreCopyAsync(containers, cancellationToken))
            {
                ReportLeftOut();
                return Result(BackupStatus.Incomplete, null);
            }

            var stable = tables.Where(t => !t.IsVolatile).ToList();
            var (last, previous, completion, isConsistent, isQuiesced) = await CaptureAsync(stable, tables, containers, existingContainers, cancellationToken);
            var windowEnd = Now;
            await ReleaseGateAsync();

            if (!isConsistent)
            {
                var differing = previous is null ? [] : last.DifferingFrom(previous).ToList();
                warnings.Add(new(
                    BackupWarningCode.Fuzzy,
                    $"The capture did not converge within {passes} passes; the snapshot is fuzzy. Tables that kept changing: {(differing.Count == 0 ? "none (a blob was missing)" : string.Join(", ", differing))}.",
                    differing.FirstOrDefault()));
                warnings.AddRange(completion.Missing);
            }

            ReportLeftOut();
            var manifest = new Manifest
            {
                Format = completion.HasAppendBlobs ? Layout.FormatWithAppendBlobs : Layout.FormatVersion,
                Library = typeof(BackupService).Assembly.GetName().Version?.ToString() ?? "",
                SnapshotId = Layout.NewSnapshotId(last.StartedAt),
                SourceId = options.SourceId,
                CapturedAt = last.StartedAt,
                WindowStart = StartedAt,
                WindowEnd = windowEnd,
                Consistency = isConsistent ? SnapshotConsistency.Consistent : SnapshotConsistency.Fuzzy,
                Passes = passes,
                Quiesced = isQuiesced,
                Label = runOptions.Label,
                Tables = [.. last.Tables.Concat(completion.VolatileTables).Select(t => t.ToManifest())],
                Containers = completion.Containers,
                CompletedMigrations = last.CompletedMigrations,
                Stores = service.DeclarationDigests(),
                Warnings = [.. warnings.Select(w => $"{w.Code}: {w.Message}")],
            };

            await CommitAsync(manifest, cancellationToken);
            if (await service.IsMigratingAsync(cancellationToken))
                return Result(BackupStatus.Skipped, null);
            await access.WriteAsync(Layout.Manifest(manifest.SnapshotId), ManifestFile.Write(manifest), cancellationToken);
            return Result(warnings.Count == 0 ? BackupStatus.Succeeded : BackupStatus.SucceededWithWarnings, manifest);
        }

        /// <summary>Withdraws the write stop and gives the lock back, whatever happened.</summary>
        public async Task CleanUpAsync()
        {
            await ReleaseGateAsync();
            if (held is not null)
                await held.ReleaseAsync();
        }

        // Scope and repository

        /// <summary>BK-2: reports what exists but nobody listed, and what is listed but does not exist. Returns the containers that exist, if known.</summary>
        private async Task<HashSet<string>?> CheckScopeAsync(List<TableScope> tables, List<ContainerScope> containers, CancellationToken cancellationToken)
        {
            // BK-58, BK-60: the account is listed under its own names, and it may hold other environments.
            var unlisted = new List<string>();
            if (await service.source.ListTablesAsync(cancellationToken) is { } allTables)
            {
                unlisted.AddRange(allTables.Where(name => !StoreRegistry.IsSameTable(name, service.stateTable)
                    && tables.All(t => !StoreRegistry.IsSameTable(t.Physical, name)) && !service.IsOfOtherNames(name, isTable: true) && !service.IsExcluded(name)).Select(name => $"table {name}"));
            }

            HashSet<string>? existing = null;
            if (await service.source.ListContainersAsync(cancellationToken) is { } allContainers)
            {
                existing = new(allContainers, StringComparer.Ordinal);
                unlisted.AddRange(allContainers.Where(name => containers.All(c => c.Physical != name) && !service.IsOfOtherNames(name, isTable: false) && !service.IsExcluded(name)).Select(name => $"container {name}"));
            }

            if (unlisted.Count > 0 && options.Unlisted == UnlistedPolicy.Fail)
                throw new InvalidOperationException($"The storage holds what no backup covers: {string.Join(", ", unlisted)}. Add it with IncludeTable/IncludeContainer or leave it out with Exclude.");
            if (options.Unlisted == UnlistedPolicy.Warn)
                warnings.AddRange(unlisted.Select(name => new BackupWarning(BackupWarningCode.Unlisted, "Exists in the storage but is neither backed up nor excluded.", name)));
            return existing;
        }

        /// <summary>
        /// What the repository holds, and which of it committed snapshots vouch for (BK-17). Checks on the way that every
        /// snapshot still has its objects (BK-19).
        /// </summary>
        private async Task LoadRepositoryAsync(CancellationToken cancellationToken)
        {
            foreach (var (name, size) in await IndexAsync(access, cancellationToken))
                index[name] = size;

            var snapshots = await LoadSnapshotsAsync(access, cancellationToken);
            warnings.AddRange(snapshots.Incomplete.Select(id => new BackupWarning(BackupWarningCode.IncompleteManifest, "The manifest was never completed; this is not a snapshot.", id)));
            warnings.AddRange(snapshots.Damaged.Select(id => new BackupWarning(BackupWarningCode.Damaged, "The manifest is damaged.", id)));
            var listings = new Dictionary<string, List<(BlobEntry Entry, string ObjectName)>>(StringComparer.Ordinal);
            foreach (var manifest in snapshots.Valid)
            {
                await KeepLockAsync(cancellationToken);
                Dictionary<string, long> objects;
                try
                {
                    objects = await ObjectsOfAsync(access, manifest, listings, cancellationToken);
                }
                catch (BackupRepositoryException exception)
                {
                    warnings.Add(new(BackupWarningCode.Damaged, exception.Message, manifest.SnapshotId));
                    continue;
                }

                var bad = objects.Where(o => !index.TryGetValue(o.Key, out var size) || size != o.Value).Select(o => o.Key).ToList();
                if (bad.Count > 0)
                    warnings.Add(new(BackupWarningCode.Damaged, $"{bad.Count} object(s) are missing or have another size, first: {bad[0]}.", manifest.SnapshotId));
                foreach (var (name, size) in objects)
                    trusted[name] = size;
            }
        }

        /// <summary>
        /// Makes sure an object is in the repository. One that exists is used when a committed snapshot vouches for it or it
        /// has the expected size; otherwise it is what a crashed run left, and is replaced (BK-17).
        /// </summary>
        private async Task<long> EnsureAsync(string name, long size, Func<CancellationToken, Task<bool>> write, CancellationToken cancellationToken)
        {
            if (index.TryGetValue(name, out var found))
            {
                if (trusted.TryGetValue(name, out var vouched) ? vouched == found : found == size)
                    return found;
                await access.DeleteAsync(name, cancellationToken);
                index.TryRemove(name, out _);
            }

            if (!await write(cancellationToken))
                return -1;
            index[name] = size;
            written[name] = true;
            Interlocked.Add(ref bytesWritten, size);
            return size;
        }

        private Task<long> StoreSegmentAsync(SegmentData segment, CancellationToken cancellationToken) => EnsureAsync(
            Layout.Segment(segment.Segment.Id), segment.Content.Length,
            async token =>
            {
                await access.WriteAsync(Layout.Segment(segment.Segment.Id), segment.Content, token);
                return true;
            },
            cancellationToken);

        private async Task KeepLockAsync(CancellationToken cancellationToken)
        {
            await lockGate.WaitAsync(cancellationToken);
            try
            {
                await held!.KeepAsync(cancellationToken);
            }
            finally
            {
                lockGate.Release();
            }
        }

        // Blobs

        private async Task<Dictionary<string, BlobEntry>> ListSourceAsync(string container, CancellationToken cancellationToken)
        {
            var entries = new Dictionary<string, BlobEntry>(StringComparer.Ordinal);
            var others = 0;
            await foreach (var entry in service.source.ListBlobsAsync(container, cancellationToken))
            {
                if (entry.Kind is BlobKind.Block or BlobKind.Append)
                    entries[entry.Name] = entry;
                else
                    others++;
            }

            leftOut[container] = others;
            return entries;
        }

        /// <summary>BK-69: what the last listing of each container held that no backup covers.</summary>
        private void ReportLeftOut() => warnings.AddRange(leftOut.Where(c => c.Value > 0).OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => new BackupWarning(
            BackupWarningCode.BlobsLeftOut, $"{c.Value} blob(s) of container {c.Key} are not backed up: page blobs are not supported.", c.Key)));

        /// <summary>Copies what the repository lacks. False when the time budget ended first (BK-47).</summary>
        private async Task<bool> PreCopyAsync(List<ContainerScope> containers, CancellationToken cancellationToken)
        {
            var deadline = runOptions.TimeBudget is { } budget ? StartedAt + budget : (DateTimeOffset?)null;
            foreach (var container in containers)
            {
                var entries = await ListSourceAsync(container.Name, cancellationToken);
                listedBefore[container.Name] = [.. entries.Keys];
                if ((await CopyAsync(container.Name, entries.Values, deadline, cancellationToken)).OutOfTime)
                    return false;
            }

            return true;
        }

        /// <summary>Copies blobs in parallel (BK-48). Returns the names of those that were gone or had changed.</summary>
        private async Task<(List<string> Failed, bool OutOfTime)> CopyAsync(
            string container, IEnumerable<BlobEntry> entries, DateTimeOffset? deadline, CancellationToken cancellationToken)
        {
            var failed = new ConcurrentBag<string>();
            var outOfTime = false;
            var parallel = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelism), CancellationToken = cancellationToken };
            await Parallel.ForEachAsync(entries.OrderBy(e => e.Name, StringComparer.Ordinal), parallel, async (entry, token) =>
            {
                if (Volatile.Read(ref outOfTime) || (deadline is { } end && Now >= end))
                {
                    Volatile.Write(ref outOfTime, true);
                    return;
                }

                await KeepLockAsync(token);
                if (!await CopyBlobAsync(container, entry, token))
                    failed.Add(entry.Name);
            });
            return ([.. failed], outOfTime);
        }

        private async Task<bool> CopyBlobAsync(string container, BlobEntry entry, CancellationToken cancellationToken)
        {
            var name = Layout.Blob(container, entry.Name, entry.ETag);
            return await EnsureAsync(name, entry.Size, async token =>
            {
                if (access.Repository is IBackupBlobCopier copier && await service.source.GetCopySourceAsync(container, entry.Name, entry.ETag, token) is { } from)
                {
                    try
                    {
                        if (await copier.TryCopyAsync(name, from, token))
                        {
                            Interlocked.Increment(ref blobsByService);
                            return true;
                        }
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        // BK-43: the copy may have taken effect although it threw.
                        if ((await access.FindAsync(name, token))?.Size == entry.Size)
                            return true;
                    }

                    if (await access.FindAsync(name, token) is not null)
                        await access.DeleteAsync(name, token);
                }

                return await access.WriteAsync(name, entry.Size, t => service.source.OpenReadAsync(container, entry, t), token);
            }, cancellationToken) >= 0;
        }

        // Capture

        /// <summary>
        /// BK-9 to BK-14 with the write stop of BK-49 to BK-53: passes until two in a row are equal and every blob their rows
        /// name is captured. The stop only makes that happen sooner; whether the snapshot is consistent is decided by the
        /// comparison alone.
        /// </summary>
        private async Task<(Pass Last, Pass? Previous, Completion Completion, bool IsConsistent, bool IsQuiesced)> CaptureAsync(
            List<TableScope> stable, List<TableScope> tables, List<ContainerScope> containers, HashSet<string>? existingContainers, CancellationToken cancellationToken)
        {
            var maxPasses = Math.Max(2, options.MaxCapturePasses);
            var quiesce = options.Quiesce;
            Pass? previous = null;
            var (previousUnderStop, sawDifference) = (false, false);
            TimeSpan? passDuration = null;
            while (true)
            {
                if (announced is null && (quiesce.Mode == BackupQuiesceMode.Always || (quiesce.Mode == BackupQuiesceMode.WhenNeeded && sawDifference)))
                {
                    await AnnounceAsync(cancellationToken);

                    // The stop needs two passes to prove itself.
                    maxPasses = Math.Max(maxPasses, passes + 2);
                }

                // BK-52: a pass that cannot end within the stop is not worth keeping writers waiting.
                if (IsGateActive && passDuration is { } needed && Now + needed >= announced!.Until)
                    await GiveUpStopAsync();

                var underStop = IsGateActive;
                var pass = new Pass { StartedAt = Now };
                foreach (var table in stable)
                    pass.Tables.Add(await CaptureTableAsync(table, pass, cancellationToken));
                passes++;
                passDuration = Now - pass.StartedAt;
                if (announced is not null && gateReleasedAt is null && Now >= announced.Until)
                    await GiveUpStopAsync();
                underStop &= IsGateActive;

                Completion? completion = null;
                if (previous is not null && pass.IsSameAs(previous))
                {
                    completion = await CompleteAsync(pass, tables, containers, existingContainers, cancellationToken);
                    if (completion.Missing.Count == 0)
                        return (pass, previous, completion, true, underStop && previousUnderStop && (IsGateActive || stopLastedUntilRelease));
                }

                sawDifference |= previous is not null;
                if (passes >= maxPasses)
                    return (pass, previous, completion ?? await CompleteAsync(pass, tables, containers, existingContainers, cancellationToken), false, false);
                (previous, previousUnderStop) = (pass, underStop);
            }
        }

        private async Task<TableCapture> CaptureTableAsync(TableScope table, Pass? pass, CancellationToken cancellationToken)
        {
            var writer = new SegmentWriter(options.SegmentRows, StoreSegmentAsync);
            string? continuation = null;
            do
            {
                await KeepLockAsync(cancellationToken);
                RowPage page;
                try
                {
                    page = await service.Backend.QueryRowsAsync(table.Name, null, 1000, continuation, cancellationToken);
                }
                catch (RequestFailedException exception) when (exception.Status == 404 && continuation is null)
                {
                    if (!warnings.Any(w => w.Code == BackupWarningCode.Missing && w.Subject == table.Name))
                        warnings.Add(new(BackupWarningCode.Missing, "The table is in the scope of backups but does not exist.", table.Name));
                    return new TableCapture(table, true, 0, []);
                }

                foreach (var row in page.Rows)
                {
                    if (pass is not null)
                    {
                        Collect(table, row, pass);

                        // U-14: a large unit of work that is committed and not applied needs its journal and what the journal names.
                        if (table.Role == RoleStore && LargeUnits.JournalBlobOf(row) is not null)
                            pass.Overflow.UnionWith(await LargeUnits.BlobsOfJournalAsync(service.Backend, service.Storage.OverflowContainer, row, cancellationToken));
                    }
                    await writer.AddAsync(row.PartitionKey, row.RowKey, json => SegmentCodec.WriteRow(json, row, table.Name), cancellationToken);
                }

                Interlocked.Add(ref rowsRead, page.Rows.Count);
                continuation = page.Continuation;
            }
            while (continuation is not null);
            await writer.CompleteAsync(cancellationToken);
            return new TableCapture(table, false, writer.Rows, writer.Segments);
        }

        /// <summary>What a row refers to outside its table (BK-11), and the migrations that completed (BK-36).</summary>
        private void Collect(TableScope table, TableRow row, Pass pass)
        {
            switch (table.Role)
            {
                case RoleStore:
                    foreach (var note in OverflowNote.Parse(row))
                        pass.Overflow.Add(note.Blob);
                    break;
                case RoleFiles when row.Columns.GetValueOrDefault("Name") is string name:
                    pass.Files[(service.ContainerOf(row), name)] = row.Columns.GetValueOrDefault("State") is nameof(FileState.Attached) or nameof(FileState.Claimed);
                    break;
                case RoleMigrations when row.Columns.GetValueOrDefault("Id") is string id && row.Columns.ContainsKey("CompletedAt"):
                    pass.CompletedMigrations.Add(id);
                    break;
            }
        }

        /// <summary>
        /// After a stable capture, or the last pass: the volatile tables (BK-4), then the containers. Of the overflow container
        /// a snapshot holds the blobs its rows name, of the files container those with a tracking row or from before the
        /// capture: nothing tracks other blobs, so a restore must not bring them back (BK-34). A blob that a row needs and
        /// that cannot be captured was deleted after the row was read: the capture is not stable (BK-11).
        /// </summary>
        private async Task<Completion> CompleteAsync(
            Pass pass, List<TableScope> tables, List<ContainerScope> containers, HashSet<string>? existingContainers, CancellationToken cancellationToken)
        {
            var volatileTables = new List<TableCapture>();
            foreach (var table in tables.Where(t => t.IsVolatile))
                volatileTables.Add(await CaptureTableAsync(table, null, cancellationToken));

            var missing = new List<BackupWarning>();
            var result = new List<ManifestContainer>();
            var hasAppendBlobs = false;
            foreach (var container in containers)
            {
                var isMissing = existingContainers is not null && !existingContainers.Contains(container.Physical);
                if (isMissing && !warnings.Any(w => w.Code == BackupWarningCode.Missing && w.Subject == container.Name))
                    warnings.Add(new(BackupWarningCode.Missing, "The container is in the scope of backups but does not exist.", container.Name));

                var listed = await ListSourceAsync(container.Name, cancellationToken);
                var before = listedBefore.GetValueOrDefault(container.Name) ?? [];
                var wanted = container.Role switch
                {
                    RoleOverflow => listed.Values.Where(e => pass.Overflow.Contains(e.Name)).ToList(),
                    RoleFiles => listed.Values.Where(e => pass.Files.ContainsKey((container.Name, e.Name)) || before.Contains(e.Name)).ToList(),
                    _ => [.. listed.Values],
                };
                var required = container.Role switch
                {
                    RoleOverflow => pass.Overflow,
                    RoleFiles => pass.Files.Where(f => f.Value && f.Key.Container == container.Name).Select(f => f.Key.Name).ToHashSet(StringComparer.Ordinal),
                    _ => [],
                };

                // The stop protects the library's own containers; an app's own blobs are not written through the library.
                if (containers.SkipWhile(c => c != container).All(c => c.Role == RoleIncluded))
                    await ReleaseGateAsync();
                var failed = (await CopyAsync(container.Name, wanted, null, cancellationToken)).Failed.ToHashSet(StringComparer.Ordinal);
                if (container.Role is RoleIncluded or RoleRaw && failed.Count > 0)
                {
                    // BK-16, BK-67: an app's own blob changed while it was copied; its new version is listed and copied once more.
                    var again = await ListSourceAsync(container.Name, cancellationToken);
                    var retry = again.Values.Where(e => failed.Contains(e.Name)).ToList();
                    foreach (var name in failed)
                        listed.Remove(name);
                    failed = (await CopyAsync(container.Name, retry, null, cancellationToken)).Failed.ToHashSet(StringComparer.Ordinal);
                    foreach (var entry in retry.Where(e => !failed.Contains(e.Name)))
                        listed[entry.Name] = entry;
                    wanted = [.. listed.Values];
                    missing.AddRange(failed.Select(name => new BackupWarning(BackupWarningCode.BlobChanged, "The blob changed again and again while it was copied.", $"{container.Name}/{name}")));
                }

                var captured = wanted.Where(e => !failed.Contains(e.Name)).OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
                hasAppendBlobs |= captured.Any(e => e.Kind == BlobKind.Append);
                var names = captured.Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
                missing.AddRange(required.Where(name => !names.Contains(name)).Order(StringComparer.Ordinal).Select(name => new BackupWarning(
                    BackupWarningCode.MissingBlob, "A captured row names this blob, but it could not be captured.", $"{container.Name}/{name}")));

                var writer = new SegmentWriter(options.SegmentRows, StoreSegmentAsync);
                foreach (var entry in captured)
                {
                    var objectName = Layout.Blob(container.Name, entry.Name, entry.ETag);
                    await writer.AddAsync(entry.Name, "", json => SegmentCodec.WriteBlob(json, entry, objectName), cancellationToken);
                }

                await writer.CompleteAsync(cancellationToken);
                result.Add(new ManifestContainer(container.Name, container.Role, isMissing, captured.Count, captured.Sum(e => e.Size), writer.Segments, container.Physical));
            }

            return new Completion(volatileTables, result, missing, hasAppendBlobs);
        }

        // Write stop

        /// <summary>BK-49: announces the stop to all instances and waits until it begins.</summary>
        private async Task AnnounceAsync(CancellationToken cancellationToken)
        {
            var from = Now + options.Quiesce.Notice;
            announced = new GateState(from, from + options.Quiesce.MaxDuration, runId);
            await service.state.AnnounceGateAsync(announced, cancellationToken);
            service.gate.Set(announced);
            service.logger.LogInformation("Backup: writes stop from {From} until {Until} at the latest", announced.From, announced.Until);
            if (from - Now is var wait && wait > TimeSpan.Zero)
                await Task.Delay(wait, service.time, cancellationToken);
        }

        private async Task GiveUpStopAsync()
        {
            if (!windowExceeded)
            {
                windowExceeded = true;
                warnings.Add(new(
                    BackupWarningCode.QuiesceWindowExceeded,
                    $"The capture did not fit into the write stop of {options.Quiesce.MaxDuration}; it goes on while the app writes."));
            }

            await ReleaseGateAsync();
        }

        private async Task ReleaseGateAsync()
        {
            if (announced is null || gateReleasedAt is not null)
                return;
            stopLastedUntilRelease = IsGateActive;
            gateReleasedAt = Now;
            await Quietly.RunAsync(() => service.state.ClearGateAsync(runId));
            service.gate.Set(null);
        }

        // Commit

        /// <summary>BK-19, BK-24: before the manifest, every object this run wrote for it is looked up, and the lock confirmed.</summary>
        private async Task CommitAsync(Manifest manifest, CancellationToken cancellationToken)
        {
            await held!.ConfirmAsync(cancellationToken);
            var listings = new Dictionary<string, List<(BlobEntry Entry, string ObjectName)>>(StringComparer.Ordinal);
            var needed = await ObjectsOfAsync(access, manifest, listings, cancellationToken);
            foreach (var folder in needed.Keys.Where(written.ContainsKey).Select(Layout.Folder).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            {
                var present = (await access.ListAsync(folder, cancellationToken)).ToDictionary(o => o.Name, o => o.Size, StringComparer.Ordinal);
                foreach (var name in needed.Keys.Where(n => written.ContainsKey(n) && Layout.Folder(n) == folder))
                {
                    if (!present.TryGetValue(name, out var size) || size != needed[name])
                        throw new BackupRepositoryException($"{name} is not in the repository as it was written ({(present.ContainsKey(name) ? $"{size} bytes instead of {needed[name]}" : "missing")}). No snapshot was written; run the backup again.");
                }
            }

            if (needed.Keys.FirstOrDefault(name => !index.ContainsKey(name)) is { } lost)
                throw new BackupRepositoryException($"{lost} is not in the repository. No snapshot was written; run the backup again.");
        }

        private BackupResult Result(BackupStatus status, Manifest? manifest)
        {
            var named = manifest is null ? [] : manifest.Tables.SelectMany(t => t.Segments).Concat(manifest.Containers.SelectMany(c => c.Segments))
                .Select(s => Layout.Segment(s.Id)).Distinct(StringComparer.Ordinal).ToList();
            var segmentsWritten = named.Count(written.ContainsKey);
            var blobsWritten = written.Keys.Count(name => name.StartsWith(Layout.Blobs, StringComparison.Ordinal));
            var stop = announced is null ? TimeSpan.Zero : (gateReleasedAt ?? Now) - announced.From;
            if (announced is not null && stop > options.Quiesce.MaxDuration)
                stop = options.Quiesce.MaxDuration;
            var statistics = new BackupStatistics(
                passes, rowsRead, segmentsWritten, named.Count - segmentsWritten, blobsWritten, Interlocked.Read(ref blobsByService),
                Math.Max(0, (manifest?.Containers.Sum(c => c.Blobs) ?? 0) - blobsWritten), Interlocked.Read(ref bytesWritten), manifest?.Quiesced ?? false,
                stop > TimeSpan.Zero ? stop : TimeSpan.Zero, Now - StartedAt);
            return new BackupResult(status, manifest?.ToInfo(), [.. warnings], statistics);
        }
    }
}
