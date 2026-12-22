using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC J-13 and J-15 with B-6 and J-9: raw sends and legacy messages when calls fail or the process crashes. Needs the fake.</summary>
[Trait("Area", "Jobs")]
public sealed class LegacyJobFaultTests() : JobTestBase(new FakeEnvironment())
{
    private FakeQueues Queues => ((FakeEnvironment)Env).QueueStorage;

    private TestHost RawHost() => JobHost(new JobScript(), configure: o => o.OutboxCheckQueue = Env.Queue);

    [StorageTheory]
    [Trait("Rule", "J-15")]
    [Trait("Rule", "J-9")]
    [InlineData("crash before")]
    [InlineData("crash after")]
    public async Task A_crash_at_any_call_of_a_commit_with_a_raw_text_sends_it_exactly_when_the_commit_took_effect(string fault)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 50, "More than 50 backend calls for one commit.");
            await using var test = new LegacyJobFaultTests();
            var host = test.RawHost();
            if (fault == "crash before")
                host.Fake.CrashBefore(_ => true, n);
            else
                host.Fake.CrashAfter(_ => true, n);

            var exception = await Check.Capture(() => host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "1")).EnqueueRaw(test.Env.OtherQueue, "raw text").CommitAsync());
            var what = $"{fault} call {n}:\n{host.Fake.Log}\n";
            var after = test.RawHost();
            var committed = await after.Store<Note>().In("f").GetAsync("1") is not null;
            await test.RunQueueAsync(after);

            var sent = test.Queues.Messages(test.Env.OtherQueue).Select(m => m.Text).ToList();
            Assert.True(committed ? sent.Count >= 1 : sent.Count == 0, $"{what}Committed {committed}, texts sent: {sent.Count}.");
            Assert.True(sent.All(t => t == "raw text"), $"{what}Only the text, unchanged.");
            Check.Equal(committed ? 1 : 0, (await test.RawRowsAsync()).Count, $"{what}No outbox row is left behind.");
            if (exception is null)
            {
                Assert.True(committed, $"{what}Success means committed.");
                return;
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "J-15")]
    [Trait("Rule", "J-4")]
    public async Task A_failure_of_the_queue_passes_through_SendRawAsync()
    {
        var host = RawHost();
        var error = new InvalidDataException("queue down");
        host.Fake.FailBefore(c => c.Kind == CallKind.QueueSend, error);

        Assert.Same(error, await Check.Capture(() => host.Jobs.SendRawAsync(Env.OtherQueue, "x")));
        Assert.Empty(Queues.Messages(Env.OtherQueue));
    }

    [StorageFact]
    [Trait("Rule", "J-13")]
    [Trait("Rule", "J-6")]
    public async Task When_the_retry_of_a_legacy_job_cannot_be_sent_the_message_is_delivered_again()
    {
        var script = new JobScript().SucceedAt(2);
        var host = JobHost(script, q => q.Job<LegacyPhotoJob>("photo-processing").AcceptLegacy(LegacyPhotoJob.Parse, j => j.RequestId),
            s => s.AddJobHandler<LegacyPhotoJob, ScriptedHandler<LegacyPhotoJob>>());
        var error = new InvalidDataException("queue down");
        host.Fake.FailBefore(c => c.Kind == CallKind.QueueSend, error);
        var text = new LegacyPhotoJob("t", "p", "r1").ToLegacyText();

        Assert.Same(error, await Check.Capture(() => host.Dispatcher.DispatchAsync(text, 1)));
        Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(text, 2), "The redelivery is attempt 2 and succeeds.");

        Check.Sequence([1, 2], script.Handled.Select(h => h.Context.Attempt), "Attempts.");
        Assert.Empty(await AllFailedAsync(host));
    }
}
