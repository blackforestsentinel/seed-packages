namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// What the library has under way in one environment, for all its app instances: backend calls, and of the flow of a
/// test (<see cref="Flow"/>) the continuations that wait for a thread and the threads that run its code. A timer of the
/// library fires while the test advances the clock; what it started runs in real time, and the test waits for it here
/// instead of guessing how long it takes.
/// <para>
/// A call is under way from the moment the library makes it until its answer is delivered. The code that awaits the
/// answer runs inside that delivery or is posted to the flow before the delivery ends, and what is posted counts until
/// it has run. So there is no moment between two calls, or between the last call and the timer set after it, at which
/// the library looks idle, however long a thread waits for a processor in between. What a timer of the fake clock
/// starts runs inside <c>Advance</c> up to its first await.
/// </para>
/// <para>
/// Not seen: work of the library that waits in the queue of the thread pool without having been posted to the flow,
/// until a thread takes it up: the body of a parallel loop of a backup or of a hosted service that has not started,
/// and the moment in which a semaphore hands over to a waiting caller. And calls to Azurite, which are no calls of a fake.
/// </para>
/// </summary>
public sealed class BackendActivity
{
    private readonly Lock gate = new();
    private int inFlight;
    private long started;
    private long changes;
    private TaskCompletionSource? idle;

    public BackendActivity() => Flow = new(Begin, End);

    /// <summary>The context of the tests that move the clock; what is posted to it counts like a call.</summary>
    public FlowContext Flow { get; }

    /// <summary>Calls whose answer has not been delivered, continuations of the flow that have not run, and threads that run its code.</summary>
    public int InFlight
    {
        get
        {
            lock (gate)
            {
                return inFlight;
            }
        }
    }

    /// <summary>Calls begun so far.</summary>
    public long Started
    {
        get
        {
            lock (gate)
            {
                return started;
            }
        }
    }

    /// <summary>Grows whenever something begins or is done; stands still while a hook of a test holds a call.</summary>
    public long Changes
    {
        get
        {
            lock (gate)
            {
                return changes;
            }
        }
    }

    /// <summary>Completes when nothing is under way.</summary>
    public Task WhenIdleAsync()
    {
        lock (gate)
        {
            return inFlight == 0 ? Task.CompletedTask : (idle ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public Task<TResult> TrackAsync<TResult>(Func<Task<TResult>> call)
    {
        lock (gate)
        {
            started++;
        }

        Begin();
        Task<TResult> running;
        try
        {
            running = call();
        }
        catch (Exception exception)
        {
            running = Task.FromException<TResult>(exception);
        }

        var answer = new TaskCompletionSource<TResult>();
        running.ContinueWith(
            done =>
            {
                // Setting the answer runs or posts the code of the library that awaits it before the call stops counting.
                try
                {
                    FlowContext.Outside(() =>
                    {
                        TResult result;
                        try
                        {
                            result = done.GetAwaiter().GetResult();
                        }
                        catch (Exception exception)
                        {
                            answer.SetException(exception);
                            return;
                        }

                        answer.SetResult(result);
                    });
                }
                finally
                {
                    End();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return answer.Task;
    }

    private void Begin()
    {
        lock (gate)
        {
            changes++;
            inFlight++;
        }
    }

    private void End()
    {
        TaskCompletionSource? waiting = null;
        lock (gate)
        {
            changes++;
            if (--inFlight == 0)
            {
                (waiting, idle) = (idle, null);
            }
        }

        waiting?.SetResult();
    }
}

/// <summary>Moves the clock of a test on while the library works in real time.</summary>
public static class Clock
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Real time to leave the library once nothing is under way, for the little that <see cref="BackendActivity"/>
    /// does not see: work that waits for a thread of the pool without having been posted to the flow of the test.
    /// </summary>
    public static TimeSpan PauseFor(StorageEnvironment environment) =>
        environment is AzuriteEnvironment ? TimeSpan.FromMilliseconds(10) : TimeSpan.FromMilliseconds(2);

    /// <summary>
    /// Waits until the library is idle: nothing of the environment is under way (see <see cref="BackendActivity"/>), and
    /// nothing began in a short pause after that. How long the calls take does not matter. Gives up when something is
    /// under way and for five seconds nothing begins or ends, e.g. when a hook of a test holds a call. The test must
    /// track its flow, see <see cref="StorageEnvironment.TrackFlow"/>.
    /// </summary>
    public static Task SettleAsync(this StorageEnvironment environment, Task? until = null)
    {
        var (activity, pause) = (environment.Activity, PauseFor(environment));
        if (SynchronizationContext.Current != activity.Flow)
        {
            throw new InvalidOperationException(
                "Call TrackFlow() as the first statement of the test: without it the environment does not see all the library does between its calls.");
        }

        return WaitAsync();

        // Not in the flow: the test itself counts as under way until it waits here.
        async Task WaitAsync()
        {
            FlowContext.Leave();
            while (until is not { IsCompleted: true })
            {
                var (seen, idle) = (activity.Changes, activity.WhenIdleAsync());
                if (!idle.IsCompleted)
                {
                    using var patience = new CancellationTokenSource();
                    var waited = until is null ? idle : Task.WhenAny(idle, until);
                    var inTime = await Task.WhenAny(waited, Task.Delay(Patience, patience.Token)).ConfigureAwait(false) == waited;
                    await patience.CancelAsync().ConfigureAwait(false);
                    if (!inTime && activity.Changes == seen)
                    {
                        return;
                    }

                    continue;
                }

                var delay = Task.Delay(pause);
                await (until is null ? delay : Task.WhenAny(until, delay)).ConfigureAwait(false);
                if (activity.Changes == seen)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Advances the clock by <paramref name="total"/> in steps and lets the library become idle after each.</summary>
    public static async Task AdvanceAsync(this StorageEnvironment environment, TimeSpan total, TimeSpan step)
    {
        await environment.SettleAsync();
        for (var passed = TimeSpan.Zero; passed < total; passed += step)
        {
            environment.Time.Advance(step < total - passed ? step : total - passed);
            await environment.SettleAsync();
        }
    }

    /// <summary>
    /// Advances the clock in steps until <paramref name="task"/> is complete or <paramref name="max"/> has passed on it.
    /// Before each step the library is idle and waits for the clock, see <see cref="WaitsForClockAsync"/>.
    /// With <paramref name="mustComplete"/> the task then gets up to ten seconds of real time, with the clock standing still,
    /// to finish its calls, also on a slow machine; whether it did is for the caller to check.
    /// </summary>
    public static async Task AdvanceUntilAsync(this StorageEnvironment environment, Task task, TimeSpan max, TimeSpan step, bool mustComplete = false)
    {
        var forTimer = await environment.WaitsForClockAsync(task, forTimer: true);
        for (var passed = TimeSpan.Zero; passed < max && !task.IsCompleted; passed += step)
        {
            environment.Time.Advance(step < max - passed ? step : max - passed);
            forTimer = await environment.WaitsForClockAsync(task, forTimer);
        }

        if (mustComplete)
        {
            await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        }
    }

    /// <summary>
    /// Waits until the library is idle and a timer is set on the clock, or <paramref name="task"/> is complete. A task that
    /// is not complete while nothing waits for the clock cannot be completed by moving the clock on: the library is still
    /// on its way to its timer, on a path that <see cref="BackendActivity"/> does not see, and a step now would pass
    /// before the timer is set. So this waits for the timer itself, however long the library takes to set it. Gives up
    /// after five seconds without a timer and returns false: then the task waits for something else, the caller's check
    /// tells, and the next steps (<paramref name="forTimer"/> false) only wait for the library to be idle.
    /// </summary>
    private static async Task<bool> WaitsForClockAsync(this StorageEnvironment environment, Task task, bool forTimer)
    {
        while (true)
        {
            await environment.SettleAsync(task);
            if (!forTimer || task.IsCompleted || environment.Time is not TestClock clock || clock.TimersSet > 0)
            {
                return forTimer;
            }

            using var patience = new CancellationTokenSource();
            var set = clock.WhenTimerSetAsync();
            var first = await Task.WhenAny(set, task, Task.Delay(Patience, patience.Token));
            await patience.CancelAsync();
            if (first != set && !task.IsCompleted)
            {
                return false;
            }
        }
    }

    /// <summary>The result of a task that must complete without the clock moving on; fails after ten seconds of real time.</summary>
    public static async Task<T> WithinAsync<T>(this Task<T> task, string because)
    {
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(task.IsCompleted, $"{because} The call has not returned after ten seconds of real time, with the clock of the TimeProvider standing still.");
        return await task;
    }

    /// <summary>Like <see cref="WithinAsync{T}(Task{T}, string)"/>, without a result.</summary>
    public static async Task WithinAsync(this Task task, string because)
    {
        await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(task.IsCompleted, $"{because} The call has not returned after ten seconds of real time, with the clock of the TimeProvider standing still.");
        await task;
    }

    /// <summary>
    /// Whether <see cref="ILockHandle.Lost"/> is cancelled within ten seconds of real time, with the clock standing still: at once
    /// when a call or a timer cancelled it, later only if the library did so on another thread after the call had returned.
    /// </summary>
    public static async Task<bool> LostSoonAsync(this ILockHandle handle)
    {
        if (!handle.Lost.IsCancellationRequested)
        {
            await Task.WhenAny(Task.Delay(Timeout.InfiniteTimeSpan, handle.Lost), Task.Delay(TimeSpan.FromSeconds(10)));
        }

        return handle.Lost.IsCancellationRequested;
    }

    /// <summary>Describes how a task ended, for failure messages.</summary>
    public static string Outcome(Task task) =>
        !task.IsCompleted ? "It has not returned." : task.IsCompletedSuccessfully ? "It returned." : $"It failed with {task.Exception?.InnerException?.GetType().Name ?? "cancellation"}: {task.Exception?.InnerException?.Message}";
}
