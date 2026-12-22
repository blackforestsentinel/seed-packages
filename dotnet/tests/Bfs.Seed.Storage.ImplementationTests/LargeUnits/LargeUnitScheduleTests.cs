using Bfs.Seed.Storage.ImplementationTests.Robustness;

namespace Bfs.Seed.Storage.ImplementationTests.LargeUnits;

/// <summary>
/// SPEC U-10 to U-18 under random schedules: several instances rewrite two runs of more than a hundred records each with
/// large units of work, others write single records and small units into the same partition, read, and run the recovery.
/// Every call to storage of an instance may fail before it took effect, lose its answer, be cancelled or be the last thing
/// the instance does. Every large unit gives all records of its run a stamp of its own, so that half a unit shows:
/// <list type="bullet">
/// <item>after every write, the rows of a partition without a committed journal hold each run with one stamp, gate and
/// journal agree and every record has exactly its index rows;</item>
/// <item>every read of the library returns each run with one stamp and without gaps, whatever is under way, also a
/// query with <c>Select</c> (Q-26) and a page that a scan budget ends (Q-30);</item>
/// <item>a unit that failed with a conflict or as busy is never seen by anybody; one that succeeded was applied;</item>
/// <item>once the faults are over, the next access and the recovery leave no unit unfinished, no gate closed, no blob
/// and no marker.</item>
/// </list>
/// </summary>
[Trait("Area", "LargeUnits")]
[Trait("Category", "Robustness")]
public sealed class LargeUnitScheduleTests
{
    private const int Rounds = 5;
    private static readonly string[] Runs = ["a", "b"];

    [Fact]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "U-16")]
    [Trait("Rule", "B-8")]
    public void No_reader_sees_half_a_unit_and_every_unit_completes_or_is_absent_after_any_schedule_of_faults()
    {
        var totals = new System.Collections.Concurrent.ConcurrentDictionary<string, int>();
        Sim.RunSeeds(Sim.Schedules(120), (sim, seed) => RunAsync(sim, seed, totals));

        // The schedules reach what they are for: units that commit, units that are refused, faults in the middle of the protocol.
        var summary = string.Join(", ", totals.OrderBy(t => t.Key).Select(t => $"{t.Key} {t.Value}"));
        Assert.True(totals.GetValueOrDefault("applied") > 300, summary);
        Assert.True(totals.GetValueOrDefault("refused") > 30, summary);
        Assert.True(totals.GetValueOrDefault("unknown") > 100, summary);
        Assert.True(totals.GetValueOrDefault("faults in the protocol") > 300, summary);
        Assert.True(totals.GetValueOrDefault("deaths with a committed unit") > 20, summary);
    }

    /// <summary>One seed, to repeat a failure of the test above.</summary>
    [Theory]
    [InlineData(68)]
    public void One_schedule(int seed) => Sim.Run(seed, sim => RunAsync(sim, seed, new()));

    private static int Number(string run, int index) => (run == "a" ? 0 : 1000) + index;

    /// <summary>Calls that belong to the protocol of large units: journal, gate of a unit, journal blob, marker.</summary>
    private static bool IsProtocol(Call call) =>
        call.Detail.Contains("~wj") || call.Detail.Contains("unit-") || call.Detail.Contains("~w|");

    private static async Task RunAsync(Sim sim, int seed, System.Collections.Concurrent.ConcurrentDictionary<string, int> totals)
    {
        void Count(string what) => totals.AddOrUpdate(what, 1, (_, n) => n + 1);
        var random = sim.Random;
        var env = new Env(Ledger.On());
        var log = new List<string>();
        var idle = 0;
        sim.Idle = () =>
        {
            // Waiting ends after LargeUnitWait or LargeUnitLease; whoever still waits after an hour waits for nothing.
            if (++idle > 3600)
                throw new InvalidOperationException($"Nothing can go on, however much time passes.\n{string.Join('\n', log.TakeLast(60))}");
            env.Time.Advance(TimeSpan.FromSeconds(1));
            return true;
        };

        // A unit makes some 400 calls, a handful of them for the protocol. Faults are rare in general, so that units get
        // through, and frequent at the calls of the protocol, where they matter. Out of 10,000:
        var (rare, often) = (1 + random.Next(3) * 2, 30 + random.Next(3) * 50);
        int Rate(Call call) => IsProtocol(call) ? often : rare;
        var dead = new HashSet<int>();
        var tokens = new Dictionary<int, CancellationTokenSource>();
        var refused = new HashSet<string>();
        var applied = new HashSet<string>();
        var seen = new HashSet<string> { "s0" };
        var targets = new Dictionary<string, string>();
        string? violation = null;

        foreach (var run in Runs)
        {
            var seed0 = env.Store<Entry>().In("t").BeginUnitOfWork();
            for (var i = 0; i < 105; i++)
                seed0.Add(Ledger.Item(Number(run, i), run, "s0") with { Slot = $"{run}{i}" });
            await seed0.CommitAsync();
        }

        void Die(int actor)
        {
            dead.Add(actor);
            if (Ledger.State(env) == "committed")
                Count("deaths with a committed unit");
        }

        env.Faults.Before = call =>
        {
            var actor = Sim.Actor;
            if (env.Faults.Calls.Count > 200_000)
                throw new InvalidOperationException("More than 200,000 calls to storage: something goes round in circles.");
            if (actor == 0)
                return Task.CompletedTask;
            var rate = Rate(call);
            var roll = dead.Contains(actor) ? 0 : random.Next(10_000);
            if (roll < rate * 3 / 2)
            {
                if (roll >= rate)
                    Die(actor);
                else if (IsProtocol(call))
                    Count("faults in the protocol");
                log.Add($"  {actor}: {(dead.Contains(actor) ? "dead" : "fails")} before {call.Method} {Short(call)}");
                return Task.FromException(new LostException("before"));
            }

            if (roll < rate * 2 && tokens.TryGetValue(actor, out var source))
            {
                log.Add($"  {actor}: cancelled before {call.Method} {Short(call)}");
                source.Cancel();
            }

            return Task.CompletedTask;
        };
        env.Faults.After = call =>
        {
            var actor = Sim.Actor;
            if (call.Method == "Execute" && call.Table == Ledger.Table)
                violation ??= (Ledger.Problem(env) ?? Mixed(env)) is { } problem ? $"after {call.Method} {Short(call)} of {actor}: {problem}" : null;
            if (actor == 0)
                return Task.CompletedTask;
            var rate = Rate(call);
            var roll = random.Next(10_000);
            if (roll < rate * 3 / 2)
            {
                if (roll >= rate)
                    Die(actor);
                else if (IsProtocol(call))
                    Count("faults in the protocol");
                log.Add($"  {actor}: {(dead.Contains(actor) ? "dies after" : "answer lost of")} {call.Method} {Short(call)}");
                return Task.FromException(new LostException("after"));
            }

            if (roll < rate * 2 && tokens.TryGetValue(actor, out var source))
            {
                log.Add($"  {actor}: cancelled after {call.Method} {Short(call)}");
                source.Cancel();
                return Task.FromException(new OperationCanceledException(source.Token));
            }

            return Task.CompletedTask;
        };

        try
        {
            var units = 0;
            for (var round = 0; round < Rounds; round++)
            {
                var running = new List<Task>();
                for (var actor = 1; actor <= 5; actor++)
                {
                    var instance = env.Another();
                    var stamp = $"s{++units}";
                    var (name, work) = random.Next(actor <= 2 ? 1 : 9) switch
                    {
                        0 or 1 => Large(instance, random, stamp, targets),
                        2 or 3 => Small(instance, random),
                        8 => ("recover", token => instance.Services.GetRequiredService<IUnitRecovery>().RecoverAsync(token)),
                        _ => Read(instance, random, seen, selects: units % 2 == 0),
                    };
                    var (number, source) = (actor, new CancellationTokenSource());
                    dead.Remove(number);
                    tokens[number] = source;
                    running.Add(sim.Start(number, async () =>
                    {
                        var failure = await Record.ExceptionAsync(() => work(source.Token));
                        log.Add($"{number}: {name}: {failure?.GetType().Name ?? "ok"} {(failure is Xunit.Sdk.XunitException ? failure.Message : "")}");
                        if (failure is not (null or LostException or OperationCanceledException or StorageConflictException or PartitionBusyException))
                            violation ??= $"{name} of {number} threw {failure}";
                        if (!name.StartsWith("large"))
                            return;
                        Count(failure is null ? "applied" : failure is StorageConflictException or PartitionBusyException ? "refused" : "unknown");
                        if (failure is StorageConflictException or PartitionBusyException)
                            refused.Add(stamp);
                        if (failure is null)
                            applied.Add(stamp);
                    }));
                }

                await Task.WhenAll(running);
                Assert.True(violation is null, violation);
                var pause = random.Next(4) switch { 0 => TimeSpan.Zero, 1 => TimeSpan.FromSeconds(20), 2 => TimeSpan.FromSeconds(61), _ => TimeSpan.FromMinutes(6) };
                log.Add($"-- {pause} later");
                env.Time.Advance(pause);

                // An instance without faults reads between the rounds: whatever the others left, it sees whole runs (U-14, U-15).
                var (_, check) = Read(env.Another(), random, seen, selects: round % 2 == 1);
                await check(CancellationToken.None);
            }

            // The faults are over. Locks of dead instances run out; the recovery finds what nobody came across.
            env.Faults.Reset();
            env.Time.Advance(TimeSpan.FromMinutes(2));
            var later = env.Another();
            await later.Services.GetRequiredService<IUnitRecovery>().RecoverAsync();
            Check(Ledger.Problem(env) ?? Mixed(env) ?? Ledger.Leftovers(env));
            foreach (var run in Runs)
            {
                var (_, read) = Read(later, new Random(seed), seen, run);
                await read(CancellationToken.None);
            }

            // U-10: a unit that was refused wrote nothing, ever. U-11: one that returned was applied, so its stamp was there until the next one.
            Check(seen.Intersect(refused).FirstOrDefault() is { } ghost ? $"The unit {ghost} failed with a conflict and was seen all the same." : null);
            var final = (await later.Store<Entry>().In("t").Query().ToListAsync()).GroupBy(e => e.Value.Run).ToDictionary(g => g.Key, g => g.Select(e => e.Value.Stamp).Distinct().Single());
            foreach (var stamp in applied)
            {
                // What is there now for its run is this unit or one that ran at the same time or later: five units start in a round.
                var (now, round) = (final[targets[stamp]], (int.Parse(stamp[1..]) - 1) / 5);
                Check((int.Parse(now[1..]) - 1) / 5 < round ? $"The unit {stamp} returned without an error, and run {targets[stamp]} has the older stamp {now}." : null);
            }

            // The partition works as ever.
            await later.Store<Entry>().AddAsync(Ledger.Item(5000, "c", "x"));
            var last = later.Store<Entry>().In("t").BeginUnitOfWork();
            for (var i = 0; i < 100; i++)
                last.Upsert(Ledger.Item(Number("a", i), "a", "end") with { Slot = $"a{i}" });
            for (var i = 100; i < 130; i++)
                last.Delete<Entry>(Ledger.Key(Number("a", i)));
            await last.CommitAsync();
            Assert.Equal(100, await later.Store<Entry>().In("t").Query().Where(e => e.Stamp == "end").CountAsync());
            Check(Ledger.Problem(env) ?? Mixed(env) ?? Ledger.Leftovers(env));
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"fault rates {rare} and {often} in 10,000: {problem.Message}\n{string.Join('\n', log.TakeLast(400))}", problem);
        }
    }

    private static void Check(string? problem) => Assert.True(problem is null, problem);

    private static string Short(Call call) => call.Detail.Length > 100 ? call.Detail[..100] + "…" : call.Detail;

    /// <summary>Rows of a run with different stamps although no unit is being applied.</summary>
    private static string? Mixed(Env env)
    {
        var rows = env.Tables.Rows(Ledger.Table).Where(r => r.PartitionKey == "t").ToList();
        if (rows.Any(r => r.RowKey == "~wj" && (string)r.Columns["State"] == "committed"))
            return null;
        foreach (var run in rows.Where(r => r.RowKey.StartsWith("(Entry)", StringComparison.Ordinal)).GroupBy(r => (string)r.Columns["Run"]))
        {
            if (run.Select(r => (string)r.Columns["Stamp"]).Distinct().Count() > 1)
                return $"run {run.Key} lies there with the stamps {string.Join(" ", run.Select(r => (string)r.Columns["Stamp"]).Distinct())} and no unit is under way";
        }

        return null;
    }

    /// <summary>
    /// A unit that rewrites a run: a new stamp for every record, between 100 and 115 records (the rest is deleted, missing ones
    /// are created), the slots moved round by one or more (U-6), a code and a large text for some.
    /// </summary>
    private static (string Name, Func<CancellationToken, Task> Work) Large(Env env, Random random, string stamp, Dictionary<string, string> targets)
    {
        var run = targets[stamp] = Runs[random.Next(2)];
        var (count, shift, checks, code, text) = (100 + random.Next(16), random.Next(3), random.Next(3) == 0, random.Next(3), random.Next(2) == 0);
        return ($"large {stamp}: run {run}, {count} records, shift {shift}{(checks ? ", with ETags" : "")}", async token =>
        {
            var partition = env.Store<Entry>().In("t");
            var unit = partition.BeginUnitOfWork();
            var current = checks ? (await partition.Query().Where(e => e.Run == run).ToListAsync(token)).ToDictionary(e => e.Value.Id) : [];
            for (var i = 0; i < 115; i++)
            {
                var key = Ledger.Key(Number(run, i));
                var value = Ledger.Item(Number(run, i), run, stamp) with
                {
                    Slot = $"{run}{(i + shift) % count}",
                    Code = i == 0 && code > 0 ? $"code{code}" : null,
                    Text = i == 1 && text ? new string('x', 40_000) : null,
                };
                if (i >= count)
                    unit.Delete<Entry>(key, current.GetValueOrDefault(key)?.ETag);
                else if (!checks)
                    unit.Upsert(value);
                else if (current.TryGetValue(key, out var stored))
                    unit.Replace(value, stored.ETag);
                else
                    unit.Add(value);
            }

            await unit.CommitAsync(token);
        });
    }

    /// <summary>Writes of one batch into the partition of the runs. They keep the stamp they read, so a unit must not slip in between.</summary>
    private static (string Name, Func<CancellationToken, Task> Work) Small(Env env, Random random)
    {
        var run = Runs[random.Next(2)];
        var id = Ledger.Key(Number(run, random.Next(100)));
        var partition = env.Store<Entry>().In("t");
        return random.Next(4) switch
        {
            0 => ($"modify {id}", token => partition.ModifyAsync(id, e => e with { Touched = e.Touched + 1 }, token)),
            1 => ($"replace {id}", async token =>
            {
                if (await partition.GetAsync(id, token) is { } read)
                    await env.Store<Entry>().ReplaceAsync(read.Value with { Touched = read.Value.Touched + 1 }, read.ETag, token);
            }),
            2 => ("upsert of a run head", token => env.Store<RunHead>().UpsertAsync(new RunHead("t", run, "x", random.Next(9)), token)),
            _ => ($"small unit with {id}", async token =>
            {
                if (await partition.GetAsync(id, token) is { } read)
                    await partition.BeginUnitOfWork().Replace(read.Value with { Touched = -1 }, read.ETag).Upsert(new RunHead("t", "small", "x", 1)).Delete<RunHead>("gone").CommitAsync(token);
            }),
        };
    }

    /// <summary>What the checks of a read need of an entry.</summary>
    private sealed record Part(string Id, string Run, string Stamp, string? Slot);

    /// <summary>
    /// A read through the library; what it returns for a run has one stamp, the slots of its records and no gaps. With
    /// <paramref name="selects"/> the queries read only what the check needs (Q-26), and the page has a scan budget that ends
    /// in the second run (Q-30): what it returns of that run is its beginning.
    /// </summary>
    private static (string Name, Func<CancellationToken, Task> Work) Read(Env env, Random random, HashSet<string> seen, string? only = null, bool selects = false)
    {
        var run = only ?? Runs[random.Next(2)];
        var partition = env.Store<Entry>().In("t");
        var kind = only is null ? random.Next(6) : 0;
        return ($"read {kind} of run {run}{(selects ? " with Select" : "")}", async token =>
        {
            var cut = false;
            IEnumerable<Entry> entries;
            if (selects && kind != 3)
            {
                var query = kind switch
                {
                    1 => partition.Query().Where(e => e.Run == run),
                    2 => partition.Query().MaxScanned(150),
                    4 => partition.Query().NewestFirst(),
                    5 => partition.Query().Where(e => e.Stamp == "s0"),
                    _ => partition.Query(),
                };
                var parts = query.Select(e => new Part(e.Id, e.Run, e.Stamp, e.Slot));
                IEnumerable<Stored<Part>> found;
                if (kind is 2 or 4)
                {
                    var page = await parts.PageAsync(1000, cancellationToken: token);
                    (cut, found) = (page.ScanBudgetEnded, page.Items);
                }
                else
                {
                    found = await parts.ToListAsync(token);
                }

                entries = found.Select(e => new Entry("t", e.Value.Id, e.Value.Run, e.Value.Stamp) { Slot = e.Value.Slot });
            }
            else
            {
                entries = kind switch
                {
                    0 => (await partition.Query().ToListAsync(token)).Select(e => e.Value),
                    1 => (await partition.Query().Where(e => e.Run == run).ToListAsync(token)).Select(e => e.Value),
                    2 => (await partition.Query().PageAsync(1000, cancellationToken: token)).Items.Select(e => e.Value),
                    3 => (await partition.GetManyAsync(Enumerable.Range(0, 115).Select(i => (Key)Ledger.Key(Number(run, i))), token)).Select(e => e.Value),
                    4 => (await partition.LatestAsync(1000, cancellationToken: token)).Items.Select(e => e.Value),
                    _ => (await partition.Query().Where(e => e.Stamp == "s0").ToListAsync(token)).Select(e => e.Value),
                };
            }

            foreach (var group in entries.Where(e => e.Run is "a" or "b").GroupBy(e => e.Run))
            {
                var stamps = group.Select(e => e.Stamp).Distinct().ToList();
                Assert.True(stamps.Count == 1, $"U-15: a read of kind {kind} returned run {group.Key} with the stamps {string.Join(" ", stamps)}");
                seen.Add(stamps[0]);
                var numbers = group.Select(e => int.Parse(e.Id[1..]) % 1000).Order().ToList();

                // The budget of 150 records ends in run b, whose keys come last: run a is complete.
                var whole = !cut || group.Key == "a";
                Assert.True((numbers.Count >= 100 || !whole) && numbers.SequenceEqual(Enumerable.Range(0, numbers.Count)), $"U-15: a read of kind {kind} returned {numbers.Count} records of run {group.Key} with gaps");
                Assert.True(group.Select(e => e.Slot).Distinct().Count() == numbers.Count, $"U-15: a read of kind {kind} returned a slot twice in run {group.Key}");
            }
        });
    }
}
