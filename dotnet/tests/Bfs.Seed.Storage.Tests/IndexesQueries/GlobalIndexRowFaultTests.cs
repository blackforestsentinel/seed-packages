using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>
/// SPEC I-25 to I-28: the rows of a non-unique global index under crashes, failures, lost answers and races. They are written
/// outside the batch of the record, so every step in between is tried here. Needs the faults of the fake.
/// </summary>
[Trait("Area", "IndexesQueries")]
public sealed class GlobalIndexRowFaultTests() : FakeStorageTest
{
    private static readonly TimeSpan ClaimTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private static Func<BackendCall, bool> RecordWrite => c => c.IsRecordWrite;

    /// <summary>A write to the reserved partition of an index.</summary>
    private static Func<BackendCall, bool> IndexWrite => c => c.Kind == CallKind.Execute && c.PartitionKey!.StartsWith('~');

    private TestHost NewHost() => Host<Ticket>(Declare);

    private static void Declare(StoreBuilder<Ticket> store) => Ticket.Plain(store).Index(x => x.Assignee, new IndexOptions { Scope = IndexScope.Global });

    private static Ticket Of(string id, string? assignee, string project = "p") => new(project, id) { Assignee = assignee };

    private static Task<List<string>> WithAsync(TestHost host, string? assignee) =>
        host.Store<Ticket>().QueryAllPartitions().Where(x => x.Assignee == assignee).PathsAsync();

    private int IndexRows => Storage.Rows(Table).Count(r => r.PartitionKey.StartsWith('~'));

    /// <summary>
    /// I-25: every record is found under the value it has, and under no other; the order by the index holds all records once.
    /// With <paramref name="exactRows"/> there is also exactly one index row per record.
    /// </summary>
    private async Task AssertConsistentAsync(string when, bool exactRows, params string?[] alsoAbsent)
    {
        var host = NewHost();
        var records = await host.Store<Ticket>().QueryAllPartitions().AllowScan().ToListAsync();
        foreach (var value in records.Select(r => r.Value.Assignee).Concat(alsoAbsent).Append(null).Distinct())
        {
            Check.Sequence(
                Ticket.Paths(records.Where(r => r.Value.Assignee == value)), await WithAsync(host, value),
                $"{when}: records found through the index under '{value ?? "null"}' must be those that have it. Rows:\n{string.Join('\n', Storage.Rows(Table).Select(r => $"{r.PartitionKey} | {r.RowKey}"))}");
        }

        var ordered = records.OrderBy(r => r.Value.Assignee is null).ThenBy(r => r.Value.Assignee, StringComparer.Ordinal).ThenBy(r => r.Value.Project, StringComparer.Ordinal).ThenBy(r => r.Value.Id, StringComparer.Ordinal);
        Check.Sequence(Ticket.Paths(ordered), await host.Store<Ticket>().QueryAllPartitions().AllowScan().OrderBy(x => x.Assignee).PathsAsync(), $"{when}: all records in index order, each once.");
        if (exactRows)
            Check.Equal(records.Count, IndexRows, $"{when}: index rows; one per record, none left over.");
    }

    [StorageFact]
    [Trait("Rule", "I-26")]
    public async Task The_row_of_the_new_value_is_written_before_the_record_and_that_of_the_old_removed_after_it()
    {
        var host = NewHost();
        var added = await host.Store<Ticket>().AddAsync(Of("a", "kim"));
        AssertOrder("AddAsync", removes: false);

        await host.Store<Ticket>().ReplaceAsync(added.Value with { Assignee = "lee" }, added.ETag);
        AssertOrder("ReplaceAsync with another value", removes: true);

        await host.Store<Ticket>().In("p").DeleteAsync("a");
        var writes = host.Fake.Calls.Where(c => c.Kind == CallKind.Execute).ToList();
        Assert.True(writes.FindIndex(c => c.IsRecordWrite) < writes.FindIndex(c => !c.IsRecordWrite), $"DeleteAsync removes the record first, then its index row. Calls:\n{host.Fake.Log}");

        void AssertOrder(string what, bool removes)
        {
            var calls = host.Fake.Calls.Where(c => c.Kind == CallKind.Execute).ToList();
            var record = calls.FindIndex(c => c.IsRecordWrite);
            Assert.True(calls.FindIndex(c => !c.IsRecordWrite) is >= 0 and var row && row < record, $"{what} must write the index row before the record. Calls:\n{host.Fake.Log}");
            Check.Equal(removes, calls.FindLastIndex(c => !c.IsRecordWrite) > record, $"{what}: an index row is removed after the record was written. Calls:\n{host.Fake.Log}");
            host.Fake.ClearLog();
        }
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "I-27")]
    [Trait("Rule", "I-28")]
    public async Task After_a_crash_between_index_row_and_record_the_leftover_row_does_not_show_and_ReindexAsync_removes_it(string write)
    {
        var (crashing, other) = (NewHost(), NewHost());
        var exists = write is "ReplaceAsync" or "ModifyAsync";
        if (exists)
            await other.Store<Ticket>().AddAsync(Of("a", "kim"));
        await other.Store<Ticket>().AddAsync(Of("b", "lee"));

        crashing.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => WriteAsync(crashing, write, Of("a", "lee")), $"The process dies in {write} after the index row, before the record.");

        Check.Sequence(["p/b"], await WithAsync(other, "lee"), "Record a was not written with lee, so its leftover row must not show.");
        await AssertConsistentAsync("After the crash", exactRows: false);
        Check.Equal(exists ? 3 : 2, IndexRows, "Index rows after the crash: those of the records and the leftover one.");

        Time.Advance(ClaimTimeout - Second);
        await ReindexAsync();
        Check.Equal(exists ? 3 : 2, IndexRows, "A leftover row a second younger than ClaimTimeout may belong to a write under way: ReindexAsync leaves it (I-27).");
        Time.Advance(Second * 2);
        await ReindexAsync();
        await AssertConsistentAsync("After ReindexAsync later than ClaimTimeout", exactRows: true);
    }

    [StorageFact]
    [Trait("Rule", "I-27")]
    [Trait("Rule", "Q-20")]
    public async Task A_leftover_row_does_not_move_its_record_in_the_order_of_the_index()
    {
        var (crashing, other) = (NewHost(), NewHost());
        await other.Store<Ticket>().AddAsync(Of("a", "lee"));
        await other.Store<Ticket>().AddAsync(Of("b", "kim"));
        crashing.Fake.CrashBefore(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => crashing.Store<Ticket>().UpsertAsync(Of("a", "ann")), "The process dies after the index row for ann, before the record.");
        var ordered = other.Store<Ticket>().QueryAllPartitions().OrderBy(x => x.Assignee);

        // Record a still has lee. Its leftover row under ann comes first in the index and must be skipped, not taken for the record.
        Check.Sequence(["p/b", "p/a"], await ordered.AllowScan().PathsAsync(), "kim before lee.");
        var first = await ordered.PageAsync(1);
        Check.Sequence(["p/b"], Ticket.Paths(first.Items), "First page of one.");
        Check.Sequence(["p/a"], Ticket.Paths((await ordered.PageAsync(1, first.Cursor)).Items), "Second page of one.");
        Check.Equal("p/b", Ticket.Paths([(await ordered.FirstOrDefaultAsync())!]).Single(), "FirstOrDefaultAsync skips the leftover row.");
    }

    [StorageTheory]
    [InlineData("ReplaceAsync")]
    [InlineData("DeleteAsync")]
    [Trait("Rule", "I-27")]
    [Trait("Rule", "I-28")]
    public async Task After_a_crash_between_record_and_removal_of_the_old_row_the_record_is_found_under_its_new_value_only(string write)
    {
        var (crashing, other) = (NewHost(), NewHost());
        await other.Store<Ticket>().AddAsync(Of("a", "kim"));
        await other.Store<Ticket>().AddAsync(Of("b", "kim"));

        crashing.Fake.CrashAfter(RecordWrite);
        await Check.ThrowsAsync<SimulatedCrashException>(() => WriteAsync(crashing, write, Of("a", "lee")), $"The process dies in {write} right after the record.");

        Check.Sequence(["p/b"], await WithAsync(other, "kim"), "Record a has left kim, whatever rows are left.");
        Check.Sequence(write == "DeleteAsync" ? [] : ["p/a"], await WithAsync(other, "lee"), "The record under its new value, if it exists.");
        await AssertConsistentAsync("After the crash", exactRows: false, "kim", "lee");
        Time.Advance(ClaimTimeout + Second);
        await ReindexAsync();
        await AssertConsistentAsync("After ReindexAsync", exactRows: true, "kim", "lee");
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "I-26")]
    [Trait("Rule", "B-6")]
    public async Task If_the_record_write_fails_the_rows_written_for_it_are_removed(string write)
    {
        var host = NewHost();
        if (write == "ReplaceAsync")
            await host.Store<Ticket>().AddAsync(Of("a", "kim"));
        var error = new RequestFailedException(503, "The server is busy.");
        host.Fake.FailBefore(RecordWrite, error);

        var thrown = await Check.ThrowsAsync<RequestFailedException>(() => WriteAsync(host, write, Of("a", "lee")), "The backend rejects the record write.");

        Assert.Same(error, thrown);
        await AssertConsistentAsync("After a failed record write", exactRows: true, "lee");
    }

    [StorageFact]
    [Trait("Rule", "I-26")]
    public async Task A_conflict_of_the_record_removes_the_row_of_the_value_it_did_not_get()
    {
        var host = NewHost();
        var old = await host.Store<Ticket>().AddAsync(Of("a", "kim"));
        await host.Store<Ticket>().ReplaceAsync(old.Value with { Notes = "changed" }, old.ETag);

        await Check.ThrowsAsync<ConcurrencyException>(() => host.Store<Ticket>().ReplaceAsync(Of("a", "lee"), old.ETag), "The ETag is stale.");
        await Check.ThrowsAsync<DuplicateKeyException>(() => host.Store<Ticket>().AddAsync(Of("a", "ann")), "The key is taken.");

        await AssertConsistentAsync("After a stale replace and a duplicate add", exactRows: true, "lee", "ann");
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("DeleteAsync")]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-25")]
    public async Task A_lost_answer_of_the_record_write_leaves_index_and_records_in_agreement(string write)
    {
        var host = NewHost();
        if (write != "AddAsync")
            await host.Store<Ticket>().AddAsync(Of("a", "kim"));
        host.Fake.FailAfter(RecordWrite, new RequestFailedException(500, "The answer is lost."));

        var failure = await Check.Capture(() => WriteAsync(host, write, Of("a", "lee")));

        // B-8: the library reads the row again and decides by it; whichever way, index and records must agree.
        Assert.True(failure is null or RequestFailedException, $"Unexpected: {failure}");
        Check.Equal(write == "DeleteAsync" ? null : "lee", (await host.Store<Ticket>().In("p").GetAsync("a"))?.Value.Assignee, "The write took effect although its answer was lost.");
        await AssertConsistentAsync("After a lost answer", exactRows: false, "kim", "lee");
        Time.Advance(ClaimTimeout + Second);
        await ReindexAsync();
        await AssertConsistentAsync("After a lost answer and ReindexAsync", exactRows: true, "kim", "lee");
    }

    [StorageFact]
    [Trait("Rule", "B-6")]
    [Trait("Rule", "I-26")]
    public async Task A_failure_to_write_the_index_row_fails_the_write_before_the_record()
    {
        var host = NewHost();
        var error = new RequestFailedException(503, "The server is busy.");
        host.Fake.FailBefore(IndexWrite, error);

        var thrown = await Check.ThrowsAsync<RequestFailedException>(() => host.Store<Ticket>().AddAsync(Of("a", "kim")), "The backend rejects the index row.");

        Assert.Same(error, thrown);
        Check.Null(await host.Store<Ticket>().In("p").GetAsync("a"), "A record without its index row would be hidden from queries, so it must not be written.");
        Check.Equal(0, Storage.Rows(Table).Count, "Nothing is written.");
    }

    [StorageFact]
    [Trait("Rule", "I-14")]
    [Trait("Rule", "I-27")]
    public async Task A_failure_to_remove_the_old_row_does_not_fail_the_write()
    {
        var host = NewHost();
        var added = await host.Store<Ticket>().AddAsync(Of("a", "kim"));
        host.Fake.FailBefore(IndexWrite, new RequestFailedException(503, "The server is busy."), nth: 2);

        var replaced = await host.Store<Ticket>().ReplaceAsync(added.Value with { Assignee = "lee" }, added.ETag);

        Check.Equal("lee", replaced.Value.Assignee, "The write succeeded: the record is written, only the cleanup failed.");
        await AssertConsistentAsync("After a failed removal of the old row", exactRows: false, "kim");
        Check.Equal(2, IndexRows, "The row of the old value is left over.");
        Time.Advance(ClaimTimeout + Second);
        await ReindexAsync();
        await AssertConsistentAsync("After ReindexAsync", exactRows: true, "kim");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    public async Task A_write_cancelled_before_the_record_writes_no_record()
    {
        var host = NewHost();
        using var source = new CancellationTokenSource();
        host.Fake.RunAfter(IndexWrite, () => source.CancelAsync());

        await Check.ThrowsAsync<OperationCanceledException>(() => host.Store<Ticket>().AddAsync(Of("a", "kim"), source.Token), "Cancelled after the index row.");

        Check.Null(await host.Store<Ticket>().In("p").GetAsync("a"), "The record is not written.");
        await AssertConsistentAsync("After a cancelled write", exactRows: false, "kim");
        Time.Advance(ClaimTimeout + Second);
        await ReindexAsync();
        await AssertConsistentAsync("After a cancelled write and ReindexAsync", exactRows: true, "kim");
    }

    // Races

    [StorageFact]
    [Trait("Rule", "I-26")]
    public async Task The_loser_of_two_changes_to_the_same_value_does_not_remove_the_winners_row()
    {
        var (host, other) = (NewHost(), NewHost());
        var a = await other.Store<Ticket>().AddAsync(Of("a", "kim"));
        host.Fake.RunBefore(RecordWrite, () => other.Store<Ticket>().ReplaceAsync(Of("a", "lee"), a.ETag));

        await Check.ThrowsAsync<ConcurrencyException>(() => host.Store<Ticket>().ReplaceAsync(Of("a", "lee"), a.ETag), "Another instance changed the record to the same value just before.");

        Check.Sequence(["p/a"], await WithAsync(other, "lee"), "Record a has lee by the other instance; the loser must not take the row of that value away.");
        await AssertConsistentAsync("After two changes to the same value at once", exactRows: true, "kim");
    }

    [StorageFact]
    [Trait("Rule", "I-26")]
    public async Task The_loser_of_two_adds_of_the_same_record_does_not_remove_the_winners_row()
    {
        var (host, other) = (NewHost(), NewHost());
        host.Fake.RunBefore(RecordWrite, () => other.Store<Ticket>().AddAsync(Of("a", "kim")));

        await Check.ThrowsAsync<DuplicateKeyException>(() => host.Store<Ticket>().AddAsync(Of("a", "kim")), "Another instance added the same record between index row and record of this one.");

        Check.Sequence(["p/a"], await WithAsync(other, "kim"), "Record a exists with kim, so it must be found.");
        await AssertConsistentAsync("After two adds of the same record at once", exactRows: false);
        Time.Advance(ClaimTimeout + Second);
        await ReindexAsync();
        await AssertConsistentAsync("After two adds of the same record at once and ReindexAsync", exactRows: true);
    }

    [StorageFact]
    [Trait("Rule", "I-26")]
    public async Task A_late_removal_does_not_hide_a_record_that_has_taken_the_value_back()
    {
        var (host, other) = (NewHost(), NewHost());
        var a = await other.Store<Ticket>().AddAsync(Of("a", "kim"));
        host.Fake.RunAfter(RecordWrite, () => other.Store<Ticket>().UpsertAsync(Of("a", "kim")));

        await host.Store<Ticket>().ReplaceAsync(Of("a", "lee"), a.ETag);

        // Between the record write and the removal of the row of kim, another instance set the record back to kim.
        Check.Equal("kim", (await other.Store<Ticket>().In("p").GetAsync("a"))?.Value.Assignee, "The last write wins.");
        Check.Sequence(["p/a"], await WithAsync(other, "kim"), "Record a has kim again, so the late removal must not take its row.");
        await AssertConsistentAsync("After a late removal", exactRows: false, "lee");
        Time.Advance(ClaimTimeout + Second);
        await ReindexAsync();
        await AssertConsistentAsync("After a late removal and ReindexAsync", exactRows: true, "lee");
    }

    [StorageFact]
    [Trait("Rule", "I-26")]
    public async Task A_record_deleted_and_added_again_while_a_write_is_under_way_keeps_its_row()
    {
        var (host, other) = (NewHost(), NewHost());
        var a = await other.Store<Ticket>().AddAsync(Of("a", "kim"));
        host.Fake.RunBefore(RecordWrite, async () =>
        {
            await other.Store<Ticket>().In("p").DeleteAsync("a");
            await other.Store<Ticket>().AddAsync(Of("a", "lee"));
        });

        await Check.ThrowsAsync<ConcurrencyException>(() => host.Store<Ticket>().ReplaceAsync(Of("a", "lee"), a.ETag), "The record was deleted and created again in between.");

        Check.Sequence(["p/a"], await WithAsync(other, "lee"), "The new creation of record a has lee and must be found.");
        await AssertConsistentAsync("After a creation in between", exactRows: true, "kim");
    }

    [StorageFact]
    [Trait("Rule", "I-27")]
    public async Task ReindexAsync_leaves_the_row_of_a_write_that_is_under_way()
    {
        var host = NewHost();
        await NewHost().Store<Ticket>().AddAsync(Of("b", "lee"));
        host.Fake.RunBefore(RecordWrite, () => ReindexAsync());

        await host.Store<Ticket>().AddAsync(Of("a", "kim"));

        Check.Sequence(["p/a"], await WithAsync(host, "kim"), "ReindexAsync ran between index row and record; the row is young, so it stays and the record is found.");
        await AssertConsistentAsync("After ReindexAsync during a write", exactRows: true);
    }

    [StorageFact]
    [Trait("Rule", "I-27")]
    [Trait("Rule", "I-15")]
    public async Task A_write_that_takes_long_writes_its_rows_again_before_the_record()
    {
        var host = NewHost();
        host.Fake.RunAfter(IndexWrite, () =>
        {
            Time.Advance(ClaimTimeout - Second);
            return Task.CompletedTask;
        });
        host.Fake.RunBefore(RecordWrite, async () =>
        {
            // The row was written almost ClaimTimeout ago. Had the write not renewed it, it would count as a leftover now.
            Time.Advance(Second * 2);
            await ReindexAsync();
        });

        await host.Store<Ticket>().AddAsync(Of("a", "kim"));

        Check.Sequence(["p/a"], await WithAsync(host, "kim"), "The record of the slow write is found.");
        var calls = host.Fake.Calls.Where(c => c.Kind == CallKind.Execute).ToList();
        Check.Equal(2, calls.Take(calls.FindIndex(c => c.IsRecordWrite)).Count(c => !c.IsRecordWrite), $"Writes of the index row before the record: the first and its renewal. Calls:\n{host.Fake.Log}");
        await AssertConsistentAsync("After a slow write", exactRows: true);
    }

    [StorageFact]
    [Trait("Rule", "Q-20")]
    [Trait("Rule", "Q-8")]
    public async Task A_query_reads_only_the_rows_of_its_value_and_the_records_they_name()
    {
        var host = NewHost();
        for (var i = 0; i < 60; i++)
            await host.Store<Ticket>().AddAsync(Of($"t{i:00}", i % 20 == 0 ? "kim" : $"other{i % 7}", $"p{i % 5}"));
        host.Fake.ClearLog();

        var found = await WithAsync(host, "kim");

        Check.Sequence(["p0/t00", "p0/t20", "p0/t40"], found, "The three records with the value.");
        Assert.True(host.Fake.RowsReturned <= 8, $"3 of 60 records match: the query may read their 3 index rows and the 3 records, not the table; it read {host.Fake.RowsReturned} rows. Calls:\n{host.Fake.Log}");

        host.Fake.ClearLog();
        var page = await host.Store<Ticket>().QueryAllPartitions().OrderBy(x => x.Assignee).PageAsync(5);
        Check.Equal(5, page.Items.Count, "A page of 5 of the ordered query.");
        Assert.True(host.Fake.RowsReturned <= 30, $"A page of 5 must not read all 60 records (Q-11); it read {host.Fake.RowsReturned} rows. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "I-25")]
    [Trait("Rule", "Q-12")]
    public async Task A_record_that_changes_its_value_while_a_query_runs_is_left_out()
    {
        var (host, other) = (NewHost(), NewHost());
        await other.Store<Ticket>().AddAsync(Of("a", "kim"));
        await other.Store<Ticket>().AddAsync(Of("b", "kim"));
        host.Fake.RunAfter(c => c.Kind == CallKind.Query, () => other.Store<Ticket>().In("p").ModifyAsync("a", t => t with { Assignee = "lee" }));

        var found = await WithAsync(host, "kim");

        Check.Sequence(["p/b"], found, "Record a left kim after its index row was read; the query returns records in their current state and leaves it out (Q-12).");
    }

    private async Task<int> ReindexAsync()
    {
        var count = -1;
        Exception? error = null;
        var host = Host(
            s => s.AddStore<Ticket>(Table, Declare).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => error = await Check.Capture(async () => count = await c.ReindexAsync<Ticket>()))).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = Env.NewTable());
        await host.MigrateAsync();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return count;
    }

    private static Task WriteAsync(TestHost host, string how, Ticket ticket)
    {
        var store = host.Store<Ticket>();
        return how switch
        {
            "AddAsync" => store.AddAsync(ticket),
            "UpsertAsync" => store.UpsertAsync(ticket),
            "ReplaceAsync" => store.ReplaceAsync(ticket, ETag.All),
            "ModifyAsync" => store.In(ticket.Project).ModifyAsync(ticket.Id, _ => ticket),
            "DeleteAsync" => store.In(ticket.Project).DeleteAsync(ticket.Id),
            "unit of work" => store.In(ticket.Project).BeginUnitOfWork().Upsert(ticket).CommitAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(how), how, null),
        };
    }
}
