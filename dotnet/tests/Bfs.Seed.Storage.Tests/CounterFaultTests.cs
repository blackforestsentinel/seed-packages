namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// SPEC C-3, C-4, C-5, C-6, C-7, C-8, C-9, C-10: counters under contention and faults, and what they read and write.
/// Needs the log, faults and hooks of the fake.
/// </summary>
[Trait("Area", "Counters")]
public sealed class CounterFaultTests() : FakeStorageTest
{
    private DateTimeOffset Now => Time.GetUtcNow();

    private TestHost Instance() => Host(_ => { });

    private Func<BackendCall, bool> CounterWrite => c => c.Kind == CallKind.Execute && c.Target == Env.CountersTable;

    // C-3

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("TryAddAsync")]
    [InlineData("TryAddAllAsync, first counter")]
    [InlineData("TryAddAllAsync, second counter")]
    [Trait("Rule", "C-3")]
    public async Task A_call_that_loses_more_than_20_times_in_a_row_throws_CounterBusyException_and_adds_nothing(string call)
    {
        var (first, busy) = (new CounterKey("images", "t/u", CounterWindow.Hour), new CounterKey("images", "t", CounterWindow.Day));
        var target = call.EndsWith("first counter", StringComparison.Ordinal) ? first : busy;
        var host = Instance();
        var other = Instance().Counters;
        await other.AddAsync(first, 2);
        await other.AddAsync(busy, 3);
        var changes = 0;

        // Another instance changes the counter just before every write of this one.
        host.Fake.RunBefore(c => CounterWrite(c) && (call != "TryAddAllAsync, second counter" || changes > 0 || host.Fake.Calls.Count(CounterWrite) > 1), async () =>
        {
            await other.AddAsync(target, 1);
            changes++;
        }, times: int.MaxValue);
        var exception = await Check.ThrowsAsync<CounterBusyException>(() => call switch
        {
            "AddAsync" => host.Counters.AddAsync(busy, 5),
            "TryAddAsync" => host.Counters.TryAddAsync(busy, 5, 1_000_000),
            _ => host.Counters.TryAddAllAsync([new(first, 1_000_000), new(busy, 1_000_000)], 5),
        }, $"{call}: every write of this instance finds the counter changed by another.");

        Check.Equal(target, exception.Key, "Key of the exception.");
        Assert.True(changes > 20, $"CounterBusyException only after more than 20 lost attempts in a row, but the other instance changed the counter only {changes} times. Calls:\n{host.Fake.Log}");
        var expected = (target == busy ? 3 : 2) + changes;
        Check.Equal((long)expected, await other.GetAsync(target), $"The busy counter has only the {changes} adds of the other instance: nothing of the busy call.");
        if (target == busy && call.StartsWith("TryAddAllAsync", StringComparison.Ordinal))
        {
            Check.Equal(2L, await other.GetAsync(first), "The first counter accepted the amount before the second was busy; it must have been given back, as nothing was added.");
        }
    }

    [StorageFact]
    [Trait("Rule", "C-3")]
    public async Task A_few_conflicts_are_repeated_and_the_add_counts_once()
    {
        var key = new CounterKey("images", "t", CounterWindow.Day);
        var host = Instance();
        var other = Instance().Counters;
        host.Fake.RunBefore(CounterWrite, async () => await other.AddAsync(key, 10), times: 5);

        Check.Equal(55L, await host.Counters.AddAsync(key, 5), "Five conflicts with adds of 10 by another instance, then the add of 5 succeeds.");
        Check.Equal(55L, await other.GetAsync(key), "Value.");
    }

    // C-4, C-5

    [StorageFact]
    [Trait("Rule", "C-4")]
    [Trait("Rule", "C-5")]
    public async Task Adding_zero_and_a_refused_limited_add_write_nothing()
    {
        var key = new CounterKey("images", "t", CounterWindow.Day);
        var host = Instance();
        await host.Counters.AddAsync(key, 3);
        host.Fake.ClearLog();

        Check.Equal(3L, await host.Counters.AddAsync(key, 0), "Adding zero.");
        Check.Equal(0L, await host.Counters.AddAsync(new CounterKey("never", "t"), 0), "Adding zero to a counter never written.");
        Assert.False((await host.Counters.TryAddAsync(key, 1, 3)).Accepted, "3 + 1 is above the limit of 3.");
        Assert.False((await host.Counters.TryAddAllAsync([new(key, 3)], 1)).Accepted, "TryAddAllAsync refused by its only limit.");

        Check.Equal(3L, await host.Counters.AddAsync(key, 0, operationId: "zero"), "Adding zero with an operation id.");
        Check.Equal(0L, await host.Counters.AddAsync(new CounterKey("never", "t"), -2, operationId: "back"), "Taking away from a counter that is at zero, with an operation id.");
        Assert.False((await host.Counters.TryAddAsync(key, 1, 3, "refused")).Accepted, "A refused limited add with an operation id.");

        Assert.True(host.Fake.Calls.All(c => c.Kind != CallKind.Execute), $"Neither an add that changes nothing nor a refusal may write, with or without an operation id (C-4, C-5). Calls:\n{host.Fake.Log}");
    }

    // C-6

    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [Trait("Rule", "C-6")]
    [Trait("Rule", "B-6")]
    public async Task Without_an_operation_id_the_exception_passes_through_and_nothing_is_repeated(string fault)
    {
        var key = new CounterKey("images", "t", CounterWindow.Day);
        var host = Instance();
        var error = new InvalidDataException("injected");
        if (fault == "failure")
        {
            host.Fake.FailBefore(CounterWrite, error);
        }
        else
        {
            host.Fake.FailAfter(CounterWrite, error);
        }

        var exception = await Check.ThrowsAsync<InvalidDataException>(() => host.Counters.AddAsync(key, 5), $"The write fails ({fault}).");

        Assert.Same(error, exception);
        Check.Equal(fault == "failure" ? 0L : 5L, await Instance().Counters.GetAsync(key), fault == "failure" ? "The write did not take effect, and the library must not repeat it." : "The write took effect although its answer was lost; the library must not repeat it.");
    }

    [StorageTheory]
    [InlineData("AddAsync", "failure")]
    [InlineData("AddAsync", "lost answer")]
    [InlineData("TryAddAsync", "failure")]
    [InlineData("TryAddAsync", "lost answer")]
    [InlineData("TryAddAllAsync", "failure")]
    [InlineData("TryAddAllAsync", "lost answer")]
    [Trait("Rule", "C-6")]
    [Trait("Rule", "C-7")]
    public async Task With_an_operation_id_the_caller_can_repeat_a_call_that_failed(string call, string fault)
    {
        var (key, second) = (new CounterKey("images", "t", CounterWindow.Day), new CounterKey("images", "t", CounterWindow.Total));
        var host = Instance();
        var error = new InvalidDataException("injected");
        if (fault == "failure")
        {
            host.Fake.FailBefore(CounterWrite, error);
        }
        else
        {
            host.Fake.FailAfter(CounterWrite, error);
        }

        Func<ICounters, Task<long>> run = call switch
        {
            "AddAsync" => async c => await c.AddAsync(key, 5, operationId: "upload-1"),
            "TryAddAsync" => async c => (await c.TryAddAsync(key, 5, 100, "upload-1")).Value,
            _ => async c => (await c.TryAddAllAsync([new(key, 100), new(second, 100)], 5, "upload-1")).Results[0].Value,
        };

        var first = await Check.Capture(() => run(host.Counters));
        Assert.True(ReferenceEquals(first, error), $"The exception of the backend passes through (C-6), not {first?.ToString() ?? "no exception"}");
        Check.Equal(5L, await run(Instance().Counters), $"{call} with {fault} at its first write, repeated with the operation id by another instance.");

        Check.Equal(5L, await Instance().Counters.GetAsync(key), "The amount counts once.");
        if (call == "TryAddAllAsync")
        {
            Check.Equal(5L, await Instance().Counters.GetAsync(second), "The second counter counts it once.");
        }
    }

    // C-7

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task TryAddAll_gives_back_in_the_windows_it_added_to_even_if_the_clock_moved_on()
    {
        var (minute, total) = (new CounterKey("calls", "u", CounterWindow.Minute), new CounterKey("calls", "t"));
        var host = Instance();
        await host.Counters.AddAsync(minute, 3);
        await host.Counters.AddAsync(total, 5);
        var started = Now;
        host.Fake.ClearLog();

        // After the add to the minute counter the clock jumps two minutes on, before the total counter refuses.
        host.Fake.RunAfter(CounterWrite, () =>
        {
            Time.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        });
        var result = await host.Counters.TryAddAllAsync([new(minute, 10), new(total, 5)], 1);

        Assert.False(result.Accepted, "The total counter is at its limit.");
        Check.Equal(3L, await host.Counters.GetAsync(minute, started), "The amount must be given back to the minute in which it was added.");
        Check.Equal(0L, await host.Counters.GetAsync(minute, Now), "The minute of the give-back is untouched.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    [Trait("Rule", "C-5")]
    public async Task TryAddAll_takes_the_time_once_so_that_all_windows_belong_to_the_same_instant()
    {
        var (user, tenant, day) = (new CounterKey("calls", "u", CounterWindow.Minute), new CounterKey("calls", "t", CounterWindow.Minute), new CounterKey("calls", "t", CounterWindow.Day));
        var host = Instance();
        var started = Now;
        var minuteEnd = new DateTimeOffset(started.Ticks - (started.Ticks % TimeSpan.TicksPerMinute), TimeSpan.Zero).AddMinutes(1);

        // After the add to the first counter the clock jumps two minutes on, before the others are tried.
        host.Fake.RunAfter(CounterWrite, () =>
        {
            Time.Advance(TimeSpan.FromMinutes(2));
            return Task.CompletedTask;
        });
        var result = await host.Counters.TryAddAllAsync([new(user, 10), new(tenant, 10), new(day, 10)], 1);

        Assert.True(result.Accepted, "All limits allow the amount.");
        Check.Sequence([minuteEnd, minuteEnd, new DateTimeOffset(started.UtcDateTime.Date.AddDays(1), TimeSpan.Zero)], result.Results.Select(r => r.WindowEnd!.Value), "The time is taken once per call (C-7): the windows of all counters are those of the moment the call began.");
        Check.Equal((1L, 1L), (await host.Counters.GetAsync(user, started), await host.Counters.GetAsync(tenant, started)), "Both minute counters have the amount in the minute in which the call began.");
        Check.Equal((0L, 0L), (await host.Counters.GetAsync(user, Now), await host.Counters.GetAsync(tenant, Now)), "The minute after the jump is untouched.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task A_failed_give_back_does_not_fail_the_call()
    {
        var (user, tenant) = (new CounterKey("calls", "u", CounterWindow.Hour), new CounterKey("calls", "t", CounterWindow.Day));
        var host = Instance();
        await host.Counters.AddAsync(tenant, 5);
        host.Fake.FailBefore(CounterWrite, new Azure.RequestFailedException(503, "busy"), nth: 2, times: int.MaxValue);

        var result = await host.Counters.TryAddAllAsync([new(user, 10), new(tenant, 5)], 1);

        Assert.False(result.Accepted, "The tenant counter refuses; the give-back to the user counter fails, which must not fail the call.");
        Check.Equal(2, result.Results.Count, "Results.");
        Check.Equal(1L, await Instance().Counters.GetAsync(user), "The give-back failed, so the user counter keeps the amount.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    public async Task The_give_back_does_not_use_the_token_of_the_caller()
    {
        var (user, tenant) = (new CounterKey("calls", "u", CounterWindow.Hour), new CounterKey("calls", "t", CounterWindow.Day));
        var host = Instance();
        await host.Counters.AddAsync(tenant, 5);
        using var cancellation = new CancellationTokenSource();

        // The caller cancels just as the amount is given back.
        host.Fake.RunBefore(CounterWrite, () => cancellation.CancelAsync(), nth: 2);
        await Check.Capture(() => host.Counters.TryAddAllAsync([new(user, 10), new(tenant, 5)], 1, cancellationToken: cancellation.Token));

        Check.Equal(0L, await Instance().Counters.GetAsync(user), $"The give-back must not use the cancelled token of the caller. Calls:\n{host.Fake.Log}");
        Check.Equal(5L, await Instance().Counters.GetAsync(tenant), "The tenant counter refused.");
    }

    [StorageTheory]
    [InlineData("failure", null)]
    [InlineData("failure", "upload-1")]
    [InlineData("lost answer", null)]
    [InlineData("lost answer", "upload-1")]
    [Trait("Rule", "C-7")]
    [Trait("Rule", "B-6")]
    public async Task When_an_add_of_TryAddAll_fails_the_amount_is_given_back_to_the_counters_before_and_the_exception_passes_through(string fault, string? operationId)
    {
        var (user, tenant, global) = (new CounterKey("calls", "u", CounterWindow.Hour), new CounterKey("calls", "t", CounterWindow.Day), new CounterKey("calls", "all"));
        var host = Instance();
        var other = Instance().Counters;
        await other.AddAsync(user, 1);
        await other.AddAsync(tenant, 10);
        var error = new InvalidDataException("injected");

        // The write to the second counter fails, once; the first counter has accepted by then.
        if (fault == "failure")
        {
            host.Fake.FailBefore(CounterWrite, error, nth: 2);
        }
        else
        {
            host.Fake.FailAfter(CounterWrite, error, nth: 2);
        }

        var exception = await Check.Capture(() => host.Counters.TryAddAllAsync([new(user, 100), new(tenant, 100), new(global, 100)], 5, operationId));

        Assert.True(ReferenceEquals(exception, error), $"The exception of the add passes through (C-7), not {exception?.ToString() ?? "no exception"}. Calls:\n{host.Fake.Log}");
        Check.Equal(1L, await other.GetAsync(user), $"The amount was given back to the counter that had accepted before the failure. Calls:\n{host.Fake.Log}");
        var second = await other.GetAsync(tenant);
        if (fault == "failure")
        {
            Check.Equal(10L, second, "The failed add did not happen.");
        }
        else if (operationId is null)
        {
            Check.Equal(15L, second, "The add whose answer was lost happened; the counter whose add failed is left as it is (C-6, C-7).");
        }
        else
        {
            Check.Equal(15L, second, "The add whose answer was lost happened; the counter whose add failed is left as it is, with its id (C-7).");
        }

        Check.Equal(0L, await other.GetAsync(global), "The third counter was not reached.");
        if (operationId is null)
        {
            return;
        }

        // Giving back removed the id from the first counter: there the repetition is a new try, which a full counter refuses.
        await other.AddAsync(user, 99);
        var full = await other.TryAddAllAsync([new(user, 100), new(tenant, 100), new(global, 100)], 5, operationId);
        Assert.False(full.Accepted, "The give-back removed the operation id from the first counter, so the repetition is a new try there (C-7); the counter is full meanwhile and refuses.");
        Check.Equal(1, full.Results.Count, "Refused by the first counter.");

        // With room again, the repetition counts once in every counter, whether the failed add had happened or not.
        await other.AddAsync(user, -99);
        var repeated = await other.TryAddAllAsync([new(user, 100), new(tenant, 100), new(global, 100)], 5, operationId);
        Assert.True(repeated.Accepted, "The repetition with room in every counter.");
        Check.Equal((6L, 15L, 5L), (await other.GetAsync(user), await other.GetAsync(tenant), await other.GetAsync(global)), "Every counter has the amount exactly once.");
    }

    [StorageFact]
    [Trait("Rule", "C-7")]
    [Trait("Rule", "C-6")]
    public async Task A_repeated_TryAddAll_that_is_refused_gives_back_what_the_interrupted_first_call_had_added()
    {
        var (user, tenant) = (new CounterKey("calls", "u", CounterWindow.Hour), new CounterKey("calls", "t", CounterWindow.Day));
        CounterLimit[] limits = [new(user, 10), new(tenant, 10)];
        var other = Instance().Counters;
        await other.AddAsync(tenant, 8);
        var host = Instance();
        host.Fake.CrashAfter(CounterWrite);

        // The process dies after the add to the first counter: nothing is given back, the id is recorded there.
        await Check.ThrowsAsync<SimulatedCrashException>(() => host.Counters.TryAddAllAsync(limits, 5, "upload-1"), "The process crashes after the first add.");
        Check.Equal((5L, 8L), (await other.GetAsync(user), await other.GetAsync(tenant)), "The first counter has the amount, the second was not reached.");

        // Repeated: the first counter accepts again without adding, the second refuses (8 + 5 > 10).
        var refused = await other.TryAddAllAsync(limits, 5, "upload-1");

        Assert.False(refused.Accepted, "The second counter has no room.");
        Check.Sequence([true, false], refused.Results.Select(r => r.Accepted), "The first counter accepts the repetition, the second refuses.");
        Check.Equal((0L, 8L), (await other.GetAsync(user), await other.GetAsync(tenant)), "A counter that accepted a repetition without adding is given back too, and its id removed (C-7); otherwise the amount of a refused call would stay.");

        // The give-back removed the id, so with room the next repetition is a new try and counts once.
        await other.AddAsync(tenant, -3);
        Assert.True((await other.TryAddAllAsync(limits, 5, "upload-1")).Accepted, "Repeated with room in both counters.");
        Assert.True((await other.TryAddAllAsync(limits, 5, "upload-1")).Accepted, "Repeated once more.");
        Check.Equal((5L, 10L), (await other.GetAsync(user), await other.GetAsync(tenant)), "Both counters have the amount exactly once.");
    }

    // C-11, C-12

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "C-11")]
    [Trait("Rule", "C-12")]
    public async Task A_delete_that_fails_at_any_batch_is_finished_by_calling_it_again(bool byPrefix)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 20, "More than 20 batches.");
            await using var test = new CounterFaultTests();
            if (!await test.DeleteAfterFaultAsync(byPrefix, n))
            {
                Assert.True(n > 3, "Several batches were hit.");
                break;
            }
        }
    }

    /// <summary>Fails the n-th write of a delete and repeats it; false when the delete has fewer writes.</summary>
    private async Task<bool> DeleteAfterFaultAsync(bool byPrefix, int n)
    {
        var scope = new string('|', 90) + "1";
        var other = Instance().Counters;
        CounterKey[] keys = [new("n", scope), new("n", scope, CounterWindow.Day)];
        for (var i = 0; i < 105; i++)
        {
            await other.AddAsync(keys[0], 1, operationId: $"op{i}");
        }

        await other.AddAsync(keys[1], 1, operationId: "op");
        // As an older release left them: the operation ids carry no column, only the counters do.
        foreach (var row in (await RawRowsAsync(Env.CountersTable)).Where(r => r.RowKey.StartsWith("o,", StringComparison.Ordinal)))
        {
            await Raw.ExecuteAsync(Env.CountersTable, [new RowOperation(RowOperationKind.Upsert, row.PartitionKey, row.RowKey, new Dictionary<string, object> { ["Amount"] = 1L })]);
        }

        var host = Instance();
        host.Fake.FailBefore(CounterWrite, new InvalidDataException("injected"), n);
        Func<ICounters, Task<int>> delete = c => byPrefix ? c.DeleteByScopePrefixAsync("n", "|") : c.DeleteAsync("n", scope);
        if (await Check.Capture(() => delete(host.Counters)) is null)
        {
            return false;
        }

        await delete(Instance().Counters);

        Check.Equal(0, (await RawRowsAsync(Env.CountersTable)).Count, $"Nothing is left after the second call (fault at write {n}).");
        return true;
    }

    [StorageTheory]
    [InlineData("s")]
    [InlineData("||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||||")]
    [Trait("Rule", "C-11")]
    public async Task An_add_between_the_read_and_the_delete_leaves_no_operation_id_without_its_counter(string scope)
    {
        var key = new CounterKey("n", scope, CounterWindow.Day);
        var other = Instance().Counters;
        await other.AddAsync(key, 1, operationId: "before");
        var host = Instance();
        host.Fake.RunBefore(CounterWrite, async () => await other.AddAsync(key, 1, operationId: "between"));

        Check.Equal(1, await host.Counters.DeleteAsync("n", scope), "One window.");

        Check.Equal(0, (await RawRowsAsync(Env.CountersTable)).Count, "The counter and both ids are gone.");
    }

    [StorageFact]
    [Trait("Rule", "C-11")]
    public async Task A_counter_that_changes_before_every_delete_is_removed_after_20_conflicts()
    {
        var key = new CounterKey("n", "s", CounterWindow.Day);
        var other = Instance().Counters;
        await other.AddAsync(key);
        var host = Instance();
        var adds = 0;
        host.Fake.RunBefore(CounterWrite, async () =>
        {
            adds++;
            await other.AddAsync(key);
        }, times: int.MaxValue);

        Check.Equal(1, await host.Counters.DeleteAsync("n", "s"), "One window.");

        Check.Equal(21, adds, "Twenty conflicts, then an unconditional delete.");
        Check.Equal(0L, await other.GetAsync(key), "Deleted.");
    }

    public static TheoryData<string, bool> RepeatFaults
    {
        get
        {
            var data = new TheoryData<string, bool>();
            foreach (var fault in new[] { "failure", "lost answer", "crash before", "crash after", "cancellation" })
            {
                data.Add(fault, false);
                data.Add(fault, true);
            }

            return data;
        }
    }

    [StorageTheory, MemberData(nameof(RepeatFaults))]
    [Trait("Rule", "C-6")]
    [Trait("Rule", "C-7")]
    [Trait("Rule", "B-8")]
    public async Task After_a_fault_at_any_call_a_call_repeated_with_its_operation_id_counts_exactly_once(string fault, bool several)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 50, "More than 50 backend calls for one call.");
            await using var test = new CounterFaultTests();
            if (await test.RepeatAfterFaultAsync(fault, several, n) < n)
            {
                break;
            }
        }
    }

    /// <summary>Runs a limited add with an operation id and a fault at its n-th backend call, repeats it in another instance and returns the number of calls of the first.</summary>
    private async Task<int> RepeatAfterFaultAsync(string fault, bool several, int n)
    {
        CounterKey[] keys = several
            ? [new("calls", "u", CounterWindow.Hour), new("calls", "t", CounterWindow.Day), new("calls", "all")]
            : [new("calls", "u", CounterWindow.Hour)];
        long[] before = [10, 20, 30];
        var other = Instance().Counters;
        for (var i = 0; i < keys.Length; i++)
        {
            await other.AddAsync(keys[i], before[i]);
        }

        var host = Instance();
        var error = new InvalidDataException("injected");
        using var cancellation = new CancellationTokenSource();
        var active = true;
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
            case "crash after":
                host.Fake.CrashAfter(_ => active, n);
                break;
            default:
                host.Fake.RunBefore(_ => active, () => cancellation.CancelAsync(), n);
                break;
        }

        Func<ICounters, CancellationToken, Task<bool>> call = several
            ? async (c, token) => (await c.TryAddAllAsync([.. keys.Select(k => new CounterLimit(k, 1000))], 5, "upload-1", token)).Accepted
            : async (c, token) => (await c.TryAddAsync(keys[0], 5, 1000, "upload-1", token)).Accepted;
        bool? accepted = null;
        var exception = await Check.Capture(async () => accepted = await call(host.Counters, cancellation.Token));
        active = false;
        var calls = host.Fake.Calls.Count;
        var what = $"{(several ? "TryAddAllAsync on three counters" : "TryAddAsync")} with an operation id, {fault} at call {n}: {(calls >= n ? host.Fake.Calls[n - 1] : "(none)")}. Outcome: {exception?.GetType().Name ?? $"accepted: {accepted}"}. Calls:\n{host.Fake.Log}\n";

        Assert.True(exception is null or SimulatedCrashException or OperationCanceledException || ReferenceEquals(exception, error), $"{what}Only the exception of the backend may come out, not {exception}");
        Assert.True(exception is not null || accepted == true, $"{what}The limits allow the amount, so a call that returns must accept.");
        for (var i = 0; i < keys.Length; i++)
        {
            var value = await other.GetAsync(keys[i]);
            Assert.True(value == before[i] || value == before[i] + 5, $"{what}Counter {i + 1} was {before[i]} and may have the amount of 5 once or not at all, but is {value}.");
            Assert.True(exception is not null || value == before[i] + 5, $"{what}The call was accepted, but counter {i + 1} is {value}.");
        }

        Assert.True(await call(other, CancellationToken.None), $"{what}Repeated with its operation id by another instance.");
        for (var i = 0; i < keys.Length; i++)
        {
            Check.Equal(before[i] + 5, await other.GetAsync(keys[i]), $"{what}After the repetition counter {i + 1} has the amount exactly once (C-6): with an id the caller can repeat a call safely, whatever happened to the first.");
        }

        Assert.True(await call(other, CancellationToken.None), $"{what}Repeated once more.");
        Check.Equal(before[0] + 5, await other.GetAsync(keys[0]), $"{what}A further repetition adds nothing.");
        return calls;
    }

    // C-8, C-9

    [StorageFact]
    [Trait("Rule", "C-8")]
    [Trait("Rule", "C-9")]
    [Trait("Rule", "B-4")]
    public async Task History_and_purge_work_through_many_windows_and_short_or_empty_pages()
    {
        var key = new CounterKey("visits", "page", CounterWindow.Minute);
        var writer = Instance().Counters;
        var start = new DateTimeOffset(2025, 11, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 240; i++)
        {
            await writer.AddAsync(key, i + 1, start.AddMinutes(i), i % 3 == 0 ? $"op{i}" : null);
        }

        await writer.AddAsync(key with { Scope = "other" }, 7, start.AddMinutes(10), "op");
        var host = Instance();
        host.Fake.Paging = FakePaging.ShortAndEmpty;

        var history = await host.Counters.GetHistoryAsync(key, start, start.AddMinutes(240));
        Check.Sequence(Enumerable.Range(1, 240).Select(i => (long)i), history.Select(v => v.Value), "Values of 240 minutes, a third of them with operation ids recorded, read through pages of at most three rows of which every second is empty (B-4).");
        Check.Sequence(Enumerable.Range(0, 240).Select(i => (DateTimeOffset?)start.AddMinutes(i)), history.Select(v => v.WindowStart), "Their windows, in order.");

        Check.Equal(201, await host.Counters.PurgeAsync("visits", start.AddMinutes(200)), "200 windows of the counter ended at or before the time, and the one of the other scope: more than a batch holds, read through short and empty pages. Operation ids are not counted.");

        var after = await writer.GetHistoryAsync(key, start, start.AddMinutes(240));
        Check.Sequence(Enumerable.Range(1, 240).Select(i => i <= 200 ? 0L : i), after.Select(v => v.Value), "Windows 1 to 200 are gone, 201 to 240 are untouched.");
        Check.Equal(1L, await writer.AddAsync(key, 1, start, "op0"), "The operation ids of the purged windows are gone too: the add counts again, from zero.");
        Check.Equal(202L, await writer.AddAsync(key, 5, start.AddMinutes(201), "op201"), "The operation ids of the windows that stayed are still recorded.");
        Check.Equal(0, await host.Counters.PurgeAsync("visits", start.AddMinutes(1).AddTicks(-1)), "The window that was written again has not ended at that time.");
    }

    [StorageFact]
    [Trait("Rule", "C-8")]
    public async Task GetHistory_does_not_read_other_counters()
    {
        var key = new CounterKey("visits", "page", CounterWindow.Day);
        var writer = Instance().Counters;
        var day = new DateTimeOffset(2025, 11, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 10; i++)
        {
            await writer.AddAsync(key, i + 1, day.AddDays(i));
        }

        await FillOtherNamesAsync(writer, day);
        var host = Instance();

        var history = await host.Counters.GetHistoryAsync(key, day, day.AddDays(10));

        Check.Sequence(Enumerable.Range(1, 10).Select(i => (long)i), history.Select(v => v.Value), "Values of ten days.");
        Assert.True(host.Fake.RowsReturned <= 40, $"GetHistoryAsync of ten windows must read with point reads or ranges, not the {Storage.Rows(Env.CountersTable).Count} rows of the table; it read {host.Fake.RowsReturned}. Calls:\n{host.Fake.Log}");
    }

    [StorageFact]
    [Trait("Rule", "C-9")]
    public async Task Purge_reads_only_the_rows_of_the_name()
    {
        var writer = Instance().Counters;
        var old = new DateTimeOffset(2025, 11, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < 6; i++)
        {
            foreach (var scope in new[] { "t1", "t2", "t2/u" })
            {
                await writer.AddAsync(new CounterKey("images", scope, CounterWindow.Day), 1, old.AddDays(i * 10), i % 2 == 0 ? $"op{i}" : null);
            }
        }

        await writer.AddAsync(new CounterKey("images", "t1", CounterWindow.Day), 1);
        await writer.AddAsync(new CounterKey("images", "t1"), 1);
        await writer.AddAsync(new CounterKey("images", "t1", CounterWindow.Month), 1, old);
        var ownRows = Storage.Rows(Env.CountersTable).Count;
        await FillOtherNamesAsync(writer, old);
        var otherRows = Storage.Rows(Env.CountersTable).Count - ownRows;
        var host = Instance();

        await host.Counters.PurgeAsync("images", new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

        Assert.True(host.Fake.RowsReturned <= (3 * ownRows) + 10, $"PurgeAsync must read only the rows of its name ({ownRows}), not the {otherRows} rows of counters with names like it; it read {host.Fake.RowsReturned}. Calls:\n{host.Fake.Log}");
        for (var i = 0; i < 6; i++)
        {
            Check.Equal(0L, await writer.GetAsync(new CounterKey("images", "t2/u", CounterWindow.Day), old.AddDays(i * 10)), $"Purged window {i}.");
        }

        foreach (var name in OtherNames)
        {
            Check.Equal(1L, await writer.GetAsync(new CounterKey(name, "t1", CounterWindow.Minute), old), $"Counter of the name '{name}' after the purge.");
        }

        Check.Equal(1L, await writer.GetAsync(new CounterKey("images", "t1")), "The Total counter stays.");
        Check.Equal(1L, await writer.GetAsync(new CounterKey("images", "t1", CounterWindow.Day)), "The window of today stays.");
    }

    // C-10

    [StorageFact]
    [Trait("Rule", "C-10")]
    public async Task A_read_is_one_point_read()
    {
        var key = new CounterKey("images", "t", CounterWindow.Day);
        var host = Instance();
        await host.Counters.AddAsync(key, 2);
        host.Fake.ClearLog();

        Check.Equal(2L, await host.Counters.GetAsync(key), "Value.");
        Check.Equal(0L, await host.Counters.GetAsync(key with { Scope = "never" }), "Value of a counter never written.");

        Check.Sequence([CallKind.Get, CallKind.Get], host.Fake.Calls.Select(c => c.Kind), $"Each read is one point read. Calls:\n{host.Fake.Log}");
    }

    [StorageTheory]
    [InlineData(CounterWindow.Total)]
    [InlineData(CounterWindow.Minute)]
    [InlineData(CounterWindow.Week)]
    [Trait("Rule", "C-10")]
    public async Task A_plain_add_without_contention_is_one_read_and_one_conditional_write(CounterWindow window)
    {
        var key = new CounterKey("images", "t", window);
        var host = Instance();

        foreach (var (amount, what) in new[] { (3L, "first add"), (4L, "add to an existing counter"), (-2L, "negative add") })
        {
            host.Fake.ClearLog();
            await host.Counters.AddAsync(key, amount);
            var calls = host.Fake.Calls;

            Assert.True(calls.Count <= 2 && calls.Count(c => c.IsRead) <= 1 && calls.Count(c => c.Kind == CallKind.Execute) <= 1, $"{window}, {what}: at most one read and one write. Calls:\n{host.Fake.Log}");
            Assert.True(calls.Where(c => c.Kind == CallKind.Execute).SelectMany(c => c.Operations).All(o => o.Kind == RowOperationKind.Insert || (o.IfMatch is { } etag && etag != Azure.ETag.All)), $"{window}, {what}: the write must be conditional. Calls:\n{host.Fake.Log}");
        }

        Check.Equal(5L, await host.Counters.GetAsync(key), "Value.");
    }

    private static readonly string[] OtherNames = ["image", "imagesx", "images ", "images|", "images~", "imagez", "z"];

    /// <summary>Counters of names that sort around "images", 60 minute windows each.</summary>
    private static async Task FillOtherNamesAsync(ICounters counters, DateTimeOffset at)
    {
        foreach (var name in OtherNames)
        {
            for (var i = 0; i < 60; i++)
            {
                await counters.AddAsync(new CounterKey(name, "t1", CounterWindow.Minute), 1, at.AddMinutes(i));
            }
        }
    }
}
