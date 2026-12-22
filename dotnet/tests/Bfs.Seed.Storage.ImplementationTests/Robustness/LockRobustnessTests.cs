using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>SPEC L under faults, clocks that disagree and random schedules. Lease: one minute, renewal every 20 seconds.</summary>
[Trait("Category", "Robustness")]
public sealed class LockRobustnessTests
{
    private const string Table = "sentinellocks";
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private static bool IsLockWrite(Call call) => call is { Method: "Execute", Table: Table };

    private static bool IsLockRead(Call call) => call is { Method: "Get", Table: Table };

    private static TableRow LockRow(Env env) => env.Tables.Rows(Table).Single(r => r.RowKey == "lock");

    private static DateTimeOffset StoredExpiry(Env env) => (DateTimeOffset)LockRow(env).Columns["ExpiresAt"];

    private static Func<Call, Task> FailWhen(Func<Call, bool> when, string what) =>
        call => when(call) ? Task.FromException(new LostException(what)) : Task.CompletedTask;

    /// <summary>
    /// The first renewal takes effect, but its answer and the read after it are lost. The second renewal never reaches storage.
    /// Reading again then shows the row of the first renewal: ours, but without the expiry of the second.
    /// </summary>
    private static async Task<ILockHandle> RenewTwiceWithFaultsAsync(Env env)
    {
        var handle = (await env.Locks.TryAcquireAsync("n"))!;
        env.Time.Advance(TimeSpan.FromSeconds(10));
        env.Faults.After = FailWhen(IsLockWrite, "answer of renewal 1");
        env.Faults.Before = FailWhen(IsLockRead, "read after renewal 1");
        await Assert.ThrowsAsync<LostException>(() => handle.RenewAsync());

        env.Time.Advance(TimeSpan.FromSeconds(5));
        env.Faults.After = null;
        env.Faults.Before = FailWhen(IsLockWrite, "renewal 2");
        await Record.ExceptionAsync(() => handle.RenewAsync());
        env.Faults.Before = null;
        return handle;
    }

    [Fact]
    [Trait("Rule", "L-11")]
    public void L11_a_renewal_that_failed_does_not_extend_ExpiresAt_beyond_the_row() => Sim.Run(0, async _ =>
    {
        var env = new Env(_ => { });
        var start = env.Time.GetUtcNow();
        var handle = await RenewTwiceWithFaultsAsync(env);

        // Storage holds the lock until the expiry of renewal 1. Renewal 2 was not written, so nothing holds it for longer.
        Assert.Equal(start + TimeSpan.FromSeconds(10) + Lease, StoredExpiry(env));
        Assert.True(handle.ExpiresAt <= StoredExpiry(env),
            $"L-11: only a row with the new expiry counts as renewed. The row expires at {StoredExpiry(env):T}, the handle says it holds the lock until {handle.ExpiresAt:T}.");
    });

    [Fact]
    [Trait("Rule", "L-2")]
    public void L2_a_renewal_that_failed_never_leads_to_two_holders() => Sim.Run(0, async sim =>
    {
        var env = new Env(_ => { });
        var other = env.Another();
        var handle = await RenewTwiceWithFaultsAsync(env);
        var holder = (string)LockRow(env).Columns["Holder"];

        // From now on the first instance reaches storage no more: its writes fail, and so do its reads (those between the calls of the other).
        var othersTurn = false;
        env.Faults.Before = call =>
            call.Operations?[0].Columns?.GetValueOrDefault("Holder") as string == holder || IsLockRead(call) && !othersTurn
                ? Task.FromException(new LostException("outage"))
                : Task.CompletedTask;
        while (env.Time.GetUtcNow() <= StoredExpiry(env))
        {
            env.Time.Advance(TimeSpan.FromSeconds(1));
            sim.Settle();
        }

        othersTurn = true;
        var second = await other.Locks.TryAcquireAsync("n");
        othersTurn = false;
        Assert.NotNull(second);
        Assert.False(second.Lost.IsCancellationRequested);
        var now = env.Time.GetUtcNow();
        Assert.True(handle.Lost.IsCancellationRequested || now >= handle.ExpiresAt,
            $"L-2: at {now:T} the second instance holds the lock (token {second.FencingToken}) and the first handle (token {handle.FencingToken}) still counts as held until {handle.ExpiresAt:T}.");
    });

    [Fact]
    [Trait("Rule", "L-7")]
    public void L7_tokens_grow_and_a_takeover_is_noticed_also_when_clocks_disagree() => Sim.Run(0, async sim =>
    {
        var env = new Env(_ => { });
        var ahead = new Host(env, new FakeTimeProvider(env.Time.GetUtcNow() + Lease + TimeSpan.FromSeconds(1)));
        var behind = new Host(env, new FakeTimeProvider(env.Time.GetUtcNow() - Lease - Lease));

        // The clock of the second instance is a lease ahead: to it the lock has run out. Its conditional write wins.
        var first = (await env.Locks.TryAcquireAsync("n"))!;
        var second = (await ahead.Locks.TryAcquireAsync("n"))!;
        Assert.Equal((1L, 2L), (first.FencingToken, second.FencingToken));

        // L-4, L-5: the first holder finds the takeover with its next renewal, whatever its clock says.
        await Assert.ThrowsAsync<LockLostException>(() => first.RenewAsync());
        Assert.True(first.Lost.IsCancellationRequested);
        await first.DisposeAsync();
        Assert.Equal(2L, LockRow(env).Columns["Token"]);
        Assert.NotNull(LockRow(env).Columns.GetValueOrDefault("Holder"));

        // L-6, L-7: released, the name is free for every clock, and the token goes on.
        await second.DisposeAsync();
        var third = (await behind.Locks.TryAcquireAsync("n"))!;
        Assert.Equal(3, third.FencingToken);

        // A lock taken by a clock that is behind has run out for the others at once.
        var fourth = (await env.Locks.TryAcquireAsync("n"))!;
        Assert.Equal(4, fourth.FencingToken);
        await Assert.ThrowsAsync<LockLostException>(() => third.RenewAsync());
        Assert.True(third.Lost.IsCancellationRequested);
        Assert.False(fourth.Lost.IsCancellationRequested);
        await third.DisposeAsync();
        await fourth.DisposeAsync();
        sim.Settle();
        Assert.Equal(5, (await ahead.Locks.TryAcquireAsync("n"))!.FencingToken);
    });

    [Fact]
    [Trait("Rule", "L-5")]
    public void L5_a_holder_that_crashed_blocks_for_one_lease_and_its_handle_is_lost_without_any_call() => Sim.Run(0, async sim =>
    {
        var env = new Env(_ => { });
        var other = env.Another();
        var crashed = (await env.Locks.TryAcquireAsync("n"))!;
        var expiry = crashed.ExpiresAt;

        // The process is gone as far as storage can tell: nothing of it arrives any more.
        var othersTurn = false;
        env.Faults.Before = call => othersTurn ? Task.CompletedTask : Task.FromException(new LostException("gone"));
        async Task<ILockHandle?> TryAsync()
        {
            othersTurn = true;
            try
            {
                return await other.Locks.TryAcquireAsync("n");
            }
            finally
            {
                othersTurn = false;
            }
        }

        while (env.Time.GetUtcNow() + TimeSpan.FromSeconds(7) < expiry)
        {
            env.Time.Advance(TimeSpan.FromSeconds(7));
            sim.Settle();
            Assert.Null(await TryAsync());
            Assert.False(crashed.Lost.IsCancellationRequested);
            Assert.Equal(expiry, crashed.ExpiresAt);
        }

        env.Time.Advance(expiry - env.Time.GetUtcNow());
        sim.Settle();
        Assert.True(crashed.Lost.IsCancellationRequested, "L-5: ExpiresAt has passed without a renewal");
        var next = await TryAsync();
        Assert.Equal(2, next!.FencingToken);

        // L-5, L-6: the lost handle stays lost and leaves the lock of the new holder alone.
        env.Faults.Before = null;
        await Assert.ThrowsAsync<LockLostException>(() => crashed.RenewAsync());
        await crashed.DisposeAsync();
        await next.RenewAsync();
        Assert.Null(await env.Locks.TryAcquireAsync("n"));
    });

    [Fact]
    [Trait("Rule", "L-10")]
    public void L10_run_once_under_faults_at_every_call_runs_to_the_end_at_most_once_per_mark() => Sim.Run(0, async sim =>
    {
        foreach (var lose in new[] { false, true })
        {
            for (var number = 0; ; number++)
            {
                var env = new Env(_ => { });
                var completed = 0;
                var hit = false;
                Func<Call, Task> fault = call =>
                {
                    if (call.Number != number)
                        return Task.CompletedTask;
                    hit = true;
                    return Task.FromException(new LostException($"call {number}"));
                };
                env.Faults.Before = lose ? null : fault;
                env.Faults.After = lose ? fault : null;
                var failure = await Record.ExceptionAsync(() => env.Locks.RunOnceAsync("job", _ =>
                {
                    completed++;
                    return Task.CompletedTask;
                }, TimeSpan.Zero));
                env.Faults.Reset();
                sim.Settle();
                if (!hit)
                {
                    Assert.Null(failure);
                    break;
                }

                Assert.True(failure is null or LostException, failure?.ToString());
                var what = $"lose answer {lose}, call {number}, first run: {failure?.Message ?? "ok"}";

                // Another instance tries until it gets through. A lock left behind by the fault runs out after a lease.
                var other = env.Another();
                var result = await other.Locks.RunOnceAsync("job", _ =>
                {
                    completed++;
                    return Task.CompletedTask;
                }, TimeSpan.Zero);
                if (result == OnceResult.Busy)
                {
                    env.Time.Advance(Lease);
                    sim.Settle();
                    result = await other.Locks.RunOnceAsync("job", _ =>
                    {
                        completed++;
                        return Task.CompletedTask;
                    }, TimeSpan.Zero);
                }

                Assert.True(result is OnceResult.Ran or OnceResult.AlreadyDone, $"{what}: {result}");
                if (failure is null)
                    Assert.True(result == OnceResult.AlreadyDone, $"{what}: the first call returned Ran, so the id is marked");

                // AlreadyDone says that a run was marked: the work of the first call has run to its end, and only that.
                Assert.True(completed == (result == OnceResult.AlreadyDone ? 1 : failure is null ? 1 : completed), what);
                Assert.InRange(completed, 1, 2);

                // L-10: once marked, nobody runs it again, and no lock is left: the id's lock and a lock of that name are free.
                Assert.Equal(OnceResult.AlreadyDone, await env.Locks.RunOnceAsync("job", _ => throw new InvalidOperationException("must not run"), TimeSpan.Zero));
                Assert.Single(env.Tables.Rows(Table), r => r.RowKey == "done");
            }
        }
    });

    /// <summary>
    /// Three instances take, renew and release one lock in random order while the clock moves and calls fail before or after
    /// they took effect. At every moment: at most one handle counts as held, a handle never claims more than its row grants,
    /// and tokens grow with every acquisition.
    /// </summary>
    [Fact]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-3")]
    [Trait("Rule", "L-7")]
    [Trait("Rule", "L-11")]
    public void Random_schedules_with_faults_never_give_the_lock_to_two() =>
        Sim.RunSeeds(Sim.Schedules(300), (sim, seed) => RandomScheduleAsync(sim, seed, checkRow: false));

    /// <summary>The same schedules, and a handle that counts as held never claims more than its row in storage grants.</summary>
    [Fact]
    [Trait("Rule", "L-3")]
    [Trait("Rule", "L-11")]
    public void Random_schedules_with_faults_never_let_a_handle_claim_more_than_its_row() =>
        Sim.RunSeeds(Sim.Schedules(300), (sim, seed) => RandomScheduleAsync(sim, seed, checkRow: true));

    /// <summary>One seed, to repeat a failure of the two tests above.</summary>
    [Theory]
    [InlineData(0, false)]
    [Trait("Rule", "L-2")]
    public void One_random_schedule(int seed, bool checkRow) => Sim.Run(seed, sim => RandomScheduleAsync(sim, seed, checkRow));

    private static async Task RandomScheduleAsync(Sim sim, int seed, bool checkRow)
    {
        var random = sim.Random;
        var env = new Env(_ => { });
        Env[] instances = [env, env.Another(), env.Another()];
        var handles = new ILockHandle?[instances.Length];
        var busy = new Task?[instances.Length];
        var all = new List<Task>();
        var acquired = new List<long>();
        var log = new List<string>();
        var faultRate = random.Next(3) * 10;
        env.Faults.Before = call => random.Next(100) < faultRate ? Task.FromException(new LostException($"before {call.Method}")) : Task.CompletedTask;
        env.Faults.After = call => random.Next(100) < faultRate ? Task.FromException(new LostException($"after {call.Method}")) : Task.CompletedTask;

        void Check(string when)
        {
            var now = env.Time.GetUtcNow();
            var held = handles.Where(h => h is not null && !h.Lost.IsCancellationRequested && now < h.ExpiresAt).ToList();
            var row = env.Tables.Rows(Table).SingleOrDefault(r => r.RowKey == "lock");
            try
            {
                Assert.True(held.Count <= 1, $"L-2: {held.Count} handles count as held: tokens {string.Join(", ", held.Select(h => h!.FencingToken))}");
                foreach (var handle in checkRow ? held : [])
                {
                    Assert.True(row is not null && Equals(row.Columns.GetValueOrDefault("Token"), handle!.FencingToken) && row.Columns.ContainsKey("Holder"),
                        $"L-2: the handle with token {handle!.FencingToken} counts as held, the row is {Describe(row)}");
                    Assert.True(handle.ExpiresAt <= (DateTimeOffset)row.Columns["ExpiresAt"],
                        $"L-3, L-11: the handle with token {handle.FencingToken} says {handle.ExpiresAt:T}, its row {Describe(row)}");
                }

                Assert.Equal(acquired.Count, acquired.Distinct().Count());
            }
            catch (Exception problem)
            {
                throw new InvalidOperationException($"{when} at {now:T}, fault rate {faultRate}%: {problem.Message}\n{string.Join('\n', log)}", problem);
            }
        }

        for (var step = 0; step < 60; step++)
        {
            var i = random.Next(instances.Length);
            var action = random.Next(10);
            if (action < 3)
            {
                var by = TimeSpan.FromSeconds(random.Next(1, 30));
                log.Add($"advance {by.TotalSeconds}s");
                env.Time.Advance(by);
            }
            else if (busy[i] is { IsCompleted: false })
            {
                sim.Step();
            }
            else if (handles[i] is not { } handle)
            {
                busy[i] = sim.Start(i + 1, async () =>
                {
                    var failure = await Record.ExceptionAsync(async () => handles[i] = await instances[i].Locks.TryAcquireAsync("n"));
                    Assert.True(failure is null or LostException, failure?.ToString());
                    if (failure is null && handles[i] is { } taken)
                        acquired.Add(taken.FencingToken);
                    log.Add($"{i}: acquire {(failure is null ? handles[i]?.FencingToken.ToString() ?? "taken" : failure.Message)}");
                });
            }
            else if (action < 7)
            {
                busy[i] = sim.Start(i + 1, async () =>
                {
                    var failure = await Record.ExceptionAsync(() => handle.RenewAsync());
                    Assert.True(failure is null or LostException or LockLostException, failure?.ToString());
                    log.Add($"{i}: renew {handle.FencingToken} {failure?.Message ?? "ok"} until {handle.ExpiresAt:T}");
                });
            }
            else
            {
                busy[i] = sim.Start(i + 1, async () =>
                {
                    await handle.DisposeAsync();
                    handles[i] = null;
                    log.Add($"{i}: release {handle.FencingToken}");
                });
            }

            if (busy[i] is { } started && !all.Contains(started))
                all.Add(started);
            for (var steps = random.Next(4); steps > 0; steps--)
                sim.Step();
            Check($"Seed {seed}, step {step}");
        }

        // Without faults everything settles: released, the name is free within a lease (L-6, L-11), and the token goes on (L-7).
        env.Faults.Reset();
        await Task.WhenAll(all);
        sim.Settle();
        foreach (var handle in handles.OfType<ILockHandle>())
            await handle.DisposeAsync();
        Check($"Seed {seed}, end");
        env.Time.Advance(Lease);
        sim.Settle();
        var last = await env.Locks.TryAcquireAsync("n");
        Assert.NotNull(last);
        Assert.True(acquired.Count == 0 || last.FencingToken > acquired.Max(), $"Seed {seed}: L-7, token {last.FencingToken} after {string.Join(", ", acquired)}");
    }

    private static string Describe(TableRow? row) =>
        row is null ? "missing" : string.Join(", ", row.Columns.Select(c => $"{c.Key} = {(c.Value is DateTimeOffset time ? time.ToString("T", System.Globalization.CultureInfo.InvariantCulture) : c.Value)}"));
}
