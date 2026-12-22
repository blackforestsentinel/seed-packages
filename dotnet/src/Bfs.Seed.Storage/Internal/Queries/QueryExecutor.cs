using System.Runtime.CompilerServices;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A record that fulfils all conditions. <paramref name="Value"/> is null where a query with Select decided on the values of the row.</summary>
internal sealed record Match(Position Position, LoadedRecord Record, object? Value);

/// <summary>
/// How many rows to ask for: as many as are still missing, and if those were not enough because some did not count, more
/// and more, up to <paramref name="limit"/>.
/// </summary>
internal sealed class ReadAhead(int needed, int limit = ReadAhead.PageLimit)
{
    /// <summary>For callers that read to the end.</summary>
    public const int Everything = int.MaxValue;

    private const int PageLimit = 1000;

    private int missing = Math.Max(needed, 1);
    private int further = Math.Clamp(needed, 1, limit);
    private bool hasPeeked;

    public int Next()
    {
        if (missing > 0)
            return Math.Min(missing, limit);
        var current = further;
        further = Math.Min(further * 2, limit);
        return current;
    }

    public void Received(int count) => missing = Math.Max(missing - count, 0);

    /// <summary>One of the rows to come is known not to count.</summary>
    public void ExpectDrop() => missing = missing == Everything ? missing : missing + 1;

    /// <summary>The last row needed can only be used once the one behind it is known.</summary>
    public void Peek()
    {
        if (missing > 0 || hasPeeked)
            return;
        missing = 1;
        hasPeeked = true;
    }
}

/// <summary>Runs a planned query. Nothing is read before it is asked for (Q-11).</summary>
internal sealed class QueryExecutor(StorageCore core, QueryPlanner plan)
{
    private const int ParallelReads = 32;

    /// <summary>Up to this many index ranges are merged as streams; more are read completely first.</summary>
    private const int MaxMergedRanges = 16;

    private readonly StoreModel model = plan.Model;
    private readonly string? partitionKey = plan.Definition.PartitionKey;

    /// <summary>Q-27: what a query with Select reads of each record; null: all of it.</summary>
    private readonly RowSelection? selection = plan.Selection;

    /// <summary>Q-29: the most candidates all runs of this executor examine together; null: no limit.</summary>
    private readonly int? maxScanned = plan.Definition.MaxScanned;
    private int scanned;
    private Position? lastScanned;

    /// <summary>
    /// Of <see cref="scanned"/>: candidates the current run has taken to read their records ahead and not handed on yet. If the
    /// caller stops the run there, they were not examined, and the next run gets them back.
    /// </summary>
    private int ahead;

    /// <summary>Q-29: the last run stopped because the budget was used up, and at least one candidate behind <see cref="StoppedAt"/> is left.</summary>
    public bool BudgetEnded { get; private set; }

    /// <summary>
    /// The last candidate the last run examined; null if it examined none. Where the budget ended, a caller that has consumed
    /// the whole run continues behind it (Q-30).
    /// </summary>
    public Position? StoppedAt => lastScanned;

    /// <summary>Q-31: for the calls that cannot return a cursor.</summary>
    public void ThrowIfBudgetEnded()
    {
        if (BudgetEnded)
            throw new ScanBudgetExceededException(model.Table, maxScanned!.Value);
    }

    private bool IsOrderedByIndex => plan.Path == AccessPath.Index && plan.OrderIndex is not null;

    private bool IsGlobalIndex => plan.Index is { Kind: IndexKind.OrderedInTable };

    /// <summary>Number of parts in the positions of this query.</summary>
    public int PositionLength => (plan.OrderIndex is null ? 0 : 1) + (partitionKey is null ? 2 : 1);

    /// <param name="after">Starts behind this position.</param>
    /// <param name="needed">The number of matches the caller wants at first.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public IAsyncEnumerable<Match> RunAsync(Position? after, int needed, CancellationToken cancellationToken)
    {
        (BudgetEnded, lastScanned) = (false, null);
        (scanned, ahead) = (scanned - ahead, 0);
        if (plan.Intervals.Count == 0)
            return AsyncEnumerable.Empty<Match>();
        return plan.Path switch
        {
            AccessPath.PointRead => ReadPointAsync(after, cancellationToken),
            AccessPath.Index when IsOrderedByIndex => LoadInIndexOrderAsync(after, needed, cancellationToken),
            AccessPath.Index => LoadInKeyOrderAsync(after, needed, cancellationToken),
            _ => ScanAsync(after, needed, cancellationToken),
        };
    }

    /// <summary>
    /// Q-17: the matches can be counted and skipped by their index rows; only rows with a cut value need their record. Not in a
    /// store with an expiry: only the record tells whether it has expired (E-2).
    /// </summary>
    private bool CanCountIndexRows =>
        plan is { Path: AccessPath.Index, IndexRowsAreMatches: true, Index.IsUnique: false } && partitionKey is not null && model.Expiry is null;

    /// <summary>
    /// The matches from number <paramref name="skip"/> on, at most <paramref name="take"/>, and the number of all matches if
    /// <paramref name="countAll"/>. One pass over the query (Q-17).
    /// </summary>
    public async Task<(List<Match> Items, int? Total)> PageAtAsync(int skip, int take, bool countAll, CancellationToken cancellationToken)
    {
        var items = new List<Match>(take);
        var seen = 0;
        var needed = countAll ? ReadAhead.Everything : skip + take;
        if (plan.Intervals.Count == 0)
            return (items, countAll ? 0 : null);

        if (CanCountIndexRows)
        {
            var chosen = new List<Entry>();
            await foreach (var entry in CountableEntriesAsync(needed, cancellationToken))
            {
                if (seen >= skip && chosen.Count < take)
                    chosen.Add(entry);
                seen++;
                if (!countAll && seen >= skip + take)
                    break;
            }

            if (countAll || seen < skip + take)
                ThrowIfBudgetEnded();

            await foreach (var (entry, record) in LoadAsync(chosen.ToAsyncEnumerable(), chosen.Count, cancellationToken))
            {
                // Changed or deleted since its index row was read: left out, as in Q-12.
                if (record is not null && ToMatch(record, PositionOf(record.Row)) is { } match)
                    items.Add(match);
            }

            return (items, countAll ? seen : null);
        }

        await foreach (var match in RunAsync(null, needed, cancellationToken))
        {
            if (seen >= skip && items.Count < take)
                items.Add(match);
            seen++;
            if (!countAll && seen >= skip + take)
                break;
        }

        // Q-31: a page or a total that the budget cut short is not returned.
        if (countAll || seen < skip + take)
            ThrowIfBudgetEnded();
        return (items, countAll ? seen : null);
    }

    /// <summary>The index rows of the matches in query order, without their records where the row alone tells.</summary>
    private async IAsyncEnumerable<Entry> CountableEntriesAsync(int needed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!IsOrderedByIndex)
        {
            await foreach (var entry in CandidatesInKeyOrder(null, needed, cancellationToken))
            {
                if (!entry.IndexKey.Contains(OrderedIndexLayout.Cut) || await IsMatchAsync(entry, null, cancellationToken))
                    yield return entry;
            }

            yield break;
        }

        await foreach (var place in CandidatesInIndexOrder(null, needed, cancellationToken))
        {
            if (!place.Entry.IndexKey.Contains(OrderedIndexLayout.Cut) || await IsMatchAsync(place.Entry, place.Record, cancellationToken))
                yield return place.Entry;
        }
    }

    private async Task<bool> IsMatchAsync(Entry entry, LoadedRecord? record, CancellationToken cancellationToken) =>
        (record ?? await GetAsync(entry, cancellationToken)) is { } loaded && ToMatch(loaded, PositionOf(loaded.Row)) is not null;

    public async Task<int> CountAsync(CancellationToken cancellationToken)
    {
        var count = 0;
        if (plan.Conditions.Count == 0 && model.Expiry is null && plan.Path is (AccessPath.PartitionScan or AccessPath.TableScan))
        {
            await foreach (var _ in ScanRowsAsync(null, ReadAhead.Everything, cancellationToken))
                count++;
            ThrowIfBudgetEnded();
            return count;
        }

        await foreach (var _ in RunAsync(null, ReadAhead.Everything, cancellationToken))
            count++;
        ThrowIfBudgetEnded();
        return count;
    }

    private async IAsyncEnumerable<Match> ReadPointAsync(Position? after, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var rowKey = plan.Intervals[0].Low;
        if (await core.Mapper.GetAsync(model, partitionKey!, rowKey, selection, cancellationToken) is { } record && ToMatch(record, PositionOf(record.Row)) is { } match
            && (after is null || plan.Definition.OrderIndex is not null || match.Position.CompareTo(after) > 0))
            yield return match;
    }

    private async IAsyncEnumerable<Match> ScanAsync(Position? after, int needed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var row in ScanRowsAsync(after, needed, cancellationToken))
        {
            if (await core.Mapper.LoadAsync(model, row, selection is null ? null : selection.Includes, cancellationToken) is { } record
                && ToMatch(record, PositionOf(row)) is { } match)
                yield return match;
        }
    }

    private Position PositionOf(TableRow row) => partitionKey is null ? new Position(row.PartitionKey, row.RowKey) : new Position(row.RowKey);

    /// <summary>Null if the record does not fulfil the conditions (any more).</summary>
    private Match? ToMatch(LoadedRecord record, Position position)
    {
        // E-2: an expired record counts as deleted.
        if (!model.IsLive(record.Row, core.Now))
            return null;

        // Q-26, Q-27: a query with Select constructs no record; its conditions are decided on the values the selector would get.
        if (plan.DecidesOnValues)
        {
            if (plan.Conditions.Count > 0)
            {
                var row = new RowValues(model, core.Mapper, record.Values);
                foreach (var condition in plan.Conditions)
                {
                    if (!condition.Matches(row))
                        return null;
                }
            }

            return new Match(position, record, null);
        }

        var value = model.Create(record.Values);
        foreach (var condition in plan.Conditions)
        {
            if (!condition.Matches(value))
                return null;
        }

        return new Match(position, record, value);
    }

    /// <summary>
    /// Q-29: lets through as many candidates as the budget has left, in the order of the query, and notes the last one. It reads
    /// one candidate further to tell the end of the budget from the end of the data.
    /// </summary>
    /// <param name="candidates">The candidates in the order of the query.</param>
    /// <param name="positionOf">The position of a candidate.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="readsAhead">The caller takes several candidates before it hands on the first, and calls <see cref="HandOn"/> for each.</param>
    private IAsyncEnumerable<TItem> WithinBudget<TItem>(
        IAsyncEnumerable<TItem> candidates, Func<TItem, Position> positionOf, CancellationToken cancellationToken, bool readsAhead = false) =>
        maxScanned is null ? candidates : LimitAsync(candidates, positionOf, readsAhead, cancellationToken);

    private async IAsyncEnumerable<TItem> LimitAsync<TItem>(
        IAsyncEnumerable<TItem> candidates, Func<TItem, Position> positionOf, bool readsAhead, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var candidate in candidates.WithCancellation(cancellationToken))
        {
            if (scanned >= maxScanned)
            {
                BudgetEnded = true;
                yield break;
            }

            scanned++;
            if (readsAhead)
                ahead++;
            lastScanned = positionOf(candidate);
            yield return candidate;
        }
    }

    /// <summary>A candidate that was read ahead reaches the caller of the run: now it is examined (Q-29, Q-31).</summary>
    private void HandOn()
    {
        if (ahead > 0)
            ahead--;
    }

    /// <summary>The rows of the records in the range of the query that the server lets through, within the budget.</summary>
    private IAsyncEnumerable<TableRow> ScanRowsAsync(Position? after, int needed, CancellationToken cancellationToken) =>
        WithinBudget(ScanAllRowsAsync(after, needed, cancellationToken), PositionOf, cancellationToken);

    private async IAsyncEnumerable<TableRow> ScanAllRowsAsync(Position? after, int needed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var conditions = plan.Conditions.Except(plan.CoveredByKeyRange()).Select(c => ServerFilter.For(model, c)).ToList();
        if (conditions.Contains(ServerFilter.Nothing))
            yield break;
        var optional = conditions.Where(c => c != ServerFilter.Everything).Select(c => c.Filter!).ToList();

        // Where the server cannot check everything, some of the rows will be dropped.
        var initial = optional.Count == conditions.Count ? needed : Math.Max(needed, 50);
        var size = new ReadAhead(initial);

        foreach (var (partitions, rows) in Ranges(after))
        {
            var filters = FilterSplitter.Split([partitions, rows.ToFilter("RowKey")], optional);
            var streams = filters.Select(filter => ReadRowsAsync(
                filter, filters.Count == 1 ? size : new ReadAhead(initial / filters.Count), cancellationToken, selection?.Columns)).ToList();
            await foreach (var row in Merging.MergeAsync(streams, CompareKeys, cancellationToken))
                yield return row;
        }
    }

    /// <summary>The key ranges to scan, in order. Behind a cursor the rest of its partition comes first.</summary>
    private IEnumerable<(TableFilter Partitions, KeyInterval Rows)> Ranges(Position? after)
    {
        if (partitionKey is not null)
        {
            var partition = new TableFilter.Compare("PartitionKey", CompareOperator.Equal, partitionKey);
            foreach (var interval in plan.Intervals)
            {
                var rest = after is null ? interval : interval.After(after.Parts[0]);
                if (!rest.IsEmpty)
                    yield return (partition, rest);
            }

            yield break;
        }

        var rows = plan.Intervals[0];
        if (plan.PartitionIntervals is { } partitions)
        {
            // Q-21: only the partitions the conditions allow, in key order; behind a cursor the rest of its partition first.
            if (after is not null && partitions.Any(p => !p.Intersect(KeyInterval.Point(after.Parts[0])).IsEmpty) && rows.After(after.Parts[1]) is { IsEmpty: false } rest)
                yield return (new TableFilter.Compare("PartitionKey", CompareOperator.Equal, after.Parts[0]), rest);
            foreach (var interval in PartitionRanges.After(partitions, after?.Parts[0]))
                yield return (interval.ToFilter("PartitionKey"), rows);
            yield break;
        }

        if (after is null)
        {
            yield return (model.Scope.Filter, rows);
            yield break;
        }

        // A cursor never leads outside the partitions of the store (Q-16, K-10).
        if (!model.Scope.Contains(after.Parts[0]))
            yield break;
        if (rows.After(after.Parts[1]) is { IsEmpty: false } remaining)
            yield return (new TableFilter.Compare("PartitionKey", CompareOperator.Equal, after.Parts[0]), remaining);
        if (model.Scope.After(after.Parts[0]) is { } behind)
            yield return (behind, rows);
    }

    private static int CompareKeys(TableRow left, TableRow right)
    {
        var partitions = string.CompareOrdinal(left.PartitionKey, right.PartitionKey);
        return partitions != 0 ? partitions : string.CompareOrdinal(left.RowKey, right.RowKey);
    }

    /// <param name="filter">The rows to read.</param>
    /// <param name="size">How many rows to ask for.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <param name="columns">Q-27: the columns needed of rows of records; null: all.</param>
    /// <param name="isCandidates">False for rows that are all needed before the first candidate is known; the budget does not shorten their pages.</param>
    private async IAsyncEnumerable<TableRow> ReadRowsAsync(
        TableFilter filter, ReadAhead size, [EnumeratorCancellation] CancellationToken cancellationToken, IReadOnlyList<string>? columns = null,
        bool isCandidates = true)
    {
        string? continuation = null;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = size.Next();

            // Q-29: no more rows than the budget has left, and the one that tells whether anything follows.
            if (isCandidates && maxScanned is { } max)
                count = Math.Min(count, Math.Max(max - scanned, 0) + 1);
            var page = columns is null
                ? await core.Backend.QueryRowsAsync(model.Table, filter, count, continuation, cancellationToken)
                : await core.Backend.QueryColumnsAsync(model.Table, filter, columns, count, continuation, cancellationToken);
            size.Received(page.Rows.Count);
            foreach (var row in page.Rows)
                yield return row;
            continuation = page.Continuation;
        }
        while (continuation is not null);
    }

    /// <summary>An index row: where it is and the record it names.</summary>
    private sealed record Entry(string IndexKey, string PartitionKey, string RowKey);

    /// <summary>Reads index rows; those whose order only their records tell come together, see <see cref="OrderedIndexLayout.GroupOf"/>.</summary>
    private IAsyncEnumerable<List<Entry>> ReadGroupsAsync(
        string indexPartition, KeyInterval rows, ReadAhead size, Func<string, string> groupOf, CancellationToken cancellationToken) =>
        Merging.GroupAsync(ReadEntriesAsync(indexPartition, rows, size, groupOf, cancellationToken), e => groupOf(e.IndexKey), cancellationToken);

    private async IAsyncEnumerable<Entry> ReadEntriesAsync(
        string indexPartition, KeyInterval rows, ReadAhead size, Func<string, string> groupOf, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var filter = new TableFilter.And([new TableFilter.Compare("PartitionKey", CompareOperator.Equal, indexPartition), rows.ToFilter("RowKey")]);
        await foreach (var row in ReadRowsAsync(filter, size, cancellationToken))
        {
            if (groupOf(row.RowKey).EndsWith(OrderedIndexLayout.Cut))
                size.Peek();
            yield return new Entry(
                row.RowKey,
                row.Columns.GetValueOrDefault(LibraryKeys.OwnerPartitionKey) as string ?? row.PartitionKey,
                (string)row.Columns[LibraryKeys.OwnerRowKey]);
        }
    }

    // Key order over an index

    private async IAsyncEnumerable<Match> LoadInKeyOrderAsync(Position? after, int needed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var (_, record) in LoadAsync(CandidatesInKeyOrder(after?.Parts[0], needed, cancellationToken, readsAhead: true), needed, cancellationToken))
        {
            HandOn();
            if (record is not null && ToMatch(record, PositionOf(record.Row)) is { } match)
                yield return match;
        }
    }

    /// <summary>The index rows behind <paramref name="after"/> in key order, within the budget.</summary>
    private IAsyncEnumerable<Entry> CandidatesInKeyOrder(string? after, int needed, CancellationToken cancellationToken, bool readsAhead = false)
    {
        var entries = EntriesInKeyOrderAsync(after, needed, cancellationToken);
        if (after is not null)
            entries = entries.Where(e => string.CompareOrdinal(e.RowKey, after) > 0);
        return WithinBudget(entries, entry => new Position(entry.RowKey), cancellationToken, readsAhead);
    }

    /// <summary>Starts behind <paramref name="after"/> where the index allows it, otherwise before it.</summary>
    private async IAsyncEnumerable<Entry> EntriesInKeyOrderAsync(string? after, int needed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var layout = plan.Index!.Layout;
        if (!plan.Index.IsUnique && !plan.Index.KeysDescending && plan.Intervals.Count <= MaxMergedRanges && plan.Intervals.All(layout.HasOneValue))
        {
            // Rows with the same value are in key order already.
            var streams = plan.Intervals.Select(range =>
            {
                var size = new ReadAhead(needed);
                var interval = after is null ? range : layout.Behind(range, after);
                if (after is not null && !interval.LowExclusive)
                    size.ExpectDrop();
                return SortGroupsAsync(
                    ReadGroupsAsync(partitionKey!, interval, size, rowKey => layout.GroupOf(rowKey, ignoreValue: true), cancellationToken), cancellationToken);
            });
            await foreach (var entry in Merging.MergeAsync([.. streams], CompareRowKeys, cancellationToken))
                yield return entry;
            yield break;
        }

        // Several values: only the whole range tells which key comes first. These are index rows only, not records.
        var found = new Dictionary<string, Entry>(StringComparer.Ordinal);
        var partition = new TableFilter.Compare("PartitionKey", CompareOperator.Equal, partitionKey!);
        var ranges = plan.Intervals.Select(i => i.ToFilter("RowKey")).ToList();
        foreach (var filter in FilterSplitter.Split([partition], [ranges.Count == 1 ? ranges[0] : new TableFilter.Or(ranges)]))
        {
            await foreach (var row in ReadRowsAsync(filter, new ReadAhead(ReadAhead.Everything), cancellationToken, isCandidates: false))
            {
                var rowKey = (string)row.Columns[LibraryKeys.OwnerRowKey];
                found[rowKey] = new Entry(row.RowKey, row.PartitionKey, rowKey);
            }
        }

        foreach (var entry in found.Values.OrderBy(e => e.RowKey, StringComparer.Ordinal))
            yield return entry;
    }

    private static int CompareRowKeys(Entry left, Entry right) => string.CompareOrdinal(left.RowKey, right.RowKey);

    private static async IAsyncEnumerable<Entry> SortGroupsAsync(
        IAsyncEnumerable<List<Entry>> groups, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var group in groups.WithCancellation(cancellationToken))
        {
            group.Sort(CompareRowKeys);
            foreach (var entry in group)
                yield return entry;
        }
    }

    // Index order, also for NewestFirst

    private async IAsyncEnumerable<Match> LoadInIndexOrderAsync(Position? after, int needed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // A record whose value changes while the query runs can turn up at its new place again.
        var returned = plan.Definition.IsNewestFirst ? null : new HashSet<(string, string)>();
        await foreach (var (position, record) in LoadAsync(CandidatesInIndexOrder(after, needed, cancellationToken, readsAhead: true), needed, cancellationToken))
        {
            HandOn();
            if (record is null || ToMatch(record, position) is not { } match)
                continue;

            // Deleted and added again is another record, whose place is further to the front (N-3).
            if (plan.Definition.IsNewestFirst && plan.Index!.Layout.Position(record.AddedAt) != position.Parts[0])
                continue;

            // I-25: a row of an index of scope Global can be left over from a value the record no longer has.
            if (IsGlobalIndex && !PositionsOf(plan.Index!.Layout, record).Contains(position.Parts[0]))
                continue;
            if (returned is null || returned.Add((record.Row.PartitionKey, record.Row.RowKey)))
                yield return match;
        }
    }

    /// <summary>The index rows behind <paramref name="after"/> in index order, within the budget.</summary>
    private IAsyncEnumerable<Place> CandidatesInIndexOrder(Position? after, int needed, CancellationToken cancellationToken, bool readsAhead = false) =>
        WithinBudget(EntriesInIndexOrderAsync(after, needed, cancellationToken), place => place.Position, cancellationToken, readsAhead);

    private async IAsyncEnumerable<Place> EntriesInIndexOrderAsync(Position? after, int needed, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var layout = partitionKey is null && !IsGlobalIndex ? model.NewestAcrossPartitions! : plan.Index!.Layout;
        var indexPartition = partitionKey ?? (IsGlobalIndex ? plan.Index!.GlobalPartition : model.NewestPartition);
        var size = new ReadAhead(needed);
        foreach (var range in plan.Intervals)
        {
            var interval = range;
            if (after is not null)
                interval = layout.Behind(range, after.Parts[0], partitionKey is null ? after.Parts[1] : null, after.Parts[^1]);
            if (interval.IsEmpty)
                continue;
            if (interval.Low != range.Low && !interval.LowExclusive)
                size.ExpectDrop();

            await foreach (var group in ReadGroupsAsync(indexPartition, interval, size, rowKey => layout.GroupOf(rowKey), cancellationToken))
            {
                var places = new List<Place>(group.Count);
                foreach (var entry in group)
                    places.Add(await FindPlaceAsync(layout, entry, cancellationToken));
                foreach (var place in places.OrderBy(p => p.Position))
                {
                    if (after is null || place.Position.CompareTo(after) > 0)
                        yield return place;
                }
            }
        }
    }

    /// <summary>The exact place of an index row. If its value was cut, only the record knows the rest.</summary>
    private async Task<Place> FindPlaceAsync(OrderedIndexLayout layout, Entry entry, CancellationToken cancellationToken)
    {
        var value = layout.PositionOf(entry.IndexKey);
        LoadedRecord? record = null;
        if (value.EndsWith(OrderedIndexLayout.Cut))
        {
            record = await GetAsync(entry, cancellationToken);
            if (record is not null && PositionsOf(layout, record).FirstOrDefault(p => p.StartsWith(value[..^1], StringComparison.Ordinal)) is { } full)
                value = full;
        }

        return new Place(
            partitionKey is null
                ? new Position(value, layout.KeyOrder(entry.PartitionKey), layout.KeyOrder(entry.RowKey))
                : new Position(value, layout.KeyOrder(entry.RowKey)),
            entry, record);
    }

    /// <summary>The positions a record has in the index of the query: one, or one per element.</summary>
    private IEnumerable<string> PositionsOf(OrderedIndexLayout layout, LoadedRecord record) =>
        record.IndexedValues(model, plan.Index!).Select(layout.Position);

    private sealed record Place(Position Position, Entry Entry, LoadedRecord? Record);

    // Records named by index rows

    private IAsyncEnumerable<(Entry, LoadedRecord?)> LoadAsync(IAsyncEnumerable<Entry> entries, int needed, CancellationToken cancellationToken) =>
        LoadAsync(entries, needed, async entry => (entry, await GetAsync(entry, cancellationToken)), cancellationToken);

    private IAsyncEnumerable<(Position, LoadedRecord?)> LoadAsync(IAsyncEnumerable<Place> places, int needed, CancellationToken cancellationToken) =>
        LoadAsync(places, needed, async place => (place.Position, place.Record ?? await GetAsync(place.Entry, cancellationToken)), cancellationToken);

    private Task<LoadedRecord?> GetAsync(Entry entry, CancellationToken cancellationToken) =>
        core.Mapper.GetAsync(model, entry.PartitionKey, entry.RowKey, selection, cancellationToken);

    /// <summary>Loads several records at a time, but no more than needed.</summary>
    private static async IAsyncEnumerable<TResult> LoadAsync<TItem, TResult>(
        IAsyncEnumerable<TItem> items, int needed, Func<TItem, Task<TResult>> load, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var size = new ReadAhead(needed, ParallelReads);
        var batch = new List<TItem>();
        var limit = size.Next();
        await foreach (var item in items.WithCancellation(cancellationToken))
        {
            batch.Add(item);
            if (batch.Count < limit)
                continue;
            size.Received(batch.Count);
            foreach (var result in await Task.WhenAll(batch.Select(load)))
                yield return result;
            batch.Clear();
            limit = size.Next();
        }

        foreach (var result in await Task.WhenAll(batch.Select(load)))
            yield return result;
    }
}
