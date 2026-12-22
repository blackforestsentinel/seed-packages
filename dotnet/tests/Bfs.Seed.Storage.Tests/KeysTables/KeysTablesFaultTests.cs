using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>
/// Raw keys and shared tables under faults: lost answers (B-8), cancellation (B-7), a crash at every backend call and
/// instances racing. Needs the fake.
/// </summary>
[Trait("Area", "Robustness")]
public sealed class KeysTablesFaultTests() : FakeStorageTest
{
    private static void DeclareRows(StoreBuilder<RawRow> store) => store.RawKeys().Partition(x => x.Pk).Key(x => x.Rk).ConfineToPartitions("a:")
        .Index(x => x.City).UniqueIndex(x => x.Text).UniqueIndex(x => x.Mail, IndexScope.Global).TrackAdded();

    private static void DeclareUsers(StoreBuilder<GlobalUser> store) => store.SinglePartition("global").Key(x => x.Id)
        .UniqueIndex(x => x.EMail, IndexScope.Global).TrackAdded(acrossPartitions: true).ConfineToPartitions();

    private TestHost Shared() => Host(s => s.AddStore<RawRow>(Table, DeclareRows).AddStore<GlobalUser>(Table, DeclareUsers));

    private static readonly RawRow[] Before =
    [
        new("a:1", "r|1") { City = "Ulm", Text = "one", Mail = "one@example.com" },
        new("a:1", "r|2") { City = "Ulm", Text = "two", Mail = "two@example.com" },
        new("a:2", "r|1") { City = "Bonn", Text = "one", Mail = "other@example.com" },
    ];

    private static readonly RawRow[] After =
    [
        new("a:1", "r|1") { City = "Kiel", Text = "one", Mail = "changed@example.com" },
        new("a:1", "r|3") { City = "Ulm", Text = "three", Mail = "three@example.com" },
        new("a:2", "r|1") { City = "Bonn", Text = "one", Mail = "other@example.com" },
    ];

    private async Task ArrangeAsync()
    {
        var host = Shared();
        foreach (var row in Before)
        {
            await host.Store<RawRow>().AddAsync(row);
        }

        await host.Store<GlobalUser>().AddAsync(new GlobalUser("r|1", "Ann", "one@example.com"));
        Time.Advance(TimeSpan.FromSeconds(1));
        await host.Store<GlobalUser>().AddAsync(new GlobalUser("u-2", "Bob", "bob@example.com"));
        Time.Advance(TimeSpan.FromSeconds(1));
        await WriteRawAsync("zz", "r|1", ("Text", "row of other code"), ("City", "Ulm"));
    }

    private static Task ChangeAsync(TestHost host) => host.Store<RawRow>().In("a:1").BeginUnitOfWork()
        .Upsert(After[0])
        .Upsert(After[1])
        .Delete<RawRow>("r|2")
        .CommitAsync();

    /// <summary>Rows of the table that do not belong to the raw store: the users, their claims and listing rows, and the row of other code.</summary>
    private List<string> Foreign() =>
        [.. Storage.Rows(Table)
            .Where(r => r.PartitionKey is "global" or "zz" || r.PartitionKey.StartsWith('~') && (string?)r.Columns.GetValueOrDefault("_pk") == "global")
            .Select(r => $"{r.PartitionKey}/{r.RowKey} {r.ETag}")];

    /// <summary>What every reader of the raw store must see, whatever happened before: indexes and claims agree with the records.</summary>
    private async Task AssertConsistentAsync(RawRow[] expected, string what)
    {
        var rows = Shared().Store<RawRow>();
        var records = (await rows.QueryAllPartitions().AllowScan().ToListAsync()).Select(r => r.Value).ToList();
        Check.Sequence(expected, records, $"{what}Records of the raw store.");
        foreach (var partition in expected.Select(r => r.Pk).Distinct())
        {
            foreach (var city in new[] { "Ulm", "Bonn", "Kiel" })
            {
                Check.Sequence(
                    expected.Where(r => r.Pk == partition && r.City == city).Select(r => r.Rk),
                    (await rows.In(partition).Query().Where(r => r.City == city).ToListAsync()).Select(r => r.Value.Rk), $"{what}Index query City == {city} in {partition}.");
            }

            Check.Sequence(
                expected.Where(r => r.Pk == partition).Select(r => r.Rk).Order(StringComparer.Ordinal),
                (await rows.In(partition).Query().NewestFirst().ToListAsync()).Select(r => r.Value.Rk).Order(StringComparer.Ordinal), $"{what}NewestFirst in {partition} finds every record once.");
        }

        foreach (var record in expected)
        {
            var found = await rows.FindByUniqueAsync("Mail", record.Mail!);
            Check.Equal((record.Pk, record.Rk), found is null ? default : (found.Value.Pk, found.Value.Rk), $"{what}FindByUniqueAsync of {record.Mail}.");
            Check.Equal(record.Rk, (await rows.In(record.Pk).FindByUniqueAsync("Text", record.Text!))?.Value.Rk, $"{what}FindByUniqueAsync of {record.Text} in {record.Pk}.");
        }
    }

    [Theory]
    [InlineData("crash before")]
    [InlineData("crash after")]
    [InlineData("failure before")]
    [InlineData("lost answer")]
    [Trait("Rule", "U-1")]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "K-7")]
    public async Task A_fault_at_any_call_of_a_unit_of_work_leaves_the_store_consistent_and_the_rest_of_the_table_alone(string fault)
    {
        var completed = false;
        for (var n = 1; !completed; n++)
        {
            await using var test = new KeysTablesFaultTests();
            await test.ArrangeAsync();
            var foreign = test.Foreign();
            Check.Equal(9, foreign.Count, "Two users, each with a claim (I-10) and the rows of N-6 and N-7, and the row of other code.");
            var host = test.Shared();
            var error = new RequestFailedException(500, "injected");
            switch (fault)
            {
                case "crash before":
                    host.Fake.CrashBefore(_ => true, n);
                    break;
                case "crash after":
                    host.Fake.CrashAfter(_ => true, n);
                    break;
                case "failure before":
                    host.Fake.FailBefore(_ => true, error, n);
                    break;
                default:
                    host.Fake.FailAfter(_ => true, error, n);
                    break;
            }

            var exception = await Check.Capture(() => ChangeAsync(host));
            completed = host.Fake.Calls.Count < n;
            var call = completed ? "(none)" : host.Fake.Calls[n - 1].ToString();
            var what = $"{fault} call {n}: {call}. Outcome: {exception?.GetType().Name ?? "success"}. Calls:\n{host.Fake.Log}\n";
            Assert.True(!completed || exception is null, $"{what}Without a fault the unit of work succeeds.");

            // All or nothing (U-1), seen by another instance at once.
            var records = (await test.Shared().Store<RawRow>().QueryAllPartitions().AllowScan().ToListAsync()).Select(r => r.Value).ToList();
            var committed = records.SequenceEqual(After);
            Assert.True(committed || records.SequenceEqual(Before), $"{what}The records are neither all as before nor all as after: {string.Join("; ", records)}");
            Assert.True(exception is not null || committed, $"{what}A unit of work that reported success took effect.");
            Check.Sequence(foreign, test.Foreign(), $"{what}Rows of the other store and of other code (K-10).");

            // Later, the same change again by another instance: whatever was left times out or is taken over (I-9, I-11).
            test.Time.Advance(TimeSpan.FromMinutes(30));
            await ChangeAsync(test.Shared());
            await test.AssertConsistentAsync(After, $"{what}After the change was repeated: ");
            var rows = test.Shared().Store<RawRow>();
            await rows.AddAsync(new RawRow("a:9", "free") { Mail = "two@example.com", Text = "two" });
            Check.Sequence(foreign, test.Foreign(), $"{what}Rows of the other store and of other code after the repetition (K-10).");
            Check.Equal("Ann", (await test.Shared().Store<GlobalUser>().FindByUniqueAsync("EMail", "one@example.com"))?.Value.Name, $"{what}The user with the address a record of the raw store had too.");
        }
    }

    [Theory]
    [InlineData("AddAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "K-7")]
    public async Task A_write_with_raw_keys_whose_answer_is_lost_passes_the_exception_through_and_stays_in_place(string operation)
    {
        var (host, other) = (Shared(), Shared());
        var error = new RequestFailedException(500, "answer lost");
        host.Fake.FailAfter(c => c.IsRecordWrite, error);
        var record = new RawRow("a:tu|t1|u1", "0000000000000002518|x") { City = "Ulm", Text = "t", Mail = "new@example.com" };

        var exception = await Check.ThrowsAsync<RequestFailedException>(() => operation switch
        {
            "AddAsync" => host.Store<RawRow>().AddAsync(record),
            "UpsertAsync" => host.Store<RawRow>().UpsertAsync(record),
            _ => host.Store<RawRow>().In("a:tu|t1|u1").BeginUnitOfWork().Add(record).CommitAsync(),
        }, $"{operation}: the write took effect, but threw.");

        Assert.True(ReferenceEquals(error, exception), $"The exception of the write must pass through (B-8), but was: {exception}\nCalls:\n{host.Fake.Log}");
        Check.Equal(record, (await other.Store<RawRow>().In("a:tu|t1|u1").GetAsync("0000000000000002518|x"))?.Value, "The record is there, under its raw keys.");
        Check.Equal(record.Rk, (await other.Store<RawRow>().FindByUniqueAsync("Mail", "new@example.com"))?.Value.Rk, "Its claim was not released, as the record has the value (I-11).");
        Time.Advance(TimeSpan.FromMinutes(30));
        await Check.ThrowsAsync<UniqueConstraintException>(() => other.Store<RawRow>().AddAsync(new RawRow("a:2", "y") { Mail = "new@example.com" }), "Half an hour later the value is still taken.");
    }

    public static TheoryData<string> Operations => ["AddAsync", "UpsertAsync", "GetAsync", "DeleteAsync", "ModifyAsync", "unit of work", "ToListAsync", "scan", "CountAsync", "FindByUniqueAsync", "LatestAsync"];

    [Theory]
    [MemberData(nameof(Operations))]
    [Trait("Rule", "B-7")]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "K-10")]
    public async Task A_cancelled_token_cancels_and_writes_nothing(string operation)
    {
        await ArrangeAsync();
        var host = Shared();
        var rows = host.Store<RawRow>();
        var before = Storage.Rows(Table).Select(r => (r.PartitionKey, r.RowKey, r.ETag)).ToList();
        var token = new CancellationToken(true);

        await Check.ThrowsAsync<OperationCanceledException>(() => operation switch
        {
            "AddAsync" => rows.AddAsync(new RawRow("a:1", "new|1") { Mail = "n@example.com" }, token),
            "UpsertAsync" => rows.UpsertAsync(Before[0] with { City = "Kiel" }, token),
            "GetAsync" => rows.In("a:1").GetAsync("r|1", token),
            "DeleteAsync" => rows.In("a:1").DeleteAsync("r|1", cancellationToken: token),
            "ModifyAsync" => rows.In("a:1").ModifyAsync("r|1", r => r with { City = "Kiel" }, token),
            "unit of work" => rows.In("a:1").BeginUnitOfWork().Upsert(After[0]).Delete<RawRow>("r|2").CommitAsync(token),
            "ToListAsync" => rows.In("a:1").Query().Where(r => r.Rk.StartsWith("r|")).ToListAsync(token),
            "scan" => rows.QueryAllPartitions().AllowScan().ToListAsync(token),
            "CountAsync" => rows.QueryAllPartitions().AllowScan().CountAsync(token),
            "FindByUniqueAsync" => rows.FindByUniqueAsync("Mail", "one@example.com", token),
            _ => rows.In("a:1").LatestAsync(5, cancellationToken: token),
        }, $"{operation} with a cancelled token.");

        Check.Sequence(before, Storage.Rows(Table).Select(r => (r.PartitionKey, r.RowKey, r.ETag)), $"{operation} with a cancelled token writes nothing.");
    }

    [Fact]
    [Trait("Rule", "W-1")]
    [Trait("Rule", "K-7")]
    [Trait("Rule", "I-11")]
    public async Task Of_two_instances_adding_the_same_raw_key_one_wins_and_the_claims_of_the_other_are_released()
    {
        var (first, second) = (Shared(), Shared());
        var winner = new RawRow("a:tu|t1", "k|1") { Text = "winner", Mail = "winner@example.com", City = "Ulm" };
        var loser = new RawRow("a:tu|t1", "k|1") { Text = "loser", Mail = "loser@example.com", City = "Bonn" };

        // The second instance adds the record just before the write of the first one reaches the table.
        first.Fake.RunBefore(c => c.IsRecordWrite, () => second.Store<RawRow>().AddAsync(winner));
        await Check.ThrowsAsync<DuplicateKeyException>(() => first.Store<RawRow>().AddAsync(loser), "AddAsync of the instance that came second.");

        await AssertConsistentAsync([winner], "After the race: ");
        Check.Null(await second.Store<RawRow>().FindByUniqueAsync("Mail", "loser@example.com"), "The address of the losing write belongs to no record.");
        await second.Store<RawRow>().AddAsync(new RawRow("a:2", "k|2") { Mail = "loser@example.com", Text = "x" });
        Check.Equal("k|2", (await first.Store<RawRow>().FindByUniqueAsync("Mail", "loser@example.com"))?.Value.Rk, "And can be taken at once: the claim was released (I-11).");
    }

    [Fact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "K-11")]
    [Trait("Rule", "I-10")]
    public async Task Two_stores_of_one_table_racing_for_the_same_value_in_their_own_indexes_both_succeed()
    {
        var (first, second) = (Shared(), Shared());

        first.Fake.RunBefore(c => c.IsRecordWrite, () => second.Store<GlobalUser>().AddAsync(new GlobalUser("k|1", "Ann", "same@example.com")));
        await first.Store<RawRow>().AddAsync(new RawRow("a:1", "k|1") { Mail = "same@example.com", Text = "t" });

        Check.Equal("a:1", (await second.Store<RawRow>().FindByUniqueAsync("Mail", "same@example.com"))?.Value.Pk, "The record of the raw store: index Mail.");
        Check.Equal("Ann", (await first.Store<GlobalUser>().FindByUniqueAsync("EMail", "same@example.com"))?.Value.Name, "The user with the same RowKey in another partition: index EMail.");
        Check.Equal(1, await first.Store<RawRow>().QueryAllPartitions().AllowScan().CountAsync(), "Records of the raw store.");
        Check.Equal(1, await first.Store<GlobalUser>().QueryAllPartitions().AllowScan().CountAsync(), "Users.");
    }

    [Fact]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "G-5")]
    public async Task A_write_of_another_store_during_ReindexAsync_is_not_undone()
    {
        await ArrangeAsync();
        var writer = Shared();
        var added = false;
        var migrations = Env.NewTable();
        await using var host = new TestHost(Env, Time, s =>
        {
            s.AddStore<RawRow>(Table, DeclareRows).AddStore<GlobalUser>(Table, DeclareUsers);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, context => context.ReindexAsync<RawRow>()));
            s.AddMigration<FirstMigration>();
        }, o => o.MigrationsTable = migrations);

        // While the reindex of the raw store reads the table, the other store adds a user with claims and listing rows.
        host.Fake.RunAfter(c => c.Kind == CallKind.Query && c.Target == Table, async () =>
        {
            added = true;
            await writer.Store<GlobalUser>().AddAsync(new GlobalUser("u-new", "New", "new@example.com"));
        });

        await host.MigrateAsync();

        Assert.True(added, "The user was added during the reindex.");
        var users = Shared().Store<GlobalUser>();
        Check.Equal("New", (await users.FindByUniqueAsync("EMail", "new@example.com"))?.Value.Name, "The claim of the new user survived the reindex of the other store.");
        Check.Sequence(["u-new", "u-2", "r|1"], (await users.QueryAllPartitions().NewestFirst().AllowScan().ToListAsync()).Select(u => u.Value.Id), "So did its listing row (N-7).");
        await AssertConsistentAsync(Before, "After the reindex: ");
    }

    public sealed record RawDoc(string Pk, string Rk)
    {
        public FileRef? Scan { get; init; }
    }

    public sealed record BoxDoc(string Id)
    {
        public FileRef? Paper { get; init; }
    }

    // The store of the boxes is registered first: a lookup by table alone would find it for every record of the table.
    private TestHost Docs() => Host(s => s
        .AddStore<BoxDoc>(Table, b => b.SinglePartition("box").Key(x => x.Id).ConfineToPartitions())
        .AddStore<RawDoc>(Table, b => b.RawKeys().Partition(x => x.Pk).Key(x => x.Rk).ConfineToPartitions("a:")));

    /// <summary>
    /// Cleanup asks the record that a file row names whether it has the file. In a shared table two stores have records
    /// with the same RowKey, and their files are in different columns: asking with the wrong store would delete a file a
    /// record has, or keep one for ever.
    /// </summary>
    [Theory]
    [InlineData("crash before")]
    [InlineData("crash after")]
    [Trait("Rule", "F-14")]
    [Trait("Rule", "K-10")]
    [Trait("Rule", "K-7")]
    public async Task After_a_crash_at_any_call_cleanup_keeps_the_files_of_the_records_of_both_stores_and_removes_the_rest(string fault)
    {
        var completed = false;
        for (var n = 1; !completed; n++)
        {
            await using var test = new KeysTablesFaultTests();
            var setup = test.Docs();
            var paper = await setup.UploadAsync("paper of the box");
            await setup.Store<BoxDoc>().AddAsync(new BoxDoc("d|1") { Paper = paper });
            var old = await setup.UploadAsync("old scan");
            await setup.Store<RawDoc>().AddAsync(new RawDoc("a:1", "d|1") { Scan = old });
            var host = test.Docs();
            var scan = await setup.UploadAsync("new scan");
            if (fault == "crash before")
            {
                host.Fake.CrashBefore(_ => true, n);
            }
            else
            {
                host.Fake.CrashAfter(_ => true, n);
            }

            var exception = await Check.Capture(() => host.Store<RawDoc>().UpsertAsync(new RawDoc("a:1", "d|1") { Scan = scan }));
            completed = host.Fake.Calls.Count < n;
            var what = $"{fault} call {n} of an upsert that replaces the file of a raw record. Outcome: {exception?.GetType().Name ?? "success"}. Calls:\n{host.Fake.Log}\n";

            test.Time.Advance(TimeSpan.FromDays(2));
            var other = test.Docs();
            await other.Files.CleanupAsync();

            var record = Check.NotNull(await other.Store<RawDoc>().In("a:1").GetAsync("d|1"), $"{what}The raw record.").Value;
            Assert.True(record.Scan == scan || record.Scan == old, $"{what}The record has the old or the new file, but has {record.Scan}.");
            Check.Equal(record.Scan == scan ? "new scan" : "old scan", await other.Files.ReadTextAsync(record.Scan!), $"{what}The file of the raw record after cleanup.");
            var box = Check.NotNull(await other.Store<BoxDoc>().In("box").GetAsync("d|1"), $"{what}The record of the other store.").Value;
            Check.Equal("paper of the box", await other.Files.ReadTextAsync(box.Paper!), $"{what}The file of the record with the same RowKey in the other store.");
            Check.Sequence(
                new[] { record.Scan!.Name, paper.Name }.Order(StringComparer.Ordinal),
                test.FileStorage.Names(test.Env.FilesContainer), $"{what}Files left after cleanup: those of the two records and no other (F-14).");
        }
    }
}
