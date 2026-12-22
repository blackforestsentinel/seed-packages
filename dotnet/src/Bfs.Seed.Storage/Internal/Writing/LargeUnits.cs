using System.Collections.Concurrent;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>How a batch of a table with large units of work proves that no large unit is under way in its partition.</summary>
internal enum GateMode
{
    /// <summary>The table has no large units of work.</summary>
    None,

    /// <summary>The batch replaces the gate row, which fails while a large unit has removed it.</summary>
    Check,

    /// <summary>The partition has neither gate nor journal yet; the batch creates both.</summary>
    Initialize,
}

/// <summary>What became of a large unit of work.</summary>
internal enum UnitOutcome
{
    /// <summary>Certainly not committed: nothing of it will ever be written.</summary>
    NotCommitted,

    /// <summary>The answer of the commit got lost and reading again did not tell.</summary>
    Unknown,

    /// <summary>Committed: it is applied completely, by this instance or by any other.</summary>
    Committed,
}

/// <summary>A partition locked for a large unit of work that is being prepared.</summary>
internal sealed class UnitLock(string table, string partitionKey, string unit, long generation, ETag etag, DateTimeOffset at)
{
    public string Table => table;

    public string PartitionKey => partitionKey;

    /// <summary>Identifies the unit in the journal row and names its blob.</summary>
    public string Unit => unit;

    /// <summary>Units committed in the partition before this one.</summary>
    public long Generation => generation;

    /// <summary>The journal row as this instance wrote it last.</summary>
    public ETag ETag { get; set; } = etag;

    public DateTimeOffset At { get; set; } = at;

    public UnitOutcome Outcome { get; set; } = UnitOutcome.NotCommitted;
}

/// <summary>
/// Units of work beyond one batch (U-8 to U-20). Two reserved rows per partition carry the protocol:
/// <list type="bullet">
/// <item>The gate row exists exactly while no large unit is under way. Every other write of the library to the partition
/// replaces it unconditionally in its own batch, which costs no call and fails as a whole while the gate is gone.</item>
/// <item>The journal row is idle, locked (a unit reads and checks, nothing is written yet) or committed (the operations lie
/// in a blob and are applied batch by batch; each batch also moves the position in the journal row, conditionally, so every
/// batch is applied exactly once whoever applies it).</item>
/// </list>
/// Gate and journal change together in one batch. After the commit nothing can fail any more: the operations are
/// unconditional and nobody else writes to the partition, so whoever meets a committed journal completes it.
/// </summary>
internal sealed class LargeUnits(StorageCore core) : IUnitRecovery
{
    /// <summary>Row operations a single batch keeps free for gate and journal (U-9).</summary>
    public const int ReservedOperations = 2;

    /// <summary>U-12.</summary>
    public const int MaxOperations = 5000;

    /// <summary>U-12, counted as B-3 counts a batch.</summary>
    public const long MaxJournalBytes = 32_000_000;

    /// <summary>Operations of the unit per batch; one more moves the journal on.</summary>
    public const int ChunkOperations = RowSize.MaxOperations - 1;

    public const string GateRow = "~wg";
    public const string JournalRow = "~wj";

    /// <summary>Partition of the rows that name the units under way and their partitions, for <see cref="RecoverAsync(CancellationToken)"/>. The row key is the unit.</summary>
    public const string MarkerPartition = "~w";

    private const string PartitionColumn = "P";
    private const string OverColumn = "Over";

    private const string StateColumn = "State";
    private const string GenerationColumn = "Gen";
    private const string UnitColumn = "Unit";
    private const string AtColumn = "At";
    private const string NextColumn = "Next";
    private const string ChunksColumn = "Chunks";
    private const string LastColumn = "Last";

    /// <summary>
    /// On the journal row of a committed unit that a restore wrote (BK-35): the batches of the unit are applied without the
    /// rows of its jobs, whoever applies them, so no check message finds one to send. The column goes with the unit.
    /// </summary>
    public const string NoJobsColumn = "NoJobs";

    private const string Idle = "idle";
    private const string Locked = "locked";
    private const string Committed = "committed";

    private const int MaxRounds = 200;
    private const int MaxReadAttempts = 20;
    private const int MaxKnownPartitions = 10_000;

    private static readonly IReadOnlyDictionary<string, object> NoColumns = new Dictionary<string, object>();

    private readonly ConcurrentDictionary<string, bool> tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<(string Table, string PartitionKey), long> generations = new();

    /// <summary>True if writes and reads of the partition take part in the protocol.</summary>
    public bool Guards(string table, string partitionKey) =>
        !partitionKey.StartsWith(LibraryKeys.Reserved, StringComparison.Ordinal) && tables.GetOrAdd(table, core.Registry.UsesLargeUnits);

    public static string BlobName(string unit) => "unit-" + unit;

    /// <summary>
    /// The blob a row needs outside its table: that of a journal row of a committed unit that is not applied yet. A copy of the
    /// table without it could never be completed (U-14), so a backup takes it along like a long value.
    /// </summary>
    public static string? JournalBlobOf(TableRow row) =>
        row.RowKey == JournalRow && row.Columns.GetValueOrDefault(StateColumn) is Committed && row.Columns.GetValueOrDefault(UnitColumn) is string unit
            ? BlobName(unit)
            : null;

    /// <summary>
    /// <see cref="JournalBlobOf"/> and the blobs of long values that the operations in it name: the records that will refer to
    /// them are not written yet. Only the journal if it is gone, which means the unit has been completed since the row was read.
    /// </summary>
    /// <summary>
    /// BK-35: the jobs that the journal of a committed unit still carries: the rows of jobs in the batches that are not applied.
    /// Zero if its blob is gone.
    /// </summary>
    public static async Task<int> JobsLeftInJournalAsync(IStorageBackend backend, string container, TableRow row, CancellationToken cancellationToken)
    {
        if (JournalBlobOf(row) is not { } journal || await backend.ReadBlobAsync(container, journal, cancellationToken) is not { } content)
            return 0;
        return JournalCodec.Read(row.PartitionKey, content).Skip(new Journal(row).Next).Sum(chunk => chunk.Count(operation => Outbox.IsJob(operation.RowKey, operation.Columns)));
    }

    public static async Task<IReadOnlyList<string>> BlobsOfJournalAsync(IStorageBackend backend, string container, TableRow row, CancellationToken cancellationToken)
    {
        if (JournalBlobOf(row) is not { } journal)
            return [];
        var blobs = new List<string> { journal };
        if (await backend.ReadBlobAsync(container, journal, cancellationToken) is { } content)
        {
            foreach (var operation in JournalCodec.Read(row.PartitionKey, content).SelectMany(chunk => chunk).Where(o => o.Columns is not null))
                blobs.AddRange(OverflowNote.Parse(new TableRow(operation.PartitionKey, operation.RowKey, default, operation.Columns!)).Select(note => note.Blob));
        }

        return blobs;
    }

    public static IReadOnlyList<RowOperation> GateOperations(string partitionKey, GateMode mode) => mode switch
    {
        GateMode.Check => [new RowOperation(RowOperationKind.Replace, partitionKey, GateRow, NoColumns, ETag.All)],
        GateMode.Initialize =>
        [
            new RowOperation(RowOperationKind.Insert, partitionKey, GateRow, NoColumns),
            new RowOperation(RowOperationKind.Insert, partitionKey, JournalRow, IdleColumns(0, null)),
        ],
        _ => [],
    };

    /// <summary>Executes a batch of library rows in a partition, with the gate if the table has one (U-17).</summary>
    /// <exception cref="RowOperationException">an operation of the caller was rejected; its index is that in <paramref name="operations"/></exception>
    public async Task<IReadOnlyList<ETag>> ExecuteAsync(string table, string partitionKey, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken)
    {
        if (!Guards(table, partitionKey))
            return await core.Backend.ExecuteAsync(table, operations, cancellationToken);

        var mode = GateMode.Check;
        var wait = new GateWait(core, table, partitionKey);
        while (true)
        {
            var gate = GateOperations(partitionKey, mode);
            try
            {
                var etags = await core.Backend.ExecuteAsync(table, [.. gate, .. operations.Take(RowSize.MaxOperations - gate.Count)], cancellationToken);
                if (operations.Count <= RowSize.MaxOperations - gate.Count)
                    return [.. etags.Skip(gate.Count)];

                // The caller filled the batch; the rest follows on its own.
                try
                {
                    var rest = await ExecuteAsync(table, partitionKey, [.. operations.Skip(etags.Count - gate.Count)], cancellationToken);
                    return [.. etags.Skip(gate.Count), .. rest];
                }
                catch (RowOperationException exception)
                {
                    throw new RowOperationException(exception.Status, exception.FailedIndex + etags.Count, exception);
                }
            }
            catch (RowOperationException exception) when (exception.FailedIndex < gate.Count)
            {
                mode = await ResolveAsync(table, partitionKey, wait, cancellationToken);
            }
            catch (RowOperationException exception)
            {
                throw new RowOperationException(exception.Status, exception.FailedIndex - gate.Count, exception);
            }
        }
    }

    /// <summary>
    /// After a batch failed at the gate: completes or waits for the unit that is under way and tells how to try again.
    /// </summary>
    /// <exception cref="PartitionBusyException">another instance still prepares a unit after the wait</exception>
    public async Task<GateMode> ResolveAsync(string table, string partitionKey, GateWait wait, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            wait.Round();
            var journal = await ReadJournalAsync(table, partitionKey, cancellationToken);
            if (journal is null)
                return GateMode.Initialize;

            switch (journal.State)
            {
                case Committed:
                    await CompleteAsync(table, partitionKey, journal, cancellationToken);
                    return GateMode.Check;
                case Locked when IsExpired(journal):
                    await TakeOverAsync(table, partitionKey, journal, cancellationToken);
                    return GateMode.Check;
                case Locked:
                    await wait.DelayAsync(cancellationToken);
                    break;
                default:
                    // Idle twice in a row without a change in between: the gate row itself is missing. Somebody outside the library removed it.
                    if (wait.SawIdle(journal.Row.ETag))
                        await ReopenAsync(table, partitionKey, journal.Row.ETag, journal.Row.Columns, cancellationToken);
                    return GateMode.Check;
            }
        }
    }

    /// <summary>Closes the gate of a partition for a unit of this instance (U-10). Nothing of the unit is written yet.</summary>
    /// <exception cref="PartitionBusyException">another instance still prepares a unit after the wait</exception>
    public async Task<UnitLock> LockAsync(string table, string partitionKey, CancellationToken cancellationToken)
    {
        if (core.Options.LargeUnitLease <= TimeSpan.Zero || core.Options.LargeUnitWait < TimeSpan.Zero)
            throw new InvalidOperationException("LargeUnitLease must be positive and LargeUnitWait must not be negative.");
        var attempt = new LockAttempt();
        try
        {
            return await LockAsync(table, partitionKey, attempt, cancellationToken);
        }
        catch (Exception) when (attempt is { Marked: true, MayHold: false })
        {
            // Nothing is locked, so the marker has nothing to tell.
            await Quietly.RunAsync(() => core.TryExecuteAsync(table, new RowOperation(RowOperationKind.Delete, MarkerPartition, attempt.Unit, IfMatch: ETag.All), CancellationToken.None));
            throw;
        }
    }

    private async Task<UnitLock> LockAsync(string table, string partitionKey, LockAttempt attempt, CancellationToken cancellationToken)
    {
        var wait = new GateWait(core, table, partitionKey);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            wait.Round();
            var journal = await ReadJournalAsync(table, partitionKey, cancellationToken);
            if (journal is { State: Committed })
            {
                await CompleteAsync(table, partitionKey, journal, cancellationToken);
                continue;
            }

            if (journal is { State: Locked })
            {
                if (IsExpired(journal))
                    await TakeOverAsync(table, partitionKey, journal, cancellationToken);
                else
                    await wait.DelayAsync(cancellationToken);
                continue;
            }

            var (unit, now) = (attempt.Unit, core.Now);
            var generation = journal?.Generation ?? 0;
            var locked = Columns(Locked, generation, unit, now);
            var hasGate = journal is not null && !wait.SawIdle(journal.Row.ETag);
            IReadOnlyList<RowOperation> operations = journal is null
                ? [new RowOperation(RowOperationKind.Insert, partitionKey, JournalRow, locked)]
                : hasGate
                    ? [new RowOperation(RowOperationKind.Delete, partitionKey, GateRow, IfMatch: ETag.All), new RowOperation(RowOperationKind.Replace, partitionKey, JournalRow, locked, journal.Row.ETag)]
                    : [new RowOperation(RowOperationKind.Replace, partitionKey, JournalRow, locked, journal.Row.ETag)];

            // First the marker, so that RecoverAsync finds the unit whenever this instance dies from here on (U-19).
            var marker = new Dictionary<string, object> { [PartitionColumn] = partitionKey, [AtColumn] = now };
            attempt.Marked = true;
            var marked = (await core.Backend.ExecuteAsync(table, [new RowOperation(RowOperationKind.Upsert, MarkerPartition, unit, marker)], cancellationToken))[0];
            UnitLock held;
            try
            {
                var etags = await core.Backend.ExecuteAsync(table, operations, cancellationToken);
                held = new UnitLock(table, partitionKey, unit, generation, etags[^1], now);
            }
            catch (RowOperationException)
            {
                // Another unit or the first write of the partition came first.
                continue;
            }
            catch (Exception)
            {
                // B-8: the lock may have been taken. If nobody can tell, the exception passes through and the row, if any, runs out.
                var written = await Quietly.GetAsync(async () => new[] { await ReadJournalAsync(table, partitionKey, CancellationToken.None) });
                if (written is not [{ State: Locked } mine] || mine.Unit != unit)
                {
                    attempt.MayHold = written is null;
                    throw;
                }

                held = new UnitLock(table, partitionKey, unit, generation, mine.Row.ETag, now);
            }

            // The marker may be so old by now that RecoverAsync takes its unit for dead and removes what it has left. Writing it
            // once more, on the condition that it is still there, settles which of the two it is.
            attempt.MayHold = true;
            try
            {
                await core.Backend.ExecuteAsync(table, [new RowOperation(RowOperationKind.Replace, MarkerPartition, unit, marker, marked)], cancellationToken);
                return held;
            }
            catch (RowOperationException)
            {
                await AbortAsync(held);
                attempt.Unit = Guid.NewGuid().ToString("N");
                attempt.Marked = false;
                attempt.MayHold = false;
            }
            catch (Exception)
            {
                await AbortAsync(held);
                throw;
            }
        }
    }

    private sealed class LockAttempt
    {
        public string Unit { get; set; } = Guid.NewGuid().ToString("N");

        public bool Marked { get; set; }

        public bool MayHold { get; set; }
    }

    /// <summary>Extends the lock of a unit that takes long to prepare (U-13).</summary>
    /// <exception cref="PartitionBusyException">the lock ran out and was taken</exception>
    public async Task KeepAsync(UnitLock held, CancellationToken cancellationToken)
    {
        if (core.Now - held.At < core.Options.LargeUnitLease / 3)
            return;
        var now = core.Now;
        try
        {
            var renewed = new RowOperation(RowOperationKind.Replace, held.PartitionKey, JournalRow, Columns(Locked, held.Generation, held.Unit, now), held.ETag);
            held.ETag = (await core.Backend.ExecuteAsync(held.Table, [renewed], cancellationToken))[0];
            held.At = now;
        }
        catch (RowOperationException)
        {
            throw Abandoned(held);
        }
        catch (Exception)
        {
            // B-8: the renewal may have taken effect; then the lock goes on with the new ETag.
            if (await Quietly.GetAsync(() => ReadJournalAsync(held.Table, held.PartitionKey, CancellationToken.None)) is { State: Locked } written && written.Unit == held.Unit)
                held.ETag = written.Row.ETag;
            throw;
        }
    }

    /// <summary>
    /// The commit point (U-11) and everything behind it. Returns when the unit is applied completely. When it throws,
    /// <see cref="UnitLock.Outcome"/> tells whether the unit is committed.
    /// </summary>
    public async Task CommitAsync(UnitLock held, IReadOnlyList<List<RowOperation>> chunks, CancellationToken cancellationToken)
    {
        var (table, partitionKey) = (held.Table, held.PartitionKey);

        await core.Backend.WriteBlobAsync(core.Options.OverflowContainer, BlobName(held.Unit), JournalCodec.Write(chunks), cancellationToken);

        var columns = Columns(Committed, held.Generation + 1, held.Unit, core.Now);
        columns[NextColumn] = 0;
        columns[ChunksColumn] = chunks.Count;
        Journal journal;
        try
        {
            var etag = (await core.Backend.ExecuteAsync(
                table, [new RowOperation(RowOperationKind.Replace, partitionKey, JournalRow, columns, held.ETag)], cancellationToken))[0];
            journal = new Journal(new TableRow(partitionKey, JournalRow, etag, columns));
        }
        catch (RowOperationException)
        {
            throw Abandoned(held);
        }
        catch (Exception)
        {
            // B-8: only the journal tells whether the commit took effect.
            held.Outcome = UnitOutcome.Unknown;
            if (await Quietly.GetAsync(() => ReadJournalAsync(table, partitionKey, CancellationToken.None)) is not { } now)
                throw;
            if (now.State == Committed && now.Unit == held.Unit)
            {
                journal = now;
            }
            else if (now.State == Idle && now.Last == held.Unit)
            {
                // Committed, and another instance has applied it already.
                held.Outcome = UnitOutcome.Committed;
                await CleanAsync(table, held.Unit);
                return;
            }
            else
            {
                if (now.Generation == held.Generation)
                    held.Outcome = UnitOutcome.NotCommitted;
                throw;
            }
        }

        // Committed: cancelling now would only leave the rest to others.
        held.Outcome = UnitOutcome.Committed;
        await CompleteAsync(table, partitionKey, journal, CancellationToken.None);
    }

    /// <summary>Gives up a lock whose unit was not committed. Never throws; a lock that stays runs out (U-13).</summary>
    public async Task AbortAsync(UnitLock held)
    {
        // The marker stays unless the gate is open again for certain: RecoverAsync needs it to find a lock that is left.
        var open = false;
        await Quietly.RunAsync(async () =>
        {
            // Read first: a renewal with a lost answer has changed the ETag.
            var journal = await ReadJournalAsync(held.Table, held.PartitionKey, CancellationToken.None);
            open = journal is not { State: Locked } || journal.Unit != held.Unit
                || await ReopenAsync(held.Table, held.PartitionKey, journal.Row.ETag, IdleColumns(journal.Generation, journal.Last), CancellationToken.None);
        });
        if (open)
            await CleanAsync(held.Table, held.Unit);
    }

    /// <summary>
    /// Applies what is left of a committed unit and opens the gate (U-14). Any instance can do it, several at once: each
    /// batch is conditional on the journal row, so it is applied once.
    /// </summary>
    public async Task CompleteAsync(string table, string partitionKey, Journal? journal, CancellationToken cancellationToken)
    {
        var unit = journal?.Unit;
        IReadOnlyList<List<RowOperation>>? chunks = null;
        for (var round = 0; journal is { State: Committed } && journal.Unit == unit; round++)
        {
            if (round > MaxOperations)
                throw new InvalidOperationException($"The unit of work {unit} in {table}({partitionKey}) cannot be completed.");
            if (journal.Next >= journal.Chunks)
            {
                if (await ReopenAsync(table, partitionKey, journal.Row.ETag, IdleColumns(journal.Generation, unit), cancellationToken))
                {
                    Remember(table, partitionKey, journal.Generation);
                    await CleanAsync(table, unit!);
                    return;
                }

                journal = await ReadJournalAsync(table, partitionKey, cancellationToken);
                continue;
            }

            if (chunks is null)
            {
                var content = await core.Backend.ReadBlobAsync(core.Options.OverflowContainer, BlobName(unit!), cancellationToken);
                if (content is null)
                {
                    // Whoever finished the unit has deleted the blob; otherwise it is lost and nobody can go on.
                    var current = await ReadJournalAsync(table, partitionKey, cancellationToken);
                    if (current?.Row.ETag == journal.Row.ETag)
                        throw new UnreadableRecordException($"The journal of the unit of work {unit} in {table}({partitionKey}) refers to a blob in {core.Options.OverflowContainer} that does not exist.");
                    journal = current;
                    continue;
                }

                chunks = JournalCodec.Read(partitionKey, content);
                if (journal.Row.Columns.ContainsKey(NoJobsColumn))
                {
                    foreach (var chunk in chunks)
                        chunk.RemoveAll(operation => Outbox.IsJob(operation.RowKey, operation.Columns));
                }
            }

            var operations = chunks[journal.Next];
            var columns = new Dictionary<string, object>(journal.Row.Columns) { [NextColumn] = journal.Next + 1 };
            try
            {
                // The journal comes first: a batch that another instance has applied already is rejected there.
                var etags = await core.Backend.ExecuteAsync(
                    table, [new RowOperation(RowOperationKind.Replace, partitionKey, JournalRow, columns, journal.Row.ETag), .. operations], cancellationToken);
                journal = new Journal(new TableRow(partitionKey, JournalRow, etags[0], columns));
            }
            catch (RowOperationException exception)
            {
                var current = await ReadJournalAsync(table, partitionKey, cancellationToken);
                if (current?.Row.ETag != journal.Row.ETag)
                {
                    // Another instance has applied this batch.
                    journal = current;
                    continue;
                }

                // Only a delete can be rejected, and only if somebody outside the library has removed the row: it is gone, as wanted.
                var failed = exception.FailedIndex - 1;
                if (failed < 0 || failed >= operations.Count || operations[failed].Kind != RowOperationKind.Delete)
                    throw;
                operations.RemoveAt(failed);
            }
            catch (Exception)
            {
                // B-8: if the batch took effect, the journal has moved on.
                if (await Quietly.GetAsync(() => ReadJournalAsync(table, partitionKey, CancellationToken.None)) is not { } now || now.Row.ETag == journal.Row.ETag)
                    throw;
                journal = now;
            }
        }

        if (journal is { State: not Committed })
            Remember(table, partitionKey, journal.Generation);
    }

    /// <summary>
    /// U-15: runs a read of one partition so that it never shows a unit half applied. The journal row is read after the
    /// data: if no unit was committed since this instance last looked and none is being applied, none has changed anything
    /// in between. Otherwise the unit is completed and the read repeated.
    /// </summary>
    public async Task<T> ReadAsync<T>(string table, string partitionKey, Func<Task<T>> read, CancellationToken cancellationToken)
    {
        if (!Guards(table, partitionKey))
            return await read();

        if (!generations.TryGetValue((table, partitionKey), out var known))
            known = await SettleAsync(table, partitionKey, cancellationToken);
        for (var attempt = 0; attempt < MaxReadAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = await read();
            var current = await SettleAsync(table, partitionKey, cancellationToken);
            if (current == known)
                return result;
            known = current;
        }

        throw new PartitionBusyException(table, partitionKey, $"Large units of work keep changing {table}({partitionKey}); the read found no moment between them.");
    }

    /// <summary>Completes a committed unit of the partition, if there is one, and returns the number of units committed so far.</summary>
    public async Task<long> SettleAsync(string table, string partitionKey, CancellationToken cancellationToken)
    {
        if (!Guards(table, partitionKey))
            return 0;
        for (var round = 0; ; round++)
        {
            var journal = await ReadJournalAsync(table, partitionKey, cancellationToken);
            if (journal is { State: Committed })
            {
                if (round >= MaxRounds)
                    throw new PartitionBusyException(table, partitionKey, $"Large units of work keep changing {table}({partitionKey}).");
                await CompleteAsync(table, partitionKey, journal, cancellationToken);
                continue;
            }

            var generation = journal?.Generation ?? 0;
            Remember(table, partitionKey, generation);
            return generation;
        }
    }

    /// <inheritdoc />
    public Task<int> RecoverAsync(CancellationToken cancellationToken = default) => RecoverAsync(_ => true, cancellationToken);

    /// <summary>U-19 for the tables that <paramref name="includes"/> takes: a restore knows which of them exist.</summary>
    public async Task<int> RecoverAsync(Func<string, bool> includes, CancellationToken cancellationToken)
    {
        var count = 0;
        var filter = new TableFilter.Compare("PartitionKey", CompareOperator.Equal, MarkerPartition);
        foreach (var table in core.Registry.TablesWithLargeUnits().Where(includes))
        {
            string? continuation = null;
            do
            {
                cancellationToken.ThrowIfCancellationRequested();
                var page = await core.Backend.QueryRowsAsync(table, filter, 1000, continuation, cancellationToken);
                foreach (var marker in page.Rows)
                {
                    // K-10: partitions outside the confinement of this app's stores belong to others, and so do their units.
                    if (marker.Columns.GetValueOrDefault(PartitionColumn) is not string partitionKey || !core.Registry.HasPartition(table, partitionKey))
                        continue;
                    var (unit, etag) = (marker.RowKey, marker.ETag);
                    if (!marker.Columns.ContainsKey(OverColumn))
                    {
                        var journal = await ReadJournalAsync(table, partitionKey, cancellationToken);
                        if (journal is { State: Committed })
                        {
                            // Whichever unit it is: it has to be completed.
                            await CompleteAsync(table, partitionKey, journal, cancellationToken);
                            count++;
                        }
                        else if (journal is { State: Locked })
                        {
                            // A lock that cannot be taken over is renewed or committed just now.
                            if (IsExpired(journal) ? !await TakeOverAsync(table, partitionKey, journal, cancellationToken) : journal.Unit == unit)
                                continue;
                        }

                        // A marker is written right before its unit locks the partition: a young one may belong to a unit that is about to.
                        if (marker.Columns.GetValueOrDefault(AtColumn) is DateTimeOffset at && core.Now - at < core.Options.LargeUnitLease)
                            continue;

                        // The unit of the marker is over or never locked. This write settles it: a unit confirms its marker after
                        // it has locked (see LockAsync), and of the two conditional writes only one gets through.
                        var over = new Dictionary<string, object>(marker.Columns) { [OverColumn] = true };
                        if (await core.TryExecuteAsync(table, new RowOperation(RowOperationKind.Replace, MarkerPartition, unit, over, etag), cancellationToken) is not { } settled)
                            continue;
                        etag = settled;
                    }

                    // A blob that the unit has left is a leftover. The marker goes last, so that a failure here is made up for next time.
                    await core.Backend.DeleteBlobAsync(core.Options.OverflowContainer, BlobName(unit), cancellationToken);
                    await core.TryExecuteAsync(table, new RowOperation(RowOperationKind.Delete, MarkerPartition, unit, IfMatch: etag), cancellationToken);
                }

                continuation = page.Continuation;
            }
            while (continuation is not null);
        }

        return count;
    }

    public async Task<Journal?> ReadJournalAsync(string table, string partitionKey, CancellationToken cancellationToken) =>
        await core.Backend.GetRowAsync(table, partitionKey, JournalRow, cancellationToken) is { } row ? new Journal(row) : null;

    private bool IsExpired(Journal journal) => core.Now - journal.At >= core.Options.LargeUnitLease;

    /// <summary>Reopens a partition whose unit ran out before it was committed (U-13). Its instance then fails at the commit.</summary>
    private async Task<bool> TakeOverAsync(string table, string partitionKey, Journal journal, CancellationToken cancellationToken)
    {
        if (!await ReopenAsync(table, partitionKey, journal.Row.ETag, IdleColumns(journal.Generation, journal.Last), cancellationToken))
            return false;

        // The marker stays for RecoverAsync: the instance of the unit may still be at work and write the blob after this.
        await Quietly.RunAsync(() => core.Backend.DeleteBlobAsync(core.Options.OverflowContainer, BlobName(journal.Unit!), CancellationToken.None));
        return true;
    }

    /// <summary>Puts the gate back and makes the journal idle, in one batch. False if the journal has changed.</summary>
    private async Task<bool> ReopenAsync(string table, string partitionKey, ETag etag, IReadOnlyDictionary<string, object> columns, CancellationToken cancellationToken)
    {
        var journal = new RowOperation(RowOperationKind.Replace, partitionKey, JournalRow, columns, etag);
        try
        {
            await core.Backend.ExecuteAsync(table, [new RowOperation(RowOperationKind.Insert, partitionKey, GateRow, NoColumns), journal], cancellationToken);
            return true;
        }
        catch (RowOperationException exception) when (exception.FailedIndex == 0)
        {
            // The gate is there although it should not be; the journal alone decides.
            return await core.TryExecuteAsync(table, journal, cancellationToken) is not null;
        }
        catch (RowOperationException)
        {
            return false;
        }
    }

    /// <summary>
    /// Removes what a unit that is over has left outside its partition: the blob, then the marker. Never throws; while the
    /// marker is there, RecoverAsync tries again.
    /// </summary>
    private Task CleanAsync(string table, string unit) => Quietly.RunAsync(async () =>
    {
        await core.Backend.DeleteBlobAsync(core.Options.OverflowContainer, BlobName(unit), CancellationToken.None);
        await core.TryExecuteAsync(table, new RowOperation(RowOperationKind.Delete, MarkerPartition, unit, IfMatch: ETag.All), CancellationToken.None);
    });

    private void Remember(string table, string partitionKey, long generation)
    {
        if (generations.Count >= MaxKnownPartitions)
            generations.Clear();
        generations[(table, partitionKey)] = generation;
    }

    private static PartitionBusyException Abandoned(UnitLock held) => new(
        held.Table, held.PartitionKey,
        $"The unit of work on {held.Table}({held.PartitionKey}) took longer to prepare than LargeUnitLease and was abandoned; nothing was written.");

    private static Dictionary<string, object> Columns(string state, long generation, string unit, DateTimeOffset at) => new()
    {
        [StateColumn] = state,
        [GenerationColumn] = generation,
        [UnitColumn] = unit,
        [AtColumn] = at,
    };

    private static Dictionary<string, object> IdleColumns(long generation, string? last)
    {
        var columns = new Dictionary<string, object> { [StateColumn] = Idle, [GenerationColumn] = generation };
        if (last is not null)
            columns[LastColumn] = last;
        return columns;
    }

    /// <summary>The journal row of a partition.</summary>
    internal sealed record Journal(TableRow Row)
    {
        public string State => Row.Columns.GetValueOrDefault(StateColumn) as string ?? Idle;

        /// <summary>Units committed in the partition, this one included if it is committed.</summary>
        public long Generation => Row.Columns.GetValueOrDefault(GenerationColumn) is long generation ? generation : 0;

        public string? Unit => Row.Columns.GetValueOrDefault(UnitColumn) as string;

        /// <summary>The unit committed last, while idle.</summary>
        public string? Last => State == Idle ? Row.Columns.GetValueOrDefault(LastColumn) as string : null;

        public DateTimeOffset At => Row.Columns.GetValueOrDefault(AtColumn) is DateTimeOffset at ? at : DateTimeOffset.MinValue;

        public int Next => Row.Columns.GetValueOrDefault(NextColumn) is int next ? next : 0;

        public int Chunks => Row.Columns.GetValueOrDefault(ChunksColumn) is int chunks ? chunks : 0;
    }
}

/// <summary>How long one write has waited for a partition, over all its attempts.</summary>
internal sealed class GateWait(StorageCore core, string table, string partitionKey)
{
    private const int MaxRounds = 200;
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly DateTimeOffset deadline = core.Now + core.Options.LargeUnitWait;
    private ETag? idle;
    private int rounds;

    /// <summary>True if the journal was idle with this ETag the last time too.</summary>
    public bool SawIdle(ETag etag)
    {
        var again = idle == etag;
        idle = etag;
        return again;
    }

    public void Round()
    {
        if (++rounds > MaxRounds)
            throw Busy();
    }

    public async Task DelayAsync(CancellationToken cancellationToken)
    {
        var left = deadline - core.Now;
        if (left <= TimeSpan.Zero)
            throw Busy();
        await Task.Delay(left < PollInterval ? left : PollInterval, core.Time, cancellationToken);
    }

    private PartitionBusyException Busy() =>
        new(table, partitionKey, $"{table}({partitionKey}) is locked by a large unit of work of another instance.");
}
