using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A message an app sent as bare PascalCase JSON before it used the library.</summary>
public sealed record LegacyPhotoJob(string TenantId, string Prompt, string? RequestId = null)
{
    /// <summary>The parser an app would write: null for anything that is not one of these.</summary>
    public static LegacyPhotoJob? Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<LegacyPhotoJob>(text) is { TenantId: not null, Prompt: not null } job ? job : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ToLegacyText() => JsonSerializer.Serialize(this);
}

/// <summary>SPEC J-12 to J-15: messages without the library's envelope, received and sent.</summary>
[Trait("Area", "Jobs")]
public abstract class LegacyJobTests(StorageEnvironment environment) : JobTestBase(environment)
{
    private static readonly LegacyPhotoJob Job = new("t1", "a red fox", "req-42");

    private static void DeclareLegacy(JobQueueBuilder queue) =>
        queue.Job<LegacyPhotoJob>("photo-processing").AcceptLegacy(LegacyPhotoJob.Parse, j => j.RequestId).Job<Email>("email");

    private static void HandleLegacy(IServiceCollection services) => services
        .AddJobHandler<LegacyPhotoJob, ScriptedHandler<LegacyPhotoJob>>()
        .AddJobHandler<Email, ScriptedHandler<Email>>();

    private TestHost LegacyHost(JobScript script, Action<SentinelStorageOptions>? configure = null) => JobHost(script, DeclareLegacy, HandleLegacy, configure);

    private static string Sha256(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // J-12, J-13

    [StorageFact]
    [Trait("Rule", "J-12")]
    [Trait("Rule", "J-13")]
    public async Task A_message_of_the_old_producer_runs_as_a_job_with_the_id_the_selector_gives()
    {
        var script = new JobScript();
        var host = LegacyHost(script);
        await host.Jobs.SendRawAsync(Env.Queue, Job.ToLegacyText());
        var enqueuedAt = Now;

        var deliveries = await RunQueueAsync(host);

        Check.Sequence([JobOutcome.Completed], deliveries.Select(d => d.Outcome), $"Outcomes: {Describe(deliveries)}");
        var handled = Assert.Single(script.Handled);
        Check.Equal(Job, handled.Job, "The parsed job.");
        Check.Equal((Env.Queue, "photo-processing", "req-42", 1), (handled.Context.Queue, handled.Context.Kind, handled.Context.JobId, handled.Context.Attempt), "Queue, kind, job id of the selector, first attempt.");
        Assert.True((handled.Context.EnqueuedAt - enqueuedAt).Duration() < TimeSpan.FromMinutes(1), $"Enqueued at the time the message was sent or received, not {handled.Context.EnqueuedAt}.");
    }

    [StorageFact]
    [Trait("Rule", "J-13")]
    public async Task Without_an_id_from_the_selector_the_job_id_is_the_SHA_256_of_the_text()
    {
        var script = new JobScript();
        var host = JobHost(script, q => q.Job<LegacyPhotoJob>("photo-processing").AcceptLegacy(LegacyPhotoJob.Parse, j => j.RequestId).Job<Email>("email"), HandleLegacy);
        var noId = Job with { RequestId = null };
        var empty = Job with { RequestId = "" };
        var overlong = Job with { RequestId = new string('r', 101) };

        foreach (var job in new[] { noId, empty, overlong })
        {
            Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(job.ToLegacyText(), 1), $"Dispatch of {job}.");
        }

        Check.Sequence(
            [Sha256(noId.ToLegacyText()), Sha256(empty.ToLegacyText()), Sha256(new string('r', 101))],
            script.Handled.Select(h => h.Context.JobId),
            "Null and empty: the SHA-256 of the text; longer than 100 characters: the SHA-256 of the id.");
    }

    [StorageFact]
    [Trait("Rule", "J-13")]
    [Trait("Rule", "J-5")]
    public async Task Redeliveries_count_as_attempts_and_keep_the_job_id()
    {
        var script = new JobScript();
        var host = JobHost(script, q => q.Job<LegacyPhotoJob>("photo-processing").AcceptLegacy(LegacyPhotoJob.Parse).Job<Email>("email"), HandleLegacy);
        var text = Job.ToLegacyText();

        await host.Dispatcher.DispatchAsync(text, 1);
        await host.Dispatcher.DispatchAsync(text, 3);

        Check.Sequence([1, 3], script.Handled.Select(h => h.Context.Attempt), "The delivery count is the attempt.");
        Check.Equal(1, script.Handled.Select(h => h.Context.JobId).Distinct().Count(), "The same text has the same id.");
    }

    [StorageFact]
    [Trait("Rule", "J-13")]
    public async Task A_QueueMessage_gives_its_insertion_time_as_enqueue_time()
    {
        var script = new JobScript();
        var host = LegacyHost(script);
        var inserted = Now.AddMinutes(-7);
        var message = QueuesModelFactory.QueueMessage("id", "receipt", BinaryData.FromString(Job.ToLegacyText()), 2, Now, inserted, Now.AddDays(7));

        Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(message), "Dispatch.");

        var context = Assert.Single(script.Handled).Context;
        Check.Equal((inserted, 2), (context.EnqueuedAt, context.Attempt), "Insertion time and delivery count.");
    }

    [StorageFact]
    [Trait("Rule", "J-12")]
    public async Task A_message_bound_in_Base64_is_decoded_for_the_parser()
    {
        var script = new JobScript();
        var host = LegacyHost(script);

        Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(Convert.ToBase64String(Encoding.UTF8.GetBytes(Job.ToLegacyText())), 1), "Base64 text.");

        Check.Equal(Job, Assert.Single(script.Handled).Job, "The decoded job.");
    }

    [StorageFact]
    [Trait("Rule", "J-12")]
    [Trait("Rule", "J-7")]
    public async Task A_message_no_parser_takes_is_recorded_as_Unreadable_with_the_errors_of_parsers_that_threw()
    {
        var script = new JobScript();
        var host = JobHost(script, q => q
            .Job<LegacyPhotoJob>("photo-processing").AcceptLegacy<LegacyPhotoJob>(_ => throw new FormatException("parser exploded"))
            .Job<Email>("email").AcceptLegacy<Email>(_ => null), HandleLegacy);

        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync("not json at all", 2), "Dispatch.");

        Assert.Empty(script.Handled);
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal((FailureReason.Unreadable, "not json at all", 2, (string?)null), (failed.Reason, failed.Message, failed.Attempts, failed.Queue), "Reason, text, delivery count, no queue.");
        Check.Contains("parser exploded", failed.Error!, "The parser's exception is kept.");
        await Check.ThrowsAsync<InvalidOperationException>(() => host.FailedJobs.RetryAsync(failed.Id), "An Unreadable entry cannot be retried (J-7).");
    }

    [StorageFact]
    [Trait("Rule", "J-12")]
    public async Task Parsers_are_asked_in_the_order_of_declaration_and_one_that_throws_does_not_stop_the_others()
    {
        var script = new JobScript();
        var host = Host(s =>
        {
            s.AddSingleton(script).AddScoped<ScopedProbe>().AddStore<Note>(Table, Note.Declare);
            s.AddJobQueue(Env.Queue, q => q.Job<Payload>("payload").AcceptLegacy<Payload>(t => t.StartsWith('!') ? throw new FormatException("not mine") : null));
            s.AddJobQueue(Env.OtherQueue, q => q.Job<Email>("email").AcceptLegacy(t => new Email("first", t)));
            s.AddJobQueue(Env.Queue, q => q.Job<Thumbnail>("thumbnail").AcceptLegacy(t => new Thumbnail(t, 1)));
            s.AddJobHandler<Payload, ScriptedHandler<Payload>>().AddJobHandler<Email, ScriptedHandler<Email>>().AddJobHandler<Thumbnail, ScriptedHandler<Thumbnail>>();
        });

        Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync("!text", 1), "Dispatch.");

        var handled = Assert.Single(script.Handled);
        Check.Equal(new Email("first", "!text"), handled.Job, "The first parser that returns a job wins, across queues.");
        Check.Equal(Env.OtherQueue, handled.Context.Queue, "With the queue of its declaration.");
    }

    [StorageFact]
    [Trait("Rule", "J-12")]
    public async Task Messages_of_the_library_never_reach_the_parsers()
    {
        var script = new JobScript();
        var parsed = 0;
        var host = JobHost(script, q => q.Job<Email>("email").AcceptLegacy<Email>(_ =>
        {
            parsed++;
            return null;
        }), handlers: s => s.AddJobHandler<Email, ScriptedHandler<Email>>());
        await host.Jobs.EnqueueAsync(new Email("a", "b"));

        await RunQueueAsync(host);

        Check.Equal((1, 0), (script.Handled.Count, parsed), "The job ran, no parser was asked.");
    }

    [StorageFact]
    [Trait("Rule", "J-12")]
    [Trait("Rule", "J-2")]
    public void Wrong_declarations_are_a_StoreConfigurationException()
    {
        Check.Throws<StoreConfigurationException>(
            () => new ServiceCollection().AddJobQueue(Env.Queue, q => q.AcceptLegacy(LegacyPhotoJob.Parse)), "AcceptLegacy without Job<T>.");
        Check.Throws<StoreConfigurationException>(
            () => new ServiceCollection().AddJobQueue(Env.Queue, q => q.Job<Email>("email")).AddJobQueue(Env.Queue, q => q.AcceptLegacy<Email>(_ => null)),
            "Job<T> in another call of AddJobQueue.");
        Check.Throws<StoreConfigurationException>(
            () => new ServiceCollection().AddJobQueue(Env.Queue, q => q.Job<Email>("email").AcceptLegacy<Email>(_ => null).AcceptLegacy<Email>(_ => null)), "Twice for one type.");
        Check.Throws<ArgumentNullException>(() => new ServiceCollection().AddJobQueue(Env.Queue, q => q.Job<Email>("email").AcceptLegacy<Email>(null!)), "No parser.");

        var services = new ServiceCollection();
        Check.Throws<StoreConfigurationException>(() => services.AddJobQueue(Env.Queue, q => q.Job<Email>("email").AcceptLegacy<Thumbnail>(_ => null)), "A type of no Job<T> of the call.");
        services.AddJobQueue(Env.Queue, q => q.Job<Email>("email"));
    }

    // J-13, J-14: failures

    [StorageFact]
    [Trait("Rule", "J-13")]
    [Trait("Rule", "J-6")]
    public async Task A_failed_attempt_is_retried_as_a_library_message_with_the_same_job_id()
    {
        var script = new JobScript().SucceedAt(2);
        var host = LegacyHost(script);
        await host.Jobs.SendRawAsync(Env.Queue, Job.ToLegacyText());

        var deliveries = await RunQueueAsync(host);

        Check.Sequence([JobOutcome.RetryScheduled, JobOutcome.Completed], deliveries.Select(d => d.Outcome), $"Outcomes: {Describe(deliveries)}");
        Check.Sequence(["req-42", "req-42"], script.Handled.Select(h => h.Context.JobId), "The same job id.");
        Check.Sequence([1, 2], script.Handled.Select(h => h.Context.Attempt), "Attempts.");
        Check.Contains("$sentinel", deliveries[1].Message.Text, "The retry is a message of the library (J-3).");
    }

    [StorageFact]
    [Trait("Rule", "J-14")]
    [Trait("Rule", "J-6")]
    public async Task A_legacy_job_that_fails_for_good_is_recorded_with_its_text_and_retried_unchanged()
    {
        var failing = new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("bad prompt") };
        var host = LegacyHost(failing);
        var text = Job.ToLegacyText();

        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(text, 1), "Dispatch.");
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal((FailureReason.Permanent, text, Env.Queue, "photo-processing", "req-42"), (failed.Reason, failed.Message, failed.Queue, failed.Kind, failed.JobId), "Reason, original text, queue, kind, job id.");
        Check.Equal(1, failing.GivenUp.Count, "GiveUpAsync was called.");

        Assert.True(await host.FailedJobs.RetryAsync(failed.Id), "Retried.");
        var received = await ReceiveAsync();
        Check.Equal(text, received.Text, "The text goes back unchanged.");
        await Queue.DeleteAsync(received);
        var script = new JobScript();
        Check.Equal(JobOutcome.Completed, await LegacyHost(script).Dispatcher.DispatchAsync(received.Text, 1), "Its first delivery.");
        Check.Equal((1, "req-42"), (Assert.Single(script.Handled).Context.Attempt, script.Handled[0].Context.JobId), "It runs again from attempt 1 with its id.");
        Assert.Empty(await AllFailedAsync(host));
    }

    // J-15

    [StorageFact]
    [Trait("Rule", "J-15")]
    public async Task SendRawAsync_sends_the_text_unchanged()
    {
        var host = JobHost(new JobScript());
        const string text = "{\"Hello\":\"Grüße 😀\"}";

        var id = await host.Jobs.SendRawAsync(Env.OtherQueue, text);

        Assert.False(string.IsNullOrEmpty(id), "The queue's message id.");
        var received = Check.NotNull(await Queue.ReceiveAsync(Env.OtherQueue), "A message in the other queue.");
        Check.Equal(text, received.Text, "The text as the trigger binds it.");
    }

    [StorageFact]
    [Trait("Rule", "J-15")]
    public async Task A_raw_text_of_exactly_49152_bytes_is_sent_one_more_is_refused()
    {
        var host = JobHost(new JobScript());
        var largest = new string('ä', 49_152 / 2);

        await host.Jobs.SendRawAsync(Env.OtherQueue, largest);
        Check.Equal(largest, Check.NotNull(await Queue.ReceiveAsync(Env.OtherQueue), "Sent.").Text, "The largest text arrives whole.");

        await Check.ThrowsAsync<ArgumentException>(() => host.Jobs.SendRawAsync(Env.OtherQueue, largest + "a"), "49,153 bytes.");
    }

    [StorageFact]
    [Trait("Rule", "J-15")]
    [Trait("Rule", "J-4")]
    public async Task Invalid_raw_sends_are_refused_before_anything_is_sent()
    {
        var host = JobHost(new JobScript());
        await host.Jobs.EnqueueAsync(new Email("a", "b"));
        var envelope = (await ReceiveAsync()).Text;
        var queues = host.Jobs;

        await Check.ThrowsAsync<ArgumentException>(() => queues.SendRawAsync("Bad_Queue", "x"), "Invalid queue name.");
        await Check.ThrowsAsync<ArgumentException>(() => queues.SendRawAsync(Env.OtherQueue, ""), "Empty text.");
        await Check.ThrowsAsync<ArgumentException>(() => queues.SendRawAsync(Env.OtherQueue, "a\uD800b"), "Half of a surrogate pair.");
        await Check.ThrowsAsync<ArgumentException>(() => queues.SendRawAsync(Env.OtherQueue, envelope), "A text that reads as a library message.");
        await Check.ThrowsAsync<ArgumentException>(() => queues.SendRawAsync(Env.OtherQueue, "x", new JobOptions { JobId = "id" }), "A job id.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => queues.SendRawAsync(Env.OtherQueue, "x", new JobOptions { Delay = TimeSpan.FromSeconds(-1) }), "A negative delay.");
        await Check.ThrowsAsync<ArgumentException>(() => queues.SendRawAsync(Env.OtherQueue, "x", new JobOptions { Delay = TimeSpan.FromMinutes(1), TimeToLive = TimeSpan.FromMinutes(1) }), "Delay not shorter than the time to live.");
        await Check.ThrowsAsync<ArgumentNullException>(() => queues.SendRawAsync(Env.OtherQueue, null!), "Null text.");

        Check.Null(await Queue.ReceiveAsync(Env.OtherQueue), "Nothing was sent.");
    }

    [StorageFact]
    [Trait("Rule", "J-15")]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-9")]
    public async Task EnqueueRaw_sends_the_text_after_the_commit_and_its_check_message_finds_nothing()
    {
        var script = new JobScript();
        var host = LegacyHost(script);

        await host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "1")).EnqueueRaw(Env.Queue, Job.ToLegacyText()).CommitAsync();

        Check.NotNull(await host.Store<Note>().In("f").GetAsync("1"), "The record is written.");
        var deliveries = await RunQueueAsync(host);
        Check.Sequence([JobOutcome.Completed, JobOutcome.OutboxChecked], deliveries.Select(d => d.Outcome).OrderBy(o => o), $"The text and the check message in the declared queue: {Describe(deliveries)}");
        Check.Equal(Job, Assert.Single(script.Handled).Job, "The text ran as a legacy job.");
        Check.Equal(1, (await RawRowsAsync()).Count, "The outbox row is gone; only the record is left.");
    }

    [StorageFact]
    [Trait("Rule", "J-15")]
    public async Task EnqueueRaw_to_an_undeclared_queue_needs_OutboxCheckQueue()
    {
        var unit = JobHost(new JobScript()).Store<Note>().In("f").BeginUnitOfWork();
        Check.Throws<InvalidOperationException>(() => unit.EnqueueRaw(Env.OtherQueue, "x"), "Undeclared queue without OutboxCheckQueue.");
        Check.Throws<ArgumentException>(() => unit.EnqueueRaw("Bad_Queue", "x"), "Invalid queue name.");
        Check.Throws<ArgumentException>(() => unit.EnqueueRaw(Env.OtherQueue, ""), "Empty text.");

        var host = JobHost(new JobScript(), configure: o => o.OutboxCheckQueue = Env.Queue);
        await host.Store<Note>().In("f").BeginUnitOfWork().EnqueueRaw(Env.OtherQueue, "for the old consumer").CommitAsync();

        Check.Equal("for the old consumer", Check.NotNull(await Queue.ReceiveAsync(Env.OtherQueue), "The text.").Text, "The text is in its queue.");
        Check.Equal(JobOutcome.OutboxChecked, Assert.Single(await RunQueueAsync(host)).Outcome, "The check message went to OutboxCheckQueue.");
    }

    [StorageFact]
    [Trait("Rule", "J-15")]
    [Trait("Rule", "J-9")]
    public async Task EnqueueRaw_of_a_failed_commit_sends_nothing()
    {
        var host = JobHost(new JobScript(), configure: o => o.OutboxCheckQueue = Env.Queue);
        await host.Store<Note>().AddAsync(new Note("f", "1"));

        await Check.ThrowsAsync<DuplicateKeyException>(
            () => host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "1")).EnqueueRaw(Env.OtherQueue, "never").CommitAsync(), "The key is taken.");

        Check.Null(await Queue.ReceiveAsync(Env.OtherQueue), "No text.");
        Check.Sequence([JobOutcome.OutboxChecked], (await RunQueueAsync(host)).Select(d => d.Outcome), "Only the check message, which finds nothing.");
        Check.Null(await Queue.ReceiveAsync(Env.OtherQueue), "Still no text.");
    }
}

public sealed class LegacyJobTests_Fake() : LegacyJobTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class LegacyJobTests_Azurite() : LegacyJobTests(new AzuriteEnvironment());
