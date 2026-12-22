using Bfs.Seed.Storage.ImplementationTests.Robustness;

namespace Bfs.Seed.Storage.ImplementationTests.LargeUnits;

/// <summary>
/// SPEC U-14 and B-8 for large units of work: a fault at every single call to storage of a unit that needs several batches.
/// Afterwards every reader sees the unit completely or not at all, whoever completes it; nothing of it is lost or doubled,
/// the caller can repeat it, and the job of the unit is sent exactly if the unit is committed (U-18, J-9).
/// </summary>
[Trait("Area", "LargeUnits")]
[Trait("Category", "Robustness")]
public sealed class LargeUnitFaultTests
{
    public enum Fault
    {
        FailBefore,
        LoseAnswer,
        CancelBefore,
        CancelAfter,
        DieBefore,
        DieAfter,
    }

    private const int Items = 70;

    private static readonly string[] Old = [.. Enumerable.Range(0, Items).Select(i => $"{Ledger.Key(i)}:s0")];

    private static readonly string[] New =
    [
        .. Enumerable.Range(0, 60).Select(i => $"{Ledger.Key(i)}:s1"), .. Enumerable.Range(65, 5).Select(i => $"{Ledger.Key(i)}:s0"),
        .. Enumerable.Range(100, 5).Select(i => $"{Ledger.Key(i)}:s1"),
    ];

    private sealed record World(Env Env, JobLog Jobs);

    private static async Task<World> StartAsync()
    {
        var jobs = new JobLog();
        var env = new Env(Ledger.On(jobs: jobs));
        var unit = env.Store<Entry>().In("t").BeginUnitOfWork();
        for (var i = 0; i < Items; i++)
            unit.Add(Ledger.Item(i) with { Slot = $"slot{i}", Code = i % 7 == 0 ? $"code{i}" : null, Text = i == 61 ? new string('o', 40_000) : null });
        await unit.CommitAsync();
        env.Faults.Reset();
        return new World(env, jobs);
    }

    /// <summary>
    /// 60 records replaced, 5 deleted with their slots, codes and one blob, 5 created that take the slots over, one job: about 240
    /// row operations in two batches.
    /// </summary>
    private static async Task ChangeAsync(Env env, CancellationToken cancellationToken)
    {
        var partition = env.Store<Entry>().In("t");
        var all = await partition.GetManyAsync(Enumerable.Range(0, Items).Select(i => (Key)Ledger.Key(i)), cancellationToken);
        var unit = partition.BeginUnitOfWork();
        foreach (var entry in all)
        {
            var number = int.Parse(entry.Value.Id[1..]);
            if (number < 60)
                unit.Replace(entry.Value with { Stamp = "s1", Text = number == 3 ? new string('n', 40_000) : null }, entry.ETag);
            else if (number < 65)
                unit.Delete<Entry>(entry.Value.Id, entry.ETag);
        }

        for (var i = 100; i < 105; i++)
            unit.Add(Ledger.Item(i, stamp: "s1") with { Slot = $"slot{i - 40}", Code = $"code{i}" });
        unit.Enqueue(new SendMail("run@x"));
        await unit.CommitAsync(cancellationToken);
    }

    private static async Task<string[]> ViewAsync(Env env) =>
        [.. (await env.Store<Entry>().In("t").Query().ToListAsync()).Select(e => $"{e.Value.Id}:{e.Value.Stamp}")];

    private static async Task<int> PumpAsync(World world, Env env)
    {
        while (world.Env.Queues.Take("mail", world.Env.Time.GetUtcNow()) is { } message)
            await env.Dispatcher.DispatchAsync(message.Text, 1);
        return world.Jobs.Handled.Count;
    }

    private static async Task<int> CallsOfAChangeAsync()
    {
        var world = await StartAsync();
        await ChangeAsync(world.Env.Another(), CancellationToken.None);
        return world.Env.Faults.Calls.Count;
    }

    [Fact]
    [Trait("Rule", "U-11")]
    public async Task The_scenario_needs_two_batches_and_a_few_hundred_calls()
    {
        var world = await StartAsync();
        await ChangeAsync(world.Env.Another(), CancellationToken.None);

        Assert.Equal(New, await ViewAsync(world.Env));
        Assert.Equal(2, world.Env.Faults.Calls.Count(c => c.Method == "Execute" && c.Operations!.Count > 50));
        Assert.InRange(world.Env.Faults.Calls.Count, 200, 600);
        Assert.Null(Ledger.Problem(world.Env));
        Assert.Null(Ledger.Leftovers(world.Env));
        Assert.Equal(1, await PumpAsync(world, world.Env));
    }

    [Theory]
    [InlineData(Fault.FailBefore)]
    [InlineData(Fault.LoseAnswer)]
    [InlineData(Fault.CancelBefore)]
    [InlineData(Fault.CancelAfter)]
    [InlineData(Fault.DieBefore)]
    [InlineData(Fault.DieAfter)]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "U-18")]
    [Trait("Rule", "B-7")]
    [Trait("Rule", "B-8")]
    public async Task A_fault_at_any_call_leaves_the_unit_complete_or_absent_for_every_reader(Fault fault)
    {
        var calls = await CallsOfAChangeAsync();
        var outcomes = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        Sim.RunSeeds(calls + 3, (_, position) => RunAsync(position, fault, outcomes));

        // Both outcomes occur: before the commit point the unit is absent, behind it complete.
        Assert.True(outcomes.GetValueOrDefault("absent") > 50, string.Join(", ", outcomes));
        Assert.True(outcomes.GetValueOrDefault("complete") > 3, string.Join(", ", outcomes));
        if (fault is Fault.DieAfter or Fault.DieBefore)
            Assert.True(outcomes.GetValueOrDefault("completed by the reader") > 0, string.Join(", ", outcomes));
    }

    /// <summary>One position, to repeat a failure of the theory above.</summary>
    [Theory]
    [InlineData(0, Fault.DieAfter)]
    public void One_position(int position, Fault fault) => Sim.Run(position, _ => RunAsync(position, fault, new()));

    private static async Task RunAsync(int position, Fault fault, System.Collections.Concurrent.ConcurrentDictionary<string, int> outcomes)
    {
        var world = await StartAsync();
        var env = world.Env;
        var actor = env.Another();
        var source = new CancellationTokenSource();
        var (count, dead) = (0, false);
        var numbers = new Dictionary<int, int>();
        env.Faults.Before = call =>
        {
            if (Sim.Actor != 1)
                return Task.CompletedTask;
            if (dead)
                return Task.FromException(new LostException("dead"));
            var number = numbers[call.Number] = count++;
            if (number != position)
                return Task.CompletedTask;
            if (fault == Fault.CancelBefore)
                source.Cancel();
            dead = fault == Fault.DieBefore;
            return fault is Fault.FailBefore or Fault.DieBefore ? Task.FromException(new LostException("before")) : Task.CompletedTask;
        };
        env.Faults.After = call =>
        {
            if (Sim.Actor != 1 || dead || numbers.GetValueOrDefault(call.Number, -1) != position)
                return Task.CompletedTask;
            dead = fault == Fault.DieAfter;
            if (fault == Fault.CancelAfter)
            {
                source.Cancel();
                return Task.FromException(new OperationCanceledException(source.Token));
            }

            return fault is Fault.LoseAnswer or Fault.DieAfter ? Task.FromException(new LostException("after")) : Task.CompletedTask;
        };

        var sim = (Sim)SynchronizationContext.Current!;
        var failure = await Record.ExceptionAsync(() => sim.Start(1, () => ChangeAsync(actor, source.Token)));
        Assert.True(failure is null or LostException or OperationCanceledException, $"The unit threw {failure}");

        // The raw rows may show a committed unit half applied; a reader of another instance never does (U-15).
        var rawState = Ledger.State(env);
        var reader = env.Another();
        var view = await ViewAsync(reader);
        var isNew = view.SequenceEqual(New);
        Assert.True(isNew || view.SequenceEqual(Old), $"A reader sees a unit half applied: {string.Join(" ", view)}");
        if (failure is null)
            Assert.True(isNew, "The unit succeeded but is absent.");
        Assert.Null(Ledger.Problem(env));
        Assert.NotEqual("committed", Ledger.State(env));
        outcomes.AddOrUpdate(isNew ? "complete" : "absent", 1, (_, n) => n + 1);
        if (rawState == "committed")
            outcomes.AddOrUpdate("completed by the reader", 1, (_, n) => n + 1);

        // Index lookups agree with the records (I-1), also for the values that moved.
        Assert.Equal(isNew ? 65 : 0, await reader.Store<Entry>().In("t").Query().Where(e => e.Stamp == "s1").CountAsync());
        Assert.Equal(isNew ? Ledger.Key(100) : Ledger.Key(60), (await reader.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot60"))?.Value.Id);
        Assert.Equal(isNew ? null : Ledger.Key(63), (await reader.Store<Entry>().FindByUniqueAsync("Code", "code63"))?.Value.Id);
        Assert.Equal(isNew ? Ledger.Key(104) : null, (await reader.Store<Entry>().FindByUniqueAsync("Code", "code104"))?.Value.Id);
        Assert.Equal(isNew ? 40_000 : null, (await reader.Store<Entry>().In("t").GetAsync(Ledger.Key(3)))!.Value.Text?.Length);
        Assert.Equal(70, (await reader.Store<Entry>().LatestAsync(1000)).Items.Count);

        // J-9: after the check delay the job has been sent if and only if the unit is committed. The lock of a dead instance has run out by then.
        env.Time.Advance(TimeSpan.FromMinutes(6));
        var sent = await PumpAsync(world, reader);
        Assert.True(isNew ? sent >= 1 : sent == 0, $"{sent} jobs sent, unit {(isNew ? "complete" : "absent")}");

        // The caller repeats a unit that is absent; one that is complete now conflicts (U-10).
        var repeated = await Record.ExceptionAsync(() => ChangeAsync(reader, CancellationToken.None));
        Assert.True(isNew ? repeated is DuplicateKeyException : repeated is null, $"Repeating threw {repeated}");
        Assert.Equal(New, await ViewAsync(reader));

        await reader.Services.GetRequiredService<IUnitRecovery>().RecoverAsync();
        Assert.Null(Ledger.Problem(env));
        Assert.Null(Ledger.Leftovers(env));
        Assert.Equal(70, env.Tables.Rows(Ledger.Table).Count(r => r.PartitionKey == "t" && r.RowKey.StartsWith("(Entry)")));
        await reader.Store<Entry>().AddAsync(Ledger.Item(999));
    }
}
