using Bfs.Seed.Storage.ImplementationTests.Robustness;

namespace Bfs.Seed.Storage.ImplementationTests.LargeUnits;

/// <summary>
/// SPEC U-13 to U-17: what other instances see and do while a large unit of work is under way. One instance is stopped at a
/// chosen call; the schedule is fixed (<see cref="Sim"/>) and time only moves when the test moves it.
/// </summary>
[Trait("Area", "LargeUnits")]
[Trait("Category", "Robustness")]
public sealed class LargeUnitConcurrencyTests
{
    private const int Items = 120;

    private sealed class Stage
    {
        private readonly TaskCompletionSource released = new();
        private Func<Call, bool>? stopsAt;

        public Stage(Sim sim, Action<SentinelStorageOptions>? options = null)
        {
            Sim = sim;
            Env = new Env(Ledger.On(options: options));
            Env.Faults.Before = call =>
            {
                if (Sim.Actor != 1 || stopsAt?.Invoke(call) != true)
                    return Task.CompletedTask;
                Stopped = call;
                stopsAt = null;
                return released.Task;
            };
        }

        public Sim Sim { get; }

        public Env Env { get; }

        /// <summary>The call at which the first instance waits.</summary>
        public Call? Stopped { get; private set; }

        public async Task SeedAsync()
        {
            var unit = Env.Store<Entry>().In("t").BeginUnitOfWork();
            for (var i = 0; i < Items; i++)
                unit.Add(Ledger.Item(i) with { Slot = $"slot{i}" });
            await unit.CommitAsync();
        }

        /// <summary>Starts the unit that sets every stamp to s1 on an instance of its own, and runs it up to the call chosen.</summary>
        public Task StartUnit(Func<Call, bool> stopAt)
        {
            stopsAt = stopAt;
            var instance = Env.Another();
            var task = Sim.Start(1, async () =>
            {
                var partition = instance.Store<Entry>().In("t");
                var unit = partition.BeginUnitOfWork();
                foreach (var entry in await partition.Query().ToListAsync())
                    unit.Replace(entry.Value with { Stamp = "s1" }, entry.ETag);
                await unit.CommitAsync();
            });
            Sim.Settle();
            Assert.True(Stopped is not null, "The unit never made the call it should stop at.");
            return task;
        }

        public void Release()
        {
            released.SetResult();
            Sim.Settle();
        }

        public void Advance(TimeSpan time)
        {
            Env.Time.Advance(time);
            Sim.Settle();
        }

        public async Task<string[]> StampsAsync(Env instance) =>
            [.. (await instance.Store<Entry>().In("t").Query().ToListAsync()).Select(e => e.Value.Stamp).Distinct()];
    }

    private static bool IsCommit(Call call) => call.Operations is [{ RowKey: "~wj" } journal] && (string)journal.Columns!["State"] == "committed";

    private static bool IsBatch(Call call, int number) =>
        call.Operations is [{ RowKey: "~wj" } journal, ..] && call.Operations.Count > 1 && journal.Columns!.GetValueOrDefault("Next") is int next && next == number;

    private static void Run(Func<Stage, Task> test, Action<SentinelStorageOptions>? options = null) => Sim.Run(0, async sim =>
    {
        var stage = new Stage(sim, options);
        await stage.SeedAsync();
        await test(stage);
    });

    [Fact]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "U-14")]
    public void A_reader_that_meets_a_unit_between_two_batches_completes_it_and_sees_all_of_it() => Run(async stage =>
    {
        var unit = stage.StartUnit(call => IsBatch(call, 2));
        var raw = stage.Env.Tables.Rows(Ledger.Table).Where(r => r.RowKey.StartsWith("(Entry)")).Select(r => (string)r.Columns["Stamp"]).ToList();
        Assert.InRange(raw.Count(s => s == "s1"), 1, Items - 1);

        var reader = stage.Env.Another();
        Assert.Equal(["s1"], await stage.StampsAsync(reader));
        Assert.Equal("s1", (await reader.Store<Entry>().In("t").GetAsync(Ledger.Key(Items - 1)))!.Value.Stamp);
        Assert.Equal("idle", Ledger.State(stage.Env));

        // The instance that committed finds its batch applied by another and returns without an error; nothing is applied twice.
        stage.Release();
        await unit;
        Assert.Equal(Items, await reader.Store<Entry>().In("t").Query().Where(e => e.Stamp == "s1").CountAsync());
        Assert.Null(Ledger.Problem(stage.Env));
        Assert.Null(Ledger.Leftovers(stage.Env));
    });

    [Theory]
    [InlineData("get")]
    [InlineData("get many")]
    [InlineData("query")]
    [InlineData("index query")]
    [InlineData("count")]
    [InlineData("first")]
    [InlineData("page")]
    [InlineData("latest")]
    [InlineData("find by unique")]
    [InlineData("modify without change")]
    [InlineData("stream")]
    [Trait("Rule", "U-15")]
    public void Every_kind_of_read_within_the_partition_completes_a_committed_unit_first(string read) => Run(async stage =>
    {
        var unit = stage.StartUnit(call => IsBatch(call, 1));
        var partition = stage.Env.Another().Store<Entry>().In("t");
        var last = Ledger.Key(Items - 1);

        IEnumerable<Entry> seen = read switch
        {
            "get" => [(await partition.GetAsync(last))!.Value],
            "get many" => (await partition.GetManyAsync([Ledger.Key(0), last])).Select(e => e.Value),
            "query" => (await partition.Query().Where(e => e.Run == "r1").AllowClientEvaluation().ToListAsync()).Select(e => e.Value),
            "index query" => (await partition.Query().Where(e => e.Stamp == "s1").ToListAsync()).Select(e => e.Value),
            "count" => Enumerable.Repeat(Ledger.Item(0, stamp: "s1"), await partition.Query().Where(e => e.Stamp == "s1").CountAsync()),
            "first" => [(await partition.Query().Where(e => e.Id == last).FirstOrDefaultAsync())!.Value],
            "page" => (await partition.Query().PageAsync(1000)).Items.Select(e => e.Value),
            "latest" => (await partition.LatestAsync(1000)).Items.Select(e => e.Value),
            "find by unique" => [(await partition.FindByUniqueAsync("Slot", $"slot{Items - 1}"))!.Value],
            "modify without change" => [(await partition.ModifyAsync(last, _ => null))!.Value],
            _ => await partition.Query().AsAsyncEnumerable().Select(e => e.Value).ToListAsync(),
        };

        var entries = seen.ToList();
        Assert.Equal(read is "get" or "first" or "find by unique" or "modify without change" ? 1 : read == "get many" ? 2 : Items, entries.Count);
        Assert.All(entries, e => Assert.Equal("s1", e.Stamp));
        stage.Release();
        await unit;
    });

    [Fact]
    [Trait("Rule", "U-13")]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "U-16")]
    public void While_a_unit_prepares_readers_see_the_old_state_at_once_and_writers_wait_for_it() => Run(async stage =>
    {
        var unit = stage.StartUnit(call => call.Method == "WriteBlob");
        Assert.Equal("locked", Ledger.State(stage.Env));
        var other = stage.Env.Another();

        // Nothing is written yet, so there is nothing to wait for.
        Assert.Equal(["s0"], await stage.StampsAsync(other));

        var write = stage.Sim.Start(2, () => other.Store<Entry>().AddAsync(Ledger.Item(500)));
        Stored<Entry>? modified = null;
        var modify = stage.Sim.Start(3, async () => modified = await other.Store<Entry>().In("t").ModifyAsync(Ledger.Key(1), e => e with { Touched = 1 }));
        stage.Sim.Settle();
        stage.Advance(TimeSpan.FromSeconds(10));
        Assert.False(write.IsCompleted || modify.IsCompleted, "A write went through while the partition was locked.");
        Assert.DoesNotContain(stage.Env.Tables.Rows(Ledger.Table), r => r.RowKey == "(Entry)" + Ledger.Key(500));

        stage.Release();
        await unit;
        stage.Advance(TimeSpan.FromSeconds(1));
        await write;

        // The modification read its record before the unit changed it, lost against it and tried again with the new state (W-3).
        await modify;
        Assert.Equal(("s1", 1), (modified!.Value.Stamp, modified.Value.Touched));
        Assert.Equal(["s0", "s1"], (await stage.StampsAsync(other)).Order());
        Assert.Null(Ledger.Problem(stage.Env));
        Assert.Null(Ledger.Leftovers(stage.Env));
    });

    [Theory]
    [InlineData(30, 29, false)]
    [InlineData(30, 31, true)]
    [InlineData(0, 0, true)]
    [Trait("Rule", "U-16")]
    public void A_writer_gives_up_with_PartitionBusyException_when_the_wait_is_over_and_nothing_is_written(int waitSeconds, int afterSeconds, bool busy) => Run(
        async stage =>
        {
            var unit = stage.StartUnit(call => call.Method == "WriteBlob");
            var other = stage.Env.Another();
            var single = stage.Sim.Start(2, () => other.Store<Entry>().AddAsync(Ledger.Item(500)));
            var second = stage.Sim.Start(3, async () =>
            {
                var large = other.Store<Entry>().In("t").BeginUnitOfWork();
                for (var i = 600; i < 720; i++)
                    large.Add(Ledger.Item(i));
                await large.CommitAsync();
            });
            stage.Sim.Settle();
            stage.Advance(TimeSpan.FromSeconds(afterSeconds));

            if (busy)
            {
                var failure = await Assert.ThrowsAsync<PartitionBusyException>(() => single);
                Assert.Equal((Ledger.Table, "t"), (failure.Table, failure.PartitionKey));
                await Assert.ThrowsAsync<PartitionBusyException>(() => second);
                Assert.Equal(Items, stage.Env.Tables.Rows(Ledger.Table).Count(r => r.RowKey.StartsWith("(Entry)")));
            }
            else
            {
                Assert.False(single.IsCompleted || second.IsCompleted);
            }

            stage.Release();
            await unit;

            // The waiting writers look again every 250 ms; both get through before the 30 seconds are over.
            stage.Advance(TimeSpan.FromMilliseconds(250));
            stage.Advance(TimeSpan.FromMilliseconds(250));
            if (!busy)
            {
                await single;
                await second;
            }

            Assert.Equal(busy ? Items : Items + 121, await other.Store<Entry>().In("t").Query().CountAsync());
            Assert.Null(Ledger.Problem(stage.Env));
            Assert.Null(Ledger.Leftovers(stage.Env));
        },
        o => o.LargeUnitWait = TimeSpan.FromSeconds(waitSeconds));

    [Theory]
    [InlineData(59, false)]
    [InlineData(60, true)]
    [Trait("Rule", "U-13")]
    public void A_lock_is_taken_over_after_the_lease_and_the_unit_that_had_it_fails_without_writing(int afterSeconds, bool takenOver) => Run(
        async stage =>
        {
            var unit = stage.StartUnit(call => call.Method == "WriteBlob");
            stage.Advance(TimeSpan.FromSeconds(afterSeconds));
            var other = stage.Env.Another();
            var write = stage.Sim.Start(2, () => other.Store<Entry>().AddAsync(Ledger.Item(500)));
            stage.Sim.Settle();
            Assert.Equal(takenOver, write.IsCompleted);

            stage.Release();
            if (takenOver)
            {
                await write;
                var failure = await Assert.ThrowsAsync<PartitionBusyException>(() => unit);
                Assert.Contains("LargeUnitLease", failure.Message);
                Assert.Equal(["s0"], await stage.StampsAsync(other));
            }
            else
            {
                await unit;
                stage.Advance(TimeSpan.FromSeconds(1));
                await write;
                Assert.Equal(["s0", "s1"], (await stage.StampsAsync(other)).Order());
            }

            Assert.Null(Ledger.Problem(stage.Env));
            Assert.Null(Ledger.Leftovers(stage.Env));
        },
        o => o.LargeUnitWait = TimeSpan.FromMinutes(5));

    [Fact]
    [Trait("Rule", "U-13")]
    public void A_unit_that_prepares_for_long_renews_its_lock_so_nobody_takes_it() => Run(
        async stage =>
        {
            // The unit stops at the first read it makes while it holds the lock; a third of the lease later it goes on.
            var unit = stage.StartUnit(call => call.Method == "Get" && call.Detail.StartsWith("t|(Entry)") && Ledger.State(stage.Env) == "locked");
            var lockedAt = (DateTimeOffset)Ledger.Protocol(stage.Env).Journal!.Columns["At"];
            stage.Advance(TimeSpan.FromSeconds(25));
            stage.Release();
            await unit;

            var renewal = stage.Env.Faults.Calls.Single(c => c.Operations is [{ RowKey: "~wj", Kind: RowOperationKind.Replace } journal] && (string)journal.Columns!["State"] == "locked");
            Assert.Equal(lockedAt + TimeSpan.FromSeconds(25), renewal.Operations![0].Columns!["At"]);
            Assert.Equal(["s1"], await stage.StampsAsync(stage.Env));
        });

    [Fact]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-16")]
    public void A_writer_that_meets_a_committed_unit_completes_it_and_then_writes_on_top_of_it() => Run(async stage =>
    {
        var unit = stage.StartUnit(call => IsBatch(call, 1));
        var other = stage.Env.Another();

        // No waiting: the clock does not move.
        var replaced = await other.Store<Entry>().UpsertAsync(Ledger.Item(Items - 1, stamp: "s2"));
        var added = await other.Store<Entry>().AddAsync(Ledger.Item(500, stamp: "s2"));
        Assert.Equal(["s1", "s2"], (await stage.StampsAsync(other)).Order());

        stage.Release();
        await unit;
        Assert.Equal("s2", (await other.Store<Entry>().In("t").GetAsync(Ledger.Key(Items - 1)))!.Value.Stamp);
        Assert.Equal(replaced.ETag, (await other.Store<Entry>().In("t").GetAsync(Ledger.Key(Items - 1)))!.ETag);
        Assert.Equal(added.ETag, (await other.Store<Entry>().In("t").GetAsync(Ledger.Key(500)))!.ETag);
        Assert.Null(Ledger.Problem(stage.Env));
    });

    [Fact]
    [Trait("Rule", "U-10")]
    [Trait("Rule", "U-2")]
    public void A_record_changed_between_the_read_of_the_caller_and_the_lock_is_a_ConcurrencyException_and_nothing_is_written() => Run(async stage =>
    {
        // The unit has read all records and stops before it locks the partition.
        var unit = stage.StartUnit(call => call.Operations is [{ Kind: RowOperationKind.Delete, RowKey: "~wg" }, ..]);
        await stage.Env.Store<Entry>().In("t").ModifyAsync(Ledger.Key(77), e => e with { Touched = 5 });
        stage.Release();

        var failure = await Assert.ThrowsAsync<ConcurrencyException>(() => unit);
        Assert.Equal("(Entry)" + Ledger.Key(77), failure.RowKey);
        Assert.Equal(["s0"], await stage.StampsAsync(stage.Env));
        Assert.Null(Ledger.Problem(stage.Env));
        Assert.Null(Ledger.Leftovers(stage.Env));
    });

    [Fact]
    [Trait("Rule", "U-13")]
    public void Two_large_units_on_one_partition_run_one_after_the_other_and_the_second_sees_the_first() => Run(async stage =>
    {
        var first = stage.StartUnit(call => call.Method == "WriteBlob");
        var other = stage.Env.Another();
        var second = stage.Sim.Start(2, async () =>
        {
            var large = other.Store<Entry>().In("t").BeginUnitOfWork();
            for (var i = 0; i < Items; i++)
                large.Upsert(Ledger.Item(i, stamp: "s2") with { Slot = $"slot{i}" });
            await large.CommitAsync();
        });
        stage.Sim.Settle();
        Assert.False(second.IsCompleted);

        stage.Release();
        await first;
        stage.Advance(TimeSpan.FromSeconds(1));
        await second;
        Assert.Equal(["s2"], await stage.StampsAsync(other));
        Assert.Equal(3L, Ledger.Protocol(stage.Env).Journal!.Columns["Gen"]);
        Assert.Null(Ledger.Problem(stage.Env));
        Assert.Null(Ledger.Leftovers(stage.Env));
    });

    [Fact]
    [Trait("Rule", "U-8")]
    public void Other_partitions_are_not_affected_by_a_unit_that_is_under_way() => Run(async stage =>
    {
        var unit = stage.StartUnit(call => call.Method == "WriteBlob");
        var other = stage.Env.Another();
        stage.Env.Faults.Calls.Clear();

        await other.Store<Entry>().AddAsync(Ledger.Item(1, tenant: "u"));
        Assert.NotNull(await other.Store<Entry>().In("u").GetAsync(Ledger.Key(1)));
        Assert.Equal(Items + 1, (await other.Store<Entry>().QueryAllPartitions().AllowScan().ToListAsync()).Count);
        stage.Release();
        await unit;
    });
}
