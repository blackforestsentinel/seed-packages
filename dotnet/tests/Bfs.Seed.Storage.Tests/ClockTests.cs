namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// What a test that moves the clock relies on (see <see cref="Clock"/>). Each test stands for a path of the library that
/// the fakes do not see by its calls; its sleep is the time a thread takes on a busy machine, far longer than all the
/// steps of the clock together, so that a helper that only guesses fails every time.
/// </summary>
[Trait("Area", "Infrastructure")]
public sealed class ClockTests() : StorageTest(new FakeEnvironment())
{
    private static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(300);

    [StorageFact]
    public async Task Settling_waits_for_code_that_runs_on_another_thread_without_a_call()
    {
        Env.TrackFlow();
        var done = 0;
        var work = Task.Run(() =>
        {
            Thread.Sleep(Slow);
            Volatile.Write(ref done, 1);
        });

        await Env.SettleAsync();

        Check.Equal(1, Volatile.Read(ref done), "A thread ran code of the test, as the body of a parallel loop or a hosted service of the library does; the environment is idle only when it is done.");
        await work;
    }

    [StorageFact]
    public async Task Settling_waits_for_a_timer_that_another_thread_sets_late()
    {
        Env.TrackFlow();
        var waiting = Task.Run(async () =>
        {
            Thread.Sleep(Slow);
            await Task.Delay(TimeSpan.FromSeconds(30), Time);
        });

        await Env.AdvanceAsync(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(5));

        await waiting.WithinAsync("The clock went on by the 30 seconds of the timer, after the timer was set.");
    }

    [StorageFact]
    public async Task Advancing_until_a_task_completes_waits_for_its_timer_on_a_path_that_nobody_sees()
    {
        Env.TrackFlow();
        Task waiting;
        using (ExecutionContext.SuppressFlow())
        {
            // Like work of the library that waits in the queue of the thread pool: it belongs to no flow.
            waiting = Task.Run(async () =>
            {
                Thread.Sleep(Slow);
                await Task.Delay(TimeSpan.FromSeconds(30), Time);
            });
        }

        await Env.AdvanceUntilAsync(waiting, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), mustComplete: true);

        Assert.True(waiting.IsCompletedSuccessfully, $"Nothing waited for the clock until the timer was set, so the clock must not move on before. {Clock.Outcome(waiting)}");
    }

    [StorageFact]
    public async Task The_clock_counts_the_timers_that_are_set_and_have_not_fired()
    {
        var clock = (TestClock)Time;
        Check.Equal(0, clock.TimersSet, "A new clock.");

        var once = Task.Delay(TimeSpan.FromSeconds(10), Time);
        using var periodic = Time.CreateTimer(_ => { }, null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        using var unset = Time.CreateTimer(_ => { }, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        Check.Equal(2, clock.TimersSet, "A delay and a timer with a period wait for the clock; a timer without a due time does not.");

        Time.Advance(TimeSpan.FromSeconds(10));
        await once;
        Check.Equal(1, clock.TimersSet, "The delay has fired; the timer with a period stays set.");

        unset.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
        Check.Equal(2, clock.TimersSet, "A timer that is given a due time is set.");
        unset.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        periodic.Dispose();
        Check.Equal(0, clock.TimersSet, "Neither a timer whose due time is taken away nor a disposed one waits for the clock.");
    }
}
