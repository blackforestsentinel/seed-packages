namespace Bfs.Seed.Storage.ImplementationTests.LargeUnits;

/// <summary>
/// SPEC U-13, U-14 and U-17 to U-19: what is left when the instance of a large unit of work is gone, and who cleans it up.
/// An instance "dies" at a chosen call: from then on nothing of it reaches storage.
/// </summary>
[Trait("Area", "LargeUnits")]
[Trait("Category", "Robustness")]
public sealed class LargeUnitRecoveryTests
{
    private const int Items = 120;

    private static bool IsCommit(Call call) => call.Operations is [{ RowKey: "~wj" } journal] && (string)journal.Columns!["State"] == "committed";

    private static bool IsFirstBatch(Call call) => call.Operations is [{ RowKey: "~wj" } journal, _, ..] && journal.Columns!.GetValueOrDefault("Next") is 1;

    private static bool IsLock(Call call) => call.Operations is [.., { RowKey: "~wj" } journal] && (string)journal.Columns!["State"] == "locked";

    private static async Task<Env> SeedAsync(Action<SentinelStorageOptions>? options = null)
    {
        var env = new Env(Ledger.On(options: options));
        var unit = env.Store<Entry>().In("t").BeginUnitOfWork();
        for (var i = 0; i < Items; i++)
            unit.Add(Ledger.Item(i) with { Slot = $"slot{i}" });
        await unit.CommitAsync();
        return env;
    }

    /// <summary>Runs a unit on an instance of its own that dies right after the call given.</summary>
    private static async Task DieAsync(Env env, Func<Call, bool> lastCall, Func<IPartition<Entry>, IUnitOfWork, Task>? fill = null)
    {
        var instance = env.Another();
        var dead = false;
        env.Faults.Before = _ => dead ? Task.FromException(new LostException("dead")) : Task.CompletedTask;
        env.Faults.After = call =>
        {
            if (dead || !lastCall(call))
                return Task.CompletedTask;
            dead = true;
            return Task.FromException(new LostException("dies"));
        };
        var partition = instance.Store<Entry>().In("t");
        var unit = partition.BeginUnitOfWork();
        if (fill is not null)
        {
            await fill(partition, unit);
        }
        else
        {
            foreach (var entry in await partition.Query().ToListAsync())
                unit.Replace(entry.Value with { Stamp = "s1" }, entry.ETag);
        }

        await Assert.ThrowsAsync<LostException>(() => unit.CommitAsync());
        Assert.True(dead, "The unit never made the call it should die at.");
        env.Faults.Reset();
    }

    private static string[] RawStamps(Env env) =>
        [.. env.Tables.Rows(Ledger.Table).Where(r => r.RowKey.StartsWith("(Entry)")).Select(r => (string)r.Columns["Stamp"]).Distinct().Order()];

    private static IUnitRecovery Recovery(Env env) => env.Services.GetRequiredService<IUnitRecovery>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "U-14")]
    public async Task RecoverAsync_completes_the_committed_unit_of_an_instance_that_is_gone(bool afterTheFirstBatch)
    {
        var env = await SeedAsync();
        await DieAsync(env, afterTheFirstBatch ? IsFirstBatch : IsCommit);
        Assert.Equal(afterTheFirstBatch ? ["s0", "s1"] : ["s0"], RawStamps(env));
        Assert.Equal("committed", Ledger.State(env));

        // Nobody touches the partition; an instance that never heard of it runs the sweep, at once.
        var other = env.Another();
        Assert.Equal(1, await Recovery(other).RecoverAsync());

        Assert.Equal(["s1"], RawStamps(env));
        Assert.Null(Ledger.Problem(env));
        Assert.Null(Ledger.Leftovers(env));
        env.Faults.Reset();
        Assert.Equal(0, await Recovery(other).RecoverAsync());
        Assert.Equal(["Query ~w"], env.Faults.Calls.Select(c => $"{c.Method} {c.Detail.Split(' ')[^1].Trim('\'')}").Distinct());
    }

    [Fact]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "U-13")]
    public async Task RecoverAsync_leaves_a_lock_alone_until_its_lease_is_over_and_then_opens_the_partition()
    {
        var env = await SeedAsync();
        await DieAsync(env, IsLock);
        var other = env.Another();

        env.Time.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(0, await Recovery(other).RecoverAsync());
        Assert.Equal("locked", Ledger.State(env));

        // U-15: nothing is written while a unit prepares, so reads go on.
        Assert.Equal(Items, (await other.Store<Entry>().In("t").Query().ToListAsync()).Count);

        env.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(0, await Recovery(other).RecoverAsync());
        Assert.Equal("idle", Ledger.State(env));
        Assert.Equal(["s0"], RawStamps(env));
        Assert.Null(Ledger.Problem(env));
        Assert.Null(Ledger.Leftovers(env));

        env.Faults.Reset();
        await other.Store<RunHead>().AddAsync(new RunHead("t", "r9", "s", 0));
        Assert.Single(env.Faults.Calls);
    }

    [Fact]
    [Trait("Rule", "U-19")]
    public async Task RecoverAsync_removes_the_blob_of_a_unit_that_died_before_its_commit_and_keeps_what_a_running_one_needs()
    {
        var env = await SeedAsync();
        await DieAsync(env, call => call.Method == "WriteBlob");
        Assert.Single(env.Tables.Blobs.Keys, b => b.Contains("/unit-"));

        // Another unit is at work in the meantime, by an instance that takes the lock over: its marker is young, its blob needed.
        env.Time.Advance(TimeSpan.FromSeconds(61));
        var second = env.Another();
        var recovered = -1;
        env.Faults.Before = async call =>
        {
            if (call.Method != "WriteBlob" || recovered >= 0)
                return;
            recovered = 0;
            recovered = await Recovery(env.Another()).RecoverAsync();
        };
        var unit = second.Store<Entry>().In("t").BeginUnitOfWork();
        for (var i = 0; i < Items; i++)
            unit.Upsert(Ledger.Item(i, stamp: "s2") with { Slot = $"slot{i}" });
        await unit.CommitAsync();

        Assert.Equal(0, recovered);
        Assert.Equal(["s2"], RawStamps(env));
        Assert.Null(Ledger.Problem(env));

        // The marker of the dead unit is old by now, so the sweep before the blob was written took it and what it pointed to.
        Assert.Null(Ledger.Leftovers(env));
    }

    [Fact]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "U-8")]
    public async Task RecoverAsync_does_nothing_without_tables_with_large_units_and_looks_at_every_table_with_them()
    {
        var plain = Ledger.Start(large: false);
        Assert.Equal(0, await Recovery(plain).RecoverAsync());
        Assert.Empty(plain.Faults.Calls);

        var env = Ledger.Start();
        Assert.Equal(0, await Recovery(env).RecoverAsync());
        Assert.Equal([Ledger.BareTable, Ledger.Table], env.Faults.Calls.Select(c => c.Table).Order());
        var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Recovery(env).RecoverAsync(cancelled.Token));
    }

    [Fact]
    [Trait("Rule", "U-18")]
    [Trait("Rule", "I-10")]
    public async Task A_unique_value_that_a_committed_unit_is_about_to_give_a_record_cannot_be_taken_by_another()
    {
        var env = await SeedAsync();
        await DieAsync(env, IsCommit, async (partition, unit) =>
        {
            foreach (var entry in await partition.Query().ToListAsync())
                unit.Replace(entry.Value with { Stamp = "s1", Code = entry.Value.Id == Ledger.Key(7) ? "wanted" : null }, entry.ETag);
        });
        Assert.Equal(["s0"], RawStamps(env));

        // The claim is there and the record does not have the value yet: only the journal knows that it will (I-10: the record decides).
        var other = env.Another();
        env.Time.Advance(TimeSpan.FromMinutes(10));
        var failure = await Assert.ThrowsAsync<UniqueConstraintException>(() => other.Store<Entry>().AddAsync(Ledger.Item(1, tenant: "u") with { Code = "wanted" }));
        Assert.Equal("Code", failure.IndexName);
        Assert.Equal(Ledger.Key(7), (await other.Store<Entry>().FindByUniqueAsync("Code", "wanted"))?.Value.Id);
        Assert.Equal(["s1"], RawStamps(env));
        Assert.Null(Ledger.Problem(env));
    }

    [Fact]
    [Trait("Rule", "U-18")]
    [Trait("Rule", "F-9")]
    public async Task A_file_that_a_committed_unit_is_about_to_attach_stays()
    {
        var env = await SeedAsync();
        var file = await env.Files.UploadTextAsync("receipt");
        await DieAsync(env, IsCommit, async (partition, unit) =>
        {
            foreach (var entry in await partition.Query().ToListAsync())
                unit.Replace(entry.Value with { Stamp = "s1", Receipt = entry.Value.Id == Ledger.Key(7) ? file : null }, entry.ETag);
        });

        // Days later the cleanup comes first. The file belongs to a record, although the row of the record does not say so yet.
        var other = env.Another();
        env.Time.Advance(TimeSpan.FromDays(3));
        await other.Files.CleanupAsync();
        await other.Files.CleanupAsync();

        Assert.Equal("receipt", await other.Files.ReadTextAsync(file));
        Assert.Equal(file.Name, (await other.Store<Entry>().In("t").GetAsync(Ledger.Key(7)))!.Value.Receipt!.Name);
        await Assert.ThrowsAsync<FileInUseException>(() => other.Files.DeleteAsync(file));
    }

    [Theory]
    [InlineData("committed")]
    [InlineData("locked")]
    [Trait("Rule", "U-17")]
    [Trait("Rule", "G-5")]
    public async Task ReindexAsync_completes_a_unit_it_meets_and_writes_behind_the_gate(string state)
    {
        var env = await SeedAsync();

        // An index row is missing and one is left over, as after a change of the declaration.
        var rows = env.Tables.Rows(Ledger.Table);
        var missing = rows.First(r => r.RowKey.StartsWith("~(Entry)iRun,") && r.RowKey.EndsWith(Ledger.Key(110)));
        await env.Tables.ExecuteAsync(Ledger.Table, [new RowOperation(RowOperationKind.Delete, "t", missing.RowKey, IfMatch: Azure.ETag.All)]);
        await DieAsync(env, state == "committed" ? IsFirstBatch : IsLock);
        env.Time.Advance(TimeSpan.FromSeconds(61));

        var migrating = env.Another(s =>
        {
            Ledger.On()(s);
            s.AddMigration<ReindexEntries>();
        });
        Assert.Single(await migrating.Migrations.RunAsync());

        Assert.Equal(state == "committed" ? ["s1"] : ["s0"], RawStamps(env));
        Assert.Null(Ledger.Problem(env));
        Assert.Equal("idle", Ledger.State(env));
        Assert.Equal(Items, await env.Another().Store<Entry>().In("t").Query().Where(e => e.Run == "r1").CountAsync());

        // Every write of the reindex to the partition carried the gate.
        var writes = env.Faults.Calls.Where(c => c.Method == "Execute" && c.Operations!.Any(o => o.PartitionKey == "t" && o.RowKey.StartsWith("~(Entry)"))).ToList();
        Assert.NotEmpty(writes);
        Assert.All(writes, w => Assert.Contains(w.Operations!, o => o.RowKey is "~wg" or "~wj"));
    }

    public sealed class ReindexEntries : IMigration
    {
        public string Id => "reindex-entries";

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => context.ReindexAsync<Entry>(cancellationToken);
    }

    [Fact]
    [Trait("Rule", "U-16")]
    public async Task A_gate_row_that_somebody_removed_past_the_library_is_put_back_by_the_next_write()
    {
        var env = await SeedAsync();
        await env.Tables.ExecuteAsync(Ledger.Table, [new RowOperation(RowOperationKind.Delete, "t", "~wg", IfMatch: Azure.ETag.All)]);
        env.Faults.Reset();

        await env.Another().Store<RunHead>().AddAsync(new RunHead("t", "r9", "s", 0));
        Assert.Null(Ledger.Problem(env));

        // Rejected at the gate, the journal says idle; rejected again, still idle: the gate is put back, then the write.
        Assert.Equal(["Execute", "Get", "Execute", "Get", "Execute", "Execute"], env.Faults.Calls.Select(c => c.Method));

        // The same for a large unit, which closes the gate itself.
        await env.Tables.ExecuteAsync(Ledger.Table, [new RowOperation(RowOperationKind.Delete, "t", "~wg", IfMatch: Azure.ETag.All)]);
        var unit = env.Another().Store<Entry>().In("t").BeginUnitOfWork();
        for (var i = 0; i < Items; i++)
            unit.Upsert(Ledger.Item(i, stamp: "s1") with { Slot = $"slot{i}" });
        await unit.CommitAsync();
        Assert.Equal(["s1"], RawStamps(env));
        Assert.Null(Ledger.Problem(env));
        Assert.Null(Ledger.Leftovers(env));
    }

    [Fact]
    [Trait("Rule", "U-14")]
    public async Task A_row_that_somebody_removed_past_the_library_does_not_stop_a_committed_unit_that_deletes_it()
    {
        var env = await SeedAsync();
        await DieAsync(env, IsCommit, async (partition, unit) =>
        {
            foreach (var entry in await partition.Query().ToListAsync())
                unit.Delete<Entry>(entry.Value.Id, entry.ETag);
        });
        var rows = env.Tables.Rows(Ledger.Table).Where(r => r.PartitionKey == "t" && r.RowKey.Contains(Ledger.Key(3))).ToList();
        Assert.Equal(4, rows.Count);
        await env.Tables.ExecuteAsync(Ledger.Table, [.. rows.Take(2).Select(r => new RowOperation(RowOperationKind.Delete, "t", r.RowKey, IfMatch: Azure.ETag.All))]);

        Assert.Empty(await env.Another().Store<Entry>().In("t").Query().ToListAsync());
        Assert.Equal(["~wg", "~wj"], env.Tables.Rows(Ledger.Table).Where(r => r.PartitionKey == "t").Select(r => r.RowKey));
        Assert.Null(Ledger.Leftovers(env));
    }

    [Fact]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "B-7")]
    public async Task Cancellation_before_the_commit_point_leaves_nothing_and_is_ignored_behind_it()
    {
        var env = await SeedAsync();
        foreach (var (at, applied) in new (Func<Call, bool>, bool)[] { (IsLock, false), (c => c.Method == "WriteBlob", false), (IsCommit, true) })
        {
            var source = new CancellationTokenSource();
            var stamp = applied ? "s2" : "s1";
            env.Faults.After = call =>
            {
                if (at(call))
                    source.Cancel();
                return Task.CompletedTask;
            };
            var unit = env.Another().Store<Entry>().In("t").BeginUnitOfWork();
            for (var i = 0; i < Items; i++)
                unit.Upsert(Ledger.Item(i, stamp: stamp) with { Slot = $"slot{i}" });

            var failure = await Record.ExceptionAsync(() => unit.CommitAsync(source.Token));

            env.Faults.Reset();
            Assert.True(applied ? failure is null : failure is OperationCanceledException, $"{failure}");
            Assert.Equal(applied ? ["s2"] : ["s0"], RawStamps(env));
            Assert.Null(Ledger.Problem(env));
            Assert.Null(Ledger.Leftovers(env));
        }
    }
}
