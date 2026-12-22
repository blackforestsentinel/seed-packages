using System.Globalization;
using System.Text;
using Bfs.Seed.Storage.Tests.IndexesQueries;
using Bfs.Seed.Storage.Tests.KeysTables;
using Bfs.Seed.Storage.Tests.SequencesExpiry;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// The restore drill for the shapes of storage beyond the newsroom (BK-62 to BK-64, BK-38): raw keys and confined stores
/// that share a table with rows of other code, indexes over several properties, over elements and across partitions,
/// sequences, and records that expire. Each is backed up, lost, restored and read by a new instance of the app.
/// </summary>
[Trait("Area", "Backups")]
public abstract class BackupShapeTests(StorageEnvironment environment) : BackupTestBase(environment)
{
    private static readonly IndexOptions Global = new() { Scope = IndexScope.Global };

    /// <summary>Backs up, loses everything, and restores with a new instance. The storage must be as it was, except <paramref name="changed"/>.</summary>
    protected async Task<(SnapshotInfo Snapshot, RestoreResult Restored)> DrillAsync(Func<TestHost> app, RestoreOptions? options = null, params string[] changed)
    {
        await Env.SettleAsync();
        if (Env is AzuriteEnvironment azurite)
        {
            // Provisioned storage has the containers of the library; these shapes write no blob, so Azurite would not have
            // them, and BK-2 would report them as Missing.
            await azurite.Clients.Blobs.GetBlobContainerClient(Env.OverflowContainer).CreateIfNotExistsAsync();
            await azurite.Clients.Blobs.GetBlobContainerClient(Env.FilesContainer).CreateIfNotExistsAsync();
        }

        var snapshot = Check.NotNull((await BackUpAsync(app())).Snapshot, "A backup that succeeded has a snapshot.");
        Check.Equal(SnapshotConsistency.Consistent, snapshot.Consistency, "BK-10: nothing wrote during the capture.");
        var expected = await StorageStateAsync([Env.LocksTable, .. changed]);
        await WipeAsync();

        var restored = await Backups(app()).RestoreAsync(snapshot.Id, options);

        Check.Sequence([], restored.Warnings.Select(w => w.Message), "Warnings of the restore.");
        Check.Sequence([], restored.Integrity.Errors, "BK-38: a consistent snapshot needs no repair in the partitions of its records.");
        Check.Equal((0L, 0L), (restored.Integrity.IndexRowsRepaired, restored.Integrity.OtherRowsRepaired), "BK-38: the restored index rows, claims and lists fit their records; ReindexAsync had nothing to write.");
        Check.Equal((snapshot.Rows, snapshot.Blobs), (restored.RowsRestored, restored.BlobsRestored), "Rows and blobs restored.");
        CheckSameState(expected, await StorageStateAsync([Env.LocksTable, .. changed]), "BK-37: after the restore the storage holds what it held when the snapshot was captured");
        return (snapshot, restored);
    }

    [StorageFact]
    [Trait("Rule", "BK-64")]
    [Trait("Rule", "BK-37")]
    public async Task Confined_stores_with_raw_keys_come_back_with_the_rows_of_other_code_in_their_table()
    {
        Env.TrackFlow();
        TestHost App() => BackupHost(stores: s => s.AddStore<GlobalUser>(Table, GlobalUser.Declare).AddStore<TenantUser>(Table, TenantUser.Declare));
        var host = App();
        await host.Store<GlobalUser>().AddAsync(new GlobalUser("u-1", "Ann", "ann@example.com"));
        await host.Store<GlobalUser>().AddAsync(new GlobalUser("u-2", "Bob", "bob@example.com"));
        await host.Store<TenantUser>().AddAsync(new TenantUser("t1", "u-1", "Ann", "ann@example.com"));
        await host.Store<TenantUser>().AddAsync(new TenantUser("t1", "u-2", "Bob", "bob@example.com"));
        await host.Store<TenantUser>().AddAsync(new TenantUser("t2", "u-1", "Ann", "ann@example.com"));

        // Rows of other code: before, between and behind the partitions of the stores, one of them shaped like a row of the outbox.
        var likeOutbox = "~o" + new string('b', 32);
        await WriteRawAsync("a-first", "u-1", ("Name", "foreign before"), ("EMail", "x@example.com"));
        await WriteRawAsync("globalx", "u-9", ("Name", "foreign behind global"), ("EMail", "ann@example.com"));
        await WriteRawAsync("tenant;", "u-7", ("Name", "foreign behind the tenants"), ("EMail", "y@example.com"));
        await WriteRawAsync("zz", "~odd", ("Name", "a foreign row that looks like one of the library"));
        await WriteRawAsync("zz", likeOutbox, ("Queue", "theirs"), ("Message", Encoding.UTF8.GetBytes("not ours")));
        var rows = (await RawRowsAsync()).Count;

        var (snapshot, restored) = await DrillAsync(App);

        Check.Equal((long)rows, snapshot.Items.Single(i => i.Name == Table).Count, "BK-1: a table is captured as a whole, with the rows of other code in it.");
        Check.Equal((0L, 5L), (restored.OutboxRowsDropped, restored.Integrity.RecordsChecked), "BK-64: no row outside the partitions of the stores is dropped, and the check reads the five records of the stores only.");
        Assert.Contains(await RawRowsAsync(), r => r.PartitionKey == "zz" && r.RowKey == likeOutbox);

        var app = App();
        var users = app.Store<GlobalUser>();
        var copies = app.Store<TenantUser>();
        Check.Sequence(["u-1", "u-2"], (await users.QueryAllPartitions().AllowScan().ToListAsync()).Select(u => u.Value.Id), "The users of partition global.");
        Check.Equal("u-2", (await users.FindByUniqueAsync("EMail", "bob@example.com"))?.Value.Id, "The claims of the unique index were restored.");
        Check.Null(await users.FindByUniqueAsync("EMail", "x@example.com"), "An address only a foreign row has is not claimed.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => users.AddAsync(new GlobalUser("u-3", "Ann again", "ann@example.com")), "The address of Ann is taken.");
        Check.Sequence(
            [("t1", "u-1"), ("t1", "u-2"), ("t2", "u-1")], (await copies.QueryAllPartitions().AllowScan().ToListAsync()).Select(u => (u.Value.TenantId, u.Value.Id)),
            "The copies in the partitions tenant:… under their raw keys.");
        Check.Sequence(["u-1"], (await copies.In("t1").Query().Where(u => u.Name == "Ann").ToListAsync()).Select(u => u.Value.Id), "The index of the confined store with raw keys.");
        Check.Equal(new TenantUser("t2", "u-1", "Ann", "ann@example.com"), (await copies.In("t2").GetAsync("u-1"))?.Value, "A point read.");
    }

    [StorageFact]
    [Trait("Rule", "BK-38")]
    [Trait("Rule", "BK-37")]
    public async Task Indexes_over_several_properties_over_elements_and_across_partitions_come_back_and_need_no_reindex()
    {
        Env.TrackFlow();
        TestHost App() => BackupHost(stores: s => s.AddStore<Ticket>(Table, b => Ticket.Plain(b)
            .Index(x => new { x.Status, x.Priority })
            .UniqueIndex(x => new { x.Assignee, x.Due })
            .IndexEach(x => x.Tags)
            .Index(x => x.Assignee, Global)
            .Index(x => new { x.Status, x.Priority }, Global with { Name = "Board" })
            .IndexEach(x => x.Sprints, Global)));
        var store = App().Store<Ticket>();
        await store.AddAsync(new Ticket("p", "a") { Status = "open", Priority = 2, Assignee = "kim", Due = new DateOnly(2026, 3, 1), Tags = ["bug", "ui"], Sprints = [1, 2] });
        await store.AddAsync(new Ticket("p", "b") { Status = "open", Priority = 1, Assignee = "lee", Tags = ["ui"], Sprints = [2] });
        await store.AddAsync(new Ticket("p", "c") { Status = "done", Priority = 2, Assignee = null, Tags = [], Sprints = null, Notes = Newsroom.Long("notes", 40_000) });
        await store.AddAsync(new Ticket("q", "a") { Status = "open", Priority = 2, Assignee = "kim", Due = new DateOnly(2026, 3, 2), Tags = ["ui"], Sprints = [3] });
        Assert.Contains(await RawRowsAsync(), r => r.PartitionKey.StartsWith("~i(", StringComparison.Ordinal));

        var (snapshot, restored) = await DrillAsync(App);

        Check.Equal(4L, restored.Integrity.RecordsChecked, "BK-38: every record was compared with its index rows.");
        Assert.True(snapshot.Rows > 4 * 6, $"The snapshot holds the records and their index rows, {snapshot.Rows} rows.");
        Assert.Contains(await RawRowsAsync(), r => r.PartitionKey.StartsWith("~i(", StringComparison.Ordinal));

        var app = App().Store<Ticket>();
        var board = app.In("p").Query().Where(x => x.Status == "open" && x.Priority == 2);
        Check.Equal(AccessPath.Index, board.Explain().Path, "The query over two properties uses its index.");
        Check.Sequence(["a"], await board.IdsAsync(), "The index over two properties.");
        Check.Sequence(["a", "b"], await app.In("p").Query().Where(x => x.Tags!.Contains("ui")).IdsAsync(), "The index over elements.");
        Check.Sequence(["p/a", "q/a"], await app.QueryAllPartitions().Where(x => x.Assignee == "kim").PathsAsync(), "The index across partitions.");
        Check.Sequence(["p/c"], await app.QueryAllPartitions().Where(x => x.Assignee == null).PathsAsync(), "Null is a value of it.");
        Check.Sequence(["p/a", "q/a"], await app.QueryAllPartitions().Where(x => x.Status == "open" && x.Priority == 2).PathsAsync(), "The index over two properties across partitions.");
        Check.Sequence(["p/a", "p/b"], await app.QueryAllPartitions().Where(x => x.Sprints!.Contains(2)).PathsAsync(), "The index over elements across partitions.");
        await Check.ThrowsAsync<UniqueConstraintException>(
            () => app.AddAsync(new Ticket("p", "z") { Assignee = "kim", Due = new DateOnly(2026, 3, 1) }), "The claim of the unique index over two properties was restored.");
        Check.Equal(40_000, (await app.In("p").GetAsync("c"))?.Value.Notes?.Length, "The long text of a record came back from its blob.");
    }

    [StorageFact]
    [Trait("Rule", "BK-63")]
    public async Task A_restored_sequence_goes_on_beyond_every_value_a_restored_record_uses()
    {
        Env.TrackFlow();
        TestHost App() => BackupHost(stores: s => s.AddStore<Note>(Table, Note.Declare));
        var host = App();
        var sequences = host.Sequences();
        for (var i = 0; i < 3; i++)
        {
            var number = await sequences.NextAsync("invoice");
            await host.Store<Note>().AddAsync(new Note("invoices", number.ToString("D6", CultureInfo.InvariantCulture)));
        }

        var reserved = await sequences.ReserveAsync("invoice", 2, "batch-1");
        await sequences.NextAsync("other");
        await host.Counters.AddAsync(new CounterKey("visits", "acme"), 7);

        var (snapshot, _) = await DrillAsync(App);
        Assert.True(snapshot.Items.Single(i => i.Role == "Counters").IsVolatile, "BK-4: sequences are in the table of the counters, which is captured once, after the records.");

        var app = App();
        var restoredRecords = (await app.Store<Note>().In("invoices").Query().ToListAsync()).Select(n => long.Parse(n.Value.Id, CultureInfo.InvariantCulture)).ToList();
        Check.Sequence([1L, 2L, 3L], restoredRecords, "The records with their numbers.");
        Check.Equal(5L, await app.Sequences().GetAsync("invoice"), "BK-63: the sequence is where the snapshot saw it.");
        Check.Equal(reserved, await app.Sequences().ReserveAsync("invoice", 2, "batch-1"), "SPEC R-4: a call repeated with its operation id gets its range again, also after a restore.");
        var next = await app.Sequences().NextAsync("invoice");
        Assert.True(next > restoredRecords.Max() && next == 6, $"BK-63: the next value must be beyond every value a restored record uses, it is {next}.");

        // The same snapshot with a jump: values handed out after the snapshot, which only the lost storage knew, are not handed out again.
        await WipeAsync();
        var jumped = await Backups(App()).RestoreAsync(snapshot.Id, new RestoreOptions { SequenceJump = 1000 });
        Check.Sequence([], jumped.Warnings.Select(w => w.Message), "Warnings of the restore with a jump.");
        var after = App();
        Check.Equal((1005L, 1001L), (await after.Sequences().GetAsync("invoice"), await after.Sequences().GetAsync("other")), "BK-63: SequenceJump is added to every sequence.");
        Check.Equal(1006L, await after.Sequences().NextAsync("invoice"), "The next value after the jump.");
        Check.Equal(reserved, await after.Sequences().ReserveAsync("invoice", 2, "batch-1"), "The recorded range of an operation id is not moved.");
        Check.Equal(7L, await after.Counters.GetAsync(new CounterKey("visits", "acme")), "BK-4: counters are not sequences and keep their value.");
    }

    [StorageFact]
    [Trait("Rule", "BK-64")]
    [Trait("Rule", "BK-37")]
    public async Task Records_that_expire_come_back_with_their_expiry_and_are_purged_as_before()
    {
        Env.TrackFlow();
        TestHost App() => BackupHost(stores: s => s.AddStore<Session>(Table, Session.Declare));
        var store = App().Store<Session>();
        var now = Time.GetUtcNow();
        await store.AddAsync(new Session("ann", "s0", now.AddMinutes(1)) { Token = "t0", Slot = "a", Tag = "web" });
        await store.AddAsync(new Session("ann", "s1", now.AddHours(1)) { Token = "t1", Slot = "b", Tag = "web" });
        await store.AddAsync(new Session("ann", "s2", now.AddDays(10)) { Token = "t2", Slot = "c", Tag = "app" });
        await store.AddAsync(new Session("bob", "s3", null) { Token = "t3", Slot = "a", Tag = "app" });
        Time.Advance(TimeSpan.FromMinutes(5));
        Check.Null(await store.In("ann").GetAsync("s0"), "s0 has expired before the backup and was not purged.");
        Assert.Contains(await RawRowsAsync(), r => r.PartitionKey.StartsWith("~x(", StringComparison.Ordinal));

        var (snapshot, _) = await DrillAsync(App);
        Time.Advance(TimeSpan.FromHours(2));

        var app = App();
        var sessions = app.Store<Session>();
        Check.Sequence(
            [false, false, true, true],
            [await sessions.In("ann").GetAsync("s0") is not null, await sessions.In("ann").GetAsync("s1") is not null, await sessions.In("ann").GetAsync("s2") is not null, await sessions.In("bob").GetAsync("s3") is not null],
            "SPEC E-2: a restored record is visible until its expiry, by the clock of the instance that reads it.");
        Check.Null(await sessions.FindByUniqueAsync("Token", "t1"), "An expired record is not found by its unique value.");
        Check.Sequence(["s2", "s3"], (await sessions.QueryAllPartitions().AllowScan().ToListAsync()).Select(s => s.Value.Id), "A scan sees the records that have not expired.");
        Check.Sequence(["s2"], (await sessions.In("ann").Query().Where(s => s.Tag == "app").ToListAsync()).Select(s => s.Value.Id), "The index.");

        var rowsBefore = (await RawRowsAsync()).Count;
        Check.Equal(2, await app.PurgeAsync(), "BK-64: the rows of SPEC E-4 were restored, so purging finds the two expired records.");
        Check.Equal(0, await app.PurgeAsync(), "And nothing else.");
        Assert.True((await RawRowsAsync()).Count < rowsBefore - 2, "The purge removed the records with their index rows and claims.");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.Contains("s0", StringComparison.Ordinal) || r.RowKey.Contains("s1", StringComparison.Ordinal));
        await sessions.AddAsync(new Session("cy", "s9", null) { Token = "t1", Slot = "a" });
        Check.Sequence(["s2", "s3", "s9"], (await sessions.QueryAllPartitions().AllowScan().ToListAsync()).Select(s => s.Value.Id).Order(StringComparer.Ordinal), "The app goes on.");
        Assert.True(snapshot.Rows > 4, "The snapshot held the expired records too.");
    }
}

public sealed class BackupShapeTests_Fake() : BackupShapeTests(new FakeEnvironment());

public sealed class BackupShapeTests_FakeWithShortPages() : BackupShapeTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class BackupShapeTests_Azurite() : BackupShapeTests(new AzuriteEnvironment());

/// <summary>What needs the faults and the lists of the fake: jobs that were not sent, further containers of files, a sequence that moves during the capture.</summary>
[Trait("Area", "Backups")]
public sealed class BackupShapeFakeTests() : BackupTestBase(new FakeEnvironment())
{
    private string Named => Env.FilesContainer + "-legacy";

    private static Stream Text(string content) => new MemoryStream(Encoding.UTF8.GetBytes(content));

    [Fact]
    [Trait("Rule", "BK-35")]
    [Trait("Rule", "J-15")]
    public async Task A_raw_text_that_was_committed_but_not_sent_is_dropped_and_counted_like_a_job()
    {
        Env.TrackFlow();
        TestHost App() => BackupHost(stores: s => s.AddStore<Note>(Table, Note.Declare), storage: o => o.OutboxCheckQueue = Env.Queue);
        var host = App();
        host.Fake.FailBefore(c => c.Kind == CallKind.QueueSend && c.Target == Env.OtherQueue, new IOException("The queue is down."));
        await host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "1")).EnqueueRaw(Env.OtherQueue, "for the old consumer").CommitAsync();
        await Env.SettleAsync();
        var outbox = Assert.Single(await RawRowsAsync(), r => r.RowKey.StartsWith("~o", StringComparison.Ordinal));
        Check.Equal("for the old consumer", Encoding.UTF8.GetString((byte[])outbox.Columns["Message"]), "SPEC J-15: the text waits in the outbox, as a job does.");
        var snapshot = (await BackUpAsync(host)).Snapshot!;
        await WipeAsync();

        var restored = await Backups(App()).RestoreAsync(snapshot.Id);

        Check.Equal((1L, snapshot.Rows - 1), (restored.OutboxRowsDropped, restored.RowsRestored), "BK-35: the row of the raw text is counted and not restored.");
        Check.Contains("1 job(s)", Assert.Single(restored.Warnings).Message, "The restore tells that a message was dropped");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith("~o", StringComparison.Ordinal));
        var app = App();
        Check.NotNull(await app.Store<Note>().In("f").GetAsync("1"), "The record of the unit of work is restored.");

        // The check message of SPEC J-9 is still in its queue: it finds nothing and sends nothing.
        Time.Advance(TimeSpan.FromMinutes(30));
        var deliveries = await Env.QueueHost.RunUntilIdleAsync(app.Dispatcher, Env.Queue);
        Check.Sequence([JobOutcome.OutboxChecked], deliveries.Select(d => d.Outcome), "The check message is delivered.");
        Check.Equal(0, await Env.QueueHost.CountAsync(Env.OtherQueue), "BK-35: no text is sent after a restore.");
    }

    [Fact]
    [Trait("Rule", "BK-62")]
    [Trait("Rule", "F-20")]
    public async Task Files_in_further_containers_are_captured_and_restored()
    {
        Env.TrackFlow();
        FakeSource.FileContainers.Add(Named);
        TestHost App() => BackupHost(stores: s => s.AddStore<Document>(Table, Document.Declare), storage: o => o.FileContainers = [Named]);
        var host = App();
        var inDefault = await host.Files.UploadAsync(Text("in the files container"), "text/plain");
        var inNamed = await host.Files.UploadAsync(Text("in the further container"), "text/markdown", new FileUploadOptions { Container = Named, Folder = "tenant/9" });
        await host.Store<Document>().AddAsync(new Document("f", "1") { Main = inDefault });
        await host.Store<Document>().AddAsync(new Document("f", "2") { Main = inNamed });
        await RawFiles.UploadAsync(Named, "from-before.txt", Text("of the app before the library"), "text/plain");
        await Env.SettleAsync();

        var snapshot = (await BackUpAsync(host)).Snapshot!;

        var item = snapshot.Items.Single(i => i.Name == Named);
        Check.Equal((true, "Files", 2L), (item.IsContainer, item.Role, item.Count), "BK-62: a container of FileContainers is in the scope like the files container, with what was in it before the capture.");
        var blobs = await BlobsOfAsync(Named);
        await WipeAsync();
        await WipeAccountAsync(name => name == Named);

        var restored = await Backups(App()).RestoreAsync(snapshot.Id);

        Check.Sequence([], restored.Warnings.Select(w => w.Message), "Warnings of the restore.");
        Check.Sequence([], restored.Integrity.Errors, "Every file a record names is there.");
        Check.Equal(3L, restored.BlobsRestored, "Three files in two containers.");
        Check.Sequence(blobs, await BlobsOfAsync(Named), "BK-37: the further container holds what it held, with content types.");
        var app = App();
        var second = Check.NotNull(await app.Store<Document>().In("f").GetAsync("2"), "The record.").Value;
        Check.Equal((Named, "in the further container"), (second.Main!.Container, await app.Files.ReadTextAsync(second.Main)), "The record names its file in the further container, and the app reads it.");
        Check.Equal("in the files container", await app.Files.ReadTextAsync((await app.Store<Document>().In("f").GetAsync("1"))!.Value.Main!), "The file in the files container.");
    }

    [Fact]
    [Trait("Rule", "BK-62")]
    [Trait("Rule", "BK-11")]
    public async Task A_file_of_a_further_container_that_a_record_needs_and_that_is_gone_makes_the_snapshot_fuzzy()
    {
        Env.TrackFlow();
        FakeSource.FileContainers.Add(Named);
        var host = BackupHost(o => o.MaxCapturePasses = 2, s => s.AddStore<Document>(Table, Document.Declare), o => o.FileContainers = [Named]);

        // The same name in both containers: only the one in the further container is lost.
        var inDefault = await host.Files.UploadAsync(Text("a"), "text/plain", new FileUploadOptions("same.txt"));
        var inNamed = await host.Files.UploadAsync(Text("b"), "text/plain", new FileUploadOptions("same.txt") { Container = Named });
        await host.Store<Document>().AddAsync(new Document("f", "1") { Main = inDefault });
        await host.Store<Document>().AddAsync(new Document("f", "2") { Main = inNamed });
        await Env.SettleAsync();
        Assert.True(await RawFiles.DeleteAsync(Named, inNamed.Name), "The file is deleted past the library.");

        var result = await Backups(host).RunAsync().WithinAsync("A backup of quiet storage.");

        Check.Equal(SnapshotConsistency.Fuzzy, result.Snapshot!.Consistency, "BK-11: a file a record needs is missing.");
        Check.Sequence(
            [$"{Named}/{inNamed.Name}"], result.Warnings.Where(w => w.Code == BackupWarningCode.MissingBlob).Select(w => w.Subject),
            "BK-62: the warning names the file with its container; the file of the same name in the files container is not missing.");
    }

    [Fact]
    [Trait("Rule", "BK-63")]
    [Trait("Rule", "BK-4")]
    public async Task A_value_handed_out_during_the_capture_is_never_handed_out_again_after_the_restore()
    {
        TestHost App() => BackupHost(stores: s => s.AddStore<Note>(Table, Note.Declare));
        var host = App();
        var writer = App();
        await host.Store<Note>().AddAsync(new Note("invoices", (await host.Sequences().NextAsync("invoice")).ToString("D6", CultureInfo.InvariantCulture)));

        // While the backup reads: another instance takes numbers and stores a record with each, after the first and after the third read of the table.
        var taken = new List<long>();
        async Task TakeAsync()
        {
            var number = await writer.Sequences().NextAsync("invoice");
            taken.Add(number);
            await writer.Store<Note>().AddAsync(new Note("invoices", number.ToString("D6", CultureInfo.InvariantCulture)));
        }

        host.Fake.RunAfter(c => c.Kind == CallKind.Query && c.Target == Table, TakeAsync, nth: 1);
        host.Fake.RunAfter(c => c.Kind == CallKind.Query && c.Target == Env.FailedJobsTable, TakeAsync, nth: 2);

        var result = await Backups(host).RunAsync().WithinAsync("The capture converges once the writes end.");
        Check.Sequence([2L, 3L], taken, "Two numbers were taken during the capture.");
        var snapshot = result.Snapshot!;
        await WipeAsync();
        await Backups(App()).RestoreAsync(snapshot.Id);

        var app = App();
        var used = (await app.Store<Note>().In("invoices").Query().ToListAsync()).Select(n => long.Parse(n.Value.Id, CultureInfo.InvariantCulture)).ToList();
        var value = await app.Sequences().GetAsync("invoice");
        Assert.True(used.Count >= 1 && value >= used.Max(), $"BK-63: the sequence is captured after the records, so it is at or beyond every number they use: {value} against {string.Join(", ", used)} ({result.Status}, {result.Statistics.Passes} passes).");
        Assert.True(await app.Sequences().NextAsync("invoice") > used.Max(), "BK-63: the next number is new.");
    }
}
