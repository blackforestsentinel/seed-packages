namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>
/// SPEC G under random schedules: several hosts start at the same time, again and again. Every call to storage may fail, lose
/// its answer, be cancelled or be the last of its host (which then keeps the lock). Migrations work in steps with checkpoints,
/// and now and then one takes longer than <c>MigrationLease</c>. Time only moves while everybody waits.
/// </summary>
[Trait("Category", "Robustness")]
public sealed class MigrationRobustnessTests
{
    private const int Rounds = 6;
    private const int Steps = 3;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(10);

    [Fact]
    [Trait("Rule", "G-1")]
    [Trait("Rule", "G-2")]
    [Trait("Rule", "G-3")]
    [Trait("Rule", "G-4")]
    [Trait("Rule", "G-6")]
    public void Hosts_that_start_together_run_each_migration_in_order_one_at_a_time_and_to_the_end_once() => Sim.RunSeeds(Sim.Schedules(150), RunAsync);

    /// <summary>One seed, to repeat a failure of the test above.</summary>
    [Theory]
    [InlineData(0)]
    [Trait("Rule", "G-3")]
    public void One_schedule(int seed) => Sim.Run(seed, sim => RunAsync(sim, seed));

    private sealed class Body
    {
        public required string Id { get; init; }
        public required int Actor { get; init; }
        public DateTimeOffset Heartbeat { get; set; }
        public bool Superseded { get; set; }
    }

    private sealed class World
    {
        public required Env Env { get; init; }
        public required Random Random { get; init; }
        public List<string> Log { get; } = [];
        public List<Body> Running { get; } = [];
        public Dictionary<string, int> Confirmed { get; } = [];
        public Dictionary<string, int> Attempted { get; } = [];
        public HashSet<string> Finished { get; } = [];
        public HashSet<string> Reported { get; } = [];
        public Dictionary<int, HashSet<string>> FinishedBy { get; } = [];
        public Dictionary<int, HashSet<string>> SupersededOf { get; } = [];
        public bool Slow { get; set; } = true;
        public string? Violation { get; set; }

        public void Require(bool condition, string message)
        {
            if (!condition)
                Violation ??= message;
        }
    }

    private sealed class Migration(World world, string id, string[] known) : IMigration
    {
        public string Id => id;

        public async Task UpAsync(IMigrationContext context, CancellationToken cancellationToken)
        {
            var (env, actor) = (world.Env, Sim.Actor);
            var now = env.Time.GetUtcNow();
            world.Log.Add($"  {actor}: {id} starts at {now:HH:mm:ss} with checkpoint {context.Checkpoint ?? "null"}");

            // G-1: each completes once, in order; G-2: later ones do not run before it; G-6: also one added later.
            world.Require(!world.Reported.Contains(id), $"G-1: {id} runs again after a RunAsync has returned it");
            world.Require(known.Where(k => string.CompareOrdinal(k, id) < 0).All(world.Finished.Contains), $"G-1: {id} starts before the migrations before it have run");

            // G-3: one at a time. G-4: unless the lock of the other is older than the lease.
            foreach (var other in world.Running)
            {
                world.Require(now - other.Heartbeat >= Lease, $"G-3: {id} starts at {now:HH:mm:ss} while {other.Actor} runs {other.Id} with a lock of {other.Heartbeat:HH:mm:ss}");
                other.Superseded = true;
            }

            // G-2: it goes on with its last checkpoint.
            var from = context.Checkpoint is null ? 0 : int.Parse(context.Checkpoint);
            world.Require(
                from >= world.Confirmed.GetValueOrDefault(id) && from <= world.Attempted.GetValueOrDefault(id),
                $"G-2: {id} starts with checkpoint {from}; saved for sure {world.Confirmed.GetValueOrDefault(id)}, at most {world.Attempted.GetValueOrDefault(id)}");

            var body = new Body { Id = id, Actor = actor, Heartbeat = now };
            world.Running.Add(body);
            try
            {
                for (var step = from + 1; step <= Steps; step++)
                {
                    await context.Backend.GetRowAsync("users", "t", "work of " + id, cancellationToken);
                    if (world.Slow && world.Random.Next(12) == 0)
                    {
                        world.Log.Add($"  {actor}: {id} is slow");
                        await Task.Delay(TimeSpan.FromMinutes(11), env.Time, cancellationToken);
                    }

                    world.Attempted[id] = Math.Max(world.Attempted.GetValueOrDefault(id), step);
                    var failure = await Record.ExceptionAsync(() => context.SaveCheckpointAsync(step.ToString(), cancellationToken));
                    world.Log.Add($"  {actor}: {id} checkpoint {step}: {failure?.GetType().Name ?? "ok"}");

                    // G-4: an instance that lost its lock gets an exception from SaveCheckpointAsync.
                    world.Require(failure is not null || !body.Superseded, $"G-4: {actor} saved checkpoint {step} of {id} after another instance had taken over");
                    if (failure is not null)
                        throw failure;
                    world.Confirmed[id] = Math.Max(world.Confirmed.GetValueOrDefault(id), step);
                    body.Heartbeat = env.Time.GetUtcNow();
                }

                if (body.Superseded)
                    (world.SupersededOf.TryGetValue(actor, out var lost) ? lost : world.SupersededOf[actor] = []).Add(id);
                else
                    world.Finished.Add(id);
                (world.FinishedBy.TryGetValue(actor, out var mine) ? mine : world.FinishedBy[actor] = []).Add(id);
            }
            finally
            {
                world.Running.Remove(body);
            }
        }
    }

    private static Env Host(World world, string[] known) => world.Env.Another(services =>
    {
        Setup.Users(services);
        foreach (var id in known)
            services.AddScoped<IMigration>(_ => new Migration(world, id, known));
    });

    private static async Task RunAsync(Sim sim, int seed)
    {
        var random = sim.Random;
        var env = new Env(Setup.Users);
        var world = new World { Env = env, Random = random };
        var log = world.Log;
        var idles = 0;
        sim.Idle = () =>
        {
            env.Time.Advance(TimeSpan.FromSeconds(5));
            return ++idles < 100_000;
        };

        var rate = 1 + random.Next(3) * 2;
        var dead = new HashSet<int>();
        var tokens = new Dictionary<int, CancellationTokenSource>();
        env.Faults.Before = call =>
        {
            var actor = Sim.Actor;
            if (actor == 0)
                return Task.CompletedTask;
            log.Add($"    {actor}: {call.Method} {call.Table} {call.Detail}");
            var roll = dead.Contains(actor) ? 0 : random.Next(100);
            if (roll < rate + 1)
            {
                if (roll >= rate)
                    dead.Add(actor);
                log.Add($"    {actor}: {(dead.Contains(actor) ? "dead" : "fails")} before it");
                return Task.FromException(new LostException("before"));
            }

            if (roll < rate + 2)
            {
                log.Add($"    {actor}: cancelled before it");
                tokens[actor].Cancel();
            }

            return Task.CompletedTask;
        };
        env.Faults.After = call =>
        {
            var actor = Sim.Actor;
            if (actor == 0)
                return Task.CompletedTask;
            var roll = random.Next(100);
            if (roll < rate + 1)
            {
                if (roll >= rate)
                    dead.Add(actor);
                log.Add($"    {actor}: {(dead.Contains(actor) ? "dies after it" : "answer lost")}");
                return Task.FromException(new LostException("after"));
            }

            return Task.CompletedTask;
        };

        try
        {
            string[] first = ["m1", "m2", "m3"];
            string[] later = ["m0", "m1", "m2", "m3"];
            for (var round = 0; round < Rounds; round++)
            {
                var running = new List<Task>();
                for (var actor = 1; actor <= 3; actor++)
                {
                    var (number, source) = (actor, new CancellationTokenSource());
                    var known = round < 3 ? first : later;
                    dead.Remove(number);
                    tokens[number] = source;
                    world.FinishedBy.Remove(number);
                    world.SupersededOf.Remove(number);
                    running.Add(sim.Start(number, async () =>
                    {
                        IReadOnlyList<string>? ran = null;
                        var failure = await Record.ExceptionAsync(async () => ran = await Host(world, known).Migrations.RunAsync(source.Token));
                        log.Add($"{number}: {(ran is null ? failure!.GetType().Name + (failure is MigrationFailedException failed ? $" for {failed.MigrationId}: {failed.InnerException!.GetType().Name}" : "") : $"ran [{string.Join(", ", ran)}]")} at {env.Time.GetUtcNow():HH:mm:ss}");
                        world.Require(
                            failure is null or LostException or MigrationLockedException or MigrationFailedException || failure is OperationCanceledException && source.IsCancellationRequested,
                            $"RunAsync of {number} threw {failure}");
                        if (ran is null)
                            return;

                        // G-1: it returns only those it ran, in order, and each is returned once.
                        var mine = world.FinishedBy.GetValueOrDefault(number) ?? [];
                        world.Require(ran.All(mine.Contains) && ran.SequenceEqual(ran.Order(StringComparer.Ordinal)), $"G-1: {number} returned [{string.Join(", ", ran)}], it ran [{string.Join(", ", mine)}]");
                        world.Require(!ran.Any(world.Reported.Contains), $"G-1: {number} returned [{string.Join(", ", ran)}], returned before: [{string.Join(", ", world.Reported)}]");

                        // G-4: an instance that lost its lock does not mark its migration completed.
                        world.Require(!ran.Any(id => world.SupersededOf.GetValueOrDefault(number)?.Contains(id) == true), $"G-4: {number} returned a migration it had lost the lock for: [{string.Join(", ", ran)}]");

                        // G-2: a RunAsync that returns has left nothing to run.
                        world.Require(known.All(world.Finished.Contains), $"G-2: {number} returned although not all of [{string.Join(", ", known)}] have run");
                        world.Reported.UnionWith(ran);
                    }));
                }

                await Task.WhenAll(running);
                Assert.True(world.Violation is null, world.Violation);
                Assert.Empty(world.Running);
                var pause = random.Next(4) switch { 0 => TimeSpan.Zero, 1 => TimeSpan.FromSeconds(30), 2 => TimeSpan.FromMinutes(2), _ => TimeSpan.FromMinutes(11) };
                log.Add($"-- {pause} later");
                env.Time.Advance(pause);
            }

            // The faults are over. Once the lease of a host that died has run out, one start brings everything to the end,
            // and after that there is nothing to do and nothing to wait for (G-3).
            env.Faults.Reset();
            world.Slow = false;
            env.Time.Advance(TimeSpan.FromMinutes(11));
            log.Add("-- 11 minutes later, without faults");
            var last = await Host(world, later).Migrations.RunAsync();
            Assert.True(world.Violation is null, world.Violation);
            Assert.DoesNotContain(last, world.Reported.Contains);
            Assert.Equal(later, world.Finished.Order(StringComparer.Ordinal));
            var calls = env.Faults.Calls.Count;
            var (starts, before) = (log.Count(l => l.Contains(" starts at ", StringComparison.Ordinal)), env.Time.GetUtcNow());
            Assert.Empty(await Host(world, later).Migrations.RunAsync());
            Assert.Empty(await Host(world, first).Migrations.RunAsync());
            Assert.Equal(starts, log.Count(l => l.Contains(" starts at ", StringComparison.Ordinal)));
            Assert.Equal(before, env.Time.GetUtcNow());
            Assert.DoesNotContain(env.Faults.Calls.Skip(calls), c => c.Method == "Execute");
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"fault rate {rate}%: {problem.Message}\n{string.Join('\n', log)}", problem);
        }
    }
}
