using System.Text.Json;
using Azure.Storage.Queues.Models;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed record SendMail(string To, string Body = "");

public sealed record Resize(int Id);

public sealed record Unhandled(int Id);

/// <summary>What handlers did, and what they do next.</summary>
public sealed class JobLog
{
    public List<(object Job, JobContext Context, int Instance)> Handled { get; } = [];
    public List<(object Job, JobContext Context, Exception Exception)> GivenUp { get; } = [];
    public Func<object, JobContext, CancellationToken, Task>? Behaviour { get; set; }
    public Func<Exception, Task>? GiveUpBehaviour { get; set; }
    public int Instances;
}

public sealed class MailHandler(JobLog log) : IJobHandler<SendMail>
{
    private readonly int instance = Interlocked.Increment(ref log.Instances);

    public async Task HandleAsync(SendMail job, JobContext context, CancellationToken cancellationToken)
    {
        lock (log)
            log.Handled.Add((job, context, instance));
        if (log.Behaviour is { } behaviour)
            await behaviour(job, context, cancellationToken);
    }

    public async Task GiveUpAsync(SendMail job, JobContext context, Exception exception, CancellationToken cancellationToken)
    {
        lock (log)
            log.GivenUp.Add((job, context, exception));
        if (log.GiveUpBehaviour is { } behaviour)
            await behaviour(exception);
    }
}

public sealed class ResizeHandler(JobLog log) : IJobHandler<Resize>
{
    public Task HandleAsync(Resize job, JobContext context, CancellationToken cancellationToken)
    {
        lock (log)
            log.Handled.Add((job, context, 0));
        return log.Behaviour?.Invoke(job, context, cancellationToken) ?? Task.CompletedTask;
    }
}

public sealed class JobTests
{
    private readonly JobLog log = new();
    private readonly Env env;

    public JobTests() => env = new Env(Configure);

    private void Configure(IServiceCollection services)
    {
        Setup.Plain(services);
        services.AddSingleton(log);
        services.AddJobQueue("mail", q => q.Job<SendMail>("send-mail").Job<Unhandled>("unhandled"));
        services.AddJobQueue("images", q => q.Job<Resize>("resize"));
        services.AddJobHandler<SendMail, MailHandler>();
        services.AddJobHandler<Resize, ResizeHandler>();
        services.Configure<SentinelStorageOptions>(o => o.JobMaxAttempts = 3);
    }

    private static JsonElement Json(SentMessage message) => JsonDocument.Parse(message.Text).RootElement;

    private static bool IsCheck(SentMessage message) => message.Text.Contains("outbox-check", StringComparison.Ordinal);

    private List<SentMessage> Jobs(string queue = "mail") => [.. env.Queues.In(queue).Where(m => !IsCheck(m))];

    /// <summary>Delivers every message that becomes visible within the time, as a queue with a trigger does, also again after a throw.</summary>
    private async Task<List<(SentMessage Message, JobOutcome? Outcome, Exception? Exception)>> DrainAsync(Env env, string queue, TimeSpan? advance = null, int maxDeliveries = 10)
    {
        env.Time.Advance(advance ?? TimeSpan.Zero);
        var results = new List<(SentMessage, JobOutcome?, Exception?)>();
        var deliveries = new Dictionary<string, int>();
        while (env.Queues.Take(queue, env.Time.GetUtcNow()) is { } message)
        {
            var count = deliveries[message.Id] = deliveries.GetValueOrDefault(message.Id) + 1;
            try
            {
                results.Add((message, await env.Dispatcher.DispatchAsync(message.Text, count), null));
            }
            catch (Exception exception) when (exception is not StoreConfigurationException)
            {
                results.Add((message, null, exception));
                if (count < maxDeliveries)
                {
                    // Delivered again later, with the same id.
                    await env.Queues.SendAsync(queue, message.Text, null, null);
                    var again = env.Queues.Messages[^1];
                    deliveries[again.Id] = count;
                }
            }
        }

        return results;
    }

    [Fact]
    public void Declarations_are_validated()
    {
        static void Bad(Action<IServiceCollection> configure) =>
            Assert.Throws<StoreConfigurationException>(() => configure(new ServiceCollection().AddSentinelStorage()));

        foreach (var name in new[] { "ab", new string('a', 64), "Mail", "-mail", "mail-", "ma--il", "ma_il", "mäil", "" })
            Bad(s => s.AddJobQueue(name, q => q.Job<SendMail>("k")));
        foreach (var kind in new[] { "", new string('k', 101), "a b", "a/b", "ü", "a,b" })
            Bad(s => s.AddJobQueue("mail", q => q.Job<SendMail>(kind)));
        Bad(s => s.AddJobQueue("mail", q => q.Job<SendMail>("k").Job<Resize>("k")));
        Bad(s => s.AddJobQueue("mail", q => q.Job<SendMail>("a").Job<SendMail>("b")));
        Bad(s => s.AddJobQueue("mail", q => q.Job<SendMail>("a")).AddJobQueue("other", q => q.Job<SendMail>("a")));
        Bad(s => s.AddJobQueue("mail", q => q.Job<SendMail>("a")).AddJobQueue("mail", q => q.Job<Resize>("a")));
        new ServiceCollection().AddSentinelStorage()
            .AddJobQueue("a-1", q => q.Job<SendMail>(new string('k', 100))).AddJobQueue(new string('a', 63), q => q.Job<Resize>("A_b.c-1"));
    }

    [Fact]
    public async Task Handlers_are_validated_at_the_latest_at_the_first_dispatch()
    {
        var undeclared = new Env(s =>
        {
            s.AddSingleton(log);
            s.AddJobQueue("mail", q => q.Job<SendMail>("send-mail"));
            s.AddJobHandler<Resize, ResizeHandler>();
        });
        await Assert.ThrowsAsync<StoreConfigurationException>(async () => await undeclared.Dispatcher.DispatchAsync("{}", 1));
        var twice = new Env(s =>
        {
            s.AddSingleton(log);
            s.AddJobHandler<SendMail, MailHandler>();
            s.AddJobQueue("mail", q => q.Job<SendMail>("send-mail"));
            s.AddJobHandler<SendMail, MailHandler>();
        });
        await Assert.ThrowsAsync<StoreConfigurationException>(async () => await twice.Dispatcher.DispatchAsync("{}", 1));
    }

    [Fact]
    public async Task Enqueue_sends_one_message()
    {
        var id = await env.Jobs.EnqueueAsync(new SendMail("a@x"), new JobOptions { Delay = TimeSpan.FromMinutes(1), TimeToLive = TimeSpan.FromDays(30) });
        var message = Assert.Single(env.Queues.Messages);
        Assert.Equal(("mail", TimeSpan.FromMinutes(1), TimeSpan.FromDays(30)), (message.Queue, message.Delay, message.TimeToLive));
        var json = Json(message);
        Assert.Equal(("send-mail", id, 1), (json.GetProperty("kind").GetString(), json.GetProperty("jobId").GetString(), json.GetProperty("attempt").GetInt32()));
        Assert.Equal("a@x", json.GetProperty("job").GetProperty("to").GetString());
        Assert.Equal("given", await env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { JobId = "given" }));
        Assert.Equal((null, null), (env.Queues.Messages[^1].Delay, env.Queues.Messages[^1].TimeToLive));
        Assert.NotEqual(await env.Jobs.EnqueueAsync(new Resize(1)), await env.Jobs.EnqueueAsync(new Resize(1)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => env.Jobs.EnqueueAsync(new Plain("p", "k")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromDays(7.01) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromSeconds(-1) }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { TimeToLive = TimeSpan.Zero }));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { Delay = TimeSpan.FromHours(1), TimeToLive = TimeSpan.FromHours(1) }));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { JobId = "" }));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Jobs.EnqueueAsync(new Resize(1), new JobOptions { JobId = new string('x', 101) }));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Jobs.EnqueueAsync(new SendMail("a", new string('x', 30_000))));
        await Assert.ThrowsAsync<ArgumentException>(() => env.Jobs.EnqueueAsync(new SendMail("a", new string('€', 13_400))));
        await env.Jobs.EnqueueAsync(new SendMail("", new string('x', 29_980)), new JobOptions { Delay = TimeSpan.FromDays(7), JobId = new string('ü', 100) });
        await env.Jobs.EnqueueAsync(new SendMail("", new string('€', 13_300)));
        Assert.Equal(6, env.Queues.Messages.Count);

        env.Faults.Before = call => call.Method == "Send" ? throw new IOException("down") : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => env.Jobs.EnqueueAsync(new Resize(1)));
    }

    [Fact]
    public async Task Dispatch_runs_the_handler_in_a_scope()
    {
        var id = await env.Jobs.EnqueueAsync(new SendMail("a@x"));
        var enqueuedAt = env.Time.GetUtcNow();
        env.Time.Advance(TimeSpan.FromMinutes(1));
        var message = env.Queues.Messages[0];
        Assert.Equal(JobOutcome.Completed, await env.Dispatcher.DispatchAsync(message.Text, 1));
        Assert.Equal(JobOutcome.Completed, await env.Dispatcher.DispatchAsync(QueuesModelFactory.QueueMessage("1", "r", BinaryData.FromString(message.Text), 3)));
        Assert.Equal(2, log.Handled.Count);
        Assert.Equal(new SendMail("a@x"), log.Handled[0].Job);
        Assert.Equal(new JobContext(id, "mail", "send-mail", 1, 3, enqueuedAt), log.Handled[0].Context);
        Assert.Equal(3, log.Handled[1].Context.Attempt);
        Assert.True(log.Handled[1].Context.IsLastAttempt);
        Assert.NotEqual(log.Handled[0].Instance, log.Handled[1].Instance);

        // Base64 as received by a trigger that does not decode.
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(message.Text));
        Assert.Equal(JobOutcome.Completed, await env.Dispatcher.DispatchAsync(encoded, 1));
    }

    [Fact]
    public async Task Retries_with_delays_then_gives_up()
    {
        env.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SentinelStorageOptions>>().Value.JobRetryDelays = [TimeSpan.FromSeconds(10)];
        var id = await env.Jobs.EnqueueAsync(new SendMail("a@x"), new JobOptions { TimeToLive = TimeSpan.FromDays(2) });
        var enqueuedAt = env.Time.GetUtcNow();
        log.Behaviour = (_, _, _) => throw new TimeoutException("smtp");
        var first = env.Queues.Take("mail", env.Time.GetUtcNow())!;
        env.Time.Advance(TimeSpan.FromHours(1));
        Assert.Equal(JobOutcome.RetryScheduled, await env.Dispatcher.DispatchAsync(first.Text, 1));
        var second = Assert.Single(env.Queues.Messages);
        Assert.Equal((TimeSpan.FromSeconds(10), TimeSpan.FromDays(2)), (second.Delay, second.TimeToLive));
        Assert.Equal((2, id), (Json(second).GetProperty("attempt").GetInt32(), Json(second).GetProperty("jobId").GetString()));
        Assert.Equal(enqueuedAt, Json(second).GetProperty("enqueuedAt").GetDateTimeOffset());
        Assert.Empty(log.GivenUp);

        // A crash during attempt 2 makes the next delivery attempt 3, the last.
        env.Queues.Clear();
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(second.Text, 2));
        Assert.Empty(env.Queues.Messages);
        var givenUp = Assert.Single(log.GivenUp);
        Assert.Equal(3, givenUp.Context.Attempt);
        Assert.IsType<TimeoutException>(givenUp.Exception);
        var failed = Assert.Single((await env.FailedJobs.ListAsync(10)).Items);
        Assert.Equal(("mail", "send-mail", id, FailureReason.AttemptsExhausted, 3, second.Text), (failed.Queue, failed.Kind, failed.JobId, failed.Reason, failed.Attempts, failed.Message));
        Assert.Contains("smtp", failed.Error);
        Assert.Equal(env.Time.GetUtcNow(), failed.FailedAt);

        // Permanent: at once; GiveUp failing does not prevent recording.
        log.Behaviour = (_, _, _) => throw new PermanentJobException("bad address");
        log.GiveUpBehaviour = _ => throw new InvalidOperationException("give up failed");
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(first.Text, 1));
        Assert.Equal(FailureReason.Permanent, (await env.FailedJobs.ListAsync(10)).Items[0].Reason);

        // Recording fails: throws, so the message comes again, and GiveUp runs again then.
        env.Faults.Before = call => call is { Method: "Execute", Table: "sentinelfailedjobs" } ? throw new IOException("down") : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => env.Dispatcher.DispatchAsync(first.Text, 1));
        env.Faults.Before = null;
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(first.Text, 2));
        Assert.Equal(4, log.GivenUp.Count);
        Assert.Equal(3, (await env.FailedJobs.ListAsync(10)).Items.Count);

        // Sending the retry fails: throws.
        log.Behaviour = (_, _, _) => throw new TimeoutException();
        env.Faults.Before = call => call.Method == "Send" ? throw new IOException("down") : Task.CompletedTask;
        await Assert.ThrowsAsync<IOException>(() => env.Dispatcher.DispatchAsync(first.Text, 1));
        env.Faults.Before = null;

        // Cancellation passes through without retry or recording.
        using var source = new CancellationTokenSource();
        log.Behaviour = (_, _, token) =>
        {
            source.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };
        env.Queues.Clear();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => env.Dispatcher.DispatchAsync(second.Text, 5, source.Token));
        Assert.Empty(env.Queues.Messages);
        Assert.Equal(3, (await env.FailedJobs.ListAsync(10)).Items.Count);
    }

    [Fact]
    public async Task Retry_delays_follow_the_list()
    {
        env.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<SentinelStorageOptions>>().Value.JobMaxAttempts = 6;
        log.Behaviour = (_, _, _) => throw new TimeoutException();
        await env.Jobs.EnqueueAsync(new SendMail("a@x"));
        var delays = new List<TimeSpan?>();
        while (env.Queues.Take("mail", DateTimeOffset.MaxValue) is { } message && await env.Dispatcher.DispatchAsync(message.Text, 1) == JobOutcome.RetryScheduled)
            delays.Add(env.Queues.Messages[^1].Delay);
        Assert.Equal([TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30)], delays);
        Assert.Equal(6, log.Handled.Count);
        Assert.Single(log.GivenUp);
    }

    [Fact]
    public async Task Unreadable_and_unknown_messages_are_recorded()
    {
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync("not json", 2));
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync("{\"to\":\"x\"}", 1));
        await env.Jobs.EnqueueAsync(new Unhandled(1));
        var unhandled = env.Queues.Messages[^1].Text;
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(unhandled, 1));
        var other = new Env(s => s.AddJobQueue("mail", q => q.Job<SendMail>("send-mail")), env);
        await env.Jobs.EnqueueAsync(new SendMail("a"), new JobOptions { JobId = "j1", TimeToLive = TimeSpan.FromHours(5) });
        var mail = env.Queues.Messages[^1].Text;
        env.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(JobOutcome.Failed, await other.Dispatcher.DispatchAsync(mail, 1));
        env.Time.Advance(TimeSpan.FromSeconds(1));
        var broken = mail.Replace("\"to\":\"a\"", "\"to\":42");
        Assert.Equal(JobOutcome.Failed, await env.Dispatcher.DispatchAsync(broken, 1));
        Assert.Empty(log.Handled);

        var items = (await env.FailedJobs.ListAsync(10)).Items;
        Assert.Equal([FailureReason.Unreadable, FailureReason.UnknownKind, FailureReason.UnknownKind, FailureReason.Unreadable, FailureReason.Unreadable], items.Select(i => i.Reason));
        Assert.Equal(("not json", null, null, null), (items[4].Message, items[4].Queue, items[4].Kind, items[4].JobId));
        Assert.Equal(("mail", "send-mail", "j1"), (items[1].Queue, items[1].Kind, items[1].JobId));

        env.Queues.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => env.FailedJobs.RetryAsync(items[4].Id));
        Assert.True(await env.FailedJobs.RetryAsync(items[1].Id));
        Assert.False(await env.FailedJobs.RetryAsync(items[1].Id));
        var resent = Assert.Single(env.Queues.Messages);
        Assert.Equal(("mail", null, null), (resent.Queue, resent.Delay, resent.TimeToLive));
        Assert.Equal((1, "j1"), (Json(resent).GetProperty("attempt").GetInt32(), Json(resent).GetProperty("jobId").GetString()));
        Assert.Equal(JobOutcome.Completed, await env.Dispatcher.DispatchAsync(resent.Text, 1));
        Assert.Equal(4, (await env.FailedJobs.ListAsync(10)).Items.Count);
        Assert.True(await env.FailedJobs.DeleteAsync(items[0].Id));
        Assert.False(await env.FailedJobs.DeleteAsync(items[0].Id));
        Assert.False(await env.FailedJobs.DeleteAsync("nonsense/#"));
        Assert.False(await env.FailedJobs.RetryAsync("nonsense"));
    }

    [Fact]
    public async Task Failed_jobs_page_and_purge()
    {
        var times = new List<DateTimeOffset>();
        for (var i = 0; i < 25; i++)
        {
            await env.Dispatcher.DispatchAsync($"garbage {i}", 1);
            times.Add(env.Time.GetUtcNow());
            env.Time.Advance(TimeSpan.FromMinutes(1));
        }

        var seen = new List<string>();
        string? cursor = null;
        var other = env.Another();
        do
        {
            var page = await other.FailedJobs.ListAsync(10, cursor);
            Assert.Equal(page.Cursor is null ? 5 : 10, page.Items.Count);
            seen.AddRange(page.Items.Select(i => i.Message));
            cursor = page.Cursor;
            other = other.Another();
        }
        while (cursor is not null);
        Assert.Equal(Enumerable.Range(0, 25).Reverse().Select(i => $"garbage {i}"), seen);
        Assert.Null((await env.FailedJobs.ListAsync(25)).Cursor);
        Assert.NotNull((await env.FailedJobs.ListAsync(24)).Cursor);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.FailedJobs.ListAsync(0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => env.FailedJobs.ListAsync(1001));
        foreach (var bad in new[] { "", "x", "AAAAAAAAAAAAAAAA", "a b" })
            await Assert.ThrowsAsync<ArgumentException>(() => env.FailedJobs.ListAsync(10, bad));

        Assert.Equal(10, await env.FailedJobs.PurgeAsync(times[9]));
        Assert.Equal(15, (await env.FailedJobs.ListAsync(100)).Items.Count);
        Assert.Equal("garbage 10", (await env.FailedJobs.ListAsync(100)).Items[^1].Message);
        Assert.Equal(0, await env.FailedJobs.PurgeAsync(times[9]));
        Assert.All(env.Tables.Rows("sentinelfailedjobs"), r => Assert.True(r.PartitionKey.Length <= 512 && r.RowKey.Length <= 512));
    }

    [Fact]
    public async Task Outbox_commits_with_the_records()
    {
        env.Faults.Reset();
        await env.Store<Plain>().In("p").BeginUnitOfWork()
            .Add(new Plain("p", "1"))
            .Enqueue(new SendMail("a@x"), new JobOptions { JobId = "j", Delay = TimeSpan.FromMinutes(2) })
            .CommitAsync();
        Assert.Equal(["Send", "Execute", "Send", "Execute"], env.Faults.Calls.Select(c => c.Method));
        var batch = env.Faults.Calls[1].Operations!;
        Assert.Equal(2, batch.Count);
        Assert.StartsWith("~", batch[1].RowKey);
        Assert.Equal(RowOperationKind.Delete, env.Faults.Calls[3].Operations![0].Kind);
        Assert.Equal(batch[1].RowKey, env.Faults.Calls[3].Operations![0].RowKey);
        var check = env.Queues.Messages[0];
        Assert.True(IsCheck(check));
        Assert.Equal((TimeSpan.FromMinutes(5), (TimeSpan?)null), (check.Delay, check.TimeToLive));
        var job = env.Queues.Messages[1];
        Assert.Equal(("mail", TimeSpan.FromMinutes(2), "j"), (job.Queue, job.Delay, Json(job).GetProperty("jobId").GetString()));
        Assert.Single(env.Tables.Rows("plain"));

        // The check finds nothing to do.
        env.Queues.Clear();
        Assert.Equal(JobOutcome.OutboxChecked, await env.Dispatcher.DispatchAsync(check.Text, 1));
        Assert.Empty(env.Queues.Messages);

        // Only jobs.
        await env.Store<Plain>().In("p").BeginUnitOfWork().Enqueue(new Resize(1)).Enqueue(new SendMail("b")).CommitAsync();
        Assert.Equal(2, Jobs("mail").Count + Jobs("images").Count);
        Assert.Single(env.Tables.Rows("plain"));

        // A failed commit sends nothing, ever.
        env.Queues.Clear();
        await Assert.ThrowsAsync<DuplicateKeyException>(() => env.Store<Plain>().In("p").BeginUnitOfWork().Add(new Plain("p", "1")).Enqueue(new SendMail("c")).CommitAsync());
        var leftover = Assert.Single(env.Queues.Messages);
        Assert.True(IsCheck(leftover));
        await DrainAsync(env, "mail", TimeSpan.FromMinutes(6));
        Assert.Empty(env.Queues.Messages);
        Assert.Empty(log.Handled);

        // Counts for U-3, validated at Enqueue, finished after commit.
        var big = env.Store<Plain>().In("q").BeginUnitOfWork();
        for (var i = 0; i < 99; i++)
            big.Add(new Plain("q", $"{i}"));
        big.Enqueue(new Resize(1)).Enqueue(new Resize(2));
        env.Queues.Clear();
        Assert.Equal(101, (await Assert.ThrowsAsync<UnitOfWorkTooLargeException>(() => big.CommitAsync())).OperationCount);
        Assert.Empty(env.Queues.Messages);
        var work = env.Store<Plain>().In("q").BeginUnitOfWork();
        Assert.Throws<InvalidOperationException>(() => work.Enqueue(new Plain("q", "x")));
        Assert.Throws<ArgumentException>(() => work.Enqueue(new Resize(1), new JobOptions { JobId = "" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => work.Enqueue(new Resize(1), new JobOptions { Delay = TimeSpan.FromDays(8) }));
        Assert.Throws<ArgumentException>(() => work.Enqueue(new SendMail("x", new string('x', 30_001))));
        await work.Enqueue(new Resize(3)).CommitAsync();
        Assert.Throws<InvalidOperationException>(() => work.Enqueue(new Resize(4)));
        Assert.DoesNotContain(env.Tables.Rows("plain"), r => r.RowKey.StartsWith('~'));
    }

    [Fact]
    public async Task Outbox_rows_are_invisible_and_checked_later()
    {
        // The send after the commit fails: the row stays until the check.
        env.Faults.Before = call => call.Method == "Send" && !call.Detail.Contains("outbox-check") ? throw new IOException("down") : Task.CompletedTask;
        await env.Store<Plain>().In("p").BeginUnitOfWork().Add(new Plain("p", "1")).Enqueue(new SendMail("a"), new JobOptions { JobId = "j", TimeToLive = TimeSpan.FromHours(1) }).CommitAsync();
        await env.Store<Plain>().In("p").BeginUnitOfWork().Enqueue(new SendMail("b")).CommitAsync();
        env.Faults.Before = null;
        Assert.Equal(3, env.Tables.Rows("plain").Count);
        Assert.Single(await env.Store<Plain>().In("p").Query().ToListAsync());
        Assert.Equal(1, await env.Store<Plain>().QueryAllPartitions().AllowScan().CountAsync());
        Assert.Single(await env.Store<Plain>().In("p").Query().Where(p => p.Number == 0).ToListAsync());
        Assert.Null((await env.Store<Plain>().In("p").Query().PageAsync(1)).Cursor);

        var reindexed = new Env(s =>
        {
            Configure(s);
            s.AddScoped<IMigration>(_ => new Reindex());
        }, env);
        await reindexed.Migrations.RunAsync();
        Assert.Equal(3, env.Tables.Rows("plain").Count);

        var results = await DrainAsync(env, "mail", TimeSpan.FromMinutes(5));
        Assert.Equal([JobOutcome.OutboxChecked, JobOutcome.OutboxChecked, JobOutcome.Completed, JobOutcome.Completed], results.Select(r => r.Outcome));
        Assert.Equal(["a", "b"], log.Handled.Select(h => ((SendMail)h.Job).To).Order());
        Assert.Equal("j", log.Handled.Single(h => ((SendMail)h.Job).To == "a").Context.JobId);
        Assert.Single(env.Tables.Rows("plain"));
    }

    private sealed class Reindex : IMigration
    {
        public string Id => "reindex";

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => context.ReindexAsync<Plain>(cancellationToken);
    }

    public enum Fault
    {
        Fail,
        LoseAnswer,
        Crash,
    }

    public static TheoryData<Fault, bool> FaultCases() => new() { { Fault.Fail, true }, { Fault.LoseAnswer, true }, { Fault.Crash, true }, { Fault.Fail, false }, { Fault.LoseAnswer, false }, { Fault.Crash, false } };

    /// <summary>
    /// J-9 with a fault at every call of the commit, and then at every call of the dispatch of the check: a committed job is
    /// sent at least once, a job of a failed commit never, and no outbox row stays.
    /// </summary>
    [Theory]
    [MemberData(nameof(FaultCases))]
    public async Task Outbox_survives_a_fault_at_every_call(Fault fault, bool withRecord)
    {
        for (var number = 0; ; number++)
        {
            var log = new JobLog();
            var env = new Env(s =>
            {
                Configure(s);
                s.AddSingleton(log);
            });
            env.Faults.Reset();
            var hit = false;
            env.Faults.Before = call =>
            {
                if (call.Number == number && fault == Fault.Fail || call.Number >= number && fault == Fault.Crash)
                {
                    hit = true;
                    throw new IOException("before");
                }

                return Task.CompletedTask;
            };
            env.Faults.After = call => call.Number == number && fault == Fault.LoseAnswer && (hit = true) ? throw new IOException("after") : Task.CompletedTask;
            var work = env.Store<Plain>().In("p").BeginUnitOfWork();
            if (withRecord)
                work.Add(new Plain("p", "1"));
            var exception = await Record.ExceptionAsync(() => work.Enqueue(new SendMail("a"), new JobOptions { JobId = "j" }).CommitAsync());
            var calls = string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Detail}"));
            env.Faults.Reset();
            if (!hit)
            {
                Assert.Null(exception);
                return;
            }

            try
            {
                if (exception is not null)
                    Assert.IsType<IOException>(exception);
                var committed = env.Tables.Rows("plain").Count(r => r.RowKey == "1") == 1 || !withRecord && exception is null;
                var hadOutboxRow = env.Tables.Rows("plain").Any(r => r.RowKey.StartsWith("~o"));
                committed |= hadOutboxRow;

                // Every check is dispatched, with faults at each of its calls too: delivered again after a throw.
                var other = env.Another();
                env.Faults.Before = call => call.Number is 1 or 5 or 9 && fault != Fault.LoseAnswer ? throw new IOException("dispatch") : Task.CompletedTask;
                env.Faults.After = call => call.Number is 1 or 5 or 9 && fault == Fault.LoseAnswer ? throw new IOException("dispatch") : Task.CompletedTask;
                var results = await DrainAsync(other, "mail", TimeSpan.FromMinutes(6));
                env.Faults.Reset();
                results.AddRange(await DrainAsync(other, "mail", TimeSpan.FromMinutes(6)));
                calls += "\n" + string.Join("\n", results.Select(r => $"{r.Outcome} {r.Exception?.Message} {r.Message.Text}"));

                Assert.DoesNotContain(env.Tables.Rows("plain"), r => r.RowKey.StartsWith("~o"));
                if (committed)
                    Assert.Contains(log.Handled, h => h.Context.JobId == "j");
                else
                    Assert.Empty(log.Handled);
                if (exception is null)
                    Assert.True(committed);
            }
            catch (Exception problem)
            {
                throw new InvalidOperationException($"{fault} {withRecord} at {number}: {exception?.Message} {problem.Message}\n{calls}\n{string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Detail}"))}", problem);
            }
        }
    }
}
