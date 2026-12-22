using System.Text.RegularExpressions;

namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>
/// SPEC J under random schedules. Producers commit units of work with jobs, enqueue jobs directly, or lose a conflict. A queue
/// host delivers what is visible, again after a throw and sometimes although the dispatch succeeded (at least once), also to
/// two workers at a time. Every call to storage or to the queue may fail, lose its answer, be cancelled or be the last of its
/// process; handlers fail on their own, too. Messages nobody can read lie in between.
/// </summary>
[Trait("Category", "Robustness")]
public sealed partial class JobRobustnessTests
{
    private const int Rounds = 12;
    private static readonly TimeSpan Invisible = TimeSpan.FromSeconds(30);

    private const string NotJson = "not a message";
    private const string UnknownKind = """{"$sentinel":"job","queue":"mail","kind":"gone","jobId":"poison-kind","attempt":1,"enqueuedAt":"2026-12-17T12:00:00+00:00","timeToLive":null,"job":{}}""";
    private const string NoHandler = """{"$sentinel":"job","queue":"mail","kind":"unhandled","jobId":"poison-handler","attempt":1,"enqueuedAt":"2026-12-17T12:00:00+00:00","timeToLive":null,"job":{"id":1}}""";
    private const string BadJob = """{"$sentinel":"job","queue":"mail","kind":"send-mail","jobId":"poison-job","attempt":1,"enqueuedAt":"2026-12-17T12:00:00+00:00","timeToLive":null,"job":[1,2]}""";

    [Fact]
    [Trait("Rule", "J-6")]
    [Trait("Rule", "J-7")]
    [Trait("Rule", "J-9")]
    [Trait("Rule", "J-10")]
    public void Committed_jobs_run_or_are_recorded_and_jobs_of_failed_commits_never_run() => Sim.RunSeeds(Sim.Schedules(150), RunAsync);

    /// <summary>One seed, to repeat a failure of the test above.</summary>
    [Theory]
    [InlineData(0)]
    [Trait("Rule", "J-9")]
    public void One_schedule(int seed) => Sim.Run(seed, sim => RunAsync(sim, seed));

    private sealed record Delivery(string Text, long Count, DateTimeOffset VisibleAt);

    private sealed class World
    {
        public required Env Env { get; init; }
        public required Random Random { get; init; }
        public List<string> Log { get; } = [];
        public List<Delivery> Again { get; } = [];
        public Dictionary<int, string> Handler { get; } = [];
        public Dictionary<string, int> Completed { get; } = [];
        public Dictionary<string, List<string>> Thrown { get; } = [];
        public Dictionary<string, DateTimeOffset> EnqueuedAt { get; } = [];
        public HashSet<string> Accepted { get; } = [];
        public HashSet<string> ReturnedFailed { get; } = [];
        public bool HandlersSucceed { get; set; }
        public string? Violation { get; set; }

        public void Require(bool condition, string message)
        {
            if (!condition)
                Violation ??= message;
        }
    }

    private static string? JobId(string text) => JobIdPattern().Match(text) is { Success: true } match ? match.Groups[1].Value : null;

    private static async Task RunAsync(Sim sim, int seed)
    {
        var random = sim.Random;
        var jobs = new JobLog();
        void Configure(IServiceCollection services)
        {
            Setup.Plain(services);
            services.AddSingleton(jobs);
            services.AddJobQueue("mail", q => q.Job<SendMail>("send-mail").Job<Unhandled>("unhandled"));
            services.AddJobHandler<SendMail, MailHandler>();
            services.Configure<SentinelStorageOptions>(o => o.JobMaxAttempts = 3);
        }

        var env = new Env(Configure);
        var world = new World { Env = env, Random = random };
        var log = world.Log;
        await env.Store<Plain>().AddAsync(new Plain("p", "taken"));

        // The handler writes a record, so faults reach it as well, and fails on its own now and then.
        jobs.Behaviour = async (job, context, token) =>
        {
            var actor = Sim.Actor;
            var mail = (SendMail)job;
            world.Require(mail.To == context.JobId && mail.Body == "body of " + context.JobId, $"J-10: job {context.JobId} arrived as {mail}");
            world.Require(context is { Attempt: >= 1, MaxAttempts: 3, Queue: "mail", Kind: "send-mail" }, $"J-5: {context}");
            world.Require(!world.EnqueuedAt.TryGetValue(context.JobId, out var at) || at == context.EnqueuedAt, $"J-10: job {context.JobId} was enqueued at {at}, the handler sees {context.EnqueuedAt}");
            var thrown = world.Thrown.TryGetValue(context.JobId, out var known) ? known : world.Thrown[context.JobId] = [];
            var roll = world.HandlersSucceed ? 100 : random.Next(100);
            if (roll < 7)
            {
                world.Handler[actor] = "permanent";
                thrown.Add("permanent");
                throw new PermanentJobException("never");
            }

            try
            {
                if (roll < 30)
                    throw new InvalidOperationException("later");
                await env.Store<Plain>().UpsertAsync(new Plain("done", context.JobId, context.Attempt), token);
            }
            catch (Exception exception)
            {
                world.Handler[actor] = exception is OperationCanceledException ? "cancelled" : context.IsLastAttempt ? "last" : "transient";
                if (exception is not OperationCanceledException)
                    thrown.Add(context.IsLastAttempt ? "last" : "transient");
                throw;
            }

            world.Handler[actor] = "completed";
            world.Completed[context.JobId] = world.Completed.GetValueOrDefault(context.JobId) + 1;
        };

        var rate = 3 + random.Next(3) * 3;
        var dead = new HashSet<int>();
        var tokens = new Dictionary<int, CancellationTokenSource>();
        env.Faults.Before = call =>
        {
            var actor = Sim.Actor;
            if (actor == 0)
                return Task.CompletedTask;
            log.Add($"    {actor}: {call.Method} {call.Table} {(call.Method == "Send" ? JobId(call.Detail) ?? "check" : call.Detail)}");
            var roll = dead.Contains(actor) ? 0 : random.Next(100);
            if (roll < rate + 2)
            {
                if (roll >= rate)
                    dead.Add(actor);
                log.Add($"    {actor}: {(dead.Contains(actor) ? "dead" : "fails")} before it");
                return Task.FromException(new LostException("before"));
            }

            if (roll < rate + 4)
            {
                log.Add($"    {actor}: cancelled before it");
                tokens[actor].Cancel();
            }

            return Task.CompletedTask;
        };
        env.Faults.After = call =>
        {
            var actor = Sim.Actor;
            if (actor == 0)
                return Task.CompletedTask;
            var roll = random.Next(100);
            if (roll < rate + 2)
            {
                if (roll >= rate)
                    dead.Add(actor);
                log.Add($"    {actor}: {(dead.Contains(actor) ? "dies after it" : "answer lost")}");
                return Task.FromException(new LostException("after"));
            }

            return Task.CompletedTask;
        };

        try
        {
            var units = 0;
            var poison = new List<string> { NotJson, UnknownKind, NoHandler, BadJob };
            for (var round = 0; round < Rounds; round++)
            {
                if (poison.Count > 0 && random.Next(2) == 0)
                {
                    await env.Queues.SendAsync("mail", poison[0], null, null);
                    poison.RemoveAt(0);
                }

                var running = new List<Task>();
                for (var actor = 1; actor <= 4; actor++)
                {
                    var (number, source) = (actor, new CancellationTokenSource());
                    dead.Remove(number);
                    tokens[number] = source;
                    var host = env.Another();
                    var delivery = random.Next(5) < 3 ? Next(world) : null;
                    var unit = units++;
                    var kind = random.Next(4);
                    running.Add(sim.Start(number, () => delivery is not null ? DeliverAsync(world, host, delivery, source.Token, random.Next(8) == 0)
                        : kind == 0 ? EnqueueAsync(world, host, $"d{unit}", source.Token)
                        : CommitAsync(world, host, unit, conflict: kind == 1, second: random.Next(3) == 0, source.Token)));
                }

                await Task.WhenAll(running);
                Assert.True(world.Violation is null, world.Violation);
                var pause = random.Next(6) switch { 0 => TimeSpan.Zero, 1 => TimeSpan.FromSeconds(10), 2 => TimeSpan.FromSeconds(31), 3 => TimeSpan.FromMinutes(2), 4 => TimeSpan.FromMinutes(6), _ => TimeSpan.FromHours(1) };
                log.Add($"-- {pause} later");
                env.Time.Advance(pause);
            }

            // The faults are over; the queue goes on delivering until it is empty.
            env.Faults.Reset();
            foreach (var text in poison)
                await env.Queues.SendAsync("mail", text, null, null);
            await DrainAsync(world);
            Assert.True(world.Violation is null, world.Violation);

            var rows = env.Tables.Rows("plain");
            var entries = (await env.FailedJobs.ListAsync(1000)).Items;

            // J-8, J-9: no outbox row stays.
            Assert.DoesNotContain(rows, r => r.RowKey.StartsWith('~'));
            foreach (var id in world.EnqueuedAt.Keys)
            {
                var unit = id.TrimEnd('b');
                var committed = id[0] == 'd' ? world.Accepted.Contains(id) : rows.Any(r => r.PartitionKey == "p" && r.RowKey == unit);
                var ran = world.Completed.ContainsKey(id) || world.Thrown.ContainsKey(id);
                var recorded = entries.Where(e => e.JobId == id).ToList();
                if (id[0] != 'd')
                    Assert.True(committed || !world.Accepted.Contains(id), $"U-1: the commit of {unit} returned, its record is missing");

                // J-9: every committed job is sent at least once, so it ends completed or recorded (J-6).
                if (committed)
                    Assert.True(world.Completed.ContainsKey(id) || recorded.Count > 0, $"J-9: job {id} was accepted and neither completed nor recorded as failed");

                // J-9: no job of a failed commit is ever sent. (A direct enqueue that threw may or may not have been sent.)
                if (!committed && id[0] != 'd')
                    Assert.False(ran || recorded.Count > 0, $"J-9: job {id} of a unit of work that did not commit was sent");

                // J-6: only a handler that threw on its last attempt or for good leads to an entry, with that reason.
                var thrown = world.Thrown.GetValueOrDefault(id) ?? [];
                foreach (var entry in recorded)
                {
                    Assert.True(
                        entry.Reason == FailureReason.Permanent ? thrown.Contains("permanent") : entry.Reason == FailureReason.AttemptsExhausted && thrown.Contains("last"),
                        $"J-6: job {id} is recorded with {entry.Reason} after {string.Join(", ", thrown)}");
                    Assert.Contains(jobs.GivenUp, g => g.Context.JobId == id);
                    Assert.Equal(("mail", "send-mail"), (entry.Queue, entry.Kind));
                }

                if (world.ReturnedFailed.Contains(id))
                    Assert.True(recorded.Count > 0, $"J-6: the dispatch of {id} returned Failed without an entry");
            }

            // J-7: what nobody can read or handle is recorded, with what the envelope says, and no handler saw it.
            Assert.Contains(entries, e => e is { Message: NotJson, Reason: FailureReason.Unreadable, JobId: null, Queue: null, Kind: null });
            Assert.Contains(entries, e => e is { Message: BadJob, Reason: FailureReason.Unreadable, JobId: "poison-job", Queue: "mail", Kind: "send-mail" });
            Assert.Contains(entries, e => e is { Message: UnknownKind, Reason: FailureReason.UnknownKind, JobId: "poison-kind", Queue: "mail", Kind: "gone" });
            Assert.Contains(entries, e => e is { Message: NoHandler, Reason: FailureReason.UnknownKind, JobId: "poison-handler", Queue: "mail", Kind: "unhandled" });
            Assert.DoesNotContain(jobs.Handled, h => h.Context.JobId.StartsWith("poison", StringComparison.Ordinal));
            Assert.All(entries, e => Assert.True(e.JobId is null || e.JobId.StartsWith("poison", StringComparison.Ordinal) || world.EnqueuedAt.ContainsKey(e.JobId), $"an entry for {e.JobId}"));

            // J-7: RetryAsync sends, then removes the entry; whatever fails, the job is in the queue or still recorded.
            var retried = entries.Where(e => e.Reason is FailureReason.Permanent or FailureReason.AttemptsExhausted).ToList();
            env.Faults.Before = call => Sim.Actor == 1 && random.Next(4) == 0 ? Task.FromException(new LostException("before")) : Task.CompletedTask;
            env.Faults.After = call => Sim.Actor == 1 && random.Next(4) == 0 ? Task.FromException(new LostException("after")) : Task.CompletedTask;
            var retryAt = env.Time.GetUtcNow();
            foreach (var entry in retried)
            {
                await sim.Start(1, async () =>
                {
                    var removed = false;
                    var failure = await Record.ExceptionAsync(async () => removed = await env.Another().FailedJobs.RetryAsync(entry.Id));
                    log.Add($"retry {entry.JobId}: {failure?.GetType().Name ?? removed.ToString()}");
                    world.Require(failure is null or LostException, $"RetryAsync threw {failure}");
                    world.Require(failure is not null || removed, $"J-7: RetryAsync returned false for the entry {entry.Id}");
                });
                var left = env.Tables.Rows("sentinelfailedjobs").Count;
                var sent = env.Queues.In("mail").Where(m => JobId(m.Text) == entry.JobId).ToList();
                var still = (await EntriesAsync(env)).Any(e => e.Id == entry.Id);
                Assert.True(still || sent.Count > 0, $"J-7: after RetryAsync the job {entry.JobId} is neither recorded nor in the queue ({left} entries)");
                Assert.All(sent, m => Assert.Contains("\"attempt\":1,", m.Text, StringComparison.Ordinal));
                Assert.All(sent, m => Assert.Null(m.TimeToLive));
            }

            Assert.True(world.Violation is null, world.Violation);
            env.Faults.Reset();
            world.HandlersSucceed = true;
            foreach (var entry in retried)
                world.EnqueuedAt[entry.JobId!] = retryAt;
            var before = retried.ToDictionary(e => e.Id, e => world.Completed.GetValueOrDefault(e.JobId!));
            var gone = retried.Where(e => env.Queues.In("mail").Any(m => JobId(m.Text) == e.JobId)).ToList();
            await DrainAsync(world);
            Assert.True(world.Violation is null, world.Violation);
            Assert.All(gone, e => Assert.True(world.Completed.GetValueOrDefault(e.JobId!) > before[e.Id], $"J-7: the retried job {e.JobId} did not run"));
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"fault rate {rate}%: {problem.Message}\n{string.Join('\n', log)}", problem);
        }
    }

    private static async Task<IReadOnlyList<FailedJob>> EntriesAsync(Env env) => (await env.FailedJobs.ListAsync(1000)).Items;

    private static Delivery? Next(World world)
    {
        var now = world.Env.Time.GetUtcNow();
        if (world.Again.FirstOrDefault(d => d.VisibleAt <= now) is { } again && (world.Random.Next(2) == 0 || !world.Env.Queues.In("mail").Any(m => m.VisibleAt <= now)))
        {
            world.Again.Remove(again);
            return again;
        }

        return world.Env.Queues.Take("mail", now) is { } message ? new Delivery(message.Text, 1, now) : null;
    }

    private static async Task DrainAsync(World world)
    {
        for (var i = 0; world.Again.Count > 0 || world.Env.Queues.In("mail").Count > 0; i++)
        {
            Assert.True(i < 5000, "The queue does not get empty.");
            if (Next(world) is { } delivery)
                await DeliverAsync(world, world.Env.Another(), delivery, CancellationToken.None, again: false);
            else
                world.Env.Time.Advance(TimeSpan.FromMinutes(7));
        }
    }

    /// <summary>What the queue host does with one message: dispatch, and deliver again later if that threw.</summary>
    private static async Task DeliverAsync(World world, Env host, Delivery delivery, CancellationToken token, bool again)
    {
        var (env, actor, id) = (world.Env, Sim.Actor, JobId(delivery.Text));
        var check = delivery.Text.Contains("outbox-check", StringComparison.Ordinal);
        world.Handler[actor] = "none";
        JobOutcome? outcome = null;
        var failure = await Record.ExceptionAsync(async () => outcome = await host.Dispatcher.DispatchAsync(delivery.Text, delivery.Count, token));
        var handler = world.Handler[actor];
        world.Log.Add($"{actor}: delivery {delivery.Count} of {(check ? "a check" : id ?? delivery.Text)}: handler {handler}, {outcome?.ToString() ?? failure!.GetType().Name}");

        // J-6, J-9: a dispatch that throws passes on what the backend threw, or the cancellation of its token.
        world.Require(failure is null or LostException || failure is OperationCanceledException && token.IsCancellationRequested, $"The dispatch threw {failure}");
        if (failure is not null || again)
            world.Again.Add(delivery with { Count = delivery.Count + 1, VisibleAt = env.Time.GetUtcNow() + Invisible });

        // J-5, J-6, J-7, J-9: the outcome says what happened.
        var poisoned = id?.StartsWith("poison", StringComparison.Ordinal) != false && !check;
        world.Require(outcome != JobOutcome.OutboxChecked || check && handler == "none", $"J-9: OutboxChecked for {delivery.Text}, handler {handler}");
        world.Require(outcome is null || !check || outcome == JobOutcome.OutboxChecked, $"J-9: {outcome} for a check");
        world.Require(outcome != JobOutcome.Completed || handler == "completed", $"J-5: Completed, handler {handler}");
        world.Require(outcome != JobOutcome.RetryScheduled || handler == "transient", $"J-6: RetryScheduled, handler {handler}");
        world.Require(outcome != JobOutcome.Failed || (poisoned ? handler == "none" : handler is "last" or "permanent"), $"J-6: Failed, handler {handler}");
        world.Require(handler != "completed" || outcome == JobOutcome.Completed, $"J-5: the handler completed, the dispatch gave {outcome?.ToString() ?? failure!.GetType().Name}");
        world.Require(handler != "cancelled" || failure is OperationCanceledException, $"J-6: the handler was cancelled, the dispatch gave {outcome?.ToString() ?? failure!.GetType().Name}");
        if (outcome == JobOutcome.Failed && !poisoned)
            world.ReturnedFailed.Add(id!);

        // J-6: the retry is in the queue, as the next attempt with the delay of the list.
        if (outcome == JobOutcome.RetryScheduled)
        {
            var attempt = int.Parse(AttemptPattern().Match(delivery.Text).Groups[1].Value) + (int)delivery.Count - 1;
            var delay = attempt == 1 ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(2);
            world.Require(
                env.Queues.In("mail").Any(m => JobId(m.Text) == id && m.Delay == delay && m.TimeToLive is null && m.Text.Contains($"\"attempt\":{attempt + 1},", StringComparison.Ordinal)),
                $"J-6: no message for attempt {attempt + 1} of {id} with a delay of {delay}");
        }
    }

    private static async Task EnqueueAsync(World world, Env host, string id, CancellationToken token)
    {
        world.EnqueuedAt[id] = world.Env.Time.GetUtcNow();
        string? returned = null;
        var failure = await Record.ExceptionAsync(async () => returned = await host.Jobs.EnqueueAsync(new SendMail(id, "body of " + id), new JobOptions { JobId = id }, token));
        world.Log.Add($"{Sim.Actor}: enqueue {id}: {failure?.GetType().Name ?? "ok"}");
        world.Require(failure is null or LostException or OperationCanceledException, $"EnqueueAsync threw {failure}");
        world.Require(failure is not null || returned == id, $"J-4: EnqueueAsync returned {returned} for {id}");
        if (failure is null)
            world.Accepted.Add(id);
    }

    /// <summary>A unit of work with a record and one or two jobs; with <paramref name="conflict"/> it also adds a record that exists.</summary>
    private static async Task CommitAsync(World world, Env host, int unit, bool conflict, bool second, CancellationToken token)
    {
        var (id, now) = ($"u{unit}", world.Env.Time.GetUtcNow());
        var work = host.Store<Plain>().In("p").BeginUnitOfWork().Add(new Plain("p", id));
        if (conflict)
            work.Add(new Plain("p", "taken"));
        work.Enqueue(new SendMail(id, "body of " + id), new JobOptions { JobId = id });
        world.EnqueuedAt[id] = now;
        if (second)
        {
            work.Enqueue(new SendMail(id + "b", "body of " + id + "b"), new JobOptions { JobId = id + "b", Delay = TimeSpan.FromSeconds(45) });
            world.EnqueuedAt[id + "b"] = now;
        }

        var failure = await Record.ExceptionAsync(() => work.CommitAsync(token));
        world.Log.Add($"{Sim.Actor}: commit {id}{(second ? " with two jobs" : "")}{(conflict ? " and a record that exists" : "")}: {failure?.GetType().Name ?? "ok"}");
        world.Require(failure is null or LostException or OperationCanceledException || conflict && failure is DuplicateKeyException, $"CommitAsync threw {failure}");
        world.Require(!conflict || failure is not null, "I-7: a unit of work that adds a record that exists committed");
        if (failure is null)
        {
            world.Accepted.Add(id);
            if (second)
                world.Accepted.Add(id + "b");
        }
    }

    [GeneratedRegex("\"jobId\":\"([^\"]+)\"")]
    private static partial Regex JobIdPattern();

    [GeneratedRegex("\"attempt\":([0-9]+),")]
    private static partial Regex AttemptPattern();
}
