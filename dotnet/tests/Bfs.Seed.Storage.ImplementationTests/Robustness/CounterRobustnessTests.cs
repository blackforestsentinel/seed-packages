namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>
/// SPEC C under concurrency and faults together: several instances add to the same counters while calls fail before or
/// after they took effect, and every caller repeats a failed call with its operation id (C-6).
/// </summary>
[Trait("Category", "Robustness")]
public sealed class CounterRobustnessTests
{
    private const string Table = "sentinelcounters";
    private const int Callers = 4;
    private const int CallsEach = 3;

    private static long Stored(Env env, string scope) =>
        env.Tables.Rows(Table).Where(r => r.RowKey == "c," + scope).Select(r => (long)r.Columns["Value"]).SingleOrDefault();

    private static int OperationIds(Env env, string scope) => env.Tables.Rows(Table).Count(r => r.RowKey.StartsWith("o," + scope + ",", StringComparison.Ordinal));

    private static void InjectFaults(Env env, Random random, int percent, List<string> log)
    {
        env.Faults.Before = call =>
        {
            if (random.Next(100) >= percent)
                return Task.CompletedTask;
            log.Add($"{Sim.Actor}: fails before {call.Method} {call.Detail}");
            return Task.FromException(new LostException("before"));
        };
        env.Faults.After = call =>
        {
            if (random.Next(100) >= percent)
                return Task.CompletedTask;
            log.Add($"{Sim.Actor}: answer lost of {call.Method} {call.Detail}");
            return Task.FromException(new LostException("after"));
        };
    }

    /// <summary>Repeats a call whose outcome is unknown, as C-6 allows with an operation id.</summary>
    private static async Task<T> RepeatAsync<T>(Func<Task<T>> call)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (LostException) when (attempt < 200)
            {
            }
        }
    }

    [Fact]
    [Trait("Rule", "C-3")]
    [Trait("Rule", "C-6")]
    public void Adds_repeated_with_their_operation_id_count_exactly_once_under_concurrency_and_faults() => Sim.RunSeeds(Sim.Schedules(200), async (sim, seed) =>
    {
        var random = sim.Random;
        var env = new Env(_ => { });
        var log = new List<string>();
        var key = new CounterKey("requests", "s");
        const long Limit = 12;
        long plain = 0, accepted = 0;
        var recorded = new List<string>();
        var limited = random.Next(2) == 0;
        InjectFaults(env, random, random.Next(3) * 10, log);
        var check = env.Faults.After!;
        env.Faults.After = call =>
        {
            // C-3: at no moment above the limit.
            if (limited && Stored(env, "s") > Limit)
                throw new InvalidOperationException($"C-3: the counter is at {Stored(env, "s")}, above the limit of {Limit}");
            return check(call);
        };

        var callers = Enumerable.Range(1, Callers).Select(caller => sim.Start(caller, async () =>
        {
            var counters = env.Another().Counters;
            for (var number = 0; number < CallsEach; number++)
            {
                var amount = random.Next(1, 5);
                var id = $"{caller}/{number}";
                if (limited)
                {
                    var result = await RepeatAsync(() => counters.TryAddAsync(key, amount, Limit, id));
                    log.Add($"{caller}: limited add {id} of {amount}: {(result.Accepted ? "accepted" : "refused")} at {result.Value}");
                    Assert.InRange(result.Value, result.Accepted ? amount : 0, Limit);
                    accepted += result.Accepted ? amount : 0;
                    if (result.Accepted)
                        recorded.Add(id);
                }
                else
                {
                    var value = await RepeatAsync(() => counters.AddAsync(key, amount, operationId: id));
                    log.Add($"{caller}: add {id} of {amount}: {value}");
                    Assert.True(value >= amount, $"C-6: the value {value} reported for the add of {amount}");
                    plain += amount;
                    recorded.Add(id);
                }
            }
        })).ToList();

        try
        {
            await Task.WhenAll(callers);
            env.Faults.Reset();
            var value = await env.Counters.GetAsync(key);
            Assert.Equal(limited ? accepted : plain, value);
            if (limited)
                Assert.InRange(value, 0, Limit);

            // C-6: every repetition, also much later, changes nothing.
            foreach (var id in recorded)
                Assert.Equal(value, await env.Counters.AddAsync(key, 3, operationId: id));
            Assert.Equal(value, Stored(env, "s"));
            Assert.Equal(recorded.Count, OperationIds(env, "s"));
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"{(limited ? "limited" : "plain")} adds: {problem.Message}\n{string.Join('\n', log)}", problem);
        }
    });

    [Fact]
    [Trait("Rule", "C-7")]
    public void TryAddAll_of_concurrent_callers_is_all_or_nothing_for_every_caller() => Sim.RunSeeds(Sim.Schedules(200), async (sim, seed) =>
    {
        var random = sim.Random;
        var env = new Env(_ => { });
        var log = new List<string>();
        CounterLimit[] limits = [new(new CounterKey("tokens", "user"), 9), new(new CounterKey("tokens", "team"), 14), new(new CounterKey("tokens", "all"), 11)];
        var withIds = random.Next(2) == 0;
        long accepted = 0;
        env.Faults.After = _ =>
        {
            foreach (var limit in limits)
            {
                if (Stored(env, limit.Key.Scope) > limit.Limit)
                    throw new InvalidOperationException($"C-3: {limit.Key.Scope} is at {Stored(env, limit.Key.Scope)}, above the limit of {limit.Limit}");
            }

            return Task.CompletedTask;
        };

        var callers = Enumerable.Range(1, Callers).Select(caller => sim.Start(caller, async () =>
        {
            var counters = env.Another().Counters;
            for (var number = 0; number < CallsEach; number++)
            {
                var amount = random.Next(1, 5);
                var result = await counters.TryAddAllAsync(limits, amount, withIds ? $"{caller}/{number}" : null);
                log.Add($"{caller}: {amount}: {(result.Accepted ? "accepted" : $"refused by {limits[result.Results.Count - 1].Key.Scope}")}");
                Assert.Equal(result.Accepted ? limits.Length : result.Results.Count(r => r.Accepted) + 1, result.Results.Count);
                accepted += result.Accepted ? amount : 0;
            }
        })).ToList();

        try
        {
            await Task.WhenAll(callers);
            env.Faults.Reset();

            // C-7: a refused call has given back what it had added, so every counter holds exactly the accepted amounts.
            foreach (var limit in limits)
                Assert.Equal(accepted, await env.Counters.GetAsync(limit.Key));
            Assert.InRange(accepted, 0, 9);

            // Giving back removed the ids of refused calls; those of accepted ones stay, one per counter.
            if (withIds)
                Assert.All(limits, l => Assert.Equal(log.Count(line => line.EndsWith("accepted", StringComparison.Ordinal)), OperationIds(env, l.Key.Scope)));
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"{(withIds ? "with" : "without")} operation ids: {problem.Message}\n{string.Join('\n', log)}", problem);
        }
    });

    [Fact]
    [Trait("Rule", "C-6")]
    [Trait("Rule", "C-7")]
    public void TryAddAll_repeated_after_faults_never_exceeds_a_limit_and_never_loses_an_accepted_call() => Sim.RunSeeds(Sim.Schedules(200), async (sim, seed) =>
    {
        var random = sim.Random;
        var env = new Env(_ => { });
        var log = new List<string>();
        CounterLimit[] limits = [new(new CounterKey("tokens", "user"), 9), new(new CounterKey("tokens", "team"), 14)];
        long accepted = 0, attempted = 0;
        InjectFaults(env, random, 10 + random.Next(2) * 10, log);
        var fault = env.Faults.After!;
        env.Faults.After = call =>
        {
            foreach (var limit in limits)
            {
                if (Stored(env, limit.Key.Scope) > limit.Limit)
                    throw new InvalidOperationException($"C-3: {limit.Key.Scope} is at {Stored(env, limit.Key.Scope)}, above the limit of {limit.Limit}");
            }

            return fault(call);
        };

        var callers = Enumerable.Range(1, Callers).Select(caller => sim.Start(caller, async () =>
        {
            var counters = env.Another().Counters;
            for (var number = 0; number < CallsEach; number++)
            {
                var amount = random.Next(1, 5);
                attempted += amount;
                var result = await RepeatAsync(() => counters.TryAddAllAsync(limits, amount, $"{caller}/{number}"));
                log.Add($"{caller}: {caller}/{number} of {amount}: {(result.Accepted ? "accepted" : "refused")}");
                accepted += result.Accepted ? amount : 0;
            }
        })).ToList();

        try
        {
            await Task.WhenAll(callers);
            env.Faults.Reset();
            foreach (var limit in limits)
            {
                // Giving back is best effort (C-7), so a counter may hold more than was accepted, but never less and never above its limit.
                var value = await env.Counters.GetAsync(limit.Key);
                Assert.InRange(value, accepted, Math.Min(limit.Limit, attempted));
            }

            // C-7: repeating an accepted call accepts again without adding.
            var before = limits.Select(l => Stored(env, l.Key.Scope)).ToList();
            foreach (var line in log.Where(l => l.EndsWith("accepted", StringComparison.Ordinal)))
            {
                var id = line.Split(' ')[1];
                Assert.True((await env.Counters.TryAddAllAsync(limits, 1, id)).Accepted, $"repetition of {id}");
            }

            Assert.Equal(before, limits.Select(l => Stored(env, l.Key.Scope)).ToList());
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"{problem.Message}\n{string.Join('\n', log)}", problem);
        }
    });
}
