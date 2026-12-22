using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// SPEC L-4, L-5, L-6, L-10, L-11: locks when the backend fails, answers get lost, processes crash and other instances
/// interfere between two calls. Needs the faults and hooks of the fake.
/// </summary>
[Trait("Area", "Locks")]
public sealed class LockFaultTests() : FakeStorageTest
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);

    private const string Name = "nightly-report";

    private DateTimeOffset Now => Time.GetUtcNow();

    private TestHost Instance() => Host(_ => { }, o =>
    {
        o.LockLease = Lease;
        o.LockWait = TimeSpan.FromSeconds(30);
    });

    private Func<BackendCall, bool> LockCalls => c => c.Target == Env.LocksTable;

    private Task AdvanceAsync(TimeSpan total, TimeSpan? step = null) => Env.AdvanceAsync(total, step ?? TimeSpan.FromSeconds(1));

    private Task AdvanceUntilAsync(Task task, TimeSpan max, bool mustComplete = false) => Env.AdvanceUntilAsync(task, max, TimeSpan.FromSeconds(1), mustComplete);

    private static bool IsWrite(BackendCall call) => call.Kind == CallKind.Execute;

    /// <summary>An instance whose clock stands still at the current time: it never renews, like a hung or dead process.</summary>
    private TestHost Frozen() => Host(new FakeTimeProvider(Now), _ => { }, o => o.LockLease = Lease);

    /// <summary>Leaves the lock in a state: never taken, released, or held by a holder whose lease has run out.</summary>
    private async Task PrepareAsync(string state)
    {
        switch (state)
        {
            case "released":
                await Check.NotNull(await Instance().Locks.TryAcquireAsync(Name), "The lock is free.").DisposeAsync();
                break;
            case "expired":
                _ = Check.NotNull(await Frozen().Locks.TryAcquireAsync(Name), "The lock is free.");
                await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
                break;
        }
    }

    private static bool IsLost(ILockHandle handle) => handle.Lost.IsCancellationRequested;

    // L-4, L-5

    [StorageFact]
    [Trait("Rule", "L-4")]
    public async Task A_renewal_that_fails_is_tried_again_on_the_next_tick()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        await using var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        a.Fake.FailBefore(c => LockCalls(c) && c.Kind == CallKind.Execute, new Azure.RequestFailedException(503, "busy"));

        await AdvanceAsync(Lease * 3, TimeSpan.FromSeconds(5));

        Assert.True(a.Fake.Calls.Any(c => c.Kind == CallKind.Execute && !c.TookEffect), $"The first renewal must have been tried and failed. Calls:\n{a.Fake.Log}");
        Assert.False(IsLost(held), $"One renewal failed with 503, the next ones succeeded; the handle must still hold the lock after three leases. Calls:\n{a.Fake.Log}");
        Check.Null(await b.Locks.TryAcquireAsync(Name), "The lock is still held, so another instance must not get it.");
    }

    [StorageFact]
    [Trait("Rule", "L-5")]
    [Trait("Rule", "L-3")]
    public async Task A_handle_whose_renewals_keep_failing_is_lost_when_ExpiresAt_passes_and_stays_lost()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        var failing = true;
        a.Fake.FailBefore(c => failing && LockCalls(c), new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);
        var lastWrite = Now;
        var expiresAt = held.ExpiresAt;

        await AdvanceAsync(expiresAt - Now + TimeSpan.FromSeconds(1));

        Assert.True(await held.LostSoonAsync(), $"Every renewal failed and ExpiresAt ({expiresAt:O}) has passed a second ago: Lost must be cancelled at the latest now ({Now:O}).");
        await AdvanceAsync(lastWrite + Lease + TimeSpan.FromSeconds(1) - Now);
        await using var taken = await b.Locks.TryAcquireAsync(Name);
        Assert.True(taken is not null, "The last successful write of the holder is more than a lease ago, so another instance takes the lock over.");
        failing = false;
        a.Fake.ClearLog();
        await AdvanceAsync(Lease * 2, TimeSpan.FromSeconds(5));
        Assert.True(a.Fake.Calls.All(c => c.Kind != CallKind.Execute), $"A lost handle never renews again (L-5). Calls:\n{a.Fake.Log}");
        await Check.ThrowsAsync<LockLostException>(() => held.RenewAsync(), "The handle is lost; RenewAsync must not bring it back, now that the backend works again.");
        await held.DisposeAsync();
        Assert.False(IsLost(taken), "Disposing the lost handle leaves the new holder alone (L-6).");
        Check.Null(await Instance().Locks.TryAcquireAsync(Name), "The new holder keeps the lock.");
    }

    [StorageFact]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-3")]
    [Trait("Rule", "L-5")]
    public async Task A_crashed_holder_blocks_others_for_at_most_one_lease()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        a.Fake.CrashBefore(_ => true);

        await AdvanceAsync(Lease - TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        Check.Null(await b.Locks.TryAcquireAsync(Name), "The holder crashed, but its lease has a second to go.");
        await AdvanceAsync(TimeSpan.FromSeconds(2));

        await using var taken = await b.Locks.TryAcquireAsync(Name);
        Assert.True(taken is not null, "The holder crashed more than a lease ago, so the lock must be free.");
        Assert.True(await held.LostSoonAsync(), "The handle of the crashed instance could not renew and its ExpiresAt has passed, so Lost must be cancelled.");
        Assert.True(taken.FencingToken > held.FencingToken, "Fencing token after the takeover.");
        await held.DisposeAsync();
    }

    [StorageTheory]
    [InlineData("free")]
    [InlineData("expired")]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-3")]
    public async Task Another_instance_that_takes_the_lock_between_read_and_write_wins(string state)
    {
        Env.TrackFlow();
        await PrepareAsync(state);
        var (a, b) = (Instance(), Instance());
        ILockHandle? other = null;
        a.Fake.RunBefore(c => LockCalls(c) && c.Kind == CallKind.Execute, async () => other = await b.Locks.TryAcquireAsync(Name));

        var mine = await a.Locks.TryAcquireAsync(Name);

        Assert.True(other is not null, $"The other instance takes the {state} lock just before the write of the first. Calls:\n{a.Fake.Log}");
        Check.Null(mine, $"The conditional write of the first instance must fail because the other took the {state} lock in between, and TryAcquireAsync returns null.");
        Assert.False(IsLost(other), "The other instance holds the lock.");
    }

    [StorageFact]
    [Trait("Rule", "L-9")]
    [Trait("Rule", "L-5")]
    public async Task The_token_of_the_work_is_cancelled_when_the_lock_is_lost()
    {
        Env.TrackFlow();
        var a = Instance();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var running = a.Locks.RunExclusiveAsync(Name, async (handle, token) =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await cancelled.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        a.Fake.FailBefore(LockCalls, new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);
        await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));

        Assert.True(cancelled.Task.IsCompleted, "No renewal succeeded for more than a lease, so the lock is lost and the token of the work must be cancelled.");
        await Check.Capture(() => running.WithinAsync("The work returned after its token was cancelled."));
    }

    [StorageFact]
    [Trait("Rule", "L-10")]
    public async Task AlreadyDone_does_not_take_the_lock()
    {
        var a = Instance();
        Check.Equal(OnceResult.Ran, await a.Locks.RunOnceAsync("backfill", _ => Task.CompletedTask), "First call.");
        var b = Instance();

        Check.Equal(OnceResult.AlreadyDone, await b.Locks.RunOnceAsync("backfill", _ => Task.CompletedTask), "Second call.");

        Assert.True(b.Fake.Calls.All(c => c.Kind != CallKind.Execute), $"The id is marked done, so RunOnceAsync returns without taking the lock, which needs a write. Calls:\n{b.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "L-10")]
    [Trait("Rule", "L-5")]
    public async Task The_token_of_a_run_once_work_is_cancelled_when_the_lock_is_lost_and_the_id_is_done_only_if_the_call_says_so()
    {
        Env.TrackFlow();
        var a = Instance();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = a.Locks.RunOnceAsync("backfill", async token =>
        {
            using var registration = token.Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            await finish.Task;
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var failing = true;
        a.Fake.FailBefore(c => failing && LockCalls(c), new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);

        await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        Assert.True(cancelled.Task.IsCompleted, "No renewal succeeded for more than a lease, so the lock of the id is lost and the token of the work must be cancelled.");
        failing = false;
        finish.TrySetResult();
        var outcome = await Check.Capture(() => running.WithinAsync("The work completed."));

        // Nobody took the lock over, so the conditional write of the lock row succeeds: it decides, not the clock (L-10).
        Assert.True(outcome is null, $"The lease ran out while the work ran, but nobody took the lock over: the mark and the conditional write of the lock row succeed, so the result is Ran and not {outcome}. Calls:\n{a.Fake.Log}");
        Check.Equal(OnceResult.Ran, await running, "Result of the call.");
        var runs = 0;
        var next = await Instance().Locks.RunOnceAsync("backfill", _ => Task.FromResult(++runs), TimeSpan.Zero).WithinAsync("The first run is over.");
        Check.Equal(OnceResult.AlreadyDone, next, "The first call returned Ran, so the id is marked done.");
        Check.Equal(0, runs, "The work does not run again.");
    }

    [StorageTheory]
    [InlineData("lost answer")]
    [InlineData("failure")]
    [Trait("Rule", "L-10")]
    [Trait("Rule", "B-8")]
    public async Task After_an_exception_of_the_batch_that_marks_the_run_done_the_mark_decides(string fault)
    {
        Env.TrackFlow();
        var a = Instance();
        var error = new Azure.RequestFailedException(500, fault);
        var worked = false;
        Func<BackendCall, bool> marking = c => worked && LockCalls(c) && IsWrite(c);
        if (fault == "failure")
        {
            a.Fake.FailBefore(marking, error);
        }
        else
        {
            a.Fake.FailAfter(marking, error);
        }

        OnceResult? result = null;
        var exception = await Check.Capture(async () => result = await a.Locks.RunOnceAsync("backfill", _ => Task.FromResult(worked = true)));

        var runs = 0;
        if (fault == "lost answer")
        {
            Assert.True(exception is null && result == OnceResult.Ran, $"The batch with the mark took effect and its answer was lost: the mark is read again and is there, so the result is Ran (L-10), not {exception?.ToString() ?? result.ToString()}. Calls:\n{a.Fake.Log}");
            Check.Equal(OnceResult.AlreadyDone, await Instance().Locks.RunOnceAsync("backfill", _ => Task.FromResult(++runs), TimeSpan.Zero), "The id is marked done.");
            return;
        }

        Assert.True(ReferenceEquals(exception, error), $"The batch with the mark failed: the mark is read again and is not there, so the exception of the write passes through (B-6), not {exception?.ToString() ?? result.ToString()}. Calls:\n{a.Fake.Log}");
        await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        Check.Equal(OnceResult.Ran, await Instance().Locks.RunOnceAsync("backfill", _ => Task.FromResult(++runs), TimeSpan.Zero), "The id is not marked done, and the lock of the failed call is released or has expired: the next call runs the work.");
    }

    [StorageFact]
    [Trait("Rule", "L-5")]
    [Trait("Rule", "L-4")]
    public async Task Lost_is_cancelled_when_ExpiresAt_passes_also_while_a_renewal_is_in_flight()
    {
        Env.TrackFlow();
        var a = Instance();
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        var expiresAt = held.ExpiresAt;
        var (entered, gate) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = held.Lost.Register(() => lost.TrySetResult());

        // Renewals hang in the backend, as on a network that neither answers nor fails.
        a.Fake.RunBefore(c => LockCalls(c) && IsWrite(c), () =>
        {
            entered.TrySetResult();
            return gate.Task;
        }, times: int.MaxValue);
        for (var i = 0; i < 6 && !entered.Task.IsCompleted; i++)
        {
            Time.Advance(Lease / 6);
            await Task.WhenAny(entered.Task, Task.Delay(TimeSpan.FromMilliseconds(200)));
        }

        Assert.True(entered.Task.IsCompleted && Now < expiresAt, $"The handle must have started to renew itself within half a lease (L-4). Calls:\n{a.Fake.Log}");
        Assert.False(IsLost(held), "The lease has not run out yet.");
        Time.Advance(expiresAt - Now + TimeSpan.FromSeconds(1));
        await Task.WhenAny(lost.Task, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.True(IsLost(held), "ExpiresAt has passed without a successful renewal: Lost must be cancelled although a renewal is still in flight (L-5); the holder must not go on working on a lease that has run out.");
        gate.TrySetResult();
        await Env.SettleAsync();
        Assert.True(IsLost(held), "Once lost, a handle stays lost, also when the late renewal arrives (L-5).");
        await Check.ThrowsAsync<LockLostException>(() => held.RenewAsync(), "RenewAsync of a lost handle.");
        await held.DisposeAsync();
    }

    [StorageFact]
    [Trait("Rule", "L-5")]
    [Trait("Rule", "L-4")]
    public async Task A_renewal_that_finds_the_lock_taken_over_cancels_Lost_before_ExpiresAt()
    {
        Env.TrackFlow();
        var a = Instance();
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");

        // The clock of another instance is two leases ahead: for it the lock has expired, and it takes it over.
        var ahead = Host(new FakeTimeProvider(Now + (Lease * 2)), _ => { }, o => o.LockLease = Lease);
        var taken = Check.NotNull(await ahead.Locks.TryAcquireAsync(Name), "For an instance whose clock is two leases ahead the lock has expired.");
        await AdvanceAsync(Lease / 2, TimeSpan.FromSeconds(5));

        Assert.True(await held.LostSoonAsync(), $"Half a lease has passed, so the handle has tried to renew itself and found the row changed: Lost must be cancelled without anybody calling RenewAsync (L-5). Calls:\n{a.Fake.Log}");
        Assert.True(taken.FencingToken > held.FencingToken, "Fencing token after the takeover.");
        await Check.ThrowsAsync<LockLostException>(() => held.RenewAsync(), "Once lost, a handle stays lost.");
        await held.DisposeAsync();
        Assert.False(IsLost(taken), "Disposing the lost handle leaves the new holder alone (L-6).");
        await taken.RenewAsync();
    }

    [StorageTheory]
    [InlineData("free", true)]
    [InlineData("free", false)]
    [InlineData("released", true)]
    [InlineData("released", false)]
    [InlineData("expired", true)]
    [InlineData("expired", false)]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-3")]
    [Trait("Rule", "L-7")]
    public async Task Of_two_instances_racing_at_any_call_exactly_one_gets_the_lock(string state, bool before)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 50, "More than 50 backend calls for one TryAcquireAsync.");
            await using var test = new LockFaultTests();
            test.Env.TrackFlow();
            if (await test.RaceAsync(state, before, n) < n)
            {
                break;
            }
        }
    }

    /// <summary>Another instance tries to take the lock just before or after the n-th call of TryAcquireAsync; returns the number of calls.</summary>
    private async Task<int> RaceAsync(string state, bool before, int n)
    {
        await PrepareAsync(state);
        var (a, b) = (Instance(), Instance());
        ILockHandle? other = null;
        var raced = false;
        Func<Task> race = async () =>
        {
            raced = true;
            other = await b.Locks.TryAcquireAsync(Name);
        };
        if (before)
        {
            a.Fake.RunBefore(_ => true, race, n);
        }
        else
        {
            a.Fake.RunAfter(_ => true, race, n);
        }

        var mine = await a.Locks.TryAcquireAsync(Name);
        var calls = a.Fake.Calls.Count;
        if (!raced)
        {
            await (mine?.DisposeAsync() ?? ValueTask.CompletedTask);
            return calls;
        }

        var what = $"The lock is {state}; another instance tries to take it just {(before ? "before" : "after")} call {n} of TryAcquireAsync ({a.Fake.Calls[n - 1]}). Calls:\n{a.Fake.Log}\n";
        Assert.True(mine is not null || other is not null, $"{what}Exactly one of the two must get the lock, but neither did.");
        Assert.True(mine is null || other is null, $"{what}Exactly one of the two must get the lock, but both did (fencing tokens {mine?.FencingToken} and {other?.FencingToken}).");
        var winner = mine ?? other!;
        Assert.False(IsLost(winner), $"{what}The winner holds the lock.");
        Assert.True(state == "free" ? winner.FencingToken == 1 : winner.FencingToken > 1, $"{what}Fencing token of the winner: {winner.FencingToken} (L-7).");
        Check.Null(await Instance().Locks.TryAcquireAsync(Name), $"{what}A third instance must not get the lock.");
        await winner.DisposeAsync();
        return calls;
    }

    // L-11

    [StorageTheory]
    [InlineData("free")]
    [InlineData("released")]
    [InlineData("expired")]
    [Trait("Rule", "L-11")]
    [Trait("Rule", "B-8")]
    public async Task After_a_lost_answer_TryAcquire_returns_the_handle_that_holds_the_lock(string state)
    {
        Env.TrackFlow();
        await PrepareAsync(state);
        var (a, b) = (Instance(), Instance());
        a.Fake.FailAfter(c => LockCalls(c) && IsWrite(c), new Azure.RequestFailedException(500, "answer lost"));

        ILockHandle? held = null;
        var failure = await Check.Capture(async () => held = await a.Locks.TryAcquireAsync(Name));

        Assert.True(held is not null, $"The write that takes the {state} lock took effect and its answer was lost; reading again shows that this instance holds the lock, so TryAcquireAsync goes on as after success and returns the handle (L-11), instead of {(failure is null ? "returning null" : $"throwing {failure.GetType().Name}")}. Calls:\n{a.Fake.Log}");
        Assert.False(IsLost(held), "The handle holds the lock.");
        Assert.True(state == "free" ? held.FencingToken == 1 : held.FencingToken > 1, $"Fencing token of a lock that was {state}: {held.FencingToken}.");
        await held.RenewAsync();
        await AdvanceAsync(Lease * 2, TimeSpan.FromSeconds(5));
        Assert.False(IsLost(held), $"The handle renews itself like any other. Calls:\n{a.Fake.Log}");
        await held.DisposeAsync();
        await using var next = await b.Locks.TryAcquireAsync(Name);
        Assert.True(next is not null, "Disposing releases the lock (L-6).");
        Assert.True(next.FencingToken > held.FencingToken, "Fencing token of the next holder.");
    }

    [StorageTheory]
    [InlineData("free")]
    [InlineData("released")]
    [InlineData("expired")]
    [Trait("Rule", "L-11")]
    [Trait("Rule", "B-6")]
    public async Task A_write_that_fails_while_taking_the_lock_passes_its_exception_through_and_takes_nothing(string state)
    {
        Env.TrackFlow();
        await PrepareAsync(state);
        var (a, b) = (Instance(), Instance());
        var error = new Azure.RequestFailedException(503, "busy");
        a.Fake.FailBefore(c => LockCalls(c) && IsWrite(c), error);

        ILockHandle? first = null;
        var failure = await Check.Capture(async () => first = await a.Locks.TryAcquireAsync(Name));
        Assert.True(ReferenceEquals(failure, error), $"The write failed; reading again shows that this instance does not hold the lock, so the exception of the write passes through (L-11, B-6), instead of {(failure is null ? first is null ? "returning null as if another holder had the lock" : "returning a handle" : $"throwing {failure}")}. Calls:\n{a.Fake.Log}");

        var second = new Azure.RequestFailedException(503, "busy again");
        a.Fake.FailBefore(c => LockCalls(c) && IsWrite(c), second);
        var waiting = a.Locks.AcquireAsync(Name, TimeSpan.FromSeconds(30));
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(5));
        Assert.True(waiting.IsFaulted && ReferenceEquals(waiting.Exception!.InnerException, second), $"The same for AcquireAsync: a failure of the backend is not a lock held by another, so it does not wait on but lets the exception through. {Clock.Outcome(waiting)} Calls:\n{a.Fake.Log}");

        await using var held = await b.Locks.TryAcquireAsync(Name);
        Assert.True(held is not null, "Nothing was written, so the lock is as free as before.");
        Assert.True(state == "free" ? held.FencingToken == 1 : held.FencingToken > 1, $"Fencing token after the failed attempts: {held.FencingToken} (L-7).");
    }

    [StorageFact]
    [Trait("Rule", "L-11")]
    [Trait("Rule", "L-4")]
    [Trait("Rule", "B-6")]
    public async Task RenewAsync_whose_write_fails_passes_the_exception_through_and_the_handle_keeps_its_lease()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");
        var expiresAt = held.ExpiresAt;
        await AdvanceAsync(TimeSpan.FromSeconds(5));
        var error = new Azure.RequestFailedException(503, "busy");
        a.Fake.FailBefore(c => LockCalls(c) && IsWrite(c), error);

        var failure = await Check.Capture(() => held.RenewAsync());

        Assert.True(ReferenceEquals(failure, error), $"The renewal failed; reading again shows the lock with its old expiry, so the exception of the write passes through (L-11) and is not repeated or swallowed: {failure?.ToString() ?? "no exception"}. Calls:\n{a.Fake.Log}");
        Assert.False(IsLost(held), "Nobody took the lock over and its lease has not run out: the handle is not lost.");
        Check.Equal(expiresAt, held.ExpiresAt, "Nothing was renewed, so ExpiresAt is unchanged.");
        Check.Null(await b.Locks.TryAcquireAsync(Name), "The lock is still held.");

        await held.RenewAsync();
        Check.Equal(Now + Lease, held.ExpiresAt, "The next RenewAsync works and extends the lock.");
        await AdvanceAsync(Lease * 2, TimeSpan.FromSeconds(5));
        Assert.False(IsLost(held), "The handle goes on renewing itself.");
        await held.DisposeAsync();
    }

    [StorageTheory]
    [InlineData("take")]
    [InlineData("renew")]
    [Trait("Rule", "L-11")]
    public async Task If_reading_again_fails_too_the_exception_of_the_write_passes_through(string operation)
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = operation == "renew" ? Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.") : null;
        var (writeError, readError) = (new Azure.RequestFailedException(500, "answer lost"), new InvalidDataException("cannot read either"));
        var lost = false;
        a.Fake.RunAfter(c => LockCalls(c) && IsWrite(c), () =>
        {
            lost = true;
            return Task.CompletedTask;
        });
        a.Fake.FailAfter(c => LockCalls(c) && IsWrite(c), writeError);
        a.Fake.FailBefore(c => lost && LockCalls(c) && c.IsRead, readError);

        var exception = await Check.Capture(operation == "renew" ? () => held!.RenewAsync() : async () => held = await a.Locks.TryAcquireAsync(Name));

        Assert.True(ReferenceEquals(exception, writeError), $"The answer of the write was lost and reading the row again failed too: the library cannot decide, so the exception of the write passes through (L-11), not {exception?.ToString() ?? "no exception"}. Calls:\n{a.Fake.Log}");

        // Whatever the library makes of it: never two holders, and a lock without a handle expires.
        await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        await using var other = await b.Locks.TryAcquireAsync(Name);
        if (held is null)
        {
            Assert.True(other is not null, "Nobody has a handle for the lock that was taken, so it is free after a lease.");
        }
        else
        {
            Assert.True(other is null || IsLost(held), "Another instance got the lock while the handle is not lost: two holders.");
            await held.DisposeAsync();
        }
    }

    [StorageFact]
    [Trait("Rule", "L-11")]
    [Trait("Rule", "L-4")]
    public async Task A_renewal_whose_answer_is_lost_keeps_the_lock()
    {
        Env.TrackFlow();
        var (a, b) = (Instance(), Instance());
        var held = Check.NotNull(await a.Locks.TryAcquireAsync(Name), "The lock is free.");

        // The first renewal of the timer takes effect, but its answer is lost: the row has changed by our own write.
        a.Fake.FailAfter(c => LockCalls(c) && IsWrite(c), new Azure.RequestFailedException(500, "answer lost"));
        await AdvanceAsync(Lease * 3, TimeSpan.FromSeconds(5));
        Assert.True(a.Fake.Calls.Any(c => IsWrite(c) && c.TookEffect), $"The timer must have renewed. Calls:\n{a.Fake.Log}");
        Assert.False(IsLost(held), $"A renewal took effect and its answer was lost. The library reads the row again, finds that it still holds the lock and goes on (L-11); it must not take its own write for a takeover. Calls:\n{a.Fake.Log}");
        Check.Null(await b.Locks.TryAcquireAsync(Name), "The lock is still held.");

        // The same for RenewAsync.
        a.Fake.ClearLog();
        a.Fake.FailAfter(c => LockCalls(c) && IsWrite(c), new Azure.RequestFailedException(500, "answer lost"));
        var outcome = await Check.Capture(() => held.RenewAsync());
        Assert.True(outcome is null, $"RenewAsync took effect and its answer was lost; reading again shows the lock is held, so it goes on as after success (L-11), instead of throwing {outcome?.GetType().Name}. Calls:\n{a.Fake.Log}");
        Assert.True(held.ExpiresAt > Now, "ExpiresAt after the renewal.");
        await AdvanceAsync(Lease * 3, TimeSpan.FromSeconds(5));
        Assert.False(IsLost(held), $"Three leases later the handle still holds the lock. Calls:\n{a.Fake.Log}");
        await held.DisposeAsync();
        await using var next = await b.Locks.TryAcquireAsync(Name);
        Assert.True(next is not null, "After the release the lock is free at once.");
    }

    public static TheoryData<string, string> Faults
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var operation in new[] { "acquire new", "acquire released", "acquire expired", "renew", "release", "run once" })
            {
                foreach (var fault in new[] { "failure", "lost answer", "crash before", "crash after" })
                {
                    data.Add(operation, fault);
                }
            }

            return data;
        }
    }

    [StorageTheory, MemberData(nameof(Faults))]
    [Trait("Rule", "L-11")]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-3")]
    [Trait("Rule", "L-6")]
    [Trait("Rule", "L-7")]
    [Trait("Rule", "L-10")]
    [Trait("Rule", "B-8")]
    public async Task A_fault_at_any_call_never_gives_the_lock_to_two_and_frees_it_within_a_lease(string operation, string fault)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 50, $"{operation}: more than 50 backend calls.");
            await using var test = new LockFaultTests();
            test.Env.TrackFlow();
            var calls = await test.RunWithFaultAsync(operation, fault, n);
            if (calls < n)
            {
                break;
            }
        }
    }

    /// <summary>Runs the operation with a fault at its n-th backend call, checks the lock afterwards and returns the number of calls of the operation.</summary>
    private async Task<int> RunWithFaultAsync(string operation, string fault, int n)
    {
        var handles = new List<ILockHandle>();
        var host = Instance();
        ILockHandle? held = null;
        switch (operation)
        {
            case "acquire released":
                await (await Instance().Locks.TryAcquireAsync(Name))!.DisposeAsync();
                break;
            case "acquire expired":
                handles.Add(Check.NotNull(await Frozen().Locks.TryAcquireAsync(Name), "The lock is free."));
                await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
                break;
            case "renew" or "release":
                handles.Add(held = Check.NotNull(await host.Locks.TryAcquireAsync(Name), "The lock is free."));
                await AdvanceAsync(TimeSpan.FromSeconds(5));
                break;
        }

        var active = true;
        var error = new InvalidDataException("injected");
        switch (fault)
        {
            case "failure":
                host.Fake.FailBefore(_ => active, error, n);
                break;
            case "lost answer":
                host.Fake.FailAfter(_ => active, error, n);
                break;
            case "crash before":
                host.Fake.CrashBefore(_ => active, n);
                break;
            default:
                host.Fake.CrashAfter(_ => active, n);
                break;
        }

        var before = host.Fake.Calls.Count;
        var workDone = false;
        OnceResult? once = null;
        ILockHandle? got = null;
        var exception = operation switch
        {
            "renew" => await Check.Capture(() => held!.RenewAsync()),
            "release" => await Check.Capture(async () => await held!.DisposeAsync()),
            "run once" => await Check.Capture(async () => once = await host.Locks.RunOnceAsync(Name, _ => Task.FromResult(workDone = true), TimeSpan.Zero)),
            _ => await Check.Capture(async () => got = await host.Locks.TryAcquireAsync(Name)),
        };
        active = false;
        var calls = host.Fake.Calls.Count - before;
        var what = $"{operation}, {fault} at call {n}: {(host.Fake.Calls.Count > before + n - 1 ? host.Fake.Calls[before + n - 1] : "(none)")}. Outcome: {exception?.GetType().Name ?? once?.ToString() ?? (got is null ? "no handle" : "handle")}. Calls:\n{host.Fake.Log}\n";
        if (got is not null)
        {
            handles.Add(got);
        }

        Assert.True(exception is null or LockLostException or SimulatedCrashException || ReferenceEquals(exception, error), $"{what}Only the exception of the backend or LockLostException may come out, not {exception}");
        if (fault == "failure" && calls >= n && operation is not ("release" or "run once"))
        {
            Assert.True(ReferenceEquals(exception, error), $"{what}A call of the backend failed and nothing shows that the lock is held with the new expiry, so its exception passes through (B-6, L-11).");
        }

        if (operation == "release")
        {
            Assert.True(exception is null, $"{what}Disposing never throws (L-6).");
            Assert.True(IsLost(held!), $"{what}Lost must be cancelled when the handle is disposed (L-5).");
        }

        if (operation == "run once")
        {
            await AssertRunOnceAsync(once, workDone, what);
            return calls;
        }

        // Never two live holders: whenever another instance gets the lock, every earlier handle must be lost or expired.
        await AssertSafeAsync(handles, $"{what}At once: ");
        await AdvanceAsync(Lease * 2, TimeSpan.FromSeconds(5));
        await AssertSafeAsync(handles, $"{what}Two leases later, with the handles still open: ");

        // The lock becomes free at the latest a lease after the last holder let go.
        foreach (var handle in handles)
        {
            await handle.DisposeAsync();
        }

        await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        var free = await Instance().Locks.TryAcquireAsync(Name);
        Assert.True(free is not null, $"{what}Every handle is disposed and a lease has passed, so the lock must be free.");
        AssertFencing([.. handles, free], what);
        await free.DisposeAsync();
        return calls;
    }

    private async Task AssertSafeAsync(List<ILockHandle> handles, string what)
    {
        var other = await Instance().Locks.TryAcquireAsync(Name);
        if (other is null)
        {
            return;
        }

        foreach (var earlier in handles)
        {
            Assert.True(IsLost(earlier) || earlier.ExpiresAt <= Now, $"{what}Another instance got the lock (token {other.FencingToken}) while an earlier handle (token {earlier.FencingToken}, ExpiresAt {earlier.ExpiresAt:O}, now {Now:O}) is neither lost nor expired: two live holders.");
        }

        handles.Add(other);
        AssertFencing(handles, what);
    }

    private static void AssertFencing(IReadOnlyList<ILockHandle> handles, string what)
    {
        var tokens = handles.Select(h => h.FencingToken).ToList();
        Assert.True(tokens.Zip(tokens.Skip(1)).All(p => p.Second > p.First), $"{what}Fencing tokens must grow with every acquisition (L-7), in order: {string.Join(", ", tokens)}.");
    }

    private async Task AssertRunOnceAsync(OnceResult? once, bool workDone, string what)
    {
        Assert.True(once != OnceResult.AlreadyDone, $"{what}The id was never done before.");
        Assert.True(once != OnceResult.Ran || workDone, $"{what}Ran, but the work did not run.");

        // A lease later the lock of the id is free whatever happened, so another instance runs the work or finds it done.
        await AdvanceAsync(Lease + TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        var runs = 0;
        var next = await Instance().Locks.RunOnceAsync(Name, _ => Task.FromResult(++runs), TimeSpan.Zero);
        Assert.True(next != OnceResult.Busy, $"{what}A lease later the lock of the id must be free, but the next RunOnceAsync returned Busy.");
        Assert.True(next != OnceResult.AlreadyDone || workDone, $"{what}The id is marked done, but its work never ran: a mark only after the work completed.");
        Assert.True(once != OnceResult.Ran || next == OnceResult.AlreadyDone, $"{what}The first call reported Ran, so the id must be marked done, but the next call returned {next}.");
        Check.Equal(next == OnceResult.Ran ? 1 : 0, runs, $"{what}Runs of the next call.");
    }
}
