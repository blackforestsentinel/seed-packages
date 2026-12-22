using Bfs.Seed.Storage.ImplementationTests.Robustness;

namespace Bfs.Seed.Storage.ImplementationTests.SequencesExpiry;

/// <summary>
/// SPEC S under concurrency and faults together, on seeded schedules (<see cref="Sim"/>): several instances draw from one
/// sequence while calls fail before or after they took effect.
/// </summary>
[Trait("Category", "Robustness")]
public sealed class SequenceRobustnessTests
{
    private const int Callers = 5;
    private const int CallsEach = 4;

    private sealed record Drawn(int Caller, string Call, long First, long Last, int Started, int Returned);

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

    /// <summary>R-2: a call that started after another returned has larger values.</summary>
    private static void CheckOrder(List<Drawn> drawn)
    {
        foreach (var earlier in drawn)
        {
            foreach (var later in drawn.Where(d => d.Started > earlier.Returned))
                Assert.True(later.First > earlier.Last, $"R-2: {later} started after {earlier} returned but has smaller values");
        }
    }

    [Fact]
    [Trait("Rule", "R-2")]
    [Trait("Rule", "R-3")]
    [Trait("Rule", "R-4")]
    [Trait("Rule", "R-5")]
    public void Calls_repeated_with_their_operation_ids_hand_out_every_value_exactly_once() => Sim.RunSeeds(Sim.Schedules(200), async (sim, seed) =>
    {
        var random = sim.Random;
        var env = new Env(_ => { });
        var log = new List<string>();
        var drawn = new List<Drawn>();
        var floors = new List<long>();
        var clock = 0;
        var withEnsure = random.Next(3) == 0;
        InjectFaults(env, random, random.Next(4) * 10, log);

        var callers = Enumerable.Range(1, Callers).Select(caller => sim.Start(caller, async () =>
        {
            var sequences = env.Another().Services.GetRequiredService<ISequences>();
            for (var number = 0; number < CallsEach; number++)
            {
                var id = $"{caller}/{number}";
                var started = ++clock;
                if (withEnsure && number == 1)
                {
                    var floor = 10L * caller;
                    var value = await RepeatAsync(() => sequences.EnsureAtLeastAsync("ids", floor));
                    log.Add($"{caller}: ensure {floor}: {value}");
                    Assert.True(value >= floor, $"R-5: EnsureAtLeastAsync({floor}) returned {value}");
                    floors.Add(floor);
                    continue;
                }

                SequenceRange range;
                if (random.Next(2) == 0)
                {
                    var value = await RepeatAsync(() => sequences.NextAsync("ids", id));
                    range = new SequenceRange(value, value);
                }
                else
                {
                    range = await RepeatAsync(() => sequences.ReserveAsync("ids", random.Next(1, 4), id));
                }

                log.Add($"{caller}: {id}: {range.First}..{range.Last}");
                drawn.Add(new Drawn(caller, id, range.First, range.Last, started, ++clock));
            }
        })).ToList();

        try
        {
            await Task.WhenAll(callers);
            env.Faults.Reset();
            var values = drawn.SelectMany(d => Enumerable.Range(0, (int)(d.Last - d.First + 1)).Select(o => d.First + o)).ToList();
            Assert.Equal(values.Count, values.Distinct().Count());
            CheckOrder(drawn);
            var final = await env.Services.GetRequiredService<ISequences>().GetAsync("ids");
            Assert.True(final >= values.DefaultIfEmpty().Max(), $"The sequence is at {final}, below a value handed out");

            // R-4: with ids repeated after every fault nothing is lost; only EnsureAtLeastAsync may skip values.
            if (!withEnsure)
                Assert.Equal(Enumerable.Range(1, (int)final).Select(v => (long)v), values.Order());
            else
                Assert.True(final >= floors.Max(), $"R-5: the sequence is at {final}, below a floor that was reached");

            // R-4: every repetition, also later, returns the same range and uses nothing.
            var sequences = env.Services.GetRequiredService<ISequences>();
            foreach (var call in drawn)
                Assert.Equal(new SequenceRange(call.First, call.Last), await sequences.ReserveAsync("ids", 9, call.Call));
            Assert.Equal(final, await sequences.GetAsync("ids"));
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"{(withEnsure ? "with" : "without")} EnsureAtLeastAsync: {problem.Message}\n{string.Join('\n', log)}", problem);
        }
    });

    [Fact]
    [Trait("Rule", "R-2")]
    [Trait("Rule", "R-4")]
    public void Without_operation_ids_a_failed_call_may_leave_a_gap_but_no_value_is_handed_out_twice() => Sim.RunSeeds(Sim.Schedules(200), async (sim, seed) =>
    {
        var random = sim.Random;
        var env = new Env(_ => { });
        var log = new List<string>();
        var drawn = new List<Drawn>();
        var clock = 0;
        var failed = 0;
        InjectFaults(env, random, 10 + random.Next(3) * 10, log);

        var callers = Enumerable.Range(1, Callers).Select(caller => sim.Start(caller, async () =>
        {
            var sequences = env.Another().Services.GetRequiredService<ISequences>();
            for (var number = 0; number < CallsEach; number++)
            {
                var started = ++clock;
                try
                {
                    var range = random.Next(2) == 0 ? await sequences.ReserveAsync("ids", 2) : new SequenceRange(await sequences.NextAsync("ids"), 0);
                    range = range.Last == 0 ? range with { Last = range.First } : range;
                    log.Add($"{caller}: {range.First}..{range.Last}");
                    drawn.Add(new Drawn(caller, $"{caller}/{number}", range.First, range.Last, started, ++clock));
                }
                catch (LostException)
                {
                    // R-4: the caller does not know whether the values were used, and does not repeat.
                    failed++;
                }
            }
        })).ToList();

        try
        {
            await Task.WhenAll(callers);
            env.Faults.Reset();
            var values = drawn.SelectMany(d => Enumerable.Range(0, (int)(d.Last - d.First + 1)).Select(o => d.First + o)).ToList();
            Assert.Equal(values.Count, values.Distinct().Count());
            CheckOrder(drawn);
            var next = await env.Services.GetRequiredService<ISequences>().NextAsync("ids");
            Assert.True(next > values.DefaultIfEmpty().Max(), $"R-2: the next value {next} is not above all handed out");
            Assert.True(next - 1 - values.Count <= failed * 2, $"Gaps only from the {failed} failed calls: {next - 1} used, {values.Count} handed out");
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"{problem.Message}\n{string.Join('\n', log)}", problem);
        }
    });
}
