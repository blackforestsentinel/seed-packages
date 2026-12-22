using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// SPEC J-2, J-6, J-9, J-10: retry delays, failures of the backends while dispatching and committing, and crashes at
/// every call of a commit with jobs. Needs the clock, log, faults and queues of the fake.
/// </summary>
[Trait("Area", "Jobs")]
public sealed class JobFaultTests() : JobTestBase(new FakeEnvironment())
{
    private FakeQueues Queues => ((FakeEnvironment)Env).QueueStorage;

    private static bool IsSend(BackendCall call) => call.Kind == CallKind.QueueSend;

    /// <summary>The send of a job itself, as opposed to that of the check message of its outbox row.</summary>
    private static bool IsJobSend(BackendCall call) => IsSend(call) && call.Delay != CheckDelay;

    private static void Inject(TestHost host, string fault, int n, Func<bool> active, Exception error, CancellationTokenSource? cancellation = null)
    {
        switch (fault)
        {
            case "failure":
                host.Fake.FailBefore(_ => active(), error, n);
                break;
            case "lost answer":
                host.Fake.FailAfter(_ => active(), error, n);
                break;
            case "crash before":
                host.Fake.CrashBefore(_ => active(), n);
                break;
            case "crash after":
                host.Fake.CrashAfter(_ => active(), n);
                break;
            case "cancellation":
                host.Fake.RunBefore(_ => active(), () => cancellation!.CancelAsync(), n);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(fault));
        }
    }

    // J-6

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "J-6")]
    public async Task Retries_wait_the_configured_delays_the_last_delay_repeats_and_the_time_to_live_is_kept(bool withTimeToLive)
    {
        var script = new JobScript().FailAlways();
        TimeSpan? timeToLive = withTimeToLive ? TimeSpan.FromHours(6) : null;
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"), new JobOptions { TimeToLive = timeToLive });
        Check.Equal(timeToLive, Assert.Single(Queues.Messages(Env.Queue)).ExpiresAt - Now, "Time to live of the first message; none means it never expires.");
        var host = JobHost(script);
        TimeSpan[] expected = [Delays[0], Delays[1], Delays[2], Delays[2]];

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            Assert.True(await Queue.WaitForMessageAsync(Env.Queue), $"Attempt {attempt} must be in the queue.");
            var delivery = Check.NotNull(await Queue.DeliverNextAsync(host.Dispatcher, Env.Queue), "Delivery.");
            if (attempt == MaxAttempts)
            {
                Check.Equal(JobOutcome.Failed, delivery.Outcome, "The last attempt fails for good.");
                break;
            }

            Check.Equal(JobOutcome.RetryScheduled, delivery.Outcome, $"Attempt {attempt} fails.");
            var resent = Assert.Single(Queues.Messages(Env.Queue));
            Check.Equal(Now, resent.InsertedAt, $"The job is sent again when attempt {attempt} fails.");
            Check.Equal(expected[attempt - 1], resent.VisibleFrom - resent.InsertedAt, $"Delay before attempt {attempt + 1}: JobRetryDelays[{attempt - 1}], the last one when the list is shorter.");
            Check.Equal(timeToLive, resent.ExpiresAt - resent.InsertedAt, $"The retry after attempt {attempt} keeps the time to live of the job, counted again from this send (J-6).");
        }

        Check.Sequence([1, 2, 3, 4, 5], script.Handled.Select(h => h.Context.Attempt), "Attempts.");
        Assert.True(script.Handled.All(h => h.Context.JobId == id), "One job id.");
        Check.Equal(0, Queues.Messages(Env.Queue).Count, "Nothing is left in the queue.");
    }

    [StorageFact]
    [Trait("Rule", "J-5")]
    [Trait("Rule", "J-6")]
    public async Task A_delivery_after_a_crash_counts_as_an_attempt_also_for_the_delay()
    {
        var script = new JobScript().FailAlways();
        await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));
        var message = await ReceiveAsync();

        Check.Equal(JobOutcome.RetryScheduled, await JobHost(script).Dispatcher.DispatchAsync(message.Text, 2), "The second delivery of the first attempt: attempt 2 fails.");

        Check.Equal(2, Assert.Single(script.Handled).Context.Attempt, "Attempt.");
        var resent = Queues.Messages(Env.Queue).Single(m => m.Id != message.Id);
        Check.Equal(Delays[1], resent.VisibleFrom - resent.InsertedAt, "After attempt 2 the delay is JobRetryDelays[1].");
    }

    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-10")]
    public async Task If_sending_the_retry_fails_the_dispatcher_throws_and_the_queue_delivers_again(string fault)
    {
        var script = new JobScript().SucceedAt(2);
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));
        var host = JobHost(script);
        var error = new Azure.RequestFailedException(503, "busy");
        if (fault == "failure")
        {
            host.Fake.FailBefore(IsSend, error);
        }
        else
        {
            host.Fake.FailAfter(IsSend, error);
        }

        var deliveries = await RunQueueAsync(host);

        Assert.True(deliveries[0].Error is not null, $"The retry could not be sent ({fault}), so the dispatcher must throw and the message come back: {Describe(deliveries)}");
        Assert.True(deliveries.Skip(1).All(d => d.Outcome == JobOutcome.Completed), $"Then attempt 2 completes: {Describe(deliveries)}");
        Assert.True(script.Handled.Skip(1).All(h => h.Context.Attempt == 2), $"The delivery again is attempt 2: {string.Join(", ", script.Handled.Select(h => h.Context.Attempt))}.");
        Check.Equal(fault == "failure" ? 2 : 3, script.Handled.Count, fault == "failure" ? "Attempt 1, then attempt 2." : "Attempt 1, then attempt 2 twice: the retry was sent although its answer was lost, and the message came back.");
        Assert.True(script.Handled.All(h => h.Context.JobId == id), "Every delivery has the job id.");
        Check.Equal(0, (await AllFailedAsync(host)).Count, "Nothing is recorded as failed.");
    }

    [StorageTheory]
    [InlineData("permanent", "failure")]
    [InlineData("last attempt", "failure")]
    [InlineData("permanent", "lost answer")]
    [InlineData("last attempt", "lost answer")]
    [Trait("Rule", "J-6")]
    public async Task If_recording_fails_the_dispatcher_throws_and_the_next_delivery_records_the_job(string how, string fault)
    {
        var script = how == "permanent" ? new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("gone") } : new JobScript().FailAlways();
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));
        var message = await ReceiveAsync();
        var host = JobHost(script);
        var dequeueCount = how == "permanent" ? 1 : MaxAttempts;
        var error = new Azure.RequestFailedException(503, "busy");
        if (fault == "failure")
        {
            host.Fake.FailBefore(c => c.Kind == CallKind.Execute && c.Target == Env.FailedJobsTable, error);
        }
        else
        {
            host.Fake.FailAfter(c => c.Kind == CallKind.Execute && c.Target == Env.FailedJobsTable, error);
        }

        JobOutcome? outcome = null;
        var first = await Check.Capture(async () => outcome = await host.Dispatcher.DispatchAsync(message.Text, dequeueCount));
        if (fault == "failure")
        {
            Assert.True(first is not null, "Recording failed, so the dispatcher must throw and the queue deliver the message again.");
        }
        else
        {
            // The recording took effect although its answer was lost. The library may notice (B-8) and return Failed, or throw.
            Assert.True(first is not null || outcome == JobOutcome.Failed, $"After a lost answer of the recording the dispatcher throws or returns Failed, not {outcome}.");
        }

        if (first is not null)
        {
            Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(message.Text, dequeueCount + 1), "The dispatcher threw, so the queue delivers the message again, and that delivery records the job.");
        }

        var entries = await AllFailedAsync(host);
        Assert.True(entries.Count == 1 || (fault == "lost answer" && first is not null && entries.Count == 2), $"One entry for the job{(fault == "lost answer" && first is not null ? ", or two because the first recording took effect although its answer was lost" : "")}, not {entries.Count}.");
        var failed = entries[0];
        Assert.True(entries.All(f => f.JobId == id), "Every entry has the job id.");
        Check.Equal((id, how == "permanent" ? FailureReason.Permanent : FailureReason.AttemptsExhausted), (failed.JobId, failed.Reason), "Job id and reason of the entry.");
        Assert.True(script.GivenUp.Count is 1 or 2, $"GiveUpAsync once, and again only because recording failed: {script.GivenUp.Count} calls.");
        Assert.True(Queues.Messages(Env.Queue).All(m => m.Id == message.Id), "No retry is sent for a job that failed for good.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "J-4")]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-6")]
    public async Task Delay_and_time_to_live_are_rounded_up_to_whole_seconds(bool outbox)
    {
        var script = new JobScript().SucceedAt(2);
        var host = JobHost(new JobScript());
        var options = new JobOptions { Delay = TimeSpan.FromSeconds(1.2), TimeToLive = TimeSpan.FromMinutes(2).Add(TimeSpan.FromTicks(1)) };
        if (outbox)
        {
            await host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(new Email("a", "b"), options).CommitAsync();
        }
        else
        {
            await host.Jobs.EnqueueAsync(new Email("a", "b"), options);
        }

        var job = Assert.Single(Queues.Messages(Env.Queue), m => m.VisibleFrom - m.InsertedAt != CheckDelay);
        Check.Equal((TimeSpan.FromSeconds(2), (TimeSpan?)TimeSpan.FromSeconds(121)), (job.VisibleFrom - job.InsertedAt, job.ExpiresAt - job.InsertedAt), $"A delay of 1.2 seconds and a time to live of 2 minutes and a tick are sent as 2 and 121 seconds: rounded up, as the queue takes whole seconds only (J-4). Calls:\n{host.Fake.Log}");

        var deliveries = await RunQueueAsync(JobHost(script));
        Assert.Contains(deliveries, d => d.Outcome == JobOutcome.Completed);
        Assert.True(deliveries.All(d => d.Error is null), $"No send may be rejected by the queue: {Describe(deliveries)}");
    }

    [StorageFact]
    [Trait("Rule", "J-6")]
    public async Task A_retry_is_sent_while_its_delay_is_shorter_than_the_time_to_live_and_recorded_from_then_on()
    {
        var script = new JobScript().FailAlways();
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"), new JobOptions { TimeToLive = TimeSpan.FromSeconds(61) });
        var host = JobHost(script);

        // Delays are 10 seconds, 1 minute, 5 minutes; the job lives 61 seconds from each send.
        var first = await ReceiveAsync();
        Check.Equal(JobOutcome.RetryScheduled, await host.Dispatcher.DispatchAsync(first.Text, 1), "Attempt 1: a retry after 10 seconds.");
        await Queue.DeleteAsync(first);
        Assert.True(await Queue.WaitForMessageAsync(Env.Queue), "The message of attempt 2.");
        var second = await ReceiveAsync();
        Check.Equal(JobOutcome.RetryScheduled, await host.Dispatcher.DispatchAsync(second.Text, 1), "Attempt 2: a retry after a minute, which is shorter than 61 seconds.");
        await Queue.DeleteAsync(second);
        var resent = Assert.Single(Queues.Messages(Env.Queue));
        Check.Equal((TimeSpan.FromMinutes(1), (TimeSpan?)TimeSpan.FromSeconds(61)), (resent.VisibleFrom - resent.InsertedAt, resent.ExpiresAt - resent.InsertedAt), "Delay and time to live of the message of attempt 3.");
        Assert.True(await Queue.WaitForMessageAsync(Env.Queue), "The message of attempt 3.");
        var third = await ReceiveAsync();

        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(third.Text, 1), "Attempt 3 of 5: the retry would wait 5 minutes, longer than the job lives, so it is recorded instead (J-6).");
        await Queue.DeleteAsync(third);

        Check.Equal(0, Queues.Messages(Env.Queue).Count, "Nothing is sent again.");
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal((id, FailureReason.AttemptsExhausted, 3), (failed.JobId, failed.Reason, failed.Attempts), "Job id, reason and attempts of the entry.");
    }

    // J-7

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "J-10")]
    public async Task A_failed_job_is_sent_again_at_once_with_the_time_of_the_retry_and_no_time_to_live()
    {
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Thumbnail("a.png", 10), new JobOptions { Delay = TimeSpan.FromMinutes(1), TimeToLive = TimeSpan.FromHours(6) });
        await RunQueueAsync(JobHost(new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("gone") }));
        var host = JobHost(new JobScript());
        var failed = Assert.Single(await AllFailedAsync(host));
        Time.Advance(TimeSpan.FromHours(7));

        Assert.True(await host.FailedJobs.RetryAsync(failed.Id), "RetryAsync, after the time to live of the job has passed.");

        var message = Assert.Single(Queues.Messages(Env.Queue));
        Check.Equal((Now, Now, (DateTimeOffset?)null), (message.InsertedAt, message.VisibleFrom, message.ExpiresAt), "The job is sent again without delay and without a time to live (J-7).");
        var calls = host.Fake.Calls.ToList();
        Assert.True(calls.FindLastIndex(c => IsSend(c)) < calls.FindLastIndex(c => c.Kind == CallKind.Execute), $"It sends first and then removes the entry. Calls:\n{host.Fake.Log}");
        var script = new JobScript();
        await RunQueueAsync(JobHost(script));
        var handled = Assert.Single(script.Handled);
        Check.Equal((id, 1, Now), (handled.Context.JobId, handled.Context.Attempt, handled.Context.EnqueuedAt), "Attempt 1 with its job id; its enqueue time is that of RetryAsync.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    public async Task If_sending_a_failed_job_again_fails_its_entry_stays()
    {
        var id = await JobHost(new JobScript()).Jobs.EnqueueAsync(new Thumbnail("a.png", 10));
        await RunQueueAsync(JobHost(new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("gone") }));
        var host = JobHost(new JobScript());
        var failed = Assert.Single(await AllFailedAsync(host));
        var error = new Azure.RequestFailedException(503, "busy");
        host.Fake.FailBefore(IsSend, error);

        var exception = await Check.ThrowsAsync<Azure.RequestFailedException>(() => host.FailedJobs.RetryAsync(failed.Id), "The job cannot be sent.");

        Assert.Same(error, exception);
        Check.Equal(0, Queues.Messages(Env.Queue).Count, "Nothing was sent.");
        var still = Assert.Single(await AllFailedAsync(host));
        Check.Equal((id, FailureReason.Permanent), (still.JobId, still.Reason), "The job could not be sent, so its entry must stay: it is the only place the job still exists.");
        Assert.True(await host.FailedJobs.RetryAsync(still.Id), "RetryAsync once the queue works again.");
        var script = new JobScript();
        await RunQueueAsync(JobHost(script));
        Check.Equal((id, 1), (Assert.Single(script.Handled).Context.JobId, script.Handled[0].Context.Attempt), "The job is handled as attempt 1 with its job id.");
        Check.Equal(0, (await AllFailedAsync(host)).Count, "The entry is removed.");
    }

    [StorageFact]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "B-4")]
    public async Task Failed_jobs_are_listed_and_purged_through_short_and_empty_pages_of_the_backend()
    {
        var host = JobHost(new JobScript());
        var times = new List<DateTimeOffset>();
        for (var i = 0; i < 23; i++)
        {
            times.Add(Now);
            await host.Dispatcher.DispatchAsync($"garbage {i:D2}", 1);
            Time.Advance(TimeSpan.FromMinutes(1));
        }

        var reader = JobHost(new JobScript());
        reader.Fake.Paging = FakePaging.ShortAndEmpty;
        var pages = new List<FailedJobPage>();
        string? cursor = null;
        do
        {
            var page = await reader.FailedJobs.ListAsync(5, cursor);
            pages.Add(page);
            cursor = page.Cursor;
        }
        while (cursor is not null && pages.Count < 30);

        Check.Sequence(Enumerable.Range(0, 23).Reverse().Select(i => $"garbage {i:D2}"), pages.SelectMany(p => p.Items).Select(f => f.Message), "23 entries read through backend pages of at most three rows of which every second is empty (B-4): each once, most recently failed first.");
        Check.Sequence([5, 5, 5, 5, 3], pages.Select(p => p.Items.Count), "Pages of 5: full except the last, whose cursor is null, however short the pages of the backend are.");
        Check.Equal(11, await reader.FailedJobs.PurgeAsync(times[10]), "PurgeAsync removes the eleven entries recorded at or before the time, through the same short pages.");
        Check.Sequence(Enumerable.Range(11, 12).Reverse().Select(i => $"garbage {i:D2}"), (await AllFailedAsync(reader)).Select(f => f.Message), "Entries left.");
    }

    // J-2

    [StorageTheory]
    [InlineData("a handler for a type that is not declared")]
    [InlineData("a second handler for a type")]
    [Trait("Rule", "J-2")]
    public async Task Mistakes_of_handler_registration_are_reported_at_the_latest_at_the_first_dispatch(string mistake)
    {
        await JobHost(new JobScript()).Jobs.EnqueueAsync(new Email("a", "b"));
        var text = (await ReceiveAsync()).Text;

        var exception = await Check.Capture(async () =>
        {
            var host = JobHost(new JobScript(), handlers: s =>
            {
                HandleAll(s);
                _ = mistake.StartsWith("a second", StringComparison.Ordinal) ? s.AddJobHandler<Email, OtherEmailHandler>() : s.AddJobHandler<Undeclared, ScriptedHandler<Undeclared>>();
            });
            await host.Dispatcher.DispatchAsync(text, 1);
        });

        Assert.True(exception is StoreConfigurationException, $"{mistake}: a StoreConfigurationException when the service provider is built or at the latest at the first dispatch, not: {exception?.ToString() ?? "no exception"}");
    }

    // J-9, J-10

    [StorageTheory]
    [InlineData("failure")]
    [InlineData("lost answer")]
    [Trait("Rule", "J-9")]
    public async Task If_a_check_message_cannot_be_sent_nothing_is_committed_and_the_exception_passes_through(string fault)
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var error = new Azure.RequestFailedException(503, "busy");
        if (fault == "failure")
        {
            host.Fake.FailBefore(IsSend, error);
        }
        else
        {
            host.Fake.FailAfter(IsSend, error);
        }

        var exception = await Check.ThrowsAsync<Azure.RequestFailedException>(() => host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("a", "b")).CommitAsync(), $"The check message cannot be sent ({fault}).");

        Assert.Same(error, exception);
        Assert.True(host.Fake.Calls.All(c => c.Kind != CallKind.Execute), $"The check message is sent before the batch, so nothing is committed. Calls:\n{host.Fake.Log}");
        await RunQueueAsync(JobHost(script));
        Check.Equal(0, script.Handled.Count, "No job of the failed commit is sent.");
        Check.Null(await host.Store<Note>().In("f").GetAsync("a"), "The record is not written.");
    }

    [StorageFact]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-10")]
    public async Task After_a_failed_send_the_check_message_sends_the_job_with_its_delay_from_then_on()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var enqueuedAt = Now;
        var sending = true;
        host.Fake.FailBefore(c => sending && IsSend(c) && c.Delay == TimeSpan.FromMinutes(10), new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);

        await host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("a", "b"), new JobOptions { JobId = "late", Delay = TimeSpan.FromMinutes(10), TimeToLive = TimeSpan.FromDays(1) }).CommitAsync();
        sending = false;

        Check.Equal(CheckDelay, Assert.Single(Queues.Messages(Env.Queue)).VisibleFrom - enqueuedAt, $"Sending the job failed after the commit, which must not fail the commit; only the check message, with a delay of OutboxCheckDelay, is in the queue. Calls:\n{host.Fake.Log}");
        Assert.Contains(await RawRowsAsync(), r => r.PartitionKey == "f" && r.RowKey.StartsWith('~'));
        Assert.True(await Queue.WaitForMessageAsync(Env.Queue), "The check message.");
        Check.Equal(JobOutcome.OutboxChecked, (await Queue.DeliverNextAsync(JobHost(new JobScript()).Dispatcher, Env.Queue))?.Outcome, "The check message is dispatched.");
        var job = Assert.Single(Queues.Messages(Env.Queue));
        Check.Equal(enqueuedAt + CheckDelay, job.InsertedAt, "The check sent the job.");
        Check.Equal(TimeSpan.FromMinutes(10), job.VisibleFrom - job.InsertedAt, "The delay of the job counts from this send (J-10).");
        Check.Equal(TimeSpan.FromDays(1), job.ExpiresAt - job.InsertedAt, "The time to live of the job.");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
        await RunQueueAsync(JobHost(script));
        var handled = Assert.Single(script.Handled);
        Check.Equal(("late", enqueuedAt), (handled.Context.JobId, handled.Context.EnqueuedAt), "Job id and enqueue time of the Enqueue call.");
    }

    [StorageFact]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-10")]
    public async Task After_the_commit_the_job_is_sent_with_its_delay_and_time_to_live_from_then_and_its_outbox_row_is_deleted()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var enqueuedAt = Now;
        var unit = host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("a", "b"), new JobOptions { JobId = "late", Delay = TimeSpan.FromMinutes(10), TimeToLive = TimeSpan.FromDays(1) });
        Time.Advance(TimeSpan.FromSeconds(30));

        await unit.CommitAsync();

        var messages = Queues.Messages(Env.Queue);
        Check.Equal(2, messages.Count, $"The check message and the job. Calls:\n{host.Fake.Log}");
        Assert.True(messages.All(m => m.InsertedAt == Now), "Both are sent by CommitAsync.");
        var job = Assert.Single(messages, m => m.VisibleFrom - m.InsertedAt == TimeSpan.FromMinutes(10));
        Check.Equal(TimeSpan.FromDays(1), job.ExpiresAt - job.InsertedAt, "The time to live of the job counts from the send (J-10).");
        var check = Assert.Single(messages, m => m.Id != job.Id);
        Check.Equal(CheckDelay, check.VisibleFrom - check.InsertedAt, "The check message has a delay of OutboxCheckDelay (J-9).");
        Assert.True(check.ExpiresAt is null, $"The check message has no time to live (J-9): it must not expire before it was delivered, also again and again after failures; it expires at {check.ExpiresAt:O}.");
        Assert.True(host.Fake.Calls.First(IsSend).Delay == CheckDelay && host.Fake.Calls.TakeWhile(c => c.Kind != CallKind.Execute).Any(IsSend), $"The check message is sent before the batch (J-9). Calls:\n{host.Fake.Log}");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));

        var deliveries = await RunQueueAsync(JobHost(script));
        Check.Sequence([JobOutcome.OutboxChecked, JobOutcome.Completed], deliveries.Select(d => d.Outcome), $"The check finds no outbox row and does nothing; then the job is delivered once: {Describe(deliveries)}");
        var handled = Assert.Single(script.Handled);
        Check.Equal(("late", 1, enqueuedAt), (handled.Context.JobId, handled.Context.Attempt, handled.Context.EnqueuedAt), "Job id, attempt and the time of the Enqueue call, not of the commit (J-10).");
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "J-9")]
    public async Task An_OutboxCheckDelay_of_7_days_works()
    {
        var host = JobHost(new JobScript(), configure: o => o.OutboxCheckDelay = TimeSpan.FromDays(7));

        await host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("a", "b")).CommitAsync();

        var messages = Queues.Messages(Env.Queue);
        Check.Sequence([TimeSpan.Zero, TimeSpan.FromDays(7)], messages.Select(m => m.VisibleFrom - m.InsertedAt).Order(), "The job, and its check message with the longest delay a queue allows (J-8).");
        Assert.True(messages.All(m => m.ExpiresAt is null), "Neither expires.");
    }

    [StorageFact]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "B-7")]
    public async Task After_the_commit_the_jobs_are_sent_without_the_token_of_the_caller()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        using var cancellation = new CancellationTokenSource();

        // The caller cancels the moment the batch is written.
        host.Fake.RunAfter(c => c.Kind == CallKind.Execute && c.Target == Table, () => cancellation.CancelAsync());
        var exception = await Check.Capture(() => host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("a", "1")).Enqueue(new Email("a", "2")).CommitAsync(cancellation.Token));

        Assert.True(exception is null or OperationCanceledException, $"The commit took effect; only its cancellation may come out, not {exception}");
        Check.Equal("f", (await host.Store<Note>().In("f").GetAsync("a"))?.Value.Folder, "The record is written.");
        Check.Equal(2, Queues.Messages(Env.Queue).Count(m => m.VisibleFrom == m.InsertedAt), $"Sending the jobs and deleting their outbox rows does not use the caller's token (J-9): both jobs are in the queue at once, they do not wait for the check messages. Calls:\n{host.Fake.Log}");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
        await RunQueueAsync(JobHost(script));
        Check.Sequence(["1", "2"], script.Handled.Select(h => ((Email)h.Job).Subject).Order(StringComparer.Ordinal), "Each job is handled once; the check messages find nothing.");
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "B-8")]
    public async Task After_a_lost_answer_of_the_batch_the_exception_passes_through_and_the_check_message_sends_the_job(bool onlyJobs)
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var error = new Azure.RequestFailedException(500, "answer lost");
        host.Fake.FailAfter(c => c.Kind == CallKind.Execute && c.Target == Table, error);
        var unit = host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(new Email("a", "b"), new JobOptions { JobId = "j1" });
        if (!onlyJobs)
        {
            unit.Add(new Note("f", "a"));
        }

        var exception = await Check.Capture(() => unit.CommitAsync());

        Assert.True(ReferenceEquals(exception, error), $"The batch took effect, its answer was lost: the exception passes through (B-8, J-9), not {exception?.ToString() ?? "no exception"}. Calls:\n{host.Fake.Log}");
        Check.Equal(onlyJobs ? null : "f", (await host.Store<Note>().In("f").GetAsync("a"))?.Value.Folder, "The record of the unit of work.");
        var deliveries = await RunQueueAsync(JobHost(script));
        var handled = Assert.Single(script.Handled);
        Check.Equal("j1", handled.Context.JobId, $"The commit took effect, so the job must be sent: by the check message at the latest. Deliveries: {Describe(deliveries)}");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
    }

    [StorageFact]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-10")]
    public async Task If_the_outbox_row_cannot_be_deleted_the_check_sends_the_job_again_with_the_same_job_id()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript());
        var enqueuedAt = Now;
        var deleting = true;
        host.Fake.FailBefore(c => deleting && c.Kind == CallKind.Execute && c.Target == Table && c.Operations.Any(o => o.Kind == RowOperationKind.Delete), new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);

        await host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("a", "b")).CommitAsync();
        deleting = false;

        Check.Equal("f", (await host.Store<Note>().In("f").GetAsync("a"))?.Value.Folder, "Failing to delete the outbox row does not fail the commit (J-9).");
        var deliveries = await RunQueueAsync(JobHost(script));

        Check.Equal(2, script.Handled.Count, $"The job was sent after the commit; its outbox row could not be deleted, so the check message sends it again: delivery is at least once (J-10). Deliveries: {Describe(deliveries)}");
        Check.Equal(1, script.Handled.Select(h => (h.Context.JobId, h.Context.EnqueuedAt, h.Context.Attempt, h.Job)).Distinct().Count(), "Both deliveries have the same job id, enqueue time, attempt and content, so the handler can recognise the repetition.");
        Check.Equal(enqueuedAt, script.Handled[0].Context.EnqueuedAt, "The enqueue time.");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "K-5")]
    [Trait("Rule", "G-5")]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "N-9")]
    public async Task Outbox_rows_do_not_disturb_indexes_newest_first_or_Reindex_of_indexed_stores()
    {
        var script = new JobScript();
        var memberTable = Env.NewTable();
        var host = JobHost(new JobScript(), handlers: s =>
        {
            HandleAll(s);
            s.AddStore<Post>(Env.OtherTable, Post.DeclareAcross).AddStore<Member>(memberTable, Member.Declare);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async c =>
            {
                await c.ReindexAsync<Post>();
                await c.ReindexAsync<Member>();
            })).AddMigration<FirstMigration>();
        });
        var (posts, members) = (host.Store<Post>(), host.Store<Member>());
        var sending = true;
        host.Fake.FailBefore(c => sending && IsJobSend(c), new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);
        await posts.In("a").BeginUnitOfWork().Add(new Post("a", "1") { Slug = "one" }).Enqueue(new Email("a", "1")).Add(new Post("a", "2")).CommitAsync();
        await posts.In("j").BeginUnitOfWork().Enqueue(new Email("a", "2")).CommitAsync();
        await members.In("t").BeginUnitOfWork()
            .Add(new Member("t", "m1") { City = "Ulm", Score = 5, Email = "A@x.de", Badge = "b1", Passport = "p1" })
            .Enqueue(new Email("a", "3"))
            .Add(new Member("t", "m2") { City = "Bonn", Score = 7 })
            .CommitAsync();
        sending = false;

        async Task AssertReadsAsync(string when)
        {
            Check.Sequence(["2", "1"], (await posts.In("a").Query().NewestFirst().ToListAsync()).Select(p => p.Value.Id), $"{when}: NewestFirst in the partition with an outbox row.");
            Check.Sequence(["1", "2"], (await posts.In("a").Query().ToListAsync()).Select(p => p.Value.Id), $"{when}: query of the partition.");
            Check.Sequence(["a/2", "a/1"], (await posts.LatestAsync(10)).Items.Select(Posts.Name), $"{when}: LatestAsync across partitions.");
            Check.Equal(0, (await posts.In("j").LatestAsync(10)).Items.Count, $"{when}: a partition with only an outbox row has no records.");
            Check.Equal("1", (await posts.In("a").FindByUniqueAsync(nameof(Post.Slug), "one"))?.Value.Id, $"{when}: unique index.");
            Check.Sequence(["m1"], (await members.In("t").Query().Where(m => m.City == "Ulm").ToListAsync()).Select(m => m.Value.Id), $"{when}: index query.");
            Check.Sequence(["m2", "m1"], (await members.In("t").Query().OrderBy(m => m.City).ToListAsync()).Select(m => m.Value.Id), $"{when}: ordered by an index.");
            Check.Sequence(["m2", "m1"], (await members.In("t").Query().OrderByDescending(m => m.Score).ToListAsync()).Select(m => m.Value.Id), $"{when}: ordered by a descending index.");
            Check.Equal("m1", (await members.FindByUniqueAsync(nameof(Member.Passport), "p1"))?.Value.Id, $"{when}: global unique index.");
            Check.Equal(2, await members.QueryAllPartitions().AllowScan().CountAsync(), $"{when}: table scan.");
        }

        await AssertReadsAsync("With outbox rows");
        Check.Sequence([FirstMigration.Name], await host.MigrateAsync(), "A migration that runs ReindexAsync for both stores.");
        await AssertReadsAsync("After ReindexAsync");

        var deliveries = await RunQueueAsync(JobHost(script));
        Check.Sequence(["1", "2", "3"], script.Handled.Select(h => ((Email)h.Job).Subject).Order(StringComparer.Ordinal), $"ReindexAsync left the outbox rows alone (J-8), so the check messages send all three jobs: {Describe(deliveries)}");
        await AssertReadsAsync("After the outbox rows are gone");
        await MemberIndexes.AssertConsistentAsync(host, "After a unit of work with a job, ReindexAsync and the check message", exactRows: true);
    }

    [StorageFact]
    [Trait("Rule", "J-8")]
    [Trait("Rule", "K-5")]
    [Trait("Rule", "G-5")]
    public async Task Queries_never_show_outbox_rows_and_Reindex_leaves_them_alone()
    {
        var script = new JobScript();
        var host = JobHost(new JobScript(), handlers: s =>
        {
            HandleAll(s);
            s.AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => await c.ReindexAsync<Note>())).AddMigration<FirstMigration>();
        });
        var store = host.Store<Note>();
        var sending = true;
        host.Fake.FailBefore(c => sending && IsSend(c) && c.Delay != CheckDelay, new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);
        await store.In("f").BeginUnitOfWork().Add(new Note("f", "a")).Add(new Note("f", "~b")).Enqueue(new Email("a", "1")).CommitAsync();
        await store.In("j").BeginUnitOfWork().Enqueue(new Email("a", "2")).CommitAsync();
        sending = false;
        var outbox = (await RawRowsAsync()).Where(r => r.RowKey.StartsWith('~')).Select(Describe).ToList();
        Check.Equal(2, outbox.Count, "The jobs could not be sent after the commits, so their outbox rows remain.");

        Check.Sequence(["a", "~b"], (await store.In("f").Query().ToListAsync()).Select(n => n.Value.Id).Order(StringComparer.Ordinal), "Query of the partition; a record whose key starts with ~ is a record.");
        Check.Equal(2, await store.In("f").Query().CountAsync(), "CountAsync.");
        Check.Sequence(["a", "~b"], (await store.In("f").Query().PageAsync(10)).Items.Select(n => n.Value.Id).Order(StringComparer.Ordinal), "PageAsync.");
        Check.Equal(0, (await store.In("j").Query().ToListAsync()).Count, "A partition with only an outbox row has no records.");
        Check.Null(await store.In("j").Query().FirstOrDefaultAsync(), "FirstOrDefaultAsync of that partition.");
        Check.Sequence(["a", "~b"], (await store.QueryAllPartitions().AllowScan().ToListAsync()).Select(n => n.Value.Id).Order(StringComparer.Ordinal), "QueryAllPartitions.");

        Check.Sequence([FirstMigration.Name], await host.MigrateAsync(), "A migration that runs ReindexAsync.");
        Check.Sequence(outbox, (await RawRowsAsync()).Where(r => r.RowKey.StartsWith('~')).Select(Describe), "ReindexAsync leaves the outbox rows alone.");

        await RunQueueAsync(JobHost(script));
        Check.Sequence(["1", "2"], script.Handled.Select(h => ((Email)h.Job).Subject).Order(StringComparer.Ordinal), "The check messages send both jobs.");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
    }

    public static TheoryData<string, bool> CommitFaults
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

    [StorageTheory, MemberData(nameof(CommitFaults))]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-10")]
    [Trait("Rule", "J-8")]
    public async Task A_fault_at_any_call_of_a_commit_never_loses_a_committed_job_and_never_sends_one_of_a_failed_commit(string fault, bool onlyJobs)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 50, "More than 50 backend calls for one commit.");
            await using var test = new JobFaultTests();
            var calls = await test.CommitWithFaultAsync(fault, onlyJobs, n);
            if (calls < n)
            {
                break;
            }
        }
    }

    /// <summary>Commits a unit of work with two jobs with a fault at its n-th call, then runs the queue; returns the number of calls of the commit.</summary>
    private async Task<int> CommitWithFaultAsync(string fault, bool onlyJobs, int n)
    {
        var host = JobHost(new JobScript());
        var store = host.Store<Note>();
        var existing = await store.AddAsync(new Note("f", "b", "before"));
        var enqueuedAt = Now;
        var unit = store.In("f").BeginUnitOfWork();
        if (!onlyJobs)
        {
            unit.Add(new Note("f", "a", "new")).Replace(existing.Value with { Text = "after" }, existing.ETag);
        }

        unit.Enqueue(new Email("ada", "1"), new JobOptions { JobId = "j1" }).Enqueue(new Thumbnail("t", 2), new JobOptions { JobId = "j2", Delay = TimeSpan.FromMinutes(2) });
        var active = true;
        var error = new InvalidDataException("injected");
        using var cancellation = new CancellationTokenSource();
        Inject(host, fault, n, () => active, error, cancellation);

        var before = host.Fake.Calls.Count;
        var exception = await Check.Capture(() => unit.CommitAsync(cancellation.Token));
        active = false;
        var calls = host.Fake.Calls.Count - before;
        var what = $"{(onlyJobs ? "A unit of work with only two jobs" : "A unit of work with two records and two jobs")}, {fault} at call {n}: {(calls >= n ? host.Fake.Calls[before + n - 1] : "(none)")}. Outcome: {exception?.GetType().Name ?? "success"}. Calls:\n{host.Fake.Log}\n";
        Assert.True(exception is null or SimulatedCrashException or OperationCanceledException || ReferenceEquals(exception, error), $"{what}Only the exception of the backend may come out, not {exception}");

        var script = new JobScript();
        var other = JobHost(script);
        bool? committed = null;
        if (!onlyJobs)
        {
            var added = await other.Store<Note>().In("f").GetAsync("a");
            var replaced = (await other.Store<Note>().In("f").GetAsync("b"))?.Value.Text == "after";
            Assert.True((added is not null) == replaced, $"{what}The records must be all written or none.");
            committed = replaced;
            Assert.True(exception is not null || replaced, $"{what}CommitAsync succeeded, but the records are not written.");
        }

        var deliveries = await Queue.RunUntilIdleAsync(other.Dispatcher, Env.Queue);
        what += $"Deliveries: {Describe(deliveries)}\n";
        var handled = script.Handled.Select(h => h.Context.JobId).Distinct().Order(StringComparer.Ordinal).ToList();
        if (exception is null || committed == true)
        {
            Check.Sequence(["j1", "j2"], handled, $"{what}The commit took effect, so every job must be handled at least once.");
        }
        else if (committed == false)
        {
            Check.Sequence([], handled, $"{what}The commit did not take effect, so no job may ever be handled.");
        }
        else
        {
            Assert.True(handled.Count is 0 or 2, $"{what}The jobs of a unit of work are committed together or not at all, but only {string.Join(", ", handled)} were handled.");
        }

        foreach (var job in script.Handled)
        {
            var (kind, value) = job.Context.JobId == "j1" ? ("email", (object)new Email("ada", "1")) : ("thumbnail", new Thumbnail("t", 2));
            Check.Equal((kind, enqueuedAt, value), (job.Context.Kind, job.Context.EnqueuedAt, job.Job), $"{what}Every delivery of job {job.Context.JobId} has its kind, the enqueue time of its Enqueue call and its content.");
        }

        Assert.True(deliveries.All(d => d.Error is null), $"{what}No delivery may fail.");
        Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));
        return calls;
    }

    public static TheoryData<string, string> DispatchFaults
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var scenario in new[] { "a failing handler", "a handler that gives up", "an unreadable message", "a check message" })
            {
                foreach (var fault in new[] { "failure", "lost answer", "crash before", "crash after" })
                {
                    data.Add(scenario, fault);
                }
            }

            return data;
        }
    }

    [StorageTheory, MemberData(nameof(DispatchFaults))]
    [Trait("Rule", "J-5")]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-10")]
    public async Task A_fault_at_any_call_of_a_dispatch_never_loses_the_job(string scenario, string fault)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 50, "More than 50 backend calls for one dispatch.");
            await using var test = new JobFaultTests();
            if (await test.DispatchWithFaultAsync(scenario, fault, n) < n)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Delivers a message to an instance that has a fault at its n-th backend call, as the host does: when the dispatcher
    /// throws or the process dies, the message comes back. Another instance then works the queue off. Returns the number
    /// of calls of the first delivery.
    /// </summary>
    private async Task<int> DispatchWithFaultAsync(string scenario, string fault, int n)
    {
        var script = scenario switch
        {
            "a failing handler" => new JobScript().SucceedAt(3),
            "a handler that gives up" => new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("gone") },
            _ => new JobScript(),
        };
        var sender = JobHost(new JobScript());
        var enqueuedAt = Now;
        switch (scenario)
        {
            case "an unreadable message":
                await sender.Connection.Queues!.SendAsync(Env.Queue, "not a message", null, null);
                break;
            case "a check message":
                // The job could not be sent after the commit, so its outbox row waits for the check message.
                var sending = true;
                sender.Fake.FailBefore(c => sending && IsJobSend(c), new Azure.RequestFailedException(503, "busy"), times: int.MaxValue);
                await sender.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "a")).Enqueue(new Email("ada", "1"), new JobOptions { JobId = "j1" }).CommitAsync();
                sending = false;
                break;
            default:
                await sender.Jobs.EnqueueAsync(new Email("ada", "1"), new JobOptions { JobId = "j1" });
                break;
        }

        var faulty = JobHost(script);
        var active = true;
        var error = new InvalidDataException("injected");
        Inject(faulty, fault, n, () => active, error);
        Assert.True(await Queue.WaitForMessageAsync(Env.Queue), "The message.");
        var first = Check.NotNull(await Queue.DeliverNextAsync(faulty.Dispatcher, Env.Queue), "The first delivery.");
        active = false;
        var calls = faulty.Fake.Calls.Count;
        var healthy = JobHost(script);
        var rest = await Queue.RunUntilIdleAsync(healthy.Dispatcher, Env.Queue);
        IReadOnlyList<Delivery> deliveries = [first, .. rest];
        var failedCall = calls >= n ? faulty.Fake.Calls[n - 1] : null;
        var what = $"{scenario}, {fault} at call {n} of the first delivery: {failedCall?.ToString() ?? "(none)"}. Deliveries: {Describe(deliveries)}. Calls of the first delivery:\n{faulty.Fake.Log}\n";

        Assert.True(first.Error is null or SimulatedCrashException || ReferenceEquals(first.Error, error), $"{what}Only the exception of the backend may come out of the dispatcher, not {first.Error}");
        Assert.True(rest.All(d => d.Error is null), $"{what}Without faults no delivery may fail.");
        Check.Equal(0, Queue.Poisoned.Count, $"{what}No message may end as poison.");
        foreach (var job in script.Handled)
        {
            Check.Equal(("j1", "email", enqueuedAt, (object)new Email("ada", "1")), (job.Context.JobId, job.Context.Kind, job.Context.EnqueuedAt, job.Job), $"{what}Every delivery of the job has its job id, kind, enqueue time and content (J-10).");
        }

        var failed = await AllFailedAsync(healthy);
        switch (scenario)
        {
            case "a failing handler":
                Assert.Contains(deliveries, d => d.Outcome == JobOutcome.Completed);
                Assert.True(script.Handled.Count(h => h.Context.Attempt == 3) >= 1 && script.Handled.All(h => h.Context.Attempt is >= 1 and <= 3), $"{what}The handler fails attempts 1 and 2 and completes attempt 3; however the retries were sent, the job must reach attempt 3 and not go beyond. Attempts: {string.Join(", ", script.Handled.Select(h => h.Context.Attempt))}.");
                Check.Equal(0, failed.Count, $"{what}The job completed, so nothing is recorded as failed.");
                break;
            case "a handler that gives up":
                Assert.True(failed.Count >= 1 && failed.All(f => f.JobId == "j1" && f.Reason == FailureReason.Permanent), $"{what}The job failed for good, so it must be recorded, at least once: {failed.Count} entries.");
                Assert.True(deliveries.All(d => d.Outcome is null or JobOutcome.Failed), $"{what}No retry for a job that failed for good.");
                Assert.True(script.GivenUp.Count >= 1, $"{what}GiveUpAsync is called.");
                break;
            case "an unreadable message":
                Assert.True(failed.Count >= 1 && failed.All(f => f.Reason == FailureReason.Unreadable && f.Message == "not a message"), $"{what}The message must be recorded as unreadable, at least once: {failed.Count} entries.");
                Check.Equal(0, script.Handled.Count, $"{what}No handler runs.");
                break;
            default:
                Assert.True(script.Handled.Count >= 1, $"{what}The outbox row exists, so the check message must send the job (J-9), at least once.");
                Assert.True(deliveries.All(d => d.Outcome is null or JobOutcome.OutboxChecked or JobOutcome.Completed), $"{what}Only checks and the job.");
                Check.Equal(0, failed.Count, $"{what}Nothing is recorded as failed.");

                // If the send or the delete fails, the dispatcher throws and the check is delivered again (J-9).
                if (fault == "failure" && failedCall is { Kind: CallKind.Execute or CallKind.QueueSend })
                {
                    Assert.True(ReferenceEquals(first.Error, error), $"{what}The check message could not {(failedCall.Kind == CallKind.Execute ? "delete the outbox row" : "send the job")}, so the dispatcher must throw.");
                    Check.Equal(failedCall.Kind == CallKind.Execute ? 2 : 1, script.Handled.Count, $"{what}Deliveries of the job: the check is delivered again and sends the job{(failedCall.Kind == CallKind.Execute ? " a second time, as its row is still there" : "")}.");
                }

                Assert.DoesNotContain(await RawRowsAsync(), r => r.RowKey.StartsWith('~'));

                break;
        }

        return calls;
    }

    private static string Describe(TableRow row) =>
        $"{row.PartitionKey}|{row.RowKey}|{string.Join(";", row.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={c.Value}"))}";
}
