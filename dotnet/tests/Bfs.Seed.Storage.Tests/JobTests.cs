using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// SPEC J: jobs from enqueueing to the handler, retries, failed jobs and the outbox of units of work. The queue is
/// delivered as the Functions host does it (<see cref="QueueDriver"/>), to the dispatcher of another app instance
/// than the one that sent, because messages are self-contained.
/// </summary>
[Trait("Area", "Jobs")]
public abstract class JobTests(StorageEnvironment environment) : JobTestBase(environment)
{
    // J-3, J-4, J-5

    [StorageFact]
    [Trait("Rule", "J-5")]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-4")]
    public async Task An_enqueued_job_reaches_its_handler_with_its_context()
    {
        var script = new JobScript();
        var enqueuedAt = Now;
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("ada@example.com", "Hello \"Ada\" 😀"));
        Assert.False(string.IsNullOrEmpty(id), "EnqueueAsync returns the job id.");
        Check.Equal(1, await Queue.CountAsync(Env.Queue), "One message is sent.");
        Time.Advance(TimeSpan.FromSeconds(3));

        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence([JobOutcome.Completed], deliveries.Select(d => d.Outcome), $"Outcomes: {Describe(deliveries)}");
        var handled = Assert.Single(script.Handled);
        Check.Equal(new Email("ada@example.com", "Hello \"Ada\" 😀"), handled.Job, "The job as enqueued.");
        Check.Equal(new JobContext(id, Env.Queue, "email", 1, MaxAttempts, enqueuedAt), handled.Context, "The context: job id, queue, kind, first attempt, JobMaxAttempts and the time of EnqueueAsync.");
        Assert.False(handled.Context.IsLastAttempt, "The first of five attempts is not the last.");
    }

    [StorageFact]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-4")]
    public async Task The_job_id_is_the_given_one_or_a_new_unique_one()
    {
        var script = new JobScript();
        var jobs = JobHost(new JobScript()).Jobs;

        var ids = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            ids.Add(await jobs.EnqueueAsync(new Thumbnail($"{i}.png", 100)));
        }

        var given = await jobs.EnqueueAsync(new Thumbnail("given.png", 100), new JobOptions { JobId = "thumbnail/given.png" });
        await RunQueueAsync(JobHost(script));

        Check.Equal(20, ids.Distinct().Count(), "Ids made by the library are unique.");
        Assert.True(ids.All(i => i.Length is >= 1 and <= 100), "Job ids have 1 to 100 characters.");
        Check.Equal("thumbnail/given.png", given, "A given job id is returned.");
        Check.Sequence(
            [.. ids, "thumbnail/given.png"],
            script.Handled.OrderBy(h => ((Thumbnail)h.Job).File == "given.png" ? 1000 : int.Parse(((Thumbnail)h.Job).File.Split('.')[0], System.Globalization.CultureInfo.InvariantCulture)).Select(h => h.Context.JobId),
            "Each handler sees the id that EnqueueAsync returned.");
    }

    [StorageFact]
    [Trait("Rule", "J-5")]
    public async Task Every_job_gets_a_handler_of_its_own_from_a_new_scope()
    {
        var script = new JobScript();
        var jobs = JobHost(new JobScript()).Jobs;
        await jobs.EnqueueAsync(new Email("a", "1"));
        await jobs.EnqueueAsync(new Email("b", "2"));
        await jobs.EnqueueAsync(new Thumbnail("c", 3));

        await RunQueueAsync(JobHost(script));

        Check.Equal(3, script.Handled.Count, "Three jobs handled.");
        Check.Equal(3, script.Handled.Select(h => h.Handler).Distinct().Count(), "Handlers are scoped: a new instance per job.");
        Check.Equal(3, script.Handled.Select(h => h.Probe).Distinct().Count(), "Each job is handled in a service scope of its own.");
    }

    [StorageFact]
    [Trait("Rule", "J-5")]
    public async Task The_dispatcher_takes_the_message_as_the_trigger_binds_it()
    {
        var script = new JobScript();
        await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "1"), new JobOptions { JobId = "bound" });
        var received = await ReceiveAsync();
        var message = QueuesModelFactory.QueueMessage(received.Id, received.Receipt, BinaryData.FromString(received.Text), 2, Now, Now, Now.AddDays(7));

        Check.Equal(JobOutcome.Completed, await JobHost(script).Dispatcher.DispatchAsync(message), "DispatchAsync of a QueueMessage.");

        var handled = Assert.Single(script.Handled);
        Check.Equal("bound", handled.Context.JobId, "Job id.");
        Check.Equal(2, handled.Context.Attempt, "The second delivery of the first attempt is attempt 2 (J-5).");
    }

    [StorageFact]
    [Trait("Rule", "J-3")]
    public async Task Jobs_are_serialized_with_JsonOptions()
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, Converters = { new JsonStringEnumConverter() } };
        var script = new JobScript();
        var bill = new Bill(new DateTime(2026, 2, 1, 8, 30, 0, DateTimeKind.Utc), Status.Archived, 12.345m, null);

        await JobHost(new JobScript(), configure: o => o.JsonOptions = options).Jobs.EnqueueAsync(bill);
        var text = (await ReceiveAsync()).Text;

        Check.Contains("due_at", text, "The job is serialized with JsonOptions, which name properties in snake case.");
        Assert.DoesNotContain("DueAt", text, StringComparison.Ordinal);
        Assert.DoesNotContain("dueAt", text, StringComparison.Ordinal);
        Check.Contains("Archived", text, "JsonOptions write enums as names.");
        using (JsonDocument.Parse(text))
        {
            // A message is JSON text.
        }

        Check.Equal(JobOutcome.Completed, await JobHost(script, configure: o => o.JsonOptions = options).Dispatcher.DispatchAsync(text, 1), "Dispatch.");
        Check.Equal(bill, Assert.Single(script.Handled).Job, "The job after the round trip.");
    }

    [StorageFact]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-1")]
    public async Task A_job_of_30000_characters_of_JSON_is_sent_and_one_of_more_is_an_ArgumentException()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var script = new JobScript();
        var host = JobHost(new JobScript(), configure: o => o.JsonOptions = options);
        var jobs = host.Jobs;
        var overhead = JsonSerializer.Serialize(new Payload(""), options).Length;
        var largest = new Payload(new string('x', 30_000 - overhead));
        Check.Equal(30_000, JsonSerializer.Serialize(largest, options).Length, "The JSON of the largest job.");

        await Check.ThrowsAsync<ArgumentException>(() => jobs.EnqueueAsync(largest with { Data = largest.Data + "x" }), "A job whose JSON has 30,001 characters.");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is sent for a job that is too large.");
        await jobs.EnqueueAsync(largest, new JobOptions { JobId = new string('i', 100) });
        await host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(largest, new JobOptions { JobId = new string('ö', 100) }).CommitAsync();
        await RunQueueAsync(JobHost(script, configure: o => o.JsonOptions = options));

        Check.Equal(2, script.Handled.Count, "A job of exactly 30,000 characters of JSON, with a job id of 100 characters, fits in a queue message, sent directly and through the outbox (J-8).");
        Assert.True(script.Handled.All(h => Equals(h.Job, largest)), "Both arrive whole.");
    }

    [StorageFact]
    [Trait("Rule", "J-4")]
    public async Task Delays_and_times_to_live_out_of_range_are_rejected_before_anything_is_sent()
    {
        var jobs = JobHost(new JobScript()).Jobs;
        var job = new Email("a", "b");

        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromDays(7).Add(TimeSpan.FromTicks(1)) }), "A delay above 7 days.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromTicks(-1) }), "A negative delay.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => jobs.EnqueueAsync(job, new JobOptions { TimeToLive = TimeSpan.Zero }), "A time to live of zero.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => jobs.EnqueueAsync(job, new JobOptions { TimeToLive = TimeSpan.FromSeconds(-1) }), "A negative time to live.");
        await Check.ThrowsAsync<ArgumentException>(() => jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromHours(1), TimeToLive = TimeSpan.FromHours(1) }), "A delay as long as the time to live.");
        await Check.ThrowsAsync<ArgumentException>(() => jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromHours(2), TimeToLive = TimeSpan.FromHours(1) }), "A delay longer than the time to live.");

        // Both are rounded up to whole seconds first (J-4), as the queue takes no fractions.
        await Check.ThrowsAsync<ArgumentException>(() => jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromSeconds(59.5), TimeToLive = TimeSpan.FromSeconds(60) }), "A delay of 59.5 seconds is one of 60, which is not shorter than the time to live of 60.");
        await Check.ThrowsAsync<ArgumentException>(() => jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromSeconds(0.2), TimeToLive = TimeSpan.FromSeconds(0.7) }), "A delay of 0.2 seconds and a time to live of 0.7 are both one second.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromDays(7).Add(TimeSpan.FromMilliseconds(1)) }), "A delay of 7 days and a millisecond is one of 7 days and a second.");
        Check.Throws<ArgumentException>(() => JobHost(new JobScript()).Store<Note>().In("f").BeginUnitOfWork().Enqueue(job, new JobOptions { Delay = TimeSpan.FromSeconds(59.5), TimeToLive = TimeSpan.FromSeconds(60) }), "The same at IUnitOfWork.Enqueue (J-8).");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is sent for rejected options.");

        await jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromDays(7) });
        await jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.Zero, TimeToLive = TimeSpan.FromHours(1) });
        await jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromMinutes(59), TimeToLive = TimeSpan.FromHours(1) });
        Check.Equal(3, await Queue.CountAsync(Env.Queue), "A delay of 7 days, one of zero and one shorter than the time to live are valid.");

        // Not counted: on Azurite these messages may have expired by the time the queue is asked.
        await jobs.EnqueueAsync(job, new JobOptions { TimeToLive = TimeSpan.FromSeconds(1) });
        await jobs.EnqueueAsync(job, new JobOptions { TimeToLive = TimeSpan.FromTicks(1) });
        await jobs.EnqueueAsync(job, new JobOptions { Delay = TimeSpan.FromSeconds(0.5), TimeToLive = TimeSpan.FromSeconds(1.5) });
    }

    [StorageFact]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-8")]
    public async Task Enqueueing_a_type_that_is_not_declared_is_an_InvalidOperationException()
    {
        var host = JobHost(new JobScript());

        await Check.ThrowsAsync<InvalidOperationException>(() => host.Jobs.EnqueueAsync(new Undeclared("x")), "EnqueueAsync: Undeclared is not declared with AddJobQueue.");
        Check.Throws<InvalidOperationException>(() => host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(new Undeclared("x")), "IUnitOfWork.Enqueue: Undeclared is not declared with AddJobQueue.");

        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is sent.");
    }

    [StorageFact]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-8")]
    public async Task A_job_id_of_1_to_100_characters_of_any_kind_works_and_others_are_an_ArgumentException()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var job = new Email("a", "b");

        foreach (var id in new[] { "", new string('i', 101) })
        {
            await Check.ThrowsAsync<ArgumentException>(() => host.Jobs.EnqueueAsync(job, new JobOptions { JobId = id }), $"EnqueueAsync with a job id of {id.Length} characters.");
            Check.Throws<ArgumentException>(() => host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(job, new JobOptions { JobId = id }), $"IUnitOfWork.Enqueue with a job id of {id.Length} characters.");
        }

        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is sent for an invalid job id.");

        string[] ids = ["x", new string('i', 100), string.Concat(Enumerable.Repeat("/\\#?%~|'\" ", 10)), "Größe 😀\nline\ttab\u0001", " "];
        await host.Jobs.EnqueueAsync(job, new JobOptions { JobId = ids[0] });
        await host.Jobs.EnqueueAsync(job, new JobOptions { JobId = ids[1] });
        await host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(job, new JobOptions { JobId = ids[2] }).Enqueue(job, new JobOptions { JobId = ids[3] }).Enqueue(job, new JobOptions { JobId = ids[4] }).CommitAsync();
        await RunQueueAsync(JobHost(script));

        Check.Sequence(ids.Order(StringComparer.Ordinal), script.Handled.Select(h => h.Context.JobId).Order(StringComparer.Ordinal), "Job ids of 1 and of 100 characters, and ids with characters that keys, JSON and XML do not take as they are, reach the handler unchanged.");
    }

    [StorageFact]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-1")]
    [Trait("Rule", "J-8")]
    public async Task A_job_of_40000_bytes_of_JSON_is_sent_and_one_of_more_is_an_ArgumentException()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        Action<SentinelStorageOptions> configure = o => o.JsonOptions = options;
        var script = new JobScript();
        var host = JobHost(new JobScript(), configure: configure);
        var room = 40_000 - Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new Payload(""), options));
        var largest = new Payload(new string('ä', room / 2) + new string('x', room % 2));
        var json = JsonSerializer.Serialize(largest, options);
        Check.Equal((40_000, true), (Encoding.UTF8.GetByteCount(json), json.Length <= 30_000), "The JSON of the largest job: 40,000 bytes in UTF-8 and fewer than 30,000 characters.");
        Payload[] tooLarge = [largest with { Data = largest.Data + "x" }, new Payload(new string('€', 13_400))];

        foreach (var job in tooLarge)
        {
            var bytes = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(job, options));
            await Check.ThrowsAsync<ArgumentException>(() => host.Jobs.EnqueueAsync(job), $"EnqueueAsync of a job whose JSON has {job.Data.Length + 11:N0} characters, but {bytes:N0} bytes in UTF-8.");
            Check.Throws<ArgumentException>(() => host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(job), $"IUnitOfWork.Enqueue of a job whose JSON has {bytes:N0} bytes in UTF-8.");
        }

        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is sent for a job that is too large.");
        await host.Jobs.EnqueueAsync(largest, new JobOptions { JobId = new string('ä', 100) });
        await host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(largest, new JobOptions { JobId = new string('ö', 100) }).CommitAsync();
        await RunQueueAsync(JobHost(script, configure: configure));

        Check.Equal(2, script.Handled.Count, "A job of exactly 40,000 bytes of JSON with a job id of 100 characters fits in a queue message of 64 KiB after Base64 (J-1), sent directly and through the outbox.");
        Assert.True(script.Handled.All(h => Equals(h.Job, largest)), "Both arrive whole.");
    }

    public static TheoryData<string, string> AwkwardContents => new()
    {
        { "backslashes", new string('\\', 14_990) },
        { "quotes", new string('"', 14_990) },
        { "line breaks", string.Concat(Enumerable.Repeat("\r\n", 7_495)) },
        { "markup", string.Concat(Enumerable.Repeat("<a href='x'>&amp;</a>", 1_300)) },
        { "umlauts", new string('ü', 19_900) },
        // JSON writes a character outside the basic plane as two escapes of six characters.
        { "emoji", string.Concat(Enumerable.Repeat("😀", 2_490)) },
        { "controls", new string('\u0001', 4_990) },
    };

    [StorageTheory, MemberData(nameof(AwkwardContents))]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-1")]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-7")]
    public async Task A_job_within_the_limits_fits_a_message_and_a_failed_job_entry_whatever_its_characters(string what, string data)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        Action<SentinelStorageOptions> configure = o => o.JsonOptions = options;
        var job = new Payload(data);
        var json = JsonSerializer.Serialize(job, options);
        Assert.True(json.Length <= 30_000 && Encoding.UTF8.GetByteCount(json) <= 40_000, $"The JSON of the job of {what} is within the limits of J-3: {json.Length:N0} characters, {Encoding.UTF8.GetByteCount(json):N0} bytes.");
        var failing = new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("not now") };
        var id = await JobHost(new JobScript(), configure: configure).Jobs.EnqueueAsync(job);

        var deliveries = await RunQueueAsync(JobHost(failing, configure: configure));

        Check.Sequence([JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"A job of {json.Length:N0} characters of {what} must fit in a queue message (J-1, J-3), reach its handler and, when that fails for good, fit in its entry: {Describe(deliveries)}");
        Check.Equal(job, Assert.Single(failing.Handled).Job, "The job arrives whole.");
        var host = JobHost(new JobScript(), configure: configure);
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal((id, deliveries[0].Message.Text), (failed.JobId, failed.Message), "The entry holds the job id and the message text as received, however long it is.");

        Assert.True(await host.FailedJobs.RetryAsync(failed.Id), "RetryAsync.");
        var script = new JobScript();
        await RunQueueAsync(JobHost(script, configure: configure));
        var handled = Assert.Single(script.Handled);
        Check.Equal(((object)job, id, 1), (handled.Job, handled.Context.JobId, handled.Context.Attempt), "Sent again from its entry the job arrives whole, as attempt 1 with its job id.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "J-1")]
    public async Task An_unreadable_message_of_the_largest_size_is_recorded_whole()
    {
        var host = JobHost(new JobScript());
        string[] texts = [new string('x', 48 * 1024), string.Concat(Enumerable.Repeat("{\"ä\":[", 48 * 1024 / 7 - 1))];
        Assert.True(texts.All(t => Encoding.UTF8.GetByteCount(t) <= 48 * 1024), "Both texts fit in a queue message.");

        foreach (var text in texts)
        {
            Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(text, 1), $"A message of {text.Length:N0} characters that is not one of the library.");
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        var failed = await AllFailedAsync(host);
        Check.Sequence(Enumerable.Reverse(texts).Select(t => (FailureReason.Unreadable, t.Length)), failed.Select(f => (f.Reason, f.Message.Length)), "Both are recorded as unreadable.");
        Assert.True(failed[0].Message == texts[1] && failed[1].Message == texts[0], "A queue message has up to 48 KiB of text (J-1); the entry holds it as received, although a single string column holds only 32,768 characters (B-3).");
    }

    [StorageFact]
    [Trait("Rule", "J-6")]
    public async Task An_exception_text_of_any_length_does_not_prevent_recording()
    {
        var script = new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("gone: " + new string('e', 300_000), new InvalidDataException(new string('i', 300_000))) };
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));

        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence([JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"The exception has a text of more than 600,000 characters, more than a table row holds; the job must be recorded nevertheless, or the message would come back forever: {Describe(deliveries)}");
        var failed = Assert.Single(await AllFailedAsync(JobHost(new JobScript())));
        Check.Equal((id, FailureReason.Permanent), (failed.JobId, failed.Reason), "Job id and reason of the entry.");
        Check.Contains("gone: eeeeeeee", failed.Error ?? "", "The entry holds the exception text, at least its beginning.");
        Assert.True(failed.Error!.Length <= 30_000, $"The exception text is shortened to at most 30,000 characters (J-6); the entry has {failed.Error.Length:N0}.");
    }

    // J-5, J-6

    [StorageFact]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-10")]
    public async Task A_failing_handler_is_tried_again_with_the_same_job_id_and_enqueue_time()
    {
        var script = new JobScript().SucceedAt(3);
        var enqueuedAt = Now;
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));

        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence([JobOutcome.RetryScheduled, JobOutcome.RetryScheduled, JobOutcome.Completed], deliveries.Select(d => d.Outcome), $"Two failures, then success: {Describe(deliveries)}");
        Check.Sequence([1, 2, 3], script.Handled.Select(h => h.Context.Attempt), "Attempts the handler saw.");
        Assert.True(script.Handled.All(h => h.Context.JobId == id && h.Context.EnqueuedAt == enqueuedAt && h.Context.Kind == "email"), "Every attempt has the job id, kind and enqueue time of the first.");
        Check.Equal(0, script.GivenUp.Count, "GiveUpAsync is not called for a job that succeeded.");
        Check.Equal(0, (await AllFailedAsync(JobHost(new JobScript()))).Count, "Nothing is recorded as failed.");
    }

    [StorageFact]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-7")]
    public async Task After_the_last_attempt_GiveUp_is_called_once_and_the_job_is_recorded()
    {
        var script = new JobScript();
        var thrown = new List<Exception>();
        script.OnHandle = (_, context, _) =>
        {
            var error = new InvalidDataException($"broken in attempt {context.Attempt}");
            thrown.Add(error);
            throw error;
        };
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Thumbnail("a.png", 10));

        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence([.. Enumerable.Repeat<JobOutcome?>(JobOutcome.RetryScheduled, MaxAttempts - 1), JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"Outcomes: {Describe(deliveries)}");
        var givenUp = Assert.Single(script.GivenUp);
        Check.Equal(MaxAttempts, givenUp.Context.Attempt, "GiveUpAsync is called in the last attempt.");
        Assert.True(givenUp.Context.IsLastAttempt, "IsLastAttempt in GiveUpAsync.");
        Assert.Same(thrown[^1], givenUp.Exception);
        var failed = Assert.Single(await AllFailedAsync(JobHost(new JobScript())));
        Check.Equal((Env.Queue, "thumbnail", id, FailureReason.AttemptsExhausted, MaxAttempts), (failed.Queue, failed.Kind, failed.JobId, failed.Reason, failed.Attempts), "Queue, kind, job id, reason and attempts of the entry.");
        Check.Contains("broken in attempt 5", failed.Error ?? "", "The entry holds the last exception as text.");
        Check.Equal(deliveries[^1].Message.Text, failed.Message, "The entry holds the message text as received.");
        Check.Equal(Now, failed.FailedAt, "FailedAt comes from the TimeProvider.");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is left in the queue.");
    }

    [StorageFact]
    [Trait("Rule", "J-6")]
    public async Task A_PermanentJobException_fails_the_job_at_once()
    {
        var script = new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("the file is gone") };
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Thumbnail("a.png", 10));

        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence([JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"Outcomes: {Describe(deliveries)}");
        Check.Equal(1, Assert.Single(script.GivenUp).Context.Attempt, "GiveUpAsync in the first attempt.");
        Assert.IsType<PermanentJobException>(script.GivenUp[0].Exception);
        var failed = Assert.Single(await AllFailedAsync(JobHost(new JobScript())));
        Check.Equal((id, FailureReason.Permanent, 1), (failed.JobId, failed.Reason, failed.Attempts), "Job id, reason and attempts of the entry.");
        Check.Contains("the file is gone", failed.Error ?? "", "The entry holds the exception as text.");
    }

    [StorageTheory]
    [InlineData(60)]
    [InlineData(59.5)]
    [InlineData(20)]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-4")]
    public async Task A_job_whose_retry_delay_is_not_shorter_than_its_time_to_live_is_recorded_instead_of_sent_again(double timeToLiveSeconds)
    {
        Action<SentinelStorageOptions> configure = o => o.JobRetryDelays = [TimeSpan.FromMinutes(1)];
        var script = new JobScript().FailAlways();
        var id = await JobHost(new JobScript(), configure: configure).Jobs.EnqueueAsync(new Email("a", "b"), new JobOptions { TimeToLive = TimeSpan.FromSeconds(timeToLiveSeconds) });

        var deliveries = await RunQueueAsync(JobHost(script, configure: configure));

        Check.Sequence([JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"The retry would wait a minute, the job lives {timeToLiveSeconds} seconds: a message whose delay is not shorter than its time to live cannot be sent, so the job is recorded instead (J-6). Deliveries: {Describe(deliveries)}");
        Check.Equal(1, script.Handled.Count, "The handler ran once.");
        var failed = Assert.Single(await AllFailedAsync(JobHost(new JobScript())));
        Check.Equal((id, FailureReason.AttemptsExhausted, 1), (failed.JobId, failed.Reason, failed.Attempts), "Job id, reason and attempts of the entry.");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is sent again.");
    }

    [StorageFact]
    [Trait("Rule", "J-6")]
    public async Task An_exception_from_GiveUp_does_not_prevent_recording()
    {
        var script = new JobScript
        {
            OnHandle = (_, _, _) => throw new PermanentJobException("permanent"),
            OnGiveUp = (_, _, _) => throw new InvalidOperationException("give-up failed"),
        };
        await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));

        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence([JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"GiveUpAsync throws; the job is recorded nevertheless: {Describe(deliveries)}");
        Check.Equal(FailureReason.Permanent, Assert.Single(await AllFailedAsync(JobHost(new JobScript()))).Reason, "Reason of the entry.");
    }

    [StorageTheory]
    [InlineData(10, 10)]
    [InlineData(50_000, 10)]
    [InlineData(10, 50_000)]
    [InlineData(50_000, 50_000)]
    [Trait("Rule", "J-6")]
    public async Task The_entry_tells_the_exception_from_GiveUp_behind_that_of_the_handler(int handlerLength, int giveUpLength)
    {
        var script = new JobScript
        {
            OnHandle = (_, _, _) => throw new PermanentJobException("handler failed " + new string('h', handlerLength)),
            OnGiveUp = (_, _, _) => throw new InvalidOperationException("give-up failed " + new string('g', giveUpLength)),
        };
        await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));

        await RunQueueAsync(JobHost(script));

        var error = Assert.Single(await AllFailedAsync(JobHost(new JobScript()))).Error!;
        var (handler, giveUp) = (error.IndexOf("handler failed", StringComparison.Ordinal), error.IndexOf("give-up failed", StringComparison.Ordinal));
        Assert.True(handler >= 0 && giveUp > handler, $"Both exceptions are told, that of the handler first: {handler}, {giveUp}.");
        Assert.True(error.Length <= 30_000, $"At most 30,000 characters: {error.Length}.");
    }

    [StorageTheory]
    [InlineData(1)]
    [InlineData(MaxAttempts)]
    [Trait("Rule", "J-6")]
    public async Task Cancellation_of_the_dispatcher_passes_through_without_retry_or_recording(int dequeueCount)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = new JobScript
        {
            OnHandle = async (_, _, token) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            },
        };
        await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));
        var message = await ReceiveAsync();
        using var cancellation = new CancellationTokenSource();
        var host = JobHost(script);

        var dispatch = host.Dispatcher.DispatchAsync(message.Text, dequeueCount, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cancellation.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(() => dispatch.WithinAsync("The token was cancelled while the handler ran."), $"Delivery {dequeueCount}: the OperationCanceledException must pass through, so that the queue delivers the message again.");
        Check.Equal(1, await Queue.CountAsync(Env.Queue), "No new message is sent: only the delivered one is in the queue.");
        Check.Equal(0, (await AllFailedAsync(host)).Count, "Nothing is recorded.");
        Check.Equal(0, script.GivenUp.Count, "GiveUpAsync is not called.");
    }

    [StorageFact]
    [Trait("Rule", "J-6")]
    public async Task An_OperationCanceledException_while_the_dispatcher_is_not_cancelled_is_a_failure()
    {
        var script = new JobScript { OnHandle = (_, context, _) => context.Attempt == 1 ? throw new OperationCanceledException("timeout of an HTTP call") : Task.CompletedTask };
        await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));

        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence([JobOutcome.RetryScheduled, JobOutcome.Completed], deliveries.Select(d => d.Outcome), $"Outcomes: {Describe(deliveries)}");
    }

    [StorageFact]
    [Trait("Rule", "J-5")]
    [Trait("Rule", "J-6")]
    public async Task The_attempt_is_that_of_the_message_plus_its_deliveries_minus_one()
    {
        var script = new JobScript { OnHandle = (_, context, _) => context.Attempt is 3 or 5 ? throw new InvalidDataException($"attempt {context.Attempt}") : Task.CompletedTask };
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));
        var host = JobHost(script);

        var first = await ReceiveAsync();
        Check.Equal(JobOutcome.RetryScheduled, await host.Dispatcher.DispatchAsync(first.Text, 3), "The third delivery of the first message is attempt 3, which fails.");
        await Queue.DeleteAsync(first);
        Assert.True(await Queue.WaitForMessageAsync(Env.Queue), "The job was sent again.");
        var second = await ReceiveAsync();
        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(second.Text, 2), "The second delivery of attempt 4 is attempt 5, the last one, which fails.");

        Check.Sequence([3, 5], script.Handled.Select(h => h.Context.Attempt), "Attempts the handler saw.");
        Assert.True(script.Handled[1].Context.IsLastAttempt, "Attempt 5 of 5 is the last.");
        Check.Equal(id, script.Handled[1].Context.JobId, "The job id stays.");
        Check.Equal(MaxAttempts, Assert.Single(script.GivenUp).Context.Attempt, "GiveUpAsync.");
    }

    [StorageFact]
    [Trait("Rule", "J-5")]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-11")]
    public async Task A_delivery_beyond_the_last_attempt_fails_for_good_without_another_retry()
    {
        var script = new JobScript().FailAlways();
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));
        var message = await ReceiveAsync();
        var host = JobHost(script);

        // The host delivers more often than JobMaxAttempts, e.g. after crashes: delivery 7 of a message of attempt 1.
        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(message.Text, MaxAttempts + 2), "No attempts remain, so the failure is final (J-6).");
        await Queue.DeleteAsync(message);

        Assert.True(Assert.Single(script.Handled).Context.IsLastAttempt, "IsLastAttempt for the handler.");
        Check.Equal(1, script.GivenUp.Count, "GiveUpAsync is called.");
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal((id, FailureReason.AttemptsExhausted), (failed.JobId, failed.Reason), "Job id and reason of the entry.");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "No retry is sent.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    [Trait("Rule", "J-4")]
    [Trait("Rule", "J-9")]
    public async Task A_cancelled_token_cancels_enqueueing_and_committing_and_nothing_is_sent()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var cancelled = new CancellationToken(true);

        await Check.ThrowsAsync<OperationCanceledException>(() => host.Jobs.EnqueueAsync(new Email("a", "direct"), cancellationToken: cancelled), "EnqueueAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("a", "outbox")).CommitAsync(cancelled), "CommitAsync with a cancelled token.");
        await Check.ThrowsAsync<OperationCanceledException>(() => host.FailedJobs.ListAsync(10, null, cancelled), "ListAsync with a cancelled token.");

        await RunQueueAsync(JobHost(script));
        Check.Equal(0, script.Handled.Count, "No job of the cancelled calls is ever handled.");
        Check.Null(await host.Store<Note>().In("f").GetAsync("a"), "The record of the cancelled commit is not written.");
    }

    // J-7

    [StorageTheory]
    [InlineData("not a message")]
    [InlineData("{}")]
    [InlineData("[1,2]")]
    [InlineData("null")]
    [InlineData("{\"queue\":\"x\"}")]
    [Trait("Rule", "J-7")]
    public async Task A_message_that_is_not_one_of_the_library_is_recorded_as_unreadable(string text)
    {
        var script = new JobScript();
        var host = JobHost(script);

        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(text, 1), $"Message '{text}'.");

        Check.Equal(0, script.Handled.Count, "No handler runs.");
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal(FailureReason.Unreadable, failed.Reason, "Reason.");
        Check.Equal(text, failed.Message, "The message text as received.");
        Check.Equal(((string?)null, (string?)null, (string?)null), (failed.Queue, failed.Kind, failed.JobId), "Queue, kind and job id are null when the message could not be read.");
        Check.Equal(1, failed.Attempts, "Attempts of a message without a readable envelope: its delivery count (J-7).");
        await Check.ThrowsAsync<InvalidOperationException>(() => host.FailedJobs.RetryAsync(failed.Id), "An unreadable message cannot be sent again.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    public async Task A_job_that_cannot_be_deserialized_is_recorded_as_unreadable()
    {
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("ada", "b"));
        var text = (await ReceiveAsync()).Text;
        var script = new JobScript();
        var host = JobHost(script, q => q.Job<EmailWithNumber>("email"), s => s.AddJobHandler<EmailWithNumber, ScriptedHandler<EmailWithNumber>>());

        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(text, 1), "The kind email is EmailWithNumber in this app, whose To is a number.");

        Check.Equal(0, script.Handled.Count, "No handler runs.");
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal((FailureReason.Unreadable, text), (failed.Reason, failed.Message), "Reason and message of the entry.");
        Check.Equal((Env.Queue, "email", id, 1), (failed.Queue, failed.Kind, failed.JobId, failed.Attempts), "The envelope can be read, so the entry has its queue, kind and job id, and its attempts are counted as in J-5 (J-7).");
        await Check.ThrowsAsync<InvalidOperationException>(() => host.FailedJobs.RetryAsync(failed.Id), "An unreadable job cannot be sent again.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "J-5")]
    public async Task The_attempts_of_an_entry_count_deliveries_as_in_J5_or_are_the_delivery_count()
    {
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("ada", "b"));
        var received = await ReceiveAsync();
        await Queue.DeleteAsync(received);
        var failing = new JobScript().FailAlways();
        Check.Equal(JobOutcome.RetryScheduled, await JobHost(failing).Dispatcher.DispatchAsync(received.Text, 2), "The second delivery of the message of attempt 1 fails as attempt 2; attempt 3 is sent.");
        Assert.True(await Queue.WaitForMessageAsync(Env.Queue), "The message of attempt 3.");
        var third = await ReceiveAsync();
        await Queue.DeleteAsync(third);
        var unknown = JobHost(new JobScript(), q => q.Job<Thumbnail>("thumbnail"), s => s.AddJobHandler<Thumbnail, ScriptedHandler<Thumbnail>>());
        var mistyped = JobHost(new JobScript(), q => q.Job<EmailWithNumber>("email"), s => s.AddJobHandler<EmailWithNumber, ScriptedHandler<EmailWithNumber>>());

        Check.Equal(JobOutcome.Failed, await unknown.Dispatcher.DispatchAsync(third.Text, 2), "The second delivery of the message of attempt 3, in an app without the kind.");
        Time.Advance(TimeSpan.FromSeconds(1));
        Check.Equal(JobOutcome.Failed, await mistyped.Dispatcher.DispatchAsync(third.Text, 3), "Its third delivery, in an app that cannot deserialize the job.");
        Time.Advance(TimeSpan.FromSeconds(1));
        Check.Equal(JobOutcome.Failed, await unknown.Dispatcher.DispatchAsync("garbage", 7), "The seventh delivery of a message that is not one of the library.");

        Check.Sequence(
            [(FailureReason.Unreadable, (string?)null, 7), (FailureReason.Unreadable, id, 5), (FailureReason.UnknownKind, id, 4)],
            (await AllFailedAsync(unknown)).Select(f => (f.Reason, f.JobId, f.Attempts)),
            "Attempts: the delivery count without a readable envelope; otherwise the attempt of the message plus the delivery count minus one (J-5, J-7).");
    }

    [StorageTheory]
    [InlineData("kind not declared")]
    [InlineData("no handler")]
    [Trait("Rule", "J-7")]
    public async Task A_kind_without_type_or_handler_is_recorded_as_UnknownKind_and_can_be_sent_again_after_a_new_deployment(string what)
    {
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("ada", "b"));
        var received = await ReceiveAsync();
        var text = received.Text;
        var script = new JobScript();
        var old = what == "kind not declared"
            ? JobHost(script, q => q.Job<Thumbnail>("thumbnail"), s => s.AddJobHandler<Thumbnail, ScriptedHandler<Thumbnail>>())
            : JobHost(script, handlers: s => s.AddJobHandler<Thumbnail, ScriptedHandler<Thumbnail>>());

        Check.Equal(JobOutcome.Failed, await old.Dispatcher.DispatchAsync(text, 1), $"The app that receives the message: {what}.");

        Check.Equal(0, script.Handled.Count, "No handler runs.");
        var failed = Assert.Single(await AllFailedAsync(old));
        Check.Equal((Env.Queue, "email", id, FailureReason.UnknownKind, text), (failed.Queue, failed.Kind, failed.JobId, failed.Reason, failed.Message), "Queue, kind, job id, reason and message of the entry.");

        // The new deployment knows the kind again.
        await Queue.DeleteAsync(received);
        var deployed = new JobScript();
        var current = JobHost(deployed);
        Assert.True(await current.FailedJobs.RetryAsync(failed.Id), "RetryAsync of an existing entry.");
        Check.Equal(0, (await AllFailedAsync(current)).Count, "RetryAsync removes the entry.");
        await RunQueueAsync(current);
        var handled = Assert.Single(deployed.Handled);
        Check.Equal((id, 1, "email"), (handled.Context.JobId, handled.Context.Attempt, handled.Context.Kind), "The job is sent again as attempt 1 with its job id.");
        Check.Equal(new Email("ada", "b"), handled.Job, "The job.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    public async Task A_job_whose_attempts_are_exhausted_can_be_retried_as_attempt_1()
    {
        var failing = new JobScript().FailAlways();
        var enqueuedAt = Now;
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Thumbnail("a.png", 10), new JobOptions { TimeToLive = TimeSpan.FromDays(1) });
        await RunQueueAsync(JobHost(failing));
        Assert.True(failing.Handled.All(h => h.Context.EnqueuedAt == enqueuedAt), "Every attempt has the enqueue time of the job.");
        var host = JobHost(new JobScript());
        var failed = Assert.Single(await AllFailedAsync(host));
        Time.Advance(TimeSpan.FromHours(3));
        var retriedAt = Now;

        Assert.True(await host.FailedJobs.RetryAsync(failed.Id), "RetryAsync.");
        Assert.False(await host.FailedJobs.RetryAsync(failed.Id), "The entry is removed, so a second RetryAsync finds nothing.");
        Time.Advance(TimeSpan.FromMinutes(1));
        var script = new JobScript();
        await RunQueueAsync(JobHost(script));

        var handled = Assert.Single(script.Handled);
        Check.Equal((id, 1), (handled.Context.JobId, handled.Context.Attempt), "Job id and attempt.");
        Check.Equal(retriedAt, handled.Context.EnqueuedAt, "The job sent again has the time of RetryAsync as its enqueue time (J-7).");
        Check.Equal(new Thumbnail("a.png", 10), handled.Job, "The job.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "Q-16")]
    public async Task Failed_jobs_are_listed_most_recent_first_in_pages_whose_cursors_work_anywhere()
    {
        var times = new List<DateTimeOffset>();
        for (var i = 0; i < 7; i++)
        {
            times.Add(Now);
            await JobHost(new JobScript()).Dispatcher.DispatchAsync($"garbage {i}", 1);
            Time.Advance(TimeSpan.FromMinutes(1));
        }

        var pages = new List<FailedJobPage>();
        string? cursor = null;
        do
        {
            var page = await JobHost(new JobScript()).FailedJobs.ListAsync(3, cursor);
            pages.Add(page);
            cursor = page.Cursor;
        }
        while (cursor is not null && pages.Count < 10);

        Check.Sequence([3, 3, 1], pages.Select(p => p.Items.Count), "Pages of 3: full except the last, whose cursor is null.");
        Check.Sequence(Enumerable.Range(0, 7).Reverse().Select(i => $"garbage {i}"), pages.SelectMany(p => p.Items).Select(f => f.Message), "Most recently failed first.");
        Check.Sequence(Enumerable.Reverse(times), pages.SelectMany(p => p.Items).Select(f => f.FailedAt), "FailedAt of each entry.");
        Check.Sequence(pages[1].Items.Select(f => f.Id), (await JobHost(new JobScript()).FailedJobs.ListAsync(3, pages[0].Cursor)).Items.Select(f => f.Id), "A cursor can be used again, in another instance.");
        Check.Sequence(pages.SelectMany(p => p.Items).Skip(3).Select(f => f.Id), (await JobHost(new JobScript()).FailedJobs.ListAsync(10, pages[0].Cursor)).Items.Select(f => f.Id), "The page size may change.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "Q-9")]
    public async Task Following_the_cursors_lists_each_failed_job_once_also_when_entries_are_added_and_removed_in_between()
    {
        var host = JobHost(new JobScript());
        for (var i = 0; i < 6; i++)
        {
            await host.Dispatcher.DispatchAsync($"garbage {i}", 1);
            Time.Advance(TimeSpan.FromMinutes(1));
        }

        var first = await host.FailedJobs.ListAsync(2);
        Check.Sequence(["garbage 5", "garbage 4"], first.Items.Select(f => f.Message), "The first page.");
        Assert.True(first.Cursor is not null, "Four entries follow.");

        // Meanwhile a job fails, and the entry listed last and the one that would come next are removed.
        await JobHost(new JobScript()).Dispatcher.DispatchAsync("garbage 6", 1);
        var all = await AllFailedAsync(host);
        Assert.True(await host.FailedJobs.DeleteAsync(all.Single(f => f.Message == "garbage 4").Id), "DeleteAsync of the entry the first page ended with.");
        Assert.True(await host.FailedJobs.DeleteAsync(all.Single(f => f.Message == "garbage 3").Id), "DeleteAsync of the entry that came next.");

        var second = await JobHost(new JobScript()).FailedJobs.ListAsync(2, first.Cursor);
        Check.Sequence(["garbage 2", "garbage 1"], second.Items.Select(f => f.Message), "The second page goes on behind the first: no entry twice, none that existed throughout left out, and the page is full (Q-9).");
        Assert.True(second.Cursor is not null, "One entry follows.");
        var third = await host.FailedJobs.ListAsync(2, second.Cursor);
        Check.Sequence(["garbage 0"], third.Items.Select(f => f.Message), "The last page.");
        Check.Null(third.Cursor, "Nothing follows.");

        var rest = await host.FailedJobs.ListAsync(3, first.Cursor);
        Check.Sequence(["garbage 2", "garbage 1", "garbage 0"], rest.Items.Select(f => f.Message), "With pages of 3 the rest fits exactly.");
        Check.Null(rest.Cursor, "The cursor is null exactly when nothing follows, also behind a full page (Q-9).");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "Q-16")]
    public async Task Failed_jobs_recorded_at_the_same_moment_are_all_listed_once()
    {
        var host = JobHost(new JobScript());
        for (var i = 0; i < 3; i++)
        {
            await host.Dispatcher.DispatchAsync($"earlier {i}", 1);
        }

        Time.Advance(TimeSpan.FromSeconds(1));
        for (var i = 0; i < 5; i++)
        {
            await JobHost(new JobScript()).Dispatcher.DispatchAsync($"later {i}", 1);
        }

        var listed = new List<FailedJob>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var page = await JobHost(new JobScript()).FailedJobs.ListAsync(2, cursor);
            listed.AddRange(page.Items);
            cursor = page.Cursor;
        }
        while (cursor is not null && ++pages < 20);

        Check.Sequence(
            Enumerable.Range(0, 5).Select(i => $"later {i}").Concat(Enumerable.Range(0, 3).Select(i => $"earlier {i}")),
            listed.OrderByDescending(f => f.FailedAt).ThenBy(f => f.Message, StringComparer.Ordinal).Select(f => f.Message),
            "Eight entries, recorded at two moments by several instances with the clock standing still, in pages of 2: every entry comes exactly once.");
        Check.Sequence(Enumerable.Repeat("later", 5).Concat(Enumerable.Repeat("earlier", 3)), listed.Select(f => f.Message.Split(' ')[0]), "Most recently failed first; the order of entries of one moment is open.");
        Check.Equal(8, listed.Select(f => f.Id).Distinct().Count(), "Every entry has an id of its own.");
        Check.Equal(3, await host.FailedJobs.PurgeAsync(Now.AddSeconds(-1)), "PurgeAsync removes all entries of the earlier moment.");
        Check.Sequence(Enumerable.Range(0, 5).Select(i => $"later {i}"), (await AllFailedAsync(host)).Select(f => f.Message).Order(StringComparer.Ordinal), "The entries of the later moment stay.");
        Check.Equal(5, await host.FailedJobs.PurgeAsync(Now), "PurgeAsync removes entries recorded at the time too.");
        Check.Equal(0, (await AllFailedAsync(host)).Count, "Nothing is left.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "L-1")]
    public async Task Failed_jobs_of_the_longest_kinds_and_job_ids_have_keys_of_at_most_512_characters()
    {
        var kind = new string('k', 100);
        var script = new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("gone") };
        Action<JobQueueBuilder> declare = q => q.Job<Email>(kind);
        Action<Microsoft.Extensions.DependencyInjection.IServiceCollection> handlers = s => s.AddJobHandler<Email, ScriptedHandler<Email>>();
        var sender = JobHost(new JobScript(), declare, handlers);
        string[] ids = [string.Concat(Enumerable.Repeat("/#?\\", 25)), string.Concat(Enumerable.Repeat("😀", 50)), string.Concat(Enumerable.Repeat("\u0001ä%~|", 20)), new string('/', 99) + "a", new string('/', 99) + "b"];
        foreach (var id in ids)
        {
            await sender.Jobs.EnqueueAsync(new Email("a", "b"), new JobOptions { JobId = id });
        }

        var host = JobHost(script, declare, handlers);
        var deliveries = await RunQueueAsync(host);
        await host.Dispatcher.DispatchAsync(new string('#', 1000), 1);

        Assert.True(deliveries.All(d => d.Outcome == JobOutcome.Failed), $"Every job fails for good and is recorded: {Describe(deliveries)}");
        var failed = await AllFailedAsync(host);
        Check.Sequence(ids.Order(StringComparer.Ordinal), failed.Where(f => f.Reason == FailureReason.Permanent).Select(f => f.JobId!).Order(StringComparer.Ordinal), "One entry per job, with its job id.");
        Assert.True(failed.Where(f => f.JobId is not null).All(f => f.Kind == kind && f.Queue == Env.Queue), "Kind and queue of the entries.");
        var rows = await RawRowsAsync(Env.FailedJobsTable);
        Assert.True(rows.Count > 0, "Failed jobs are rows in FailedJobsTable.");
        foreach (var row in rows)
        {
            Assert.True(row.PartitionKey.Length <= 512 && row.RowKey.Length <= 512, $"Every key the library writes for failed jobs has at most 512 characters (L-1), also for a kind and a job id of 100 characters that need escaping; this row has a PartitionKey of {row.PartitionKey.Length} and a RowKey of {row.RowKey.Length} characters.");
        }

        foreach (var entry in failed)
        {
            Assert.True(await host.FailedJobs.DeleteAsync(entry.Id), $"DeleteAsync with the id of the entry of job '{entry.JobId}'.");
        }

        Check.Equal(0, (await AllFailedAsync(host)).Count, "All entries are deleted.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    public async Task Invalid_page_sizes_and_cursors_are_rejected()
    {
        var host = JobHost(new JobScript());
        await host.Dispatcher.DispatchAsync("garbage", 1);

        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => host.FailedJobs.ListAsync(0), "Page size 0.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => host.FailedJobs.ListAsync(1001), "Page size 1,001.");
        await Check.ThrowsAsync<ArgumentException>(() => host.FailedJobs.ListAsync(10, "not a cursor"), "A cursor that is not one.");
        Check.Equal(1, (await host.FailedJobs.ListAsync(1000)).Items.Count, "Page size 1,000 is valid.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    public async Task Failed_jobs_can_be_deleted_and_purged()
    {
        var host = JobHost(new JobScript());
        var times = new List<DateTimeOffset>();
        for (var i = 0; i < 6; i++)
        {
            times.Add(Now);
            await host.Dispatcher.DispatchAsync($"garbage {i}", 1);
            Time.Advance(TimeSpan.FromMinutes(1));
        }

        var all = await AllFailedAsync(host);
        var deleted = all.Single(f => f.Message == "garbage 4");
        Assert.True(await host.FailedJobs.DeleteAsync(deleted.Id), "DeleteAsync of an existing entry.");
        Assert.False(await JobHost(new JobScript()).FailedJobs.DeleteAsync(deleted.Id), "DeleteAsync of a removed entry.");
        foreach (var unknown in new[] { "no-such-entry", "", " ", "a/b\\c#d?e", "line\nbreak\u0001", "😀", new string('9', 2000), deleted.Id + "x", deleted.Id[..^1], all[0].Id.ToUpperInvariant() + "~" })
        {
            Assert.False(await host.FailedJobs.DeleteAsync(unknown), $"DeleteAsync of an id that names no entry ({unknown.Length} characters): false, also when it is malformed (J-7).");
            Assert.False(await host.FailedJobs.RetryAsync(unknown), $"RetryAsync of an id that names no entry ({unknown.Length} characters).");
        }

        Check.Equal(5, (await AllFailedAsync(host)).Count, "Ids that name no entry remove nothing.");

        Check.Equal(3, await host.FailedJobs.PurgeAsync(times[2]), "PurgeAsync removes the entries recorded at or before the time: garbage 0, 1 and 2.");

        Check.Sequence(["garbage 5", "garbage 3"], (await AllFailedAsync(host)).Select(f => f.Message), "Entries left.");
    }

    // J-8 to J-10

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-10")]
    public async Task A_job_enqueued_in_a_unit_of_work_is_sent_after_the_commit()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var enqueuedAt = Now;
        var unit = host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a", "text")).Enqueue(new Email("ada", "welcome"), new JobOptions { JobId = "welcome-ada" });
        Time.Advance(TimeSpan.FromSeconds(30));

        await unit.CommitAsync();

        Check.Equal("text", (await host.Store<Note>().In("f").GetAsync("a"))?.Value.Text, "The record is written.");
        var deliveries = await RunQueueAsync(JobHost(script));
        var handled = Assert.Single(script.Handled);
        Check.Equal(new Email("ada", "welcome"), handled.Job, "The job.");
        Check.Equal(("welcome-ada", "email", 1, enqueuedAt), (handled.Context.JobId, handled.Context.Kind, handled.Context.Attempt, handled.Context.EnqueuedAt), "Job id, kind, attempt and the time of the Enqueue call (J-10).");
        Assert.True(deliveries.All(d => d.Outcome is JobOutcome.Completed or JobOutcome.OutboxChecked), $"The job and its check message: {Describe(deliveries)}");
        Assert.Contains(deliveries, d => d.Outcome == JobOutcome.OutboxChecked);
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    public async Task A_unit_of_work_may_contain_only_jobs()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());

        await host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(new Email("a", "1")).Enqueue(new Thumbnail("b", 2)).CommitAsync();
        await RunQueueAsync(JobHost(script));

        Check.Sequence(["email", "thumbnail"], script.Handled.Select(h => h.Context.Kind).Order(StringComparer.Ordinal), "Both jobs are handled once.");
        Check.Equal(2, script.Handled.Select(h => h.Context.JobId).Distinct().Count(), "Each job has an id of its own.");
        Check.Equal(0, (await host.Store<Note>().In("f").Query().ToListAsync()).Count, "No records.");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "U-3")]
    public async Task The_outbox_row_counts_as_a_row_operation()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var store = host.Store<Note>();

        var tooMany = store.In("full").BeginUnitOfWork();
        for (var i = 0; i < 100; i++)
        {
            tooMany.Add(new Note("full", $"{i:D3}"));
        }

        var exception = await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => tooMany.Enqueue(new Email("a", "too many")).CommitAsync(), "100 records and a job are 101 row operations.");
        Check.Equal(101, exception.OperationCount, "OperationCount.");
        var onlyJobs = store.In("jobs").BeginUnitOfWork();
        for (var i = 0; i < 101; i++)
        {
            onlyJobs.Enqueue(new Email("a", $"job {i}"));
        }

        await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => onlyJobs.CommitAsync(), "101 jobs.");

        var fits = store.In("fits").BeginUnitOfWork();
        for (var i = 0; i < 99; i++)
        {
            fits.Add(new Note("fits", $"{i:D3}"));
        }

        await fits.Enqueue(new Email("a", "fits")).CommitAsync();
        await RunQueueAsync(JobHost(script));

        Check.Equal(0, (await store.In("full").Query().ToListAsync()).Count, "Nothing of the unit of work that was too large is written.");
        Check.Equal(99, (await store.In("fits").Query().ToListAsync()).Count, "99 records and a job fit.");
        Check.Sequence(["fits"], script.Handled.Select(h => ((Email)h.Job).Subject), "Only the job of the unit of work that fit is handled.");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "U-3")]
    [Trait("Rule", "N-6")]
    public async Task Outbox_rows_and_index_rows_count_together()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript(), handlers: s =>
        {
            HandleAll(s);
            s.AddStore<Post>(Env.OtherTable, Post.Declare);
        });
        var posts = host.Store<Post>().In("a");
        IUnitOfWork Unit(int records, int jobs, string subject)
        {
            var unit = posts.BeginUnitOfWork();
            for (var i = 0; i < records; i++)
            {
                unit.Add(new Post("a", $"{subject}{i:D3}"));
            }

            for (var i = 0; i < jobs; i++)
            {
                unit.Enqueue(new Email($"{i}", subject));
            }

            return unit;
        }

        // A new record with TrackAdded is two row operations (N-6), a job is one (J-8).
        var exception = await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => Unit(50, 1, "many").CommitAsync(), "50 new records with their index rows and a job are 101 row operations.");
        Check.Equal(101, exception.OperationCount, "OperationCount.");
        await Check.ThrowsAsync<UnitOfWorkTooLargeException>(() => Unit(49, 3, "more").CommitAsync(), "49 new records with their index rows and 3 jobs are 101 row operations.");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Check messages are sent after the checks that need no write (J-9), so a unit of work that is too large sends none.");
        await Unit(49, 2, "fits").CommitAsync();
        await RunQueueAsync(JobHost(script));

        Check.Sequence(Enumerable.Range(0, 49).Reverse().Select(i => $"fits{i:D3}"), (await posts.Query().NewestFirst().ToListAsync()).Select(p => p.Value.Id), "49 records and 2 jobs are 100 row operations and fit; nothing of the larger units of work is written.");
        Check.Sequence(["fits", "fits"], script.Handled.Select(h => ((Email)h.Job).Subject), "Only the jobs of the unit of work that fit are handled.");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-10")]
    public async Task A_unit_of_work_with_files_and_jobs_attaches_and_sends_together_or_not_at_all()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript(), handlers: s =>
        {
            HandleAll(s);
            s.AddStore<Document>(Env.OtherTable, Document.DeclareWithUniqueNumber);
        });
        var documents = host.Store<Document>();
        var (first, second) = (await host.UploadAsync("first.txt"), await host.UploadAsync("second.txt"));

        await documents.In("f").BeginUnitOfWork().Add(new Document("f", "a") { Number = "1", Main = first }).Enqueue(new Thumbnail(first.Name, 100), new JobOptions { JobId = "first" }).CommitAsync();
        await Check.ThrowsAsync<UniqueConstraintException>(
            () => documents.In("f").BeginUnitOfWork().Add(new Document("f", "b") { Number = "1", Main = second }).Enqueue(new Thumbnail(second.Name, 100), new JobOptions { JobId = "never" }).CommitAsync(),
            "The second document has the unique number of the first.");
        await RunQueueAsync(JobHost(script));

        Check.Sequence(["first"], script.Handled.Select(h => h.Context.JobId), "The job of the commit that succeeded is handled, that of the failed one never.");
        await Check.ThrowsAsync<FileInUseException>(() => host.Files.DeleteAsync(first), "The file of the first document belongs to it (F-15).");
        Check.Null(await documents.In("f").GetAsync("b"), "The second document is not written.");

        // The file of the failed commit is still unattached and can be used in another write (F-10), again with a job.
        await documents.In("f").BeginUnitOfWork().Add(new Document("f", "b") { Number = "2", Main = second }).Enqueue(new Thumbnail(second.Name, 100), new JobOptions { JobId = "second" }).CommitAsync();
        await RunQueueAsync(JobHost(script));
        Check.Sequence(["first", "second"], script.Handled.Select(h => h.Context.JobId), "The job of the repeated write.");
        Check.Equal("second.txt", await host.Files.ReadTextAsync((await documents.In("f").GetAsync("b"))!.Value.Main!), "The file of the second document.");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-10")]
    public async Task A_unit_of_work_may_contain_the_same_job_id_twice()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());

        await host.Store<Note>().In("f").BeginUnitOfWork()
            .Enqueue(new Email("a", "first"), new JobOptions { JobId = "order-1" })
            .Add(new Note("f", "a"))
            .Enqueue(new Email("a", "second"), new JobOptions { JobId = "order-1" })
            .Enqueue(new Thumbnail("a.png", 1), new JobOptions { JobId = "order-1" })
            .CommitAsync();
        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Sequence(["a.png", "first", "second"], script.Handled.Select(h => h.Job is Email e ? e.Subject : ((Thumbnail)h.Job).File).Order(StringComparer.Ordinal), $"Three jobs with one job id in a unit of work are three jobs (J-8): {Describe(deliveries)}");
        Assert.True(script.Handled.All(h => h.Context.JobId == "order-1"), "Each has the job id.");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
    }

    [StorageTheory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(7 * 24 * 3600 + 1)]
    [Trait("Rule", "J-8")]
    public async Task An_OutboxCheckDelay_that_is_not_positive_or_above_7_days_is_an_InvalidOperationException_at_Enqueue(int seconds)
    {
        var script = new JobScript();
        var host = JobHost(script, configure: o => o.OutboxCheckDelay = TimeSpan.FromSeconds(seconds));
        var unit = host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a"));

        Check.Throws<InvalidOperationException>(() => unit.Enqueue(new Email("a", "b")), $"OutboxCheckDelay is {TimeSpan.FromSeconds(seconds)}: a check message cannot be sent with it.");

        // Jobs outside a unit of work need no check message.
        await host.Jobs.EnqueueAsync(new Email("a", "direct"));
        await RunQueueAsync(host);
        Check.Sequence(["direct"], script.Handled.Select(h => ((Email)h.Job).Subject), "EnqueueAsync works whatever OutboxCheckDelay is.");
    }

    [StorageFact]
    [Trait("Rule", "J-2")]
    public async Task Jobs_declared_in_several_calls_for_one_queue_are_all_sent_and_handled()
    {
        var script = new JobScript();
        TestHost Modular(JobScript s) => JobHost(s, q => q.Job<Email>("email"), services =>
        {
            services.AddJobQueue(Env.Queue, q => q.Job<Thumbnail>("thumbnail")).AddJobQueue(Env.Queue, q => q.Job<Bill>("bill"));
            services.AddJobHandler<Email, ScriptedHandler<Email>>().AddJobHandler<Thumbnail, ScriptedHandler<Thumbnail>>().AddJobHandler<Bill, ScriptedHandler<Bill>>();
        });
        var host = Modular(new JobScript());

        await host.Jobs.EnqueueAsync(new Email("a", "b"));
        await host.Jobs.EnqueueAsync(new Thumbnail("a.png", 1));
        await host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(new Bill(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc), Status.Open, 5m, null)).CommitAsync();
        var deliveries = await RunQueueAsync(Modular(script));

        Check.Sequence(["bill", "email", "thumbnail"], script.Handled.Select(h => h.Context.Kind).Order(StringComparer.Ordinal), $"AddJobQueue was called three times for the queue, by three modules; the declarations add up (J-2): {Describe(deliveries)}");
        Assert.True(script.Handled.All(h => h.Context.Queue == Env.Queue), "All in the one queue.");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "U-5")]
    public async Task After_the_commit_Enqueue_is_an_InvalidOperationException()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var unit = host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(new Email("a", "committed"));
        await unit.CommitAsync();

        Check.Throws<InvalidOperationException>(() => unit.Enqueue(new Email("a", "late")), "The unit of work is finished (U-5).");
        await RunQueueAsync(JobHost(script));

        Check.Sequence(["committed"], script.Handled.Select(h => ((Email)h.Job).Subject), "Only the committed job is handled.");
    }

    [StorageTheory]
    [InlineData("an add of an existing record")]
    [InlineData("a stale replace")]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-8")]
    public async Task The_jobs_of_a_failed_commit_are_never_sent(string conflict)
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var store = host.Store<Note>();
        var stale = await store.AddAsync(new Note("f", "a", "before"));
        await store.UpsertAsync(new Note("f", "a", "changed"));
        var unit = store.In("f").BeginUnitOfWork().Add(new Note("f", "b")).Enqueue(new Email("a", "never"));
        unit = conflict == "a stale replace" ? unit.Replace(new Note("f", "a", "after"), stale.ETag) : unit.Add(new Note("f", "a"));

        await Check.ThrowsAsync<StorageConflictException>(() => unit.CommitAsync(), $"The unit of work has {conflict}.");
        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Equal(0, script.Handled.Count, $"The commit failed, so its job must never be handled. Deliveries: {Describe(deliveries)}");
        Assert.True(deliveries.All(d => d.Outcome == JobOutcome.OutboxChecked), $"Only check messages, which find no outbox row: {Describe(deliveries)}");
        Check.Null(await store.In("f").GetAsync("b"), "Nothing of the unit of work is written.");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-3")]
    [Trait("Rule", "J-4")]
    public async Task Enqueue_validates_at_the_call()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var store = JobHost(new JobScript(), configure: o => o.JsonOptions = options).Store<Note>();
        var large = new Payload(new string('x', 30_001 - JsonSerializer.Serialize(new Payload(""), options).Length));

        Check.Throws<ArgumentException>(() => store.In("f").BeginUnitOfWork().Enqueue(large), "A job of 30,001 characters of JSON.");
        Check.Throws<ArgumentOutOfRangeException>(() => store.In("f").BeginUnitOfWork().Enqueue(new Email("a", "b"), new JobOptions { Delay = TimeSpan.FromDays(8) }), "A delay of 8 days.");
        Check.Throws<ArgumentOutOfRangeException>(() => store.In("f").BeginUnitOfWork().Enqueue(new Email("a", "b"), new JobOptions { TimeToLive = TimeSpan.Zero }), "A time to live of zero.");
        Check.Throws<ArgumentException>(() => store.In("f").BeginUnitOfWork().Enqueue(new Email("a", "b"), new JobOptions { Delay = TimeSpan.FromHours(2), TimeToLive = TimeSpan.FromHours(1) }), "A delay longer than the time to live.");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing is sent.");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-10")]
    public async Task Several_units_of_work_send_each_of_their_jobs()
    {
        var script = new JobScript();
        var store = JobHost(new JobScript()).Store<Note>();
        for (var i = 0; i < 3; i++)
        {
            await store.In($"p{i}").BeginUnitOfWork().Add(new Note($"p{i}", "a")).Enqueue(new Email($"{i}", "first"), new JobOptions { JobId = $"{i}-1" }).Enqueue(new Email($"{i}", "second"), new JobOptions { JobId = $"{i}-2" }).CommitAsync();
        }

        await RunQueueAsync(JobHost(script));

        Check.Sequence(["0-1", "0-2", "1-1", "1-2", "2-1", "2-2"], script.Handled.Select(h => h.Context.JobId).Order(StringComparer.Ordinal), "Every job of every unit of work is handled once.");
    }
}

public sealed class JobTests_Fake() : JobTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class JobTests_Azurite() : JobTests(new AzuriteEnvironment())
{
    [StorageFact]
    [Trait("Rule", "J-5")]
    [Trait("Rule", "J-1")]
    public async Task The_dispatcher_takes_a_QueueMessage_received_with_Base64_decoding_as_the_trigger_binds_it()
    {
        var script = new JobScript();
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("ada@example.com", "Grüße \"Ada\" 😀 <&>"));
        var client = await ((AzuriteEnvironment)Env).Clients.GetQueueAsync(Env.Queue);
        QueueMessage first = (await client.ReceiveMessageAsync(TimeSpan.FromMinutes(1))).Value;
        await client.UpdateMessageAsync(first.MessageId, first.PopReceipt, visibilityTimeout: TimeSpan.Zero);
        QueueMessage second = (await client.ReceiveMessageAsync(TimeSpan.FromMinutes(1))).Value;

        Check.Equal(JobOutcome.Completed, await JobHost(script).Dispatcher.DispatchAsync(second), "DispatchAsync of the QueueMessage as a client with Base64 encoding receives it, which is how the Functions trigger binds it.");

        Check.Equal(first.MessageId, second.MessageId, "The same message, delivered a second time.");
        var handled = Assert.Single(script.Handled);
        Check.Equal(new Email("ada@example.com", "Grüße \"Ada\" 😀 <&>"), handled.Job, "The job.");
        Check.Equal((id, 2), (handled.Context.JobId, handled.Context.Attempt), "Job id, and attempt 2 for the second delivery (J-5).");
    }
}
