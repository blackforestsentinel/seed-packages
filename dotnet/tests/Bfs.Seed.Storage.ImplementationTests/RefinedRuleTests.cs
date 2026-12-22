using System.Text.Json;
using Azure;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>The rules refined after the first review: L-10, L-11, C-4, C-6, C-7, C-9, J-4, J-6 to J-9.</summary>
public sealed class RefinedRuleTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    private readonly JobLog log = new();
    private readonly Env env;

    public RefinedRuleTests() => env = new Env(s =>
    {
        Setup.Plain(s);
        s.AddSingleton(log);
        s.AddJobQueue("mail", q => q.Job<SendMail>("send-mail"));
        s.AddJobQueue("mail", q => q.Job<Resize>("resize"));
        s.AddJobHandler<SendMail, MailHandler>();
        s.AddJobHandler<Resize, ResizeHandler>();
    });

    private SentinelStorageOptions Options => env.Services.GetRequiredService<IOptions<SentinelStorageOptions>>().Value;

    private static Func<Call, Task> FailWhen(Func<Call, bool> condition, string message = "down") =>
        call => condition(call) ? throw new IOException(message) : Task.CompletedTask;

    private static bool IsLockWrite(Call call) => call is { Method: "Execute", Table: "sentinellocks" };

    [Fact]
    public async Task L11_a_failed_acquire_write_passes_its_exception_through()
    {
        env.Faults.Before = FailWhen(IsLockWrite, "write");
        Assert.Equal("write", (await Assert.ThrowsAsync<IOException>(() => env.Locks.TryAcquireAsync("n"))).Message);
        env.Faults.Reset();
        env.Faults.Before = FailWhen(IsLockWrite, "write");
        await Assert.ThrowsAsync<IOException>(() => env.Locks.AcquireAsync("n", TimeSpan.FromMinutes(1)));
        Assert.Single(env.Faults.Calls, IsLockWrite);

        // A lost answer with a failing read: still the exception of the write.
        env.Faults.Reset();
        var wrote = false;
        env.Faults.After = call => IsLockWrite(call) && !wrote && (wrote = true) ? throw new IOException("write") : Task.CompletedTask;
        env.Faults.Before = FailWhen(call => wrote && call.Method == "Get", "read");
        Assert.Equal("write", (await Assert.ThrowsAsync<IOException>(() => env.Locks.TryAcquireAsync("m"))).Message);

        // A lost answer whose write took effect: the handle.
        env.Faults.Reset();
        env.Faults.After = FailWhen(IsLockWrite, "write");
        var handle = await env.Locks.TryAcquireAsync("k");
        env.Faults.Reset();
        Assert.NotNull(handle);
        Assert.Equal(env.Time.GetUtcNow() + Lease, handle.ExpiresAt);
        Assert.Null(await env.Another().Locks.TryAcquireAsync("k"));
        await handle.DisposeAsync();
    }

    [Fact]
    public async Task L11_a_failed_renewal_write_passes_through_and_keeps_the_lease()
    {
        var handle = (await env.Locks.TryAcquireAsync("n"))!;
        var expiresAt = handle.ExpiresAt;
        env.Time.Advance(TimeSpan.FromSeconds(5));
        env.Faults.Before = FailWhen(IsLockWrite, "write");
        Assert.Equal("write", (await Assert.ThrowsAsync<IOException>(() => handle.RenewAsync())).Message);
        Assert.Equal(expiresAt, handle.ExpiresAt);
        Assert.False(handle.Lost.IsCancellationRequested);

        // Lost answer, failing read: the write's exception.
        env.Faults.Reset();
        env.Faults.After = FailWhen(IsLockWrite, "write");
        env.Faults.Before = FailWhen(call => call.Method == "Get", "read");
        Assert.Equal("write", (await Assert.ThrowsAsync<IOException>(() => handle.RenewAsync())).Message);
        Assert.False(handle.Lost.IsCancellationRequested);

        // Lost answer, the read shows the new expiry: renewed.
        env.Faults.Reset();
        env.Time.Advance(TimeSpan.FromSeconds(5));
        env.Faults.After = FailWhen(IsLockWrite, "write");
        await handle.RenewAsync();
        env.Faults.Reset();
        Assert.Equal(env.Time.GetUtcNow() + Lease, handle.ExpiresAt);
        await handle.RenewAsync();

        // Taken over, and the write fails: lost, and the write's exception.
        var row = env.Tables.Rows("sentinellocks").Single();
        await env.Tables.ExecuteAsync("sentinellocks", [new RowOperation(RowOperationKind.Replace, row.PartitionKey, row.RowKey,
            new Dictionary<string, object> { ["Holder"] = "other", ["Token"] = 7L, ["ExpiresAt"] = env.Time.GetUtcNow() + Lease }, ETag.All)]);
        env.Faults.Before = FailWhen(IsLockWrite, "write");
        await Assert.ThrowsAsync<IOException>(() => handle.RenewAsync());
        Assert.True(handle.Lost.IsCancellationRequested);
        env.Faults.Reset();
        await Assert.ThrowsAsync<LockLostException>(() => handle.RenewAsync());
        await handle.DisposeAsync();
    }

    [Fact]
    public async Task An_unconfirmed_own_write_does_not_look_like_a_takeover()
    {
        env.TrackFlow();
        async Task LoseAnswerAsync(ILockHandle handle)
        {
            env.Faults.After = FailWhen(IsLockWrite, "write");
            env.Faults.Before = FailWhen(call => call.Method == "Get", "read");
            await Assert.ThrowsAsync<IOException>(() => handle.RenewAsync());
            env.Faults.Reset();
        }

        var first = (await env.Locks.TryAcquireAsync("d"))!;
        await LoseAnswerAsync(first);
        await first.DisposeAsync();
        Assert.NotNull(await env.Another().Locks.TryAcquireAsync("d"));

        Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync("o", async _ =>
        {
            env.Faults.After = FailWhen(call => IsLockWrite(call) && call.Operations!.Count == 1, "write");
            env.Faults.Before = FailWhen(call => call.Method == "Get" && env.Faults.After is not null, "read");
            await AdvanceAsync(Lease / 3 + TimeSpan.FromSeconds(1));
            env.Faults.Reset();
        }));
        Assert.Contains(env.Tables.Rows("sentinellocks"), r => r.RowKey == "done");
    }

    /// <summary>Advances the clock at once; what its timers start is finished when this returns.</summary>
    private async Task AdvanceAsync(TimeSpan by)
    {
        await env.SettleAsync();
        env.Time.Advance(by);
        await env.SettleAsync();
    }

    [Fact]
    public async Task L10_a_lost_answer_of_the_mark_batch_reads_the_mark()
    {
        env.Faults.After = FailWhen(call => IsLockWrite(call) && call.Operations!.Count == 2, "mark");
        Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync("x", _ => Task.CompletedTask));
        env.Faults.Reset();
        Assert.Equal(OnceResult.AlreadyDone, await env.Locks.RunOnceAsync("x", _ => Task.CompletedTask));

        // The caller's token reaches the work.
        using var source = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Locks.RunOnceAsync("y", async token =>
        {
            source.Cancel();
            token.ThrowIfCancellationRequested();
            await Task.CompletedTask;
        }, cancellationToken: source.Token));
        Assert.Equal(OnceResult.Ran, await env.Locks.RunOnceAsync("y", _ => Task.CompletedTask, TimeSpan.Zero));
    }

    [Fact]
    public async Task L3_held_until_expires_at()
    {
        env.TrackFlow();
        var handle = (await env.Locks.TryAcquireAsync("n"))!;
        env.Faults.Before = FailWhen(IsLockWrite);
        await AdvanceAsync(Lease - TimeSpan.FromTicks(1));
        Assert.False(handle.Lost.IsCancellationRequested, "held until ExpiresAt");
        env.Faults.Reset();
        Assert.Null(await env.Another().Locks.TryAcquireAsync("n"));
        env.Faults.Before = FailWhen(IsLockWrite);
        await AdvanceAsync(TimeSpan.FromTicks(1));
        Assert.True(handle.Lost.IsCancellationRequested, "lost at ExpiresAt");
        env.Faults.Reset();
        Assert.NotNull(await env.Another().Locks.TryAcquireAsync("n"));
    }

    [Fact]
    public async Task C4_a_change_to_nothing_writes_nothing()
    {
        var key = new CounterKey("n", "s", CounterWindow.Day);
        env.Faults.Reset();
        Assert.Equal(0, await env.Counters.AddAsync(key, -3, null, "op"));
        Assert.Equal(0, await env.Counters.AddAsync(key, 0, null, "op2"));
        Assert.DoesNotContain(env.Faults.Calls, c => c.Method == "Execute");
        Assert.Empty(env.Tables.Rows("sentinelcounters"));
        Assert.Equal(2, await env.Counters.AddAsync(key, 2, null, "op"));
    }

    [Fact]
    public async Task C6_concurrent_repetitions_report_the_value_after_the_one_add()
    {
        for (var round = 0; round < 5; round++)
        {
            var key = new CounterKey("n", $"s{round}");
            await env.Counters.AddAsync(key, 2);
            var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Counters.AddAsync(key, 5, null, "same")));
            Assert.All(results, r => Assert.Equal(7, r));
            var limited = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Counters.TryAddAsync(key, 1, 100, "limited")));
            Assert.All(limited, r => Assert.Equal(new LimitResult(true, 8, 100, null), r));
            var all = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => env.Another().Counters.TryAddAllAsync([new CounterLimit(key, 100)], 1, "all")));
            Assert.All(all, r => Assert.Equal(9, r.Results[0].Value));
        }
    }

    [Fact]
    public async Task C7_repetitions_are_given_back_and_the_failing_counter_is_left_alone()
    {
        var a = new CounterKey("n", "a");
        var b = new CounterKey("n", "b");
        Assert.True((await env.Counters.TryAddAsync(a, 2, 10, "op")).Accepted);
        await env.Counters.AddAsync(b, 9);
        var refused = await env.Counters.TryAddAllAsync([new CounterLimit(a, 10), new CounterLimit(b, 10)], 2, "op");
        Assert.False(refused.Accepted);
        Assert.Equal(0, await env.Counters.GetAsync(a));
        Assert.DoesNotContain(env.Tables.Rows("sentinelcounters"), r => r.RowKey.StartsWith("o,"));

        // The add of b fails after taking effect: b keeps it, a is given back.
        env.Faults.After = FailWhen(call => call.Method == "Execute" && call.Operations!.Any(o => o.RowKey == "c,b"));
        await Assert.ThrowsAsync<IOException>(() => env.Counters.TryAddAllAsync([new CounterLimit(a, 10), new CounterLimit(b, 20)], 3, "x"));
        env.Faults.Reset();
        Assert.Equal((0L, 12L), (await env.Counters.GetAsync(a), await env.Counters.GetAsync(b)));
        Assert.True((await env.Counters.TryAddAllAsync([new CounterLimit(a, 10), new CounterLimit(b, 20)], 3, "x")).Accepted);
        Assert.Equal((3L, 12L), (await env.Counters.GetAsync(a), await env.Counters.GetAsync(b)));
    }

    [Fact]
    public async Task C9_every_window_counts_whatever_its_value()
    {
        var key = new CounterKey("p", "s", CounterWindow.Day);
        var old = env.Time.GetUtcNow().AddDays(-10);
        await env.Counters.AddAsync(key, 3, old);
        await env.Counters.AddAsync(key, -3, old);
        await env.Counters.AddAsync(key with { Scope = "t" }, 1, old.AddDays(1), "id");
        Assert.Equal(2, await env.Counters.PurgeAsync("p", env.Time.GetUtcNow()));
        Assert.Empty(env.Tables.Rows("sentinelcounters"));
    }

    [Fact]
    public async Task J4_delay_and_time_to_live_are_rounded_up_first()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromSeconds(59.5), TimeToLive = TimeSpan.FromSeconds(60) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromDays(7) + TimeSpan.FromMilliseconds(1) }));
        Assert.Throws<ArgumentException>(() => env.Store<Plain>().In("p").BeginUnitOfWork().Enqueue(new Resize(1), new JobOptions { Delay = TimeSpan.FromSeconds(59.5), TimeToLive = TimeSpan.FromSeconds(60) }));
        // Signs are checked before rounding.
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromTicks(-1) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { TimeToLive = TimeSpan.Zero }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { TimeToLive = TimeSpan.FromTicks(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => env.Store<Plain>().In("p").BeginUnitOfWork().Enqueue(new Resize(1), new JobOptions { Delay = TimeSpan.FromTicks(-1) }));
        Assert.Empty(env.Queues.Messages);
        await env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromTicks(1), TimeToLive = TimeSpan.FromTicks(1) + TimeSpan.FromSeconds(1) });
        Assert.Equal((TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)), (env.Queues.Messages[0].Delay, env.Queues.Messages[0].TimeToLive));
        env.Queues.Clear();

        await env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromSeconds(1.2), TimeToLive = TimeSpan.FromSeconds(0.1) + TimeSpan.FromSeconds(2) });
        var sent = Assert.Single(env.Queues.Messages);
        Assert.Equal((TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3)), (sent.Delay, sent.TimeToLive));

        env.Queues.Clear();
        await env.Store<Plain>().In("p").BeginUnitOfWork().Enqueue(new Resize(2), new JobOptions { Delay = TimeSpan.FromMilliseconds(10), JobId = "j" })
            .Enqueue(new Resize(3), new JobOptions { JobId = "j" }).CommitAsync();
        Assert.Contains(env.Queues.Messages, m => m.Delay == TimeSpan.FromSeconds(1) && m.Text.Contains("\"id\":2"));
        Assert.Equal(2, env.Queues.Messages.Count(m => m.Text.Contains("\"jobId\":\"j\"")));

        Options.JobRetryDelays = [TimeSpan.FromSeconds(0.5)];
        log.Behaviour = (_, _, _) => throw new TimeoutException();
        env.Queues.Clear();
        await env.Jobs.EnqueueAsync(new SendMail("a"));
        Assert.Equal(JobOutcome.RetryScheduled, await env.Dispatcher.DispatchAsync(env.Queues.Messages[0].Text, 1));
        Assert.Equal(TimeSpan.FromSeconds(1), env.Queues.Messages[^1].Delay);
    }

    [Fact]
    public async Task J6_no_retry_beyond_the_time_to_live()
    {
        log.Behaviour = (_, _, _) => throw new InvalidOperationException(new string('e', 40_000));
        await env.Jobs.EnqueueAsync(new SendMail("a"), new JobOptions { TimeToLive = TimeSpan.FromSeconds(30) });
        var message = env.Queues.Messages[0].Text;
        env.Queues.Clear();
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(message, 1));
        Assert.Empty(env.Queues.Messages);
        Assert.Single(log.GivenUp);
        var failed = Assert.Single((await env.FailedJobs.ListAsync(10)).Items);
        Assert.Equal((FailureReason.AttemptsExhausted, 1), (failed.Reason, failed.Attempts));
        Assert.InRange(failed.Error!.Length, 1, 30_000);

        // At or above the maximum counts as the last attempt.
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(message, 9));
        Assert.Equal(9, (await env.FailedJobs.ListAsync(10)).Items[0].Attempts);
    }

    [Fact]
    public async Task J7_retry_starts_afresh()
    {
        await env.Jobs.EnqueueAsync(new SendMail("a"), new JobOptions { JobId = "j", TimeToLive = TimeSpan.FromHours(1) });
        var message = env.Queues.Messages[0].Text;
        log.Behaviour = (_, _, _) => throw new PermanentJobException("no");
        await env.Dispatcher.DispatchAsync(message, 1);
        var id = (await env.FailedJobs.ListAsync(1)).Items[0].Id;
        env.Time.Advance(TimeSpan.FromHours(3));
        env.Queues.Clear();

        env.Faults.Before = FailWhen(call => call.Method == "Send");
        await Assert.ThrowsAsync<IOException>(() => env.FailedJobs.RetryAsync(id));
        env.Faults.Reset();
        Assert.Single((await env.FailedJobs.ListAsync(10)).Items);

        Assert.True(await env.FailedJobs.RetryAsync(id));
        var resent = Assert.Single(env.Queues.Messages);
        var json = JsonDocument.Parse(resent.Text).RootElement;
        Assert.Equal((1, "j"), (json.GetProperty("attempt").GetInt32(), json.GetProperty("jobId").GetString()));
        Assert.Equal(env.Time.GetUtcNow(), json.GetProperty("enqueuedAt").GetDateTimeOffset());
        Assert.Null(resent.TimeToLive);
        Assert.Empty((await env.FailedJobs.ListAsync(10)).Items);
        Assert.False(await env.FailedJobs.RetryAsync(id));
        Assert.False(await env.FailedJobs.RetryAsync(null!));
        Assert.False(await env.FailedJobs.DeleteAsync(null!));
        Assert.False(await env.FailedJobs.RetryAsync("x"));

        await env.Dispatcher.DispatchAsync("garbage", 4);
        Assert.Equal(4, (await env.FailedJobs.ListAsync(1)).Items[0].Attempts);
    }

    [Fact]
    public async Task J8_the_outbox_check_delay_is_checked_at_enqueue()
    {
        foreach (var delay in new[] { TimeSpan.Zero, TimeSpan.FromTicks(-1), TimeSpan.FromSeconds(-1), TimeSpan.FromDays(7) + TimeSpan.FromTicks(1), TimeSpan.FromDays(7.5) })
        {
            Options.OutboxCheckDelay = delay;
            Assert.Throws<InvalidOperationException>(() => env.Store<Plain>().In("p").BeginUnitOfWork().Enqueue(new Resize(1)));
            await env.Jobs.EnqueueAsync(new Resize(1));
        }

        Options.OutboxCheckDelay = TimeSpan.FromSeconds(0.5);
        env.Queues.Clear();
        await env.Store<Plain>().In("p").BeginUnitOfWork().Enqueue(new Resize(1)).CommitAsync();
        Assert.Equal((TimeSpan.FromSeconds(1), (TimeSpan?)null), (env.Queues.Messages[0].Delay, env.Queues.Messages[0].TimeToLive));
    }

    [Fact]
    public async Task J9_after_commit_sends_ignore_the_token_and_a_lost_batch_answer_passes_through()
    {
        using var source = new CancellationTokenSource();
        env.Faults.After = call =>
        {
            if (call.Method == "Execute" && call.Table == "plain")
                source.Cancel();
            return Task.CompletedTask;
        };
        await env.Store<Plain>().In("p").BeginUnitOfWork().Add(new Plain("p", "1")).Enqueue(new Resize(1)).CommitAsync(source.Token);
        Assert.Equal(2, env.Queues.Messages.Count);
        Assert.DoesNotContain(env.Tables.Rows("plain"), r => r.RowKey.StartsWith('~'));

        env.Queues.Clear();
        env.Faults.Reset();
        env.Faults.After = FailWhen(call => call.Method == "Execute" && call.Table == "plain", "lost");
        await Assert.ThrowsAsync<IOException>(() => env.Store<Plain>().In("p").BeginUnitOfWork().Add(new Plain("p", "2")).Enqueue(new Resize(2)).CommitAsync());
        env.Faults.Reset();
        var check = Assert.Single(env.Queues.Messages);
        env.Queues.Clear();
        Assert.Equal(JobOutcome.OutboxChecked, await env.Dispatcher.DispatchAsync(check.Text, 1));
        Assert.Single(env.Queues.Messages);
        Assert.DoesNotContain(env.Tables.Rows("plain"), r => r.RowKey.StartsWith('~'));
    }

    [Fact]
    public void J2_declarations_add_up_and_kinds_are_ascii()
    {
        var services = new ServiceCollection().AddSentinelStorage();
        services.AddJobQueue("q-1", q => q.Job<SendMail>("a")).AddJobQueue("q-1", q => q.Job<Resize>("b"));
        Assert.Throws<StoreConfigurationException>(() => services.AddJobQueue("q-1", q => q.Job<Unhandled>("a")));
        Assert.Throws<StoreConfigurationException>(() => services.AddJobQueue("q-2", q => q.Job<Resize>("c")));
        Assert.Throws<StoreConfigurationException>(() => services.AddJobQueue("q-2", q => q.Job<Unhandled>("ä")));
        services.AddJobQueue("q-2", q => q.Job<Unhandled>("c"));
    }
}
