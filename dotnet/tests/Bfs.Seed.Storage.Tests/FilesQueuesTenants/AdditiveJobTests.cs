using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A job whose JSON is what the release before the library parses.</summary>
public sealed record ProjectRemoval(
    [property: JsonPropertyName("TenantId")] string TenantId,
    [property: JsonPropertyName("Reason")] string? Reason = null)
{
    public static ProjectRemoval? Parse(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<ProjectRemoval>(text) is { TenantId: not null } job ? job : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>What the old release has: a plain type, read with the defaults of System.Text.Json and nothing of the library.</summary>
public sealed class OldProjectRemoval
{
    public string? TenantId { get; set; }

    public string? Reason { get; set; }
}

/// <summary>A job without any property.</summary>
public sealed record NoData;

/// <summary>A job that keeps unknown properties, so also a $job that is in its data.</summary>
public sealed class OpenJob
{
    public string? Name { get; set; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Rest { get; set; }
}

/// <summary>SPEC J-16 to J-22: jobs sent as their own JSON with the property $job.</summary>
[Trait("Area", "Jobs")]
public abstract class AdditiveJobTests(StorageEnvironment environment) : JobTestBase(environment)
{
    private const string Kind = "project-removal";
    private static readonly ProjectRemoval Job = new("t1", "asked by Grüße 😀");
    private static readonly string Bare = JsonSerializer.Serialize(Job);

    private static Action<JobQueueBuilder> Declare(JobWireFormat? format) => q =>
    {
        q.Job<ProjectRemoval>(Kind).AcceptLegacy(ProjectRemoval.Parse, j => j.TenantId).Job<Payload>("payload").Job<NoData>("no-data").Job<int[]>("list").Job<OpenJob>("open");
        if (format is { } given)
            q.SendAs(given);
    };

    private static void Handle(IServiceCollection services) => services
        .AddJobHandler<ProjectRemoval, ScriptedHandler<ProjectRemoval>>()
        .AddJobHandler<Payload, ScriptedHandler<Payload>>()
        .AddJobHandler<NoData, ScriptedHandler<NoData>>()
        .AddJobHandler<int[], ScriptedHandler<int[]>>()
        .AddJobHandler<OpenJob, ScriptedHandler<OpenJob>>();

    private TestHost App(JobScript script, JobWireFormat? format = JobWireFormat.Additive, Action<SentinelStorageOptions>? configure = null) =>
        JobHost(script, Declare(format), Handle, configure);

    private string Message(string job = """{"TenantId":"t1"}""", string kind = Kind, string id = "id-1", int attempt = 1) =>
        $$$"""{{{job[..^1]}}}{{{(job == "{}" ? "" : ",")}}}"$job":{"queue":"{{{Env.Queue}}}","kind":"{{{kind}}}","id":"{{{id}}}","attempt":{{{attempt}}},"enqueuedAt":"2026-12-17T12:00:00+00:00","timeToLive":null}}""";

    private string Envelope(string job, string kind = Kind, int attempt = 1) =>
        $$$"""{"$sentinel":"job","queue":"{{{Env.Queue}}}","kind":"{{{kind}}}","jobId":"id-1","attempt":{{{attempt}}},"enqueuedAt":"2026-12-17T12:00:00+00:00","timeToLive":null,"job":{{{job}}}}""";

    private async Task<string> TakeAsync()
    {
        Assert.True(await Queue.WaitForMessageAsync(Env.Queue), "A message must be in the queue.");
        var received = await ReceiveAsync();
        await Queue.DeleteAsync(received);
        return received.Text;
    }

    private static JsonElement Metadata(string text)
    {
        using var document = JsonDocument.Parse(text);
        Assert.False(document.RootElement.TryGetProperty("$sentinel", out _), $"No envelope: {text}");
        Assert.True(document.RootElement.TryGetProperty("$job", out var metadata), $"An additive message: {text}");
        return metadata.Clone();
    }

    // J-17: sending

    [StorageFact]
    [Trait("Rule", "J-17")]
    public async Task EnqueueAsync_sends_the_JSON_of_the_job_with_the_metadata_as_its_last_property()
    {
        var host = App(new JobScript());

        var id = await host.Jobs.EnqueueAsync(Job, new JobOptions { TimeToLive = TimeSpan.FromHours(1) });

        var text = await TakeAsync();
        Assert.StartsWith("""{"TenantId":"t1","Reason":"asked by Grüße """, text);
        var metadata = Metadata(text);
        Check.Sequence(["queue", "kind", "id", "attempt", "enqueuedAt", "timeToLive"], metadata.EnumerateObject().Select(p => p.Name), "The metadata.");
        Check.Equal((Env.Queue, Kind, id, 1), (metadata.GetProperty("queue").GetString()!, metadata.GetProperty("kind").GetString()!, metadata.GetProperty("id").GetString()!, metadata.GetProperty("attempt").GetInt32()), "Queue, kind, id, attempt.");
        Assert.True((metadata.GetProperty("enqueuedAt").GetDateTimeOffset() - Now).Duration() < TimeSpan.FromMinutes(1), "Enqueued now.");
        Check.Equal(TimeSpan.FromHours(1).Ticks, metadata.GetProperty("timeToLive").GetInt64(), "The time to live.");
    }

    [StorageTheory]
    [Trait("Rule", "J-16")]
    [InlineData(null)]
    [InlineData(JobWireFormat.Envelope)]
    public async Task Without_SendAs_and_with_Envelope_the_message_is_an_envelope(JobWireFormat? format)
    {
        await App(new JobScript(), format).Jobs.EnqueueAsync(Job);

        var text = await TakeAsync();
        Assert.StartsWith("""{"$sentinel":"job",""", text);
        Assert.DoesNotContain("$job", text);
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    [Trait("Rule", "J-6")]
    public async Task A_release_without_the_library_reads_a_new_job_and_a_retry_of_its_own_message()
    {
        var host = App(new JobScript().FailAlways());
        await host.Jobs.EnqueueAsync(Job);
        await host.Jobs.SendRawAsync(Env.Queue, Bare);
        var sent = JsonSerializer.Deserialize<OldProjectRemoval>(await TakeAsync())!;
        Check.Equal((Job.TenantId, Job.Reason), (sent.TenantId, sent.Reason), "The new job.");

        Check.Equal(JobOutcome.RetryScheduled, Check.NotNull(await Queue.DeliverNextAsync(host.Dispatcher, Env.Queue), "The bare message.").Outcome, "Its first attempt.");

        var text = await TakeAsync();
        var metadata = Metadata(text);
        Check.Equal(("t1", 2), (metadata.GetProperty("id").GetString()!, metadata.GetProperty("attempt").GetInt32()), "The id of the selector, the second attempt.");
        var retried = JsonSerializer.Deserialize<OldProjectRemoval>(text)!;
        Check.Equal((Job.TenantId, Job.Reason), (retried.TenantId, retried.Reason), "The retry.");
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    [Trait("Rule", "J-6")]
    public async Task A_bare_message_is_tried_JobMaxAttempts_times_with_one_job_id_and_enqueue_time()
    {
        var script = new JobScript().FailAlways();
        var host = App(script);
        await host.Jobs.SendRawAsync(Env.Queue, Bare);

        var deliveries = await RunQueueAsync(host);

        Check.Sequence([1, 2, 3, 4, 5], script.Handled.Select(h => h.Context.Attempt), $"Attempts: {Describe(deliveries)}");
        Check.Equal(1, script.Handled.Skip(1).Select(h => (h.Context.JobId, h.Context.EnqueuedAt)).Distinct().Count(), "Id and enqueue time stay.");
        Assert.All(script.Handled, h => Check.Equal(Job, h.Job, "The job."));
        Assert.All(deliveries.Skip(1), d => Metadata(d.Message.Text));
        var failed = Assert.Single(await AllFailedAsync(host));
        Check.Equal((FailureReason.AttemptsExhausted, 5, "t1"), (failed.Reason, failed.Attempts, failed.JobId), "Recorded once, for good.");
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    [Trait("Rule", "J-3")]
    public async Task The_limits_of_J_3_apply_to_the_job_and_the_largest_one_fits_the_queue()
    {
        var script = new JobScript();
        var host = App(script);
        // {"data":"..."}: 11 characters around the data; the emoji of the id are escaped in JSON.
        var largest = new Payload(new string('ä', 10_000) + new string('a', 19_989));
        var id = string.Concat(Enumerable.Repeat("😀", 50));

        await host.Jobs.EnqueueAsync(largest, new JobOptions { JobId = id, TimeToLive = TimeSpan.FromDays(3650) });
        await Check.ThrowsAsync<ArgumentException>(() => host.Jobs.EnqueueAsync(new Payload(largest.Data + "a")), "30,001 characters.");

        Check.Sequence([JobOutcome.Completed], (await RunQueueAsync(host)).Select(d => d.Outcome), "It arrives.");
        Check.Equal((largest, id), ((Payload)script.Handled[0].Job, script.Handled[0].Context.JobId), "Whole.");
    }

    [StorageFact]
    [Trait("Rule", "J-18")]
    public async Task A_job_that_is_no_object_or_has_the_property_is_refused_when_it_is_sent()
    {
        var host = App(new JobScript());
        var taken = new OpenJob { Name = "n", Rest = new() { ["$job"] = JsonDocument.Parse("1").RootElement } };
        var unit = host.Store<Note>().In("f").BeginUnitOfWork();

        await Check.ThrowsAsync<ArgumentException>(() => host.Jobs.EnqueueAsync(new[] { 1, 2 }), "An array.");
        await Check.ThrowsAsync<ArgumentException>(() => host.Jobs.EnqueueAsync(taken), "The reserved property.");
        Check.Throws<ArgumentException>(() => unit.Enqueue(new[] { 1, 2 }), "An array in a unit of work.");
        Check.Throws<ArgumentException>(() => unit.Enqueue(taken), "The reserved property in a unit of work.");
        Check.Equal(0, await Queue.CountAsync(Env.Queue), "Nothing was sent.");

        var envelope = App(new JobScript(), JobWireFormat.Envelope);
        await envelope.Jobs.EnqueueAsync(new[] { 1, 2 });
        await envelope.Jobs.EnqueueAsync(taken);
        Check.Equal(2, await Queue.CountAsync(Env.Queue), "The envelope takes both, as before.");
    }

    // J-16, J-17: reading

    [StorageTheory]
    [Trait("Rule", "J-16")]
    [InlineData(null, false)]
    [InlineData(JobWireFormat.Envelope, true)]
    [InlineData(JobWireFormat.Additive, false)]
    [InlineData(JobWireFormat.Additive, true)]
    public async Task Every_form_is_read_whatever_the_setting_and_retried_in_the_current_one(JobWireFormat? format, bool base64)
    {
        var job = """{"TenantId":"t1"}""";
        foreach (var (text, attempt, id) in new[] { (Envelope(job, attempt: 2), 2, "id-1"), (Message(job, attempt: 2), 2, "id-1"), (job, 1, "t1") })
        {
            var script = new JobScript().FailAlways();
            var host = App(script, format);

            Check.Equal(JobOutcome.RetryScheduled, await host.Dispatcher.DispatchAsync(base64 ? Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) : text, 1), text);

            var context = Assert.Single(script.Handled).Context;
            Check.Equal((id, Kind, attempt), (context.JobId, context.Kind, context.Attempt), text);
            Check.Equal(new ProjectRemoval("t1"), script.Handled[0].Job, text);
            var retry = await TakeAsync();
            Check.Equal(format == JobWireFormat.Additive, retry.Contains("\"$job\"", StringComparison.Ordinal), $"The retry of {text} is {retry}");
            Check.Equal(format != JobWireFormat.Additive, retry.Contains("\"$sentinel\"", StringComparison.Ordinal), $"The retry of {text} is {retry}");
        }
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    public async Task The_job_is_read_without_the_metadata_wherever_they_stand()
    {
        var script = new JobScript();
        var host = App(script, configure: o => o.JsonOptions = new JsonSerializerOptions { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow });
        var metadata = Message("{}")[1..^1];
        string[] texts =
        [
            $$"""{"TenantId":"t1","Reason":"r",{{metadata}}}""", $$"""{ {{metadata}} , "TenantId":"t1","Reason":"r"}""", $$"""{"TenantId":"t1" , {{metadata}} , "Reason":"r" }""",
            $$"""{"TenantId":"t1","Reason":"r",{{metadata.Replace("$job", "\\u0024job", StringComparison.Ordinal)}}}""",
        ];
        foreach (var text in texts)
            Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(text, 1), text);
        Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(Message("{}", "no-data"), 1), "A job without properties.");
        Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(Message("""{"Name":"n","more":1}""", "open"), 1), "A job with extension data.");

        Assert.All(script.Handled.Take(4), h => Check.Equal(new ProjectRemoval("t1", "r"), h.Job, "The job."));
        Check.Sequence(["more"], ((OpenJob)script.Handled[^1].Job).Rest!.Keys, "The extension data do not get the metadata.");
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    public async Task A_job_without_properties_makes_the_round_trip()
    {
        var script = new JobScript();
        var host = App(script);

        await host.Jobs.EnqueueAsync(new NoData());

        Check.Sequence([JobOutcome.Completed], (await RunQueueAsync(host)).Select(d => d.Outcome), "Outcome.");
        Check.Equal(new NoData(), Assert.Single(script.Handled).Job, "The job.");
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    [Trait("Rule", "J-12")]
    public async Task A_foreign_property_of_that_name_makes_a_bare_message()
    {
        var valid = Message("{}")[1..^1];
        string[] foreign =
        [
            "\"$job\":1", "\"$job\":null", "\"$job\":{}", "\"$job\":{\"id\":\"x\"}", $"{valid},{valid}",
            valid.Replace("\"attempt\":1", "\"attempt\":0", StringComparison.Ordinal), valid.Replace("\"attempt\":1", "\"attempt\":\"1\"", StringComparison.Ordinal),
            valid.Replace("\"id-1\"", "\"\"", StringComparison.Ordinal), valid.Replace("\"id-1\"", $"\"{new string('i', 101)}\"", StringComparison.Ordinal),
            valid.Replace($"\"{Kind}\"", "\"a kind\"", StringComparison.Ordinal), valid.Replace($"\"{Env.Queue}\"", "\"A_Queue\"", StringComparison.Ordinal),
            valid.Replace("2026-12-17", "yesterday", StringComparison.Ordinal), valid.Replace("null", "-1", StringComparison.Ordinal), valid.Replace("null", "\"1\"", StringComparison.Ordinal),
        ];
        foreach (var property in foreign)
        {
            var script = new JobScript();
            var host = App(script);
            var text = $$"""{"TenantId":"t1",{{property}}}""";

            Check.Equal(JobOutcome.Completed, await host.Dispatcher.DispatchAsync(text, 3), text);

            var context = Assert.Single(script.Handled).Context;
            Check.Equal(("t1", 3), (context.JobId, context.Attempt), $"Read by the AcceptLegacy parser, with the delivery count: {text}");
        }
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    [Trait("Rule", "J-7")]
    public async Task An_additive_message_does_not_reach_the_parsers_even_if_its_job_cannot_be_read()
    {
        var parsed = 0;
        var host = JobHost(new JobScript(), q => q.Job<Email>("email").AcceptLegacy<Email>(_ =>
        {
            parsed++;
            return null;
        }).SendAs(JobWireFormat.Additive), s => s.AddJobHandler<Email, ScriptedHandler<Email>>());

        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(Message("""{"To":{}}""", "email"), 1), "No email.");
        Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(Message("""{"To":"a"}""", "gone"), 1), "An unknown kind.");

        Check.Equal(0, parsed, "No parser was asked.");
        Check.Sequence([(FailureReason.UnknownKind, "gone", "id-1"), (FailureReason.Unreadable, "email", "id-1")],
            (await AllFailedAsync(host)).Select(f => (f.Reason, f.Kind!, f.JobId!)), "Recorded with what the metadata say.");
    }

    [StorageFact]
    [Trait("Rule", "J-17")]
    [Trait("Rule", "J-15")]
    public async Task A_text_that_reads_as_an_additive_message_is_not_sent_raw()
    {
        var host = App(new JobScript(), JobWireFormat.Envelope);
        await Check.ThrowsAsync<ArgumentException>(() => host.Jobs.SendRawAsync(Env.OtherQueue, Message()), "SendRawAsync.");
        Check.Throws<ArgumentException>(() => host.Store<Note>().In("f").BeginUnitOfWork().EnqueueRaw(Env.Queue, Message()), "EnqueueRaw.");
        await host.Jobs.SendRawAsync(Env.OtherQueue, """{"TenantId":"t1","$job":"foreign"}""");
    }

    // J-18: jobs the format cannot carry

    [StorageFact]
    [Trait("Rule", "J-18")]
    public async Task A_legacy_job_the_additive_form_cannot_carry_fails_for_good_at_its_first_failure_and_keeps_its_text()
    {
        const string text = """{"Name":"n","$job":"foreign"}""";
        var large = $$"""{"Name":"{{new string('a', 48_500)}}"}""";
        foreach (var message in new[] { text, large })
        {
            var script = new JobScript().FailAlways("out of order");
            var host = JobHost(script, q => q.Job<OpenJob>("open").AcceptLegacy(t => JsonSerializer.Deserialize<OpenJob>(t)).SendAs(JobWireFormat.Additive),
                s => s.AddJobHandler<OpenJob, ScriptedHandler<OpenJob>>());
            await host.Jobs.SendRawAsync(Env.Queue, message);

            var deliveries = await RunQueueAsync(host);

            Check.Sequence([JobOutcome.Failed], deliveries.Select(d => d.Outcome), $"No loop: {Describe(deliveries)}");
            Check.Equal((1, 1), (script.Handled.Count, script.GivenUp.Count), "Handled once, given up once.");
            var failed = Assert.Single(await AllFailedAsync(host));
            Check.Equal((FailureReason.AttemptsExhausted, message, 1), (failed.Reason, failed.Message, failed.Attempts), "Not lost.");
            Check.Contains("Additive", failed.Error!, "Why there was no retry.");
            Check.Contains("out of order", failed.Error!, "The exception of the handler.");

            Assert.True(await host.FailedJobs.RetryAsync(failed.Id), "Retried by hand.");
            Check.Equal(message, await TakeAsync(), "J-19: with its text.");
        }
    }

    [StorageFact]
    [Trait("Rule", "J-18")]
    public async Task A_job_from_an_envelope_that_the_additive_form_cannot_carry_stays_in_the_envelope()
    {
        var script = new JobScript { OnHandle = (_, context, _) => throw (context.Attempt < 5 ? new InvalidDataException() : new PermanentJobException("no")) };
        var host = App(script);
        await App(new JobScript(), JobWireFormat.Envelope).Jobs.EnqueueAsync(new[] { 1, 2 });

        var deliveries = await RunQueueAsync(host);

        Check.Sequence([1, 2, 3, 4, 5], script.Handled.Select(h => h.Context.Attempt), $"All attempts: {Describe(deliveries)}");
        Assert.True(await host.FailedJobs.RetryAsync(Assert.Single(await AllFailedAsync(host)).Id), "Retried.");
        Assert.StartsWith("""{"$sentinel":"job",""", await TakeAsync());
    }

    // J-19: IFailedJobs.RetryAsync

    [StorageTheory]
    [Trait("Rule", "J-19")]
    [Trait("Rule", "J-14")]
    [InlineData("bare")]
    [InlineData("base64")]
    [InlineData("envelope")]
    [InlineData("additive")]
    public async Task RetryAsync_sends_in_the_current_format_of_the_queue(string form)
    {
        var job = """{"TenantId":"t1"}""";
        var text = form switch { "envelope" => Envelope(job, attempt: 4), "additive" => Message(job, attempt: 4), "base64" => Convert.ToBase64String(Encoding.UTF8.GetBytes(job)), _ => job };
        var id = form is "bare" or "base64" ? "t1" : "id-1";
        foreach (var format in new[] { JobWireFormat.Additive, JobWireFormat.Envelope })
        {
            var host = App(new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("no") }, format);
            await host.Dispatcher.DispatchAsync(text, 1);
            Assert.True(await host.FailedJobs.RetryAsync(Assert.Single(await AllFailedAsync(host)).Id), "Retried.");
            Assert.Empty(await AllFailedAsync(host));

            var sent = await TakeAsync();
            if (format == JobWireFormat.Additive)
                Check.Equal((id, 1), (Metadata(sent).GetProperty("id").GetString()!, Metadata(sent).GetProperty("attempt").GetInt32()), "Its id, attempt 1.");
            else if (id == "t1")
                Check.Equal(text, sent, "J-14: the original text.");
            else
                Assert.StartsWith("""{"$sentinel":"job",""", sent);

            var script = new JobScript();
            await App(script, format).Dispatcher.DispatchAsync(sent, 1);
            Check.Equal((id, 1), (Assert.Single(script.Handled).Context.JobId, script.Handled[0].Context.Attempt), "It runs again.");
        }
    }

    [StorageFact]
    [Trait("Rule", "J-19")]
    public async Task RetryAsync_keeps_the_recorded_id_and_falls_back_to_the_text_when_it_cannot_be_read_any_more()
    {
        var failing = new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("no") };
        TestHost With(Func<string, ProjectRemoval?> parse, Func<ProjectRemoval, string?>? id) => JobHost(failing,
            q => q.Job<ProjectRemoval>(Kind).AcceptLegacy(parse, id).SendAs(JobWireFormat.Additive), s => s.AddJobHandler<ProjectRemoval, ScriptedHandler<ProjectRemoval>>());
        var host = With(ProjectRemoval.Parse, _ => "recorded");
        await host.Dispatcher.DispatchAsync(Bare, 1);
        await host.Dispatcher.DispatchAsync(Bare, 1);
        await host.Dispatcher.DispatchAsync(Bare, 1);
        var ids = (await AllFailedAsync(host)).Select(f => f.Id).ToList();

        Assert.True(await With(ProjectRemoval.Parse, _ => "other").FailedJobs.RetryAsync(ids[0]), "Another selector.");
        Check.Equal("recorded", Metadata(await TakeAsync()).GetProperty("id").GetString(), "The id of the entry.");
        Assert.True(await With(_ => null, null).FailedJobs.RetryAsync(ids[1]), "The parser takes it no more.");
        Check.Equal(Bare, await TakeAsync(), "The original text.");
        Assert.True(await With(_ => throw new FormatException(), null).FailedJobs.RetryAsync(ids[2]), "The parser throws.");
        Check.Equal(Bare, await TakeAsync(), "The original text.");
    }

    [StorageFact]
    [Trait("Rule", "J-19")]
    [Trait("Rule", "J-7")]
    public async Task An_entry_of_an_undeclared_queue_keeps_the_form_of_its_message()
    {
        var host = Host(s => s.AddJobQueue(Env.OtherQueue, q => q.Job<Email>("email").SendAs(JobWireFormat.Additive)));
        foreach (var text in new[] { Message(), Envelope("""{"TenantId":"t1"}""") })
        {
            Check.Equal(JobOutcome.Failed, await host.Dispatcher.DispatchAsync(text, 1), "UnknownKind.");
            Assert.True(await host.FailedJobs.RetryAsync(Assert.Single(await AllFailedAsync(host)).Id), "Retried.");
            Check.Equal(text.Contains("$sentinel", StringComparison.Ordinal), (await TakeAsync()).Contains("$sentinel", StringComparison.Ordinal), text);
        }
    }

    // J-20: declarations

    [StorageFact]
    [Trait("Rule", "J-20")]
    [Trait("Rule", "J-2")]
    public async Task SendAs_of_several_modules_must_agree()
    {
        var services = new ServiceCollection().AddJobQueue(Env.Queue, q => q.Job<Email>("email").SendAs(JobWireFormat.Additive).SendAs(JobWireFormat.Additive));
        services.AddJobQueue(Env.Queue, q => q.Job<Bill>("bill").SendAs(JobWireFormat.Additive)).AddJobQueue(Env.Queue, q => q.Job<NoData>("no-data"));
        Check.Throws<StoreConfigurationException>(() => services.AddJobQueue(Env.Queue, q => q.Job<Payload>("payload").SendAs(JobWireFormat.Envelope)), "Another module contradicts.");
        services.AddJobQueue(Env.Queue, q => q.Job<Payload>("payload"));
        services.AddJobQueue(Env.OtherQueue, q => q.SendAs(JobWireFormat.Envelope));
        Check.Throws<StoreConfigurationException>(() => new ServiceCollection().AddJobQueue(Env.Queue, q => q.SendAs(JobWireFormat.Additive).SendAs(JobWireFormat.Envelope)), "One contradicts itself.");
        Check.Throws<StoreConfigurationException>(() => new ServiceCollection().AddJobQueue(Env.Queue, q => q.SendAs((JobWireFormat)7)), "No such format.");

        var host = Host(s => s.AddJobQueue(Env.Queue, q => q.Job<Email>("email")).AddJobQueue(Env.Queue, q => q.SendAs(JobWireFormat.Additive)));
        await host.Jobs.EnqueueAsync(new Email("a", "b"));
        Metadata(await TakeAsync());
    }

    // J-21: check messages

    [StorageTheory]
    [Trait("Rule", "J-21")]
    [Trait("Rule", "J-9")]
    [InlineData(JobWireFormat.Additive, true)]
    [InlineData(JobWireFormat.Additive, false)]
    [InlineData(JobWireFormat.Envelope, true)]
    public async Task Only_an_additive_queue_leaves_its_check_messages_to_OutboxCheckQueue(JobWireFormat format, bool isSet)
    {
        var script = new JobScript();
        var host = App(script, format, o => o.OutboxCheckQueue = isSet ? Env.OtherQueue : null);

        await host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "1")).Enqueue(Job).EnqueueRaw(Env.Queue, """{"TenantId":"raw"}""").CommitAsync();

        var goesElsewhere = isSet && format == JobWireFormat.Additive;
        Check.Equal((goesElsewhere ? 2 : 4, goesElsewhere ? 2 : 0), (await Queue.CountAsync(Env.Queue), await Queue.CountAsync(Env.OtherQueue)), "Messages in the queue and in OutboxCheckQueue.");
        var deliveries = await RunQueueAsync(host);
        var checks = await Queue.RunUntilIdleAsync(host.Dispatcher, Env.OtherQueue);
        Check.Equal(2, script.Handled.Count, "The job and the raw text ran.");
        Check.Equal(goesElsewhere ? 0 : 2, deliveries.Count(d => d.Outcome == JobOutcome.OutboxChecked), $"Checks in the queue: {Describe(deliveries)}");
        Check.Equal(goesElsewhere ? 2 : 0, checks.Count(d => d.Outcome == JobOutcome.OutboxChecked), $"Checks in OutboxCheckQueue: {Describe(checks)}");
        Check.Equal(format == JobWireFormat.Additive, deliveries.Any(d => d.Message.Text.Contains("\"$job\"", StringComparison.Ordinal)), "The job of the unit has the format of the queue.");
    }

    [StorageFact]
    [Trait("Rule", "J-21")]
    public void A_wrong_OutboxCheckQueue_is_reported_at_Enqueue()
    {
        var unit = App(new JobScript(), configure: o => o.OutboxCheckQueue = "Bad_Queue").Store<Note>().In("f").BeginUnitOfWork();
        Check.Throws<InvalidOperationException>(() => unit.Enqueue(Job), "Enqueue.");
        Check.Throws<InvalidOperationException>(() => unit.EnqueueRaw(Env.Queue, "x"), "EnqueueRaw.");
    }

    [StorageFact]
    [Trait("Rule", "J-16")]
    [Trait("Rule", "U-11")]
    public async Task A_large_unit_sends_its_jobs_in_the_format_of_the_queue()
    {
        var script = new JobScript();
        var host = Host(s =>
        {
            s.AddSingleton(script).AddScoped<ScopedProbe>().AddStore<Note>(Table, n =>
            {
                Note.Declare(n);
                n.LargeUnitsOfWork();
            });
            s.AddJobQueue(Env.Queue, Declare(JobWireFormat.Additive));
            Handle(s);
        }, o =>
        {
            o.OutboxCheckQueue = Env.OtherQueue;
            o.OutboxCheckDelay = OnAzurite ? TimeSpan.FromSeconds(1) : CheckDelay;
        });
        var unit = host.Store<Note>().In("f").BeginUnitOfWork().Enqueue(Job);
        for (var i = 0; i < 120; i++)
            unit.Add(new Note("f", $"n{i:000}"));

        await unit.CommitAsync();

        var delivery = Assert.Single(await RunQueueAsync(host));
        Metadata(delivery.Message.Text);
        Check.Equal(Job, Assert.Single(script.Handled).Job, "The job ran.");
        Check.Sequence([JobOutcome.OutboxChecked], (await Queue.RunUntilIdleAsync(host.Dispatcher, Env.OtherQueue)).Select(d => d.Outcome), "The check message.");
    }
}

public sealed class AdditiveJobTests_Fake() : AdditiveJobTests(new FakeEnvironment());

[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class AdditiveJobTests_InMemory() : AdditiveJobTests(new InMemoryEnvironment());

[Trait("Backend", "Azurite")]
public sealed class AdditiveJobTests_Azurite() : AdditiveJobTests(new AzuriteEnvironment());

/// <summary>SPEC J-16 to J-21 with B-6 and J-9: additive jobs when calls fail or the process crashes. Needs the fake.</summary>
[Trait("Area", "Jobs")]
public sealed class AdditiveJobFaultTests() : JobTestBase(new FakeEnvironment())
{
    private static readonly ProjectRemoval Job = new("t1");

    private FakeQueues Queues => ((FakeEnvironment)Env).QueueStorage;

    private TestHost App(JobScript script) => JobHost(
        script,
        q => q.Job<ProjectRemoval>("project-removal").AcceptLegacy(ProjectRemoval.Parse, j => j.TenantId).SendAs(JobWireFormat.Additive),
        s => s.AddJobHandler<ProjectRemoval, ScriptedHandler<ProjectRemoval>>(),
        o => o.OutboxCheckQueue = Env.OtherQueue);

    [StorageTheory]
    [Trait("Rule", "J-21")]
    [Trait("Rule", "J-9")]
    [InlineData("crash before")]
    [InlineData("crash after")]
    public async Task A_crash_at_any_call_of_a_commit_sends_the_job_exactly_when_the_commit_took_effect(string fault)
    {
        var sentByCheck = false;
        for (var n = 1; ; n++)
        {
            Assert.True(n < 50, "More than 50 backend calls for one commit.");
            await using var test = new AdditiveJobFaultTests();
            var host = test.App(new JobScript());
            if (fault == "crash before")
                host.Fake.CrashBefore(_ => true, n);
            else
                host.Fake.CrashAfter(_ => true, n);

            var exception = await Check.Capture(() => host.Store<Note>().In("f").BeginUnitOfWork().Add(new Note("f", "1")).Enqueue(Job).CommitAsync());
            var what = $"{fault} call {n}:\n{host.Fake.Log}\n";
            var script = new JobScript();
            var after = test.App(script);
            var committed = await after.Store<Note>().In("f").GetAsync("1") is not null;
            var before = test.Queues.Messages(test.Env.Queue).Count;
            await test.Queue.RunUntilIdleAsync(after.Dispatcher, test.Env.OtherQueue);
            var texts = test.Queues.Messages(test.Env.Queue).Select(m => m.Text).ToList();
            sentByCheck |= before == 0 && texts.Count > 0;
            Assert.All(texts, t => Assert.Equal("t1", JsonSerializer.Deserialize<OldProjectRemoval>(t)!.TenantId));
            await test.RunQueueAsync(after);

            Assert.True(committed ? script.Handled.Count >= 1 : script.Handled.Count == 0, $"{what}Committed {committed}, jobs run: {script.Handled.Count}.");
            Check.Equal(committed ? 1 : 0, (await test.RawRowsAsync()).Count, $"{what}No outbox row is left behind.");
            if (exception is null)
            {
                Assert.True(committed && sentByCheck, $"{what}Some crash left the job to the check message in OutboxCheckQueue.");
                return;
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "J-16")]
    [Trait("Rule", "J-6")]
    public async Task When_the_additive_retry_cannot_be_sent_the_message_is_delivered_again()
    {
        var script = new JobScript().SucceedAt(2);
        var host = App(script);
        var error = new InvalidDataException("queue down");
        await host.Jobs.EnqueueAsync(Job);
        host.Fake.FailBefore(c => c.Kind == CallKind.QueueSend, error);

        var deliveries = await RunQueueAsync(host);

        Assert.Same(error, deliveries[0].Error);
        Check.Sequence([1, 2], script.Handled.Select(h => h.Context.Attempt), $"The redelivery is attempt 2: {Describe(deliveries)}");
        Assert.Empty(await AllFailedAsync(host));
    }

    [StorageFact]
    [Trait("Rule", "J-19")]
    public async Task When_RetryAsync_cannot_send_the_entry_stays()
    {
        var host = App(new JobScript { OnHandle = (_, _, _) => throw new PermanentJobException("no") });
        await host.Dispatcher.DispatchAsync("""{"TenantId":"t1"}""", 1);
        var entry = Assert.Single(await AllFailedAsync(host));
        var error = new InvalidDataException("queue down");
        host.Fake.FailBefore(c => c.Kind == CallKind.QueueSend, error);

        Assert.Same(error, await Check.Capture(() => host.FailedJobs.RetryAsync(entry.Id)));
        Check.Equal(entry.Id, Assert.Single(await AllFailedAsync(host)).Id, "The entry.");
        Assert.True(await host.FailedJobs.RetryAsync(entry.Id), "Again.");
        Check.Contains("\"$job\"", Assert.Single(Queues.Messages(Env.Queue)).Text, "Additive.");
    }

    [Fact]
    [Trait("Rule", "J-17")]
    public void The_defaults_of_System_Text_Json_ignore_the_property_but_polymorphic_types_and_Preserve_refuse_it()
    {
        // The limits SPEC J-17 names for the consumers without the library.
        const string text = """{"$type":"circle","Radius":1,"$job":{"id":"x"}}""";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Shape>(text));
        Assert.Equal(1, JsonSerializer.Deserialize<Circle>("""{"Radius":1,"$job":{"id":"x"}}""")!.Radius);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<Circle>("""{"Radius":1,"$job":{"id":"x"}}""", new JsonSerializerOptions { ReferenceHandler = ReferenceHandler.Preserve }));
    }

    [JsonPolymorphic]
    [JsonDerivedType(typeof(Circle), "circle")]
    private abstract record Shape;

    private sealed record Circle(int Radius) : Shape;
}
