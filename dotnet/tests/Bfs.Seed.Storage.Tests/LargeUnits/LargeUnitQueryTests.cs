using Azure;
using Bfs.Seed.Storage.Testing;
using Microsoft.Extensions.DependencyInjection;

// The Article of Select and MaxScanned lives here; the namespace above has another one.
namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>
/// SPEC U-15 for queries with <c>Select</c> (Q-26 to Q-28) and <c>MaxScanned</c> (Q-29 to Q-31): whatever a query selects
/// and wherever its budget ends, a read of one partition returns a large unit of work as a whole. The writer of the unit
/// dies right after the commit point or after one of its batches, on every backend; another instance, which has read the
/// partition before and so does not look at the journal first, then reads.
/// </summary>
[Trait("Area", "LargeUnits")]
public abstract class LargeUnitQueryTests(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>Records before the unit: a000 to a059, all with the title "old".</summary>
    private const int Before = 60;

    /// <summary>Records after the unit: a000 to a039 and a100 to a129, all with the title "new".</summary>
    private const int After = 70;

    private static readonly string[] Complete = [.. Enumerable.Range(0, 40).Concat(Enumerable.Range(100, 30)).Select(Id)];

    private static string Id(int number) => $"a{number:000}";

    private static void Shelf(StoreBuilder<Article> store) => Article.DeclarePlain(store)
        .Index(x => x.Author)
        .Index(x => x.Rating, descending: true)
        .IndexEach(x => x.Labels)
        .LargeUnitsOfWork();

    private static Article Old(int number) => new("a", Id(number))
    {
        Title = "old",
        Words = number,
        Rating = number % 5,
        Author = number % 2 == 0 ? "ann" : "bob",
    };

    /// <summary>
    /// The backend of one instance. It notes its calls, and it can die after a write: the write takes effect, its answer
    /// and every later call are lost.
    /// </summary>
    private sealed class Instance(IStorageBackend inner) : IStorageBackend
    {
        private volatile bool dead;

        public List<string> Calls { get; } = [];

        public Func<IReadOnlyList<RowOperation>, bool>? DiesAfter { get; set; }

        /// <summary>Runs before every write of the instance, e.g. what another instance does in that moment.</summary>
        public Func<IReadOnlyList<RowOperation>, Task>? BeforeWrite { get; set; }

        public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
            RunAsync($"Get {partitionKey}|{rowKey}", () => inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken));

        public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            RunAsync("Query", () => inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken));

        public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            RunAsync($"GetColumns {partitionKey}|{rowKey}", () => inner.GetColumnsAsync(table, partitionKey, rowKey, columns, cancellationToken));

        public Task<RowPage> QueryColumnsAsync(
            string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            RunAsync("QueryColumns", () => inner.QueryColumnsAsync(table, filter, columns, maxRows, continuation, cancellationToken));

        public async Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
        {
            if (BeforeWrite is { } before)
                await before(operations);
            return await RunAsync("Execute", () => inner.ExecuteAsync(table, operations, cancellationToken), DiesAfter?.Invoke(operations) == true);
        }

        public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
            RunAsync("WriteBlob", async () =>
            {
                await inner.WriteBlobAsync(container, name, content, cancellationToken);
                return true;
            });

        public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            RunAsync("ReadBlob", () => inner.ReadBlobAsync(container, name, cancellationToken));

        public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            RunAsync("DeleteBlob", () => inner.DeleteBlobAsync(container, name, cancellationToken));

        private async Task<T> RunAsync<T>(string what, Func<Task<T>> call, bool dies = false)
        {
            if (dead)
                throw new SimulatedCrashException();
            lock (Calls)
                Calls.Add(what);
            var result = await call();
            if (dies)
            {
                dead = true;
                throw new SimulatedCrashException();
            }

            return result;
        }
    }

    private (IStore<Article> Store, Instance Backend) NewInstance()
    {
        var backend = new Instance(Env.Connect().Backend);
        return (Host(services => services.AddSingleton<IStorageBackend>(backend).AddStore<Article>(Table, Shelf)).Store<Article>(), backend);
    }

    /// <summary>The write to the journal that commits a unit (0) or that applies its batch of this number, from 1.</summary>
    private static bool Moves(IReadOnlyList<RowOperation> operations, int to) =>
        operations.Any(o => o.RowKey == "~wj" && o.Columns?.GetValueOrDefault("State") is "committed" && Convert.ToInt32(o.Columns.GetValueOrDefault("Next")) == to);

    private async Task<IReadOnlyList<TableRow>> RecordsAsync() => [.. (await RawRowsAsync()).Where(r => r.PartitionKey == "a" && !r.RowKey.StartsWith('~'))];

    /// <summary>
    /// 60 records, and a unit of some 210 row operations in three batches whose writer dies after the commit
    /// (<paramref name="applied"/> 0) or after that many batches. In the order of the calls the unit creates 30 records,
    /// replaces 40 and deletes 20: while it is half applied, the partition holds more records than before and than after.
    /// </summary>
    /// <returns>An instance that has read the partition before the unit, and its backend.</returns>
    private async Task<(IStore<Article> Reader, Instance Backend)> UnitLeftBehindAsync(int applied)
    {
        var (writer, mortal) = NewInstance();
        var (reader, backend) = NewInstance();
        var seed = writer.In("a").BeginUnitOfWork();
        for (var i = 0; i < Before; i++)
            seed.Add(Old(i));
        await seed.CommitAsync();
        Check.Equal(Before, await reader.In("a").Query().CountAsync(), "Before the unit; from now on the reader knows the partition.");

        var unit = writer.In("a").BeginUnitOfWork();
        for (var i = 100; i < 130; i++)
            unit.Add(Old(i) with { Title = "new", Author = "cy" });
        for (var i = 0; i < 40; i++)
            unit.Upsert(Old(i) with { Title = "new", Author = i % 4 == 0 ? "cy" : Old(i).Author, Body = i == 3 ? new string('n', Articles.LongBody) : null });
        for (var i = 40; i < Before; i++)
            unit.Delete<Article>(Id(i));
        mortal.DiesAfter = operations => Moves(operations, applied);
        await Check.ThrowsAsync<SimulatedCrashException>(() => unit.CommitAsync(), $"The writer dies after {(applied == 0 ? "the commit" : $"batch {applied}")}.");

        // What a read past the protocol finds: the state before the unit, or neither that nor the state after it.
        var journal = (await RawRowsAsync()).Single(r => r.PartitionKey == "a" && r.RowKey == "~wj");
        Check.Equal(("committed", applied), ((string)journal.Columns["State"], Convert.ToInt32(journal.Columns["Next"])), "The journal the writer left.");
        Assert.True(applied < Convert.ToInt32(journal.Columns["Chunks"]), $"The unit of the test must have more than {applied} batches, not {journal.Columns["Chunks"]}.");
        var titles = (await RecordsAsync()).Select(r => (string)r.Columns["Headline"]).ToList();
        if (applied == 0)
            Check.Equal((Before, 0), (titles.Count, titles.Count(t => t == "new")), "Nothing of the unit is applied: records, and those of the unit.");
        else
            Assert.True(titles.Count > After && titles.Contains("old") && titles.Contains("new"), $"After {applied} batch(es) the unit must lie there half applied, with more records than it leaves: {titles.Count} records, {titles.Count(t => t == "new")} of the unit.");
        backend.Calls.Clear();
        return (reader, backend);
    }

    private static string Show<T>(IEnumerable<Stored<T>> items, Func<T, string> describe) where T : class =>
        string.Join(" ", items.Select(i => describe(i.Value)));

    private static string Show<T>(Page<T> page, Func<T, string> describe) where T : class =>
        $"{Show(page.Items, describe)} | {page.Items.Count} items, budget ended: {page.ScanBudgetEnded}, cursor: {page.Cursor ?? "none"}";

    private static async Task<List<Stored<T>>> StreamAsync<T>(IAsyncEnumerable<Stored<T>> stream) where T : class
    {
        var items = new List<Stored<T>>();
        await foreach (var item in stream)
            items.Add(item);
        return items;
    }

    /// <summary>
    /// Reads of the partition and what they return, as text. Each of them tells the state before the unit, the state after
    /// it and any state in between apart. Those "the complete unit keeps" have a budget of the 70 records the unit leaves:
    /// while it is half applied, the partition holds more.
    /// </summary>
    private static readonly Dictionary<string, Func<IStore<Article>, Task<string>>> Reads = new()
    {
        ["Select, all"] = async s =>
            Show(await s.In("a").Query().Select(x => new { x.Id, x.Title }).ToListAsync(), x => $"{x.Id}:{x.Title}"),
        ["Select through an index"] = async s =>
            Show(await s.In("a").Query().Where(x => x.Author == "cy").Select(x => new { x.Id, x.Words }).ToListAsync(), x => $"{x.Id}:{x.Words}"),
        ["Select in index order, a page"] = async s =>
            Show(await s.In("a").Query().OrderByDescending(x => x.Rating).Select(x => new { x.Id, x.Rating, x.Title }).PageAsync(25), x => $"{x.Id}:{x.Rating}:{x.Title}"),
        ["Select, the first"] = async s =>
            (await s.In("a").Query().Where(x => x.Words >= 100).Select(x => new { x.Id, x.Title }).FirstOrDefaultAsync())?.Value.ToString() ?? "none",
        ["Select of a long value, by key"] = async s =>
            (await s.In("a").Query().Where(x => x.Id == "a003").Select(x => new { x.Title, x.Body }).FirstOrDefaultAsync()) is { } found ? $"{found.Value.Title}:{found.Value.Body?.Length}" : "none",
        ["Select, a page"] = async s =>
            Show(await s.In("a").Query().Select(x => new { x.Id, x.Title }).PageAsync(45), x => $"{x.Id}:{x.Title}"),
        ["Select, a numbered page with its total"] = async s =>
        {
            var page = await s.In("a").Query().Select(x => new { x.Id, x.Title }).PageAtAsync(2, 30);
            return $"{Show(page.Items, x => $"{x.Id}:{x.Title}")} of {page.TotalCount}";
        },
        ["Select, a stream"] = async s =>
            Show(await StreamAsync(s.In("a").Query().Select(x => new { x.Id, x.Title }).AsAsyncEnumerable()), x => $"{x.Id}:{x.Title}"),
        ["a page that the budget ends"] = async s =>
            Show(await s.In("a").Query().MaxScanned(30).PageAsync(50), x => $"{x.Id}:{x.Title}"),
        ["a search with a budget and Select"] = async s =>
            Show(await s.In("a").Query().Where(x => x.Words.ToString().EndsWith('7')).AllowClientEvaluation().MaxScanned(45).Select(x => new { x.Id, x.Title }).PageAsync(10), x => $"{x.Id}:{x.Title}"),
        ["a search in index order with a budget and Select"] = async s =>
            Show(await s.In("a").Query().OrderByDescending(x => x.Rating).Where(x => x.Words.ToString().EndsWith('4')).AllowClientEvaluation().MaxScanned(20).Select(x => new { x.Id, x.Title }).PageAsync(10), x => $"{x.Id}:{x.Title}"),
        ["a budget the complete unit keeps, all"] = async s =>
            Show(await s.In("a").Query().MaxScanned(After).ToListAsync(), x => $"{x.Id}:{x.Title}"),
        ["a budget the complete unit keeps, with Select"] = async s =>
            Show(await s.In("a").Query().MaxScanned(After).Select(x => new { x.Id, x.Title }).ToListAsync(), x => $"{x.Id}:{x.Title}"),
        ["a budget the complete unit keeps, the count"] = async s =>
            $"{await s.In("a").Query().MaxScanned(After).CountAsync()} records",
        ["a budget the complete unit keeps, the last record as the first match"] = async s =>
            (await s.In("a").Query().Where(x => x.Words.ToString() == "129").AllowClientEvaluation().MaxScanned(After).Select(x => new { x.Id, x.Title }).FirstOrDefaultAsync())?.Value.ToString() ?? "none",
        ["a budget the complete unit keeps, a numbered page with its total"] = async s =>
        {
            var page = await s.In("a").Query().MaxScanned(After).Select(x => new { x.Id, x.Title }).PageAtAsync(3, 30);
            return $"{Show(page.Items, x => $"{x.Id}:{x.Title}")} of {page.TotalCount}";
        },
        ["a budget the complete unit keeps, a stream with Select"] = async s =>
            Show(await StreamAsync(s.In("a").Query().MaxScanned(After).Select(x => new { x.Id, x.Title }).AsAsyncEnumerable()), x => $"{x.Id}:{x.Title}"),
    };

    public static TheoryData<string, int> ReadsOfAUnitLeftBehind()
    {
        var data = new TheoryData<string, int>();
        foreach (var read in Reads.Keys)
        {
            for (var applied = 0; applied <= 2; applied++)
                data.Add(read, applied);
        }

        return data;
    }

    [StorageTheory, MemberData(nameof(ReadsOfAUnitLeftBehind))]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "Q-28")]
    [Trait("Rule", "Q-29")]
    [Trait("Rule", "Q-30")]
    [Trait("Rule", "Q-31")]
    public async Task A_read_with_Select_or_a_budget_returns_a_unit_that_was_left_committed_or_half_applied_as_a_whole(string what, int applied)
    {
        var (reader, _) = await UnitLeftBehindAsync(applied);
        var state = applied == 0 ? "committed and not applied" : $"applied up to batch {applied}";

        var seen = await Reads[what](reader);

        var journal = (await RawRowsAsync()).Single(r => r.PartitionKey == "a" && r.RowKey == "~wj");
        Check.Equal("idle", journal.Columns["State"], $"U-14: {what} of a unit {state} has completed it.");
        var full = await reader.In("a").Query().ToListAsync();
        Check.Sequence(Complete, full.Ids(), $"The records of the complete unit, read after {what}.");
        Check.Sequence(["new"], full.Select(x => x.Value.Title).Distinct(), "The titles of the complete unit.");
        Check.Equal(await Reads[what](reader), seen, $"U-15: {what} of a unit {state} returns what it returns once the unit is complete.");
    }

    [StorageTheory]
    [InlineData(0)]
    [InlineData(1)]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "Q-28")]
    [Trait("Rule", "B-9")]
    public async Task A_stream_with_Select_completes_a_committed_unit_before_it_reads_the_first_row(int applied)
    {
        var (reader, backend) = await UnitLeftBehindAsync(applied);

        var ids = (await StreamAsync(reader.In("a").Query().Select(x => new { x.Id, x.Title }).AsAsyncEnumerable())).Select(x => $"{x.Value.Id}:{x.Value.Title}").ToList();

        var calls = backend.Calls.ToList();
        var (firstRead, lastWrite) = (calls.FindIndex(c => c.StartsWith("Query")), calls.LastIndexOf("Execute"));
        Check.Equal("Get a|~wj", calls[0], "U-15: the stream looks at the journal before anything else.");
        Assert.True(lastWrite > 0 && firstRead > lastWrite, $"U-15: the stream reads its first row after the unit is complete. Calls: {string.Join(", ", calls)}");
        Check.Sequence(["QueryColumns"], calls.Skip(firstRead).Distinct(), "Q-27, B-9: behind the journal the stream asks for the columns of its selector only, and looks at the journal no more.");
        Check.Sequence(Complete.Select(id => $"{id}:new"), ids, "The stream returns the complete unit.");
    }

    [StorageTheory]
    [InlineData(0)]
    [InlineData(1)]
    [Trait("Rule", "U-16")]
    [Trait("Rule", "Q-25")]
    [Trait("Rule", "Q-31")]
    public async Task DeleteAllAsync_with_a_budget_completes_a_unit_that_was_left_behind_and_deletes_what_it_leaves(int applied)
    {
        var (reader, _) = await UnitLeftBehindAsync(applied);

        var (deleted, calls) = (0, 0);
        string? cursor = null;
        do
        {
            var result = await reader.In("a").Query().MaxScanned(50).DeleteAllAsync(new DeleteAllOptions { Cursor = cursor });
            (deleted, cursor) = (deleted + result.Deleted, result.Cursor);
            Assert.True(++calls < 20, "Following the cursors of DeleteAllAsync does not end.");
        }
        while (cursor is not null);

        // It reads past the protocol (U-15) and deletes behind the gate: the first batch completes the unit and then deletes
        // each record in the state the unit left it in (Q-25); what the unit deleted is gone and not counted.
        var rows = (await RawRowsAsync()).Where(r => r.PartitionKey == "a").ToList();
        Check.Equal(After, deleted, "Records deleted: those of the complete unit, each once.");
        Check.Sequence(["~wg", "~wj"], rows.Select(r => r.RowKey).Order(StringComparer.Ordinal), "What is left in the partition: gate and journal, no record and no index row.");
        Check.Equal("idle", rows.Single(r => r.RowKey == "~wj").Columns["State"], "U-16: the delete has completed the unit.");
    }

    [StorageFact]
    [Trait("Rule", "Q-25")]
    [Trait("Rule", "U-8")]
    [Trait("Rule", "U-10")]
    public async Task DeleteAllAsync_whose_batch_is_a_large_unit_deletes_a_record_only_in_the_state_it_read()
    {
        var (writer, _) = NewInstance();
        var (deleter, backend) = NewInstance();
        var seed = writer.In("a").BeginUnitOfWork();
        for (var i = 0; i < Before; i++)
            seed.Add(Old(i) with { Labels = ["x", "y"] });
        await seed.CommitAsync();

        // The batch size counts three indexes (24 records), but every record has two more index rows for its labels: the first
        // batch holds 120 row operations, more than fit beside the gate (U-9), so it is a large unit.
        // Before its first write, which is before it locks, another instance changes two of
        // its records.
        var (changed, locked) = (false, false);
        backend.BeforeWrite = async operations =>
        {
            locked |= operations.Any(o => o.RowKey == "~wj" && o.Columns?.GetValueOrDefault("State") is "locked");
            if (changed)
                return;
            changed = true;
            await writer.UpsertAsync(Old(5) with { Title = "kept" });
            await writer.UpsertAsync(Old(6) with { Author = "cy" });
        };

        var result = await deleter.In("a").Query().Where(x => x.Title == "old").DeleteAllAsync();

        var rows = (await RawRowsAsync()).Where(r => r.PartitionKey == "a").ToList();
        Assert.True(changed && locked, "The delete of the test must have locked the partition for a batch as a large unit, after the other instance wrote.");
        Check.Sequence(["a005:kept"], rows.Where(r => !r.RowKey.StartsWith('~')).Select(r => $"{r.RowKey}:{r.Columns["Headline"]}"), "Q-25: the record that no longer matches stays; all others are gone.");
        Check.Equal(Before - 1, result.Deleted, "Records deleted, with the one that changed and still matched.");
        var left = rows.Where(r => r.RowKey.StartsWith('~') && r.RowKey is not ("~wg" or "~wj")).Select(r => r.RowKey).ToList();
        Assert.True(left.Count == 2 && left.All(key => key.EndsWith("a005")), $"Index rows left: those of the record that stays, none of a state that a deleted record had meanwhile. {string.Join(" ", left)}");
    }

    [StorageFact]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "B-9")]
    public async Task A_read_with_Select_asks_for_its_columns_and_then_for_the_whole_journal_row()
    {
        var (writer, _) = NewInstance();
        var (reader, backend) = NewInstance();
        var seed = writer.In("a").BeginUnitOfWork();
        for (var i = 0; i < Before; i++)
            seed.Add(Old(i));
        await seed.CommitAsync();
        await reader.In("a").Query().CountAsync();

        backend.Calls.Clear();
        var scanned = await reader.In("a").Query().Select(x => x.Title!).ToListAsync();
        var scan = backend.Calls.ToList();
        backend.Calls.Clear();
        var indexed = await reader.In("a").Query().Where(x => x.Author == "bob").Select(x => new { x.Id }).ToListAsync();
        var index = backend.Calls.ToList();
        backend.Calls.Clear();
        var budgeted = await reader.In("a").Query().MaxScanned(10).Select(x => new { x.Id }).PageAsync(20);
        var budget = backend.Calls.ToList();

        Check.Equal((Before, Before / 2, 10, true), (scanned.Count, indexed.Count, budgeted.Items.Count, budgeted.ScanBudgetEnded), "Records of the scan, of the index, of the page that the budget ended.");
        Check.Sequence(["QueryColumns", "Get a|~wj"], scan.Distinct(), "A scan with Select: the columns of the selector, then the journal.");
        Check.Equal("Get a|~wj", scan[^1], "U-15: the journal row is read after the data, as a whole row: no selector names its columns.");
        Check.Equal(1, scan.Count(c => c == "Get a|~wj"), "U-15: one more point read.");
        Check.Sequence(
            ["Get", "GetColumns", "Query"], index.Select(c => c.Split(' ')[0]).Distinct().Order(StringComparer.Ordinal),
            "An index query with Select: index rows, the columns of each record, and the journal.");
        Check.Equal((Before / 2, 1, "Get a|~wj"), (index.Count(c => c.StartsWith("GetColumns a|a0")), index.Count(c => c.StartsWith("Get ")), index[^1]), "Records read by their columns; the one whole row is the journal, read last.");
        Check.Sequence(["QueryColumns", "Get a|~wj"], budget.Distinct(), "A page that the budget ends: the columns of the selector, then the journal.");
        Check.Equal("Get a|~wj", budget[^1], "U-15: also a page that the budget ends is checked against the journal.");
    }
}

public sealed class LargeUnitQueryTests_Fake() : LargeUnitQueryTests(new FakeEnvironment());

public sealed class LargeUnitQueryTests_FakeWithShortPages() : LargeUnitQueryTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class LargeUnitQueryTests_Azurite() : LargeUnitQueryTests(new AzuriteEnvironment());

/// <summary>SPEC T-2, T-8: on the in-memory account, which returns only the columns a call asks for and cuts pages short.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class LargeUnitQueryTests_InMemory() : LargeUnitQueryTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));
