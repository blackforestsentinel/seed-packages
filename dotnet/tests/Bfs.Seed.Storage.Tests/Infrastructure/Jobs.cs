using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

public sealed record Email(string To, string Subject);

public sealed record Thumbnail(string File, int Width);

/// <summary>For the size limit of SPEC J-3.</summary>
public sealed record Payload(string Data);

/// <summary>Values whose JSON depends on the serializer options.</summary>
public sealed record Bill(DateTime DueAt, Status Status, decimal Amount, string? Note);

/// <summary>Not declared with any queue.</summary>
public sealed record Undeclared(string Text);

/// <summary>The JSON of an <see cref="Email"/> cannot be read as this type: To is a string there.</summary>
public sealed record EmailWithNumber(int To, string Subject);

/// <summary>A handler call that the test saw.</summary>
public sealed record HandledJob(object Job, JobContext Context, object Handler, ScopedProbe Probe);

/// <summary>A call of GiveUpAsync that the test saw.</summary>
public sealed record GivenUpJob(object Job, JobContext Context, Exception Exception);

/// <summary>A scoped service, to see the scope a handler was resolved in.</summary>
public sealed class ScopedProbe;

/// <summary>What the handlers of one app instance do, and the calls they got. Registered as a singleton.</summary>
public sealed class JobScript
{
    private readonly List<HandledJob> handled = [];
    private readonly List<GivenUpJob> givenUp = [];

    /// <summary>What a handler does; by default nothing, so the job completes.</summary>
    public Func<object, JobContext, CancellationToken, Task>? OnHandle { get; set; }

    /// <summary>What GiveUpAsync does; by default nothing.</summary>
    public Func<object, JobContext, Exception, Task>? OnGiveUp { get; set; }

    public IReadOnlyList<HandledJob> Handled
    {
        get
        {
            lock (handled)
            {
                return [.. handled];
            }
        }
    }

    public IReadOnlyList<GivenUpJob> GivenUp
    {
        get
        {
            lock (givenUp)
            {
                return [.. givenUp];
            }
        }
    }

    /// <summary>Fails every attempt with a new exception of this message.</summary>
    public JobScript FailAlways(string message = "handler failed")
    {
        OnHandle = (_, _, _) => throw new InvalidDataException(message);
        return this;
    }

    /// <summary>Fails the attempts before <paramref name="attempt"/>.</summary>
    public JobScript SucceedAt(int attempt)
    {
        OnHandle = (_, context, _) => context.Attempt < attempt ? throw new InvalidDataException($"attempt {context.Attempt} failed") : Task.CompletedTask;
        return this;
    }

    internal async Task HandleAsync(object handler, ScopedProbe probe, object job, JobContext context, CancellationToken cancellationToken)
    {
        lock (handled)
        {
            handled.Add(new(job, context, handler, probe));
        }

        if (OnHandle is { } onHandle)
        {
            await onHandle(job, context, cancellationToken);
        }
    }

    internal async Task GiveUpAsync(object job, JobContext context, Exception exception)
    {
        lock (givenUp)
        {
            givenUp.Add(new(job, context, exception));
        }

        if (OnGiveUp is { } onGiveUp)
        {
            await onGiveUp(job, context, exception);
        }
    }
}

/// <summary>A handler for any job type that does what the <see cref="JobScript"/> says.</summary>
public sealed class ScriptedHandler<TJob>(JobScript script, ScopedProbe probe) : IJobHandler<TJob> where TJob : class
{
    public Task HandleAsync(TJob job, JobContext context, CancellationToken cancellationToken) => script.HandleAsync(this, probe, job, context, cancellationToken);

    public Task GiveUpAsync(TJob job, JobContext context, Exception exception, CancellationToken cancellationToken) => script.GiveUpAsync(job, context, exception);
}

/// <summary>A second handler for <see cref="Email"/>.</summary>
public sealed class OtherEmailHandler : IJobHandler<Email>
{
    public Task HandleAsync(Email job, JobContext context, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Base of the tests of SPEC J: app instances with a job queue, scripted handlers and the host of the queue.</summary>
public abstract class JobTestBase(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>JobRetryDelays of the tests on the fake; Azurite uses zero, as its delays take real time.</summary>
    protected static readonly TimeSpan[] Delays = [TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5)];

    /// <summary>OutboxCheckDelay of the tests on the fake; Azurite uses a second.</summary>
    protected static readonly TimeSpan CheckDelay = TimeSpan.FromMinutes(5);

    protected const int MaxAttempts = 5;

    protected bool OnAzurite => Env is AzuriteEnvironment;

    protected QueueDriver Queue => Env.QueueHost;

    protected DateTimeOffset Now => Time.GetUtcNow();

    public static void DeclareAll(JobQueueBuilder queue) => queue.Job<Email>("email").Job<Thumbnail>("thumbnail").Job<Payload>("payload").Job<Bill>("bill");

    public static void HandleAll(IServiceCollection services) => services
        .AddJobHandler<Email, ScriptedHandler<Email>>()
        .AddJobHandler<Thumbnail, ScriptedHandler<Thumbnail>>()
        .AddJobHandler<Payload, ScriptedHandler<Payload>>()
        .AddJobHandler<Bill, ScriptedHandler<Bill>>();

    /// <summary>An app instance that declares the jobs in <see cref="StorageEnvironment.Queue"/> and handles them with the script; notes are stored in <see cref="StorageTest.Table"/>.</summary>
    protected TestHost JobHost(JobScript script, Action<JobQueueBuilder>? declare = null, Action<IServiceCollection>? handlers = null, Action<SentinelStorageOptions>? configure = null) =>
        Host(s =>
        {
            s.AddSingleton(script).AddScoped<ScopedProbe>().AddStore<Note>(Table, Note.Declare);
            s.AddJobQueue(Env.Queue, declare ?? DeclareAll);
            (handlers ?? HandleAll)(s);
        }, o =>
        {
            o.JobMaxAttempts = MaxAttempts;
            o.JobRetryDelays = OnAzurite ? [TimeSpan.Zero] : Delays;
            o.OutboxCheckDelay = OnAzurite ? TimeSpan.FromSeconds(1) : CheckDelay;
            configure?.Invoke(o);
        });

    /// <summary>Delivers every message of the queue to the dispatcher of the instance until the queue is empty.</summary>
    protected Task<IReadOnlyList<Delivery>> RunQueueAsync(TestHost host) => Queue.RunUntilIdleAsync(host.Dispatcher, Env.Queue);

    /// <summary>All entries of <see cref="IFailedJobs"/>, page by page.</summary>
    protected static async Task<IReadOnlyList<FailedJob>> AllFailedAsync(TestHost host)
    {
        var all = new List<FailedJob>();
        string? cursor = null;
        do
        {
            var page = await host.FailedJobs.ListAsync(1000, cursor);
            all.AddRange(page.Items);
            cursor = page.Cursor;
        }
        while (cursor is not null);
        return all;
    }

    /// <summary>The text of the next message of the queue, received as the trigger does; the message stays hidden.</summary>
    protected async Task<ReceivedMessage> ReceiveAsync() =>
        Check.NotNull(await Queue.ReceiveAsync(Env.Queue), $"A message must be in queue {Env.Queue}.");

    protected static string Describe(IEnumerable<Delivery> deliveries) => $"[{string.Join(", ", deliveries)}]";
}
