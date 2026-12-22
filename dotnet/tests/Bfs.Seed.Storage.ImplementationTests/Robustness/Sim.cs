using System.Collections.Concurrent;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>
/// Runs asynchronous code on one thread and chooses by a seeded random number which continuation goes on next. The fakes
/// yield before every call to storage, timers of the fake clock fire inside <c>Advance</c>, and the library never leaves the
/// context, so a seed always gives the same interleaving: also of renewals on timers, which otherwise run on the thread pool.
/// Nothing waits on real time.
/// </summary>
public sealed class Sim : SynchronizationContext
{
    private static readonly AsyncLocal<int> CurrentActor = new();
    private readonly List<(SendOrPostCallback Callback, object? State, int Actor)> ready = [];
    private int last = -1;

    private Sim(int seed) => Random = new Random(seed);

    /// <summary>The only source of randomness of a schedule.</summary>
    public Random Random { get; }

    /// <summary>Called when nothing can go on; advances the clock, for example. False: the schedule is stuck.</summary>
    public Func<bool>? Idle { get; set; }

    /// <summary>The actor whose code runs now; 0 for the test itself.</summary>
    public static int Actor => CurrentActor.Value;

    /// <summary>SENTINEL_STORAGE_ROBUST_SCHEDULES multiplies the number of random schedules of every test here (default 1).</summary>
    public static int Schedules(int modest) =>
        modest * (int.TryParse(Environment.GetEnvironmentVariable("SENTINEL_STORAGE_ROBUST_SCHEDULES"), out var factor) && factor > 0 ? factor : 1);

    public static void Run(int seed, Func<Sim, Task> body)
    {
        var sim = new Sim(seed);
        var previous = Current;
        SetSynchronizationContext(sim);
        try
        {
            var task = body(sim);
            while (!task.IsCompleted)
            {
                if (!sim.Step() && !task.IsCompleted && sim.Idle?.Invoke() != true && !sim.WaitForPost())
                    throw new InvalidOperationException($"Seed {seed}: the schedule is stuck, nothing can go on.");
            }

            task.GetAwaiter().GetResult();
        }
        finally
        {
            SetSynchronizationContext(previous);
        }
    }

    /// <summary>Runs the schedules of the seeds on several threads and reports the seeds that fail.</summary>
    public static void RunSeeds(int count, Func<Sim, int, Task> body, int first = 0)
    {
        var problems = new ConcurrentDictionary<int, string>();
        Parallel.For(first, first + count, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, seed =>
        {
            try
            {
                Run(seed, sim => body(sim, seed));
            }
            catch (Exception problem)
            {
                problems[seed] = $"Seed {seed}: {problem.Message}";
            }
        });
        if (!problems.IsEmpty)
            Assert.Fail($"{problems.Count} of {count} schedules fail, seeds {string.Join(", ", problems.Keys.Order().Take(20))}\n"
                + $"{string.Join('\n', problems.OrderBy(p => p.Key).Take(40).Select(p => p.Value.Split('\n')[0]))}\n\n{problems.OrderBy(p => p.Key).First().Value}");
    }

    /// <summary>Starts an actor; its code runs when the schedule chooses it.</summary>
    public Task Start(int actor, Func<Task> work)
    {
        var before = CurrentActor.Value;
        CurrentActor.Value = actor;
        try
        {
            return RunAsync(work);
        }
        finally
        {
            CurrentActor.Value = before;
        }
    }

    /// <summary>Lets everything run that can run without the clock moving.</summary>
    public void Settle()
    {
        while (Step())
        {
        }
    }

    /// <summary>Runs one continuation. Long runs of one actor find more than changing all the time.</summary>
    public bool Step()
    {
        (SendOrPostCallback Callback, object? State, int Actor) next;
        lock (ready)
        {
            if (ready.Count == 0)
                return false;
            var index = ready.FindIndex(r => r.Actor == last);
            if (index < 0 || Random.Next(4) == 0)
                index = Random.Next(ready.Count);
            next = ready[index];
            ready.RemoveAt(index);
            last = next.Actor;
        }

        next.Callback(next.State);
        return true;
    }

    public override void Post(SendOrPostCallback d, object? state)
    {
        lock (ready)
        {
            ready.Add((d, state, CurrentActor.Value));
            Monitor.PulseAll(ready);
        }
    }

    public override void Send(SendOrPostCallback d, object? state) => d(state);

    public override SynchronizationContext CreateCopy() => this;

    private static async Task RunAsync(Func<Task> work)
    {
        await Task.Yield();
        await work();
    }

    /// <summary>A guard, not a pause: a continuation that comes from another thread after all is still run.</summary>
    private bool WaitForPost()
    {
        lock (ready)
            return ready.Count > 0 || Monitor.Wait(ready, TimeSpan.FromSeconds(20));
    }
}

/// <summary>An instance of an app with a clock of its own on shared fakes, for clocks that disagree.</summary>
public sealed class Host
{
    public Host(Env shared, FakeTimeProvider time, Action<IServiceCollection>? configure = null)
    {
        Time = time;
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(time);
        services.AddSingleton<IStorageBackend>(shared.Tables);
        services.AddSingleton<IFileBackend>(shared.Blobs);
        services.AddSingleton<IQueueBackend>(shared.Queues);
        services.AddSentinelStorage();
        configure?.Invoke(services);
        Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    public FakeTimeProvider Time { get; }

    public ServiceProvider Services { get; }

    public ILocks Locks => Services.GetRequiredService<ILocks>();
}
