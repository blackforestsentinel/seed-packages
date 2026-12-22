using System.Collections.Concurrent;

namespace Bfs.Seed.Storage.ImplementationTests.IndexesQueries;

/// <summary>
/// SPEC I-25 to I-28 under interleaving: several instances write the same records of a store with a non-unique global index,
/// an index over elements and one over two properties, and before every call to storage a random one of them goes on.
/// A seed always gives the same order, so a failure can be repeated with <see cref="One_schedule"/>.
/// </summary>
[Trait("Area", "IndexesQueries")]
public sealed class GlobalIndexInterleavingTests
{
    public sealed record Chore(string House, string Id)
    {
        public string? Owner { get; init; }

        public int? Rank { get; init; }

        public List<string>? Tags { get; init; }
    }

    private sealed class Reindex : IMigration
    {
        public string Id => "reindex";

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => context.ReindexAsync<Chore>(cancellationToken);
    }

    /// <summary>A migration of its own, because the one of the writers may be completed already (G-1).</summary>
    private sealed class ReindexLater : IMigration
    {
        public string Id => "reindex-later";

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => context.ReindexAsync<Chore>(cancellationToken);
    }

    private const int Writers = 4;

    private static readonly string[] Writes = ["add ann", "upsert ann", "upsert bob", "upsert bob", "to nobody", "retag", "delete", "delete", "other", "reindex"];

    private static readonly string?[] Owners = ["ann", "bob", null];

    /// <summary>SENTINEL_STORAGE_SCHEDULES sets the number for a longer search.</summary>
    private static int Schedules => int.TryParse(Environment.GetEnvironmentVariable("SENTINEL_STORAGE_SCHEDULES"), out var number) ? number : 600;

    private static void Configure(IServiceCollection services) => services
        .AddStore<Chore>("chores", s => s.Partition(x => x.House).Key(x => x.Id)
            .Index(x => x.Owner, new IndexOptions { Scope = IndexScope.Global })
            .IndexEach(x => x.Tags, new IndexOptions { Name = "TagsEverywhere", Scope = IndexScope.Global })
            .IndexEach(x => x.Tags)
            .Index(x => new { x.Owner, x.Rank }, new IndexOptions { KeysDescending = true }))
        .AddMigration<Reindex>();

    [Fact]
    [Trait("Rule", "I-25")]
    [Trait("Rule", "I-26")]
    public async Task Records_are_always_found_by_what_they_have()
    {
        var problems = new ConcurrentDictionary<int, string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, Schedules), TestContext.Current.CancellationToken, async (seed, _) =>
        {
            if (await RunAsync(seed) is { } problem)
                problems[seed] = problem;
        });
        Assert.True(problems.IsEmpty, $"{problems.Count} of {Schedules} schedules fail, seeds {string.Join(", ", problems.Keys.Order().Take(20))}\n{problems.Values.MinBy(p => p.Length)}");
    }

    /// <summary>Seeds that once failed. The order behind a seed changes with the calls the library makes.</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task One_schedule(int seed) => Assert.Null(await RunAsync(seed));

    private static async Task<string?> RunAsync(int seed)
    {
        var random = new Random(seed);
        var env = new Env(Configure);
        var exists = random.Next(2) == 0;
        if (exists)
            await WriteAsync(env.Another(), "add ann");
        env.Faults.Reset();

        var writes = Enumerable.Range(0, Writers).Select(_ => Writes[random.Next(Writes.Length)]).ToList();
        // A second one would wait for the lock of the first, on a clock that stands still.
        for (var i = writes.IndexOf("reindex") + 1; i > 0 && i < Writers; i++)
            writes[i] = writes[i] == "reindex" ? "delete" : writes[i];
        var turns = new Turns(random, Writers);
        env.Faults.Before = turns.WaitAsync;
        var failures = await Task.WhenAll(writes.Select((write, i) => Task.Run(() => turns.RunAsync(i, () => WriteAsync(env.Another(), write)))));
        env.Faults.Reset();

        try
        {
            Assert.All(failures, f => Assert.True(f is null or StorageConflictException, f?.ToString()));
            await CheckAsync(env, exactRows: false);

            // Much later a ReindexAsync has removed what interrupted or losing writes left.
            env.Time.Advance(TimeSpan.FromHours(1));
            await env.Another(services =>
            {
                Configure(services);
                services.AddMigration<ReindexLater>();
            }).Migrations.RunAsync();
            await CheckAsync(env, exactRows: true);
            return null;
        }
        catch (Exception problem)
        {
            return $"Seed {seed}, record exists: {exists}, {string.Join(", ", writes.Zip(failures, (w, f) => $"{w}: {f?.GetType().Name ?? "ok"}"))}\n{problem.Message}\n{string.Join('\n', turns.Log)}\n"
                + string.Join('\n', env.Tables.Rows("chores").Select(r => $"  {r.PartitionKey} | {r.RowKey}"));
        }
    }

    private static async Task CheckAsync(Env env, bool exactRows)
    {
        var store = env.Another().Store<Chore>();
        var records = (await store.QueryAllPartitions().AllowScan().ToListAsync()).Select(r => r.Value).ToList();
        static string Path(Chore c) => $"{c.House}/{c.Id}";
        foreach (var owner in Owners)
        {
            Assert.Equal(records.Where(r => r.Owner == owner).Select(Path), (await store.QueryAllPartitions().Where(x => x.Owner == owner).ToListAsync()).Select(r => Path(r.Value)));
            foreach (var house in new[] { "h", "i" })
            {
                Assert.Equal(
                    records.Where(r => r.House == house && r.Owner == owner).Select(Path),
                    (await store.In(house).Query().Where(x => x.Owner == owner).OrderBy(x => new { x.Owner, x.Rank }).ToListAsync()).Select(r => Path(r.Value)));
            }
        }

        foreach (var tag in new[] { "x", "y", "z" })
        {
            Assert.Equal(records.Where(r => r.Tags?.Contains(tag) == true).Select(Path), (await store.QueryAllPartitions().Where(x => x.Tags!.Contains(tag)).ToListAsync()).Select(r => Path(r.Value)));
            Assert.Equal(records.Where(r => r.House == "h" && r.Tags?.Contains(tag) == true).Select(Path), (await store.In("h").Query().Where(x => x.Tags!.Contains(tag)).ToListAsync()).Select(r => Path(r.Value)));
        }

        Assert.Equal(
            records.OrderBy(r => r.Owner is null).ThenBy(r => r.Owner, StringComparer.Ordinal).Select(Path),
            (await store.QueryAllPartitions().AllowScan().OrderBy(x => x.Owner).ToListAsync()).Select(r => Path(r.Value)));
        if (exactRows)
        {
            // Per record: itself, a row in the index over two properties, one per tag in each of the two indexes over them, its owner row.
            var expected = records.Sum(r => 3 + (2 * (r.Tags?.Distinct().Count() ?? 0)));
            Assert.Equal(expected, env.Tables.Rows("chores").Count);
        }
    }

    private static Task WriteAsync(Env env, string write)
    {
        var chores = env.Store<Chore>();
        return write switch
        {
            "add ann" => chores.AddAsync(new Chore("h", "1") { Owner = "ann", Rank = 1, Tags = ["x", "y"] }),
            "upsert ann" => chores.UpsertAsync(new Chore("h", "1") { Owner = "ann", Rank = 2, Tags = ["y"] }),
            "upsert bob" => chores.UpsertAsync(new Chore("h", "1") { Owner = "bob", Rank = 1, Tags = ["y", "z"] }),
            "to nobody" => chores.In("h").ModifyAsync("1", c => c with { Owner = null }),
            "retag" => chores.In("h").ModifyAsync("1", c => c with { Tags = ["z", "x"] }),
            "reindex" => env.Migrations.RunAsync(),
            "other" => chores.UpsertAsync(new Chore("i", "1") { Owner = "ann", Tags = ["x"] }),
            _ => chores.In("h").DeleteAsync("1"),
        };
    }

    /// <summary>Lets one writer run at a time and chooses the next before every call.</summary>
    private sealed class Turns(Random random, int running)
    {
        private readonly AsyncLocal<int> writer = new();
        private readonly SortedDictionary<int, TaskCompletionSource> waiting = [];
        private int last = -1;

        public List<string> Log { get; } = [];

        public async Task<Exception?> RunAsync(int number, Func<Task> write)
        {
            writer.Value = number;
            var failure = await Record.ExceptionAsync(write);
            lock (waiting)
                Pause();
            return failure;
        }

        public async Task WaitAsync(Call call)
        {
            var turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (waiting)
            {
                // ReindexAsync reads several rows at once; only one of these calls waits.
                if (!waiting.TryAdd(writer.Value, turn))
                    return;
                Pause();
            }

            await turn.Task;
            lock (waiting)
                Log.Add($"{writer.Value}: {call.Method} {call.Table} {call.Detail}");
        }

        private void Pause()
        {
            if (--running > 0 || waiting.Count == 0)
                return;

            // Long runs of one writer find more than changing all the time.
            if (!waiting.ContainsKey(last) || random.Next(4) == 0)
                last = waiting.Keys.ElementAt(random.Next(waiting.Count));
            waiting.Remove(last, out var next);
            running++;
            next!.SetResult();
        }
    }
}
