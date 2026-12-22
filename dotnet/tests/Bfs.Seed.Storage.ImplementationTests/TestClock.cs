using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>
/// The clock of a test. It knows whether something waits for it: <see cref="TimersSet"/> counts the timers that are set
/// and have not fired, so a test can wait until the library has set its timer before it moves the clock on, instead of
/// guessing how long the library takes to get there.
/// <para>
/// With SENTINEL_STORAGE_LATE_TIMERS=&lt;milliseconds&gt; the library sets every timer that much real time late, as on a
/// machine whose threads wait for a processor between two statements. A test that moves the clock on before the library
/// has come to rest then misses the timer every time instead of once in many runs, so the variable shows which tests
/// depend on the speed of the machine.
/// </para>
/// </summary>
public sealed class TestClock(DateTimeOffset start) : FakeTimeProvider(start)
{
    public const string Variable = "SENTINEL_STORAGE_LATE_TIMERS";

    private static readonly int Late = int.TryParse(Environment.GetEnvironmentVariable(Variable), out var milliseconds) && milliseconds > 0 ? milliseconds : 0;

    private readonly Lock gate = new();
    private int timersSet;
    private TaskCompletionSource? timerSet;

    /// <summary>Timers that are set and have not fired; a timer with a period stays set. Zero: nothing waits for this clock.</summary>
    public int TimersSet
    {
        get
        {
            lock (gate)
            {
                return timersSet;
            }
        }
    }

    /// <summary>Completes when a timer is set, at once when one is.</summary>
    public Task WhenTimerSetAsync()
    {
        lock (gate)
        {
            return timersSet > 0 ? Task.CompletedTask : (timerSet ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, callback);
        Hesitate(dueTime);
        timer.Note(dueTime, period);
        timer.Inner = base.CreateTimer(timer.Fire, state, dueTime, period);
        return timer;
    }

    /// <summary>A timer without a due time waits for nothing yet, so there is nothing to miss.</summary>
    private static void Hesitate(TimeSpan dueTime)
    {
        if (Late > 0 && dueTime != Timeout.InfiniteTimeSpan)
        {
            Thread.Sleep(Late);
        }
    }

    private void Count(int change)
    {
        TaskCompletionSource? waiting = null;
        lock (gate)
        {
            timersSet += change;
            if (timersSet > 0)
            {
                (waiting, timerSet) = (timerSet, null);
            }
        }

        waiting?.SetResult();
    }

    /// <summary>
    /// Tells the clock when the timer is set and when it has fired. Exact as long as a timer is not set again on one
    /// thread while it fires on another; then it may count as not set until it is set once more.
    /// </summary>
    private sealed class Timer(TestClock clock, TimerCallback callback) : ITimer
    {
        private int set;
        private volatile bool periodic;

        public ITimer Inner { get; set; } = null!;

        public void Note(TimeSpan dueTime, TimeSpan period)
        {
            periodic = period > TimeSpan.Zero;
            if (dueTime == Timeout.InfiniteTimeSpan)
            {
                Unset();
            }
            else if (Interlocked.Exchange(ref set, 1) == 0)
            {
                clock.Count(1);
            }
        }

        public void Fire(object? state)
        {
            if (!periodic)
            {
                Unset();
            }

            callback(state);
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Hesitate(dueTime);
            Note(dueTime, period);
            return Inner.Change(dueTime, period);
        }

        public void Dispose()
        {
            Unset();
            Inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Unset();
            return Inner.DisposeAsync();
        }

        private void Unset()
        {
            if (Interlocked.Exchange(ref set, 0) == 1)
            {
                clock.Count(-1);
            }
        }
    }
}
