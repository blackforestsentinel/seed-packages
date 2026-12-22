using System.Collections.Concurrent;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>
/// Several instances write the same records at the same tick, and before every call to storage a random one of them goes on.
/// A seed always gives the same order, so a failure can be repeated with <see cref="One_schedule"/>.
/// </summary>
public sealed class InterleavingTests
{
    private const int Writers = 4;

    private static readonly string[] Writes = ["add", "upsert", "change", "drop photo", "delete", "delete", "other", "reindex"];

    /// <summary>SENTINEL_STORAGE_SCHEDULES sets the number for a longer search.</summary>
    private static int Schedules => int.TryParse(Environment.GetEnvironmentVariable("SENTINEL_STORAGE_SCHEDULES"), out var number) ? number : 1_000;

    [Fact]
    public async Task Index_rows_claims_and_files_stay_complete()
    {
        var problems = new ConcurrentDictionary<int, string>();
        await Parallel.ForEachAsync(Enumerable.Range(0, Schedules), TestContext.Current.CancellationToken, async (seed, _) =>
        {
            if (await RunAsync(seed) is { } problem)
                problems[seed] = problem;
        });
        var kinds = problems.Values.CountBy(p => p.Split('\n')[1]).Select(k => $"{k.Value} x {k.Key}");
        Assert.True(problems.IsEmpty, $"{problems.Count} of {Schedules} schedules fail, seeds {string.Join(", ", problems.Keys.Order().Take(20))}\n{string.Join('\n', kinds)}\n{problems.Values.MinBy(p => p.Length)}");
    }

    /// <summary>Seeds that once failed. The order behind a seed changes with the calls the library makes.</summary>
    [Theory]
    [InlineData(0)]
    public async Task One_schedule(int seed) => Assert.Null(await RunAsync(seed));

    private static async Task<string?> RunAsync(int seed)
    {
        var random = new Random(seed);
        var env = new Env(s =>
        {
            Setup.Users(s);
            s.AddMigration<CrashTests.Reindex>();
        });
        var photo = await env.Files.UploadTextAsync("photo");
        var exists = random.Next(2) == 0;
        if (exists)
            await WriteAsync(env.Another(), "add", photo);
        env.Faults.Reset();

        var writes = Enumerable.Range(0, Writers).Select(_ => Writes[random.Next(Writes.Length)]).ToList();
        // A second one would wait for the lock of the first, on a clock that stands still.
        for (var i = writes.IndexOf("reindex") + 1; i > 0 && i < Writers; i++)
            writes[i] = writes[i] == "reindex" ? "delete" : writes[i];
        var turns = new Turns(random, Writers);
        env.Faults.Before = turns.WaitAsync;
        var failures = await Task.WhenAll(writes.Select((write, i) => Task.Run(() => turns.RunAsync(i, () => WriteAsync(env.Another(), write, photo)))));
        env.Faults.Reset();

        try
        {
            Assert.All(failures, f => Assert.True(f is null or StorageConflictException or FileNotFoundException or FileInUseException, f?.ToString()));
            Invariants.Check(env, spareClaims: true);
            var users = (await env.Store<User>().In("t").Query().ToListAsync()).Select(u => u.Value).ToList();
            Assert.Equal(users.Count, users.Select(u => u.Email).Distinct().Count());
            if (users.Any(u => u.Photo is not null))
                Assert.Contains(photo.Name, env.Blobs.Names);
            return null;
        }
        catch (Exception problem)
        {
            return $"Seed {seed}, record exists: {exists}, {string.Join(", ", writes.Zip(failures, (w, f) => $"{w}: {f?.GetType().Name ?? "ok"}"))}\n{Where(problem)}{problem.Message}\n{string.Join('\n', turns.Log)}";
        }
    }

    /// <summary>The line of the check that failed.</summary>
    private static string Where(Exception problem) =>
        new System.Diagnostics.StackTrace(problem, true).GetFrames().FirstOrDefault(f => f.GetFileName()?.Contains("ImplementationTests") == true) is { } frame
            ? $"{Path.GetFileName(frame.GetFileName())}:{frame.GetFileLineNumber()} " : "";

    private static Task WriteAsync(Env env, string write, FileRef photo)
    {
        var users = env.Store<User>();
        return write switch
        {
            "add" => users.AddAsync(new User("t", "1", "a@x") { Photo = photo }),
            "upsert" => users.UpsertAsync(new User("t", "1", "a@x") { Photo = photo }),
            "change" => users.UpsertAsync(new User("t", "1", "b@x") { Photo = photo }),
            "drop photo" => users.UpsertAsync(new User("t", "1", "a@x")),
            "reindex" => env.Migrations.RunAsync(),
            "other" => users.UpsertAsync(new User("t", "2", "a@x")),
            _ => users.In("t").DeleteAsync("1"),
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
