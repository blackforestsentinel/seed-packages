using Azure;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class LockTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private readonly Env env = new(_ => { });

    private static IEnumerable<TableRow> LockRows(Env env) => env.Tables.Rows("sentinellocks");

    /// <summary>Tries of the waiting instances so far: every try begins with a read of the lock row.</summary>
    private static int Tries(Env env)
    {
        lock (env.Faults.Calls)
            return env.Faults.Calls.Count(c => c.Method == "Get");
    }

    /// <summary>
    /// Advances the clock in small steps. Renewals run on timers; after each step the library comes to rest, so that what a
    /// step started is finished, and seen by the handle, before the next.
    /// </summary>
    private static Task AdvanceAsync(Env env, TimeSpan total, TimeSpan? step = null) => env.AdvanceAsync(total, step ?? TimeSpan.FromSeconds(5));

    [Fact]
    public async Task Names_are_validated_and_any_characters_work()
    {
        foreach (var bad in new[] { null!, "", new string('x', 401) })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => env.Locks.TryAcquireAsync(bad));
            await Assert.ThrowsAsync<ArgumentException>(() => env.Locks.AcquireAsync(bad));
            await Assert.ThrowsAsync<ArgumentException>(() => env.Locks.RunExclusiveAsync(bad, (_, _) => Task.CompletedTask));
            await Assert.ThrowsAsync<ArgumentException>(() => env.Locks.RunOnceAsync(bad, _ => Task.CompletedTask));
        }

        string[] names = ["a", "A", "a/b", "a\\b", "#?", "\0", " ", "ü\ud83d\ude00", "\ud800", new string('x', 400), new string('ü', 400), string.Concat(Enumerable.Repeat("\ud83d\ude00", 200)), "a,b", ";x"];
        var handles = new List<ILockHandle>();
        foreach (var name in names)
        {
            var handle = await env.Locks.TryAcquireAsync(name);
            Assert.NotNull(handle);
            Assert.Equal(name, handle.Name);
            Assert.Equal(1, handle.FencingToken);
            handles.Add(handle);
            Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync(name, _ => Task.CompletedTask));
        }

        foreach (var name in names)
            Assert.Null(await env.Locks.TryAcquireAsync(name));
        Assert.All(LockRows(env), r => Assert.InRange(r.PartitionKey.Length + 0, 1, 512));
        Assert.All(LockRows(env), r => Assert.InRange(r.RowKey.Length, 1, 512));
        Assert.Equal(names.Length * 3, LockRows(env).Count());
        foreach (var handle in handles)
            await handle.DisposeAsync();
    }

    [Fact]
    public async Task One_holder_at_a_time_without_reentrancy()
    {
        await using var first = await env.Locks.TryAcquireAsync("job");
        Assert.NotNull(first);
        Assert.Null(await env.Locks.TryAcquireAsync("job"));
        Assert.Null(await env.Another().Locks.TryAcquireAsync("job"));
        Assert.Equal(env.Time.GetUtcNow() + Lease, first.ExpiresAt);
        Assert.False(first.Lost.IsCancellationRequested);
        await using var other = await env.Locks.TryAcquireAsync("JOB");
        Assert.NotNull(other);
    }

    [Fact]
    public async Task Release_frees_at_once_and_tokens_grow()
    {
        var tokens = new List<long>();
        for (var i = 0; i < 3; i++)
        {
            var handle = (await env.Locks.TryAcquireAsync("n"))!;
            tokens.Add(handle.FencingToken);
            await handle.DisposeAsync();
            Assert.True(handle.Lost.IsCancellationRequested);
            await handle.DisposeAsync();
            await Assert.ThrowsAsync<LockLostException>(() => handle.RenewAsync());
        }

        Assert.Equal([1, 2, 3], tokens);
        Assert.Single(LockRows(env));
        Assert.False(LockRows(env).Single().Columns.ContainsKey("Holder"));
    }

    [Fact]
    public async Task Renews_itself_while_open()
    {
        env.TrackFlow();
        var handle = (await env.Locks.TryAcquireAsync("n"))!;
        var other = env.Another();
        for (var i = 0; i < 10; i++)
        {
            await AdvanceAsync(env, Lease / 2);
            Assert.False(handle.Lost.IsCancellationRequested);
            Assert.Null(await other.Locks.TryAcquireAsync("n"));
        }

        Assert.True(handle.ExpiresAt > env.Time.GetUtcNow() + Lease / 2, "renewed");
        await handle.RenewAsync();
        Assert.Equal(env.Time.GetUtcNow() + Lease, handle.ExpiresAt);
        await handle.DisposeAsync();
        Assert.Equal(2, (await other.Locks.TryAcquireAsync("n"))!.FencingToken);
    }

    [Fact]
    public async Task Crashed_holder_blocks_for_one_lease_and_is_lost()
    {
        env.TrackFlow();
        var handle = (await env.Locks.TryAcquireAsync("n"))!;
        var failing = true;
        env.Faults.Before = call => failing && call is { Method: "Execute", Table: "sentinellocks" } ? throw new IOException("down") : Task.CompletedTask;
        await AdvanceAsync(env, Lease - TimeSpan.FromSeconds(5));
        Assert.False(handle.Lost.IsCancellationRequested);
        await AdvanceAsync(env, TimeSpan.FromSeconds(5));
        Assert.True(handle.Lost.IsCancellationRequested, "lost at expiry");
        await Assert.ThrowsAsync<LockLostException>(() => handle.RenewAsync());
        failing = false;

        var next = await env.Another().Locks.TryAcquireAsync("n");
        Assert.NotNull(next);
        Assert.Equal(2, next.FencingToken);
        await handle.DisposeAsync();
        Assert.Null(await env.Locks.TryAcquireAsync("n"));
        await next.DisposeAsync();
        Assert.Equal(3, (await env.Locks.TryAcquireAsync("n"))!.FencingToken);
    }

    [Fact]
    public async Task Takeover_is_noticed_on_the_next_renewal()
    {
        env.TrackFlow();
        var handle = (await env.Locks.TryAcquireAsync("n"))!;
        var row = LockRows(env).Single();
        await env.Tables.ExecuteAsync("sentinellocks", [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey,
            new Dictionary<string, object> { ["Holder"] = "other", ["Token"] = 9L, ["ExpiresAt"] = env.Time.GetUtcNow() + Lease }, ETag.All)]);
        await AdvanceAsync(env, Lease / 2);
        Assert.True(handle.Lost.IsCancellationRequested, "lost on takeover");
        await handle.DisposeAsync();
        Assert.Equal("other", LockRows(env).Single().Columns["Holder"]);
        await Assert.ThrowsAsync<LockLostException>(() => handle.RenewAsync());
    }

    [Fact]
    public async Task Acquire_waits_about_every_second()
    {
        env.TrackFlow();
        var held = (await env.Locks.TryAcquireAsync("n"))!;
        var other = env.Another();
        env.Faults.Reset();
        var waiting = other.Locks.AcquireAsync("n", TimeSpan.FromSeconds(10));

        // At rest the waiting instance has tried and waits for its next try on the clock: every second gives exactly one more.
        await env.SettleAsync();
        Assert.Equal(1, Tries(env));
        for (var i = 0; i < 3; i++)
        {
            env.Time.Advance(TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1));
            await env.SettleAsync();
            Assert.Equal(i + 1, Tries(env));
            env.Time.Advance(TimeSpan.FromTicks(1));
            await env.SettleAsync();
            Assert.Equal(i + 2, Tries(env));
        }

        await held.DisposeAsync();
        await env.SettleAsync();
        env.Time.Advance(TimeSpan.FromSeconds(1));
        var handle = await waiting;
        Assert.Equal(2, handle.FencingToken);

        // A wait of 2.5 seconds: tries at once, after 1, 2 and 2.5 seconds, then it gives up.
        env.Faults.Reset();
        var timeout = other.Another().Locks.AcquireAsync("n", TimeSpan.FromSeconds(2.5));
        await env.SettleAsync();
        foreach (var (seconds, tries) in new[] { (1.0, 2), (1.0, 3), (0.4, 3) })
        {
            env.Time.Advance(TimeSpan.FromSeconds(seconds));
            await env.SettleAsync();
            Assert.Equal(tries, Tries(env));
            Assert.False(timeout.IsCompleted);
        }

        env.Time.Advance(TimeSpan.FromSeconds(0.1));
        Assert.Equal("n", (await Assert.ThrowsAsync<LockUnavailableException>(() => timeout)).Name);
        Assert.Equal(4, Tries(env));
        env.Faults.Reset();
        await Assert.ThrowsAsync<LockUnavailableException>(() => other.Locks.AcquireAsync("n", TimeSpan.Zero));
        Assert.Single(env.Faults.Calls);

        // Cancelled while it waits for its next try.
        using var source = new CancellationTokenSource();
        var cancelled = other.Locks.AcquireAsync("n", TimeSpan.FromMinutes(1), source.Token);
        await env.SettleAsync();
        Assert.False(cancelled.IsCompleted);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        await handle.DisposeAsync();
    }

    [Fact]
    public async Task Run_exclusive()
    {
        env.TrackFlow();
        var ran = 0;
        Assert.True(await env.Locks.RunExclusiveAsync("n", async (handle, token) =>
        {
            ran++;
            Assert.Null(await env.Locks.TryAcquireAsync("n"));
            Assert.False(await env.Locks.RunExclusiveAsync("n", (_, _) => Task.FromResult(ran++)));
            Assert.Equal(1, handle.FencingToken);
        }));
        Assert.Equal(1, ran);
        await Assert.ThrowsAsync<InvalidTimeZoneException>(() => env.Locks.RunExclusiveAsync("n", (_, _) => throw new InvalidTimeZoneException()));
        await using (var free = await env.Locks.TryAcquireAsync("n"))
            Assert.Equal(3, free!.FencingToken);

        // The work's token follows the lock.
        var lost = false;
        Assert.True(await env.Locks.RunExclusiveAsync("n", async (handle, token) =>
        {
            var row = LockRows(env).Single();
            await env.Tables.ExecuteAsync("sentinellocks", [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey,
                new Dictionary<string, object> { ["Token"] = 99L }, ETag.All)]);
            await AdvanceAsync(env, Lease / 2);
            Assert.True(token.IsCancellationRequested, "work cancelled when lost");
            lost = true;
        }));
        Assert.True(lost);

        using var source = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Locks.RunExclusiveAsync("m", async (_, token) =>
        {
            source.Cancel();
            await Task.Delay(Timeout.Infinite, token);
        }, cancellationToken: source.Token));
        Assert.NotNull(await env.Locks.TryAcquireAsync("m"));
    }

    [Fact]
    public async Task Run_once()
    {
        env.TrackFlow();
        var runs = 0;
        Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync("backfill", _ => Task.FromResult(runs++)));
        env.Faults.Reset();
        Assert.Equal(OnceResult.AlreadyDone, await env.Another().Locks.RunOnceAsync("backfill", _ => Task.FromResult(runs++)));
        Assert.Equal(["Get"], env.Faults.Calls.Select(c => c.Method));
        Assert.Equal(1, runs);

        // Ids and names are separate.
        await using (var named = await env.Locks.TryAcquireAsync("backfill"))
            Assert.NotNull(named);

        // A failure leaves it unmarked and released.
        await Assert.ThrowsAsync<FormatException>(() => env.Locks.RunOnceAsync("x", _ => throw new FormatException()));
        Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync("x", _ => Task.CompletedTask, TimeSpan.Zero));

        // Busy while another runs it, done when it finishes during the wait.
        var gate = new TaskCompletionSource();
        var running = env.Locks.RunOnceAsync("y", _ => gate.Task);
        await env.SettleAsync();
        Assert.Contains(LockRows(env), r => r.RowKey == "lock" && r.Columns.ContainsKey("Holder") && r.PartitionKey.EndsWith(",y"));
        Assert.Equal(OnceResult.Busy, await env.Another().Locks.RunOnceAsync("y", _ => Task.FromResult(runs++), TimeSpan.Zero));
        var waiting = env.Another().Locks.RunOnceAsync("y", _ => Task.FromResult(runs++), TimeSpan.FromSeconds(5));

        // At rest the second instance has found the lock held and waits a second on the clock for its next try.
        await env.SettleAsync();
        Assert.False(waiting.IsCompleted);
        gate.SetResult();
        Assert.Equal(OnceResult.Ran, await running);
        env.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(OnceResult.AlreadyDone, await waiting);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task Run_once_never_marks_after_losing_the_lock()
    {
        env.TrackFlow();
        var exception = await Assert.ThrowsAsync<LockLostException>(() => env.Locks.RunOnceAsync("z", async token =>
        {
            var row = LockRows(env).Single(r => r.RowKey == "lock");
            await env.Tables.ExecuteAsync("sentinellocks", [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey,
                new Dictionary<string, object> { ["Holder"] = "thief", ["Token"] = 5L, ["ExpiresAt"] = env.Time.GetUtcNow().AddDays(1) }, ETag.All)]);
        }));
        Assert.Equal("z", exception.Name);
        Assert.DoesNotContain(LockRows(env), r => r.RowKey == "done");
        Assert.Equal("thief", LockRows(env).Single().Columns["Holder"]);

        // Expired during the work without renewal, but nobody took over: the conditional write decides (L-10).
        var tokenLost = false;
        env.Faults.Before = call => call is { Method: "Execute" } && call.Operations is [{ Kind: RowOperationKind.Replace }] ? throw new IOException("down") : Task.CompletedTask;
        Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync("w", async token =>
        {
            await AdvanceAsync(env, Lease + TimeSpan.FromSeconds(5));
            Assert.True(token.IsCancellationRequested, "token follows the lease");
            tokenLost = true;
        }));
        env.Faults.Before = null;
        Assert.True(tokenLost);
        Assert.Contains(LockRows(env), r => r.RowKey == "done" && r.PartitionKey.EndsWith(",w"));
        Assert.DoesNotContain(LockRows(env), r => r.PartitionKey.EndsWith(",w") && r.Columns.ContainsKey("Holder") && r.RowKey == "lock");
    }

    public enum Fault
    {
        Fail,
        LoseAnswer,
    }

    public static TheoryData<string, Fault> FaultCases()
    {
        var data = new TheoryData<string, Fault>();
        foreach (var scenario in new[] { "try", "free", "taken", "expired", "once", "exclusive" })
        {
            foreach (var fault in Enum.GetValues<Fault>())
                data.Add(scenario, fault);
        }

        return data;
    }

    /// <summary>L-11 and B-8 at every call: the outcome matches the table, and at most one holds the lock.</summary>
    [Theory]
    [MemberData(nameof(FaultCases))]
    public async Task Fault_at_every_call(string scenario, Fault fault)
    {
        for (var number = 0; ; number++)
        {
            var env = new Env(_ => { });
            env.TrackFlow();
            if (scenario is "free" or "taken" or "expired")
                await (await env.Locks.TryAcquireAsync("n"))!.DisposeAsync();
            ILockHandle? blocker = scenario is "taken" or "expired" ? await env.Another().Locks.TryAcquireAsync("n") : null;
            if (scenario == "expired")
            {
                env.Faults.Before = call => call.Method == "Execute" ? throw new IOException("down") : Task.CompletedTask;
                await AdvanceAsync(env, Lease + TimeSpan.FromSeconds(5));
                Assert.True(blocker!.Lost.IsCancellationRequested);
            }

            env.Faults.Reset();
            var hit = false;
            env.Faults.Before = call => call.Number == number && fault == Fault.Fail && (hit = true) ? throw new IOException("before") : Task.CompletedTask;
            env.Faults.After = call => call.Number == number && fault == Fault.LoseAnswer && (hit = true) ? throw new IOException("after") : Task.CompletedTask;

            var runs = 0;
            object? result = null;
            Exception? exception = null;
            try
            {
                result = scenario switch
                {
                    "once" => await env.Locks.RunOnceAsync("n", _ => Task.FromResult(++runs), TimeSpan.Zero),
                    "exclusive" => await env.Locks.RunExclusiveAsync("n", (_, _) => Task.FromResult(++runs)),
                    _ => await env.Locks.TryAcquireAsync("n"),
                };
            }
            catch (Exception caught)
            {
                exception = caught;
            }

            var calls = string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Detail}"));
            env.Faults.Reset();
            if (!hit)
            {
                Assert.Null(exception);
                return;
            }

            try
            {
                if (exception is not null)
                    Assert.IsType<IOException>(exception);
                var row = LockRows(env).SingleOrDefault(r => r.RowKey == "lock");
                var holder = row?.Columns.GetValueOrDefault("Holder") as string;
                switch (scenario)
                {
                    case "taken":
                        Assert.Null(result);
                        break;
                    case "once":
                        var done = LockRows(env).Any(r => r.RowKey == "done");
                        Assert.InRange(runs, 0, 1);
                        if (result is OnceResult.Ran)
                            Assert.True(done);
                        env.Time.Advance(Lease + TimeSpan.FromSeconds(1));
                        Assert.Equal(done ? OnceResult.AlreadyDone : OnceResult.Ran, await env.Another().Locks.RunOnceAsync("n", _ => Task.CompletedTask, TimeSpan.Zero));
                        break;
                    case "exclusive":
                        Assert.InRange(runs, 0, 1);
                        if (result is true)
                            Assert.Equal(1, runs);
                        break;
                    default:
                        if (result is ILockHandle handle)
                        {
                            Assert.NotNull(holder);
                            Assert.Null(await env.Another().Locks.TryAcquireAsync("n"));
                            Assert.Equal(scenario switch { "try" => 1, "free" => 2, _ => 3 }, handle.FencingToken);
                            await handle.DisposeAsync();
                        }

                        break;
                }

                // Whatever happened, the lock is free after at most one lease, and tokens keep growing.
                if (scenario == "once")
                    continue;
                if (blocker is not null)
                    await blocker.DisposeAsync();
                env.Time.Advance(Lease + TimeSpan.FromSeconds(1));
                var next = await env.Another().Locks.TryAcquireAsync("n");
                Assert.NotNull(next);
                Assert.True(next.FencingToken > (row is null ? 0 : (long)row.Columns["Token"]));
                await next.DisposeAsync();
            }
            catch (Exception problem)
            {
                throw new InvalidOperationException($"{scenario}, {fault} at {number}: {exception?.Message} {problem.Message}\n{calls}", problem);
            }
        }
    }

    [Fact]
    public async Task Exactly_one_of_many_instances_wins()
    {
        env.TrackFlow();
        for (var round = 0; round < 5; round++)
        {
            var handles = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Locks.TryAcquireAsync("race")));
            var winner = Assert.Single(handles, h => h is not null);
            Assert.Equal(round + 1, winner!.FencingToken);
            await winner.DisposeAsync();
        }

        // Expired: of several takers exactly one succeeds.
        var stale = (await env.Locks.TryAcquireAsync("stale"))!;
        env.Faults.Before = call => call.Method == "Execute" ? throw new IOException("down") : Task.CompletedTask;
        await AdvanceAsync(env, Lease + TimeSpan.FromSeconds(5));
        env.Faults.Before = null;
        var takers = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Locks.TryAcquireAsync("stale")));
        Assert.Equal(2, Assert.Single(takers, h => h is not null)!.FencingToken);
        await stale.DisposeAsync();
    }
}
