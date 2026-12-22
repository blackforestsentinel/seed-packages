using Azure.Storage.Queues.Models;

namespace Bfs.Seed.Storage;

/// <summary>How the library writes the jobs of a queue (SPEC J-16). It reads every form, whatever is set.</summary>
public enum JobWireFormat
{
    /// <summary>The job inside a message of the library; only consumers that use the library can read it. The default.</summary>
    Envelope,

    /// <summary>
    /// The job's own JSON object with one more property, <c>$job</c>, for the library. A consumer that reads the job's JSON and
    /// ignores unknown properties reads it as a message without envelope, e.g. a release from before the app used the library.
    /// </summary>
    Additive,
}

/// <summary>Declares the jobs of one queue.</summary>
public sealed class JobQueueBuilder
{
    internal JobQueueBuilder()
    {
    }

    internal List<(Type Type, string Kind)> Jobs { get; } = [];

    /// <summary>
    /// A type of job sent to this queue. The kind names it in messages and must stay the same across deployments
    /// and renames: 1 to 100 characters of letters, digits and - _ .
    /// </summary>
    public JobQueueBuilder Job<TJob>(string kind) where TJob : class
    {
        Jobs.Add((typeof(TJob), kind));
        return this;
    }

    internal List<LegacyJob> Legacy { get; } = [];

    /// <summary>
    /// Runs messages without the library's envelope, e.g. from a producer that sent bare JSON before the app used the library, as
    /// jobs of <typeparamref name="TJob"/>, which must be declared in this queue with <see cref="Job{TJob}"/> (SPEC J-12 to J-14).
    /// <see cref="IJobDispatcher"/> tries the parsers of all queues in the order of declaration; the first that returns a job wins.
    /// A message no parser takes, or one a parser throws on, fails as <see cref="FailureReason.Unreadable"/>.
    /// </summary>
    /// <param name="parse">The job of a message, or null if the message is not one of this type. Gets the text as sent (Base64 decoded).</param>
    /// <param name="jobId">
    /// The job id (<see cref="JobContext.JobId"/>), e.g. an id the producer put into the message, for idempotent handlers; 1 to 100
    /// characters. Null, or a selector that returns null or "": the SHA-256 of the message text, so that the same text has the same id.
    /// </param>
    public JobQueueBuilder AcceptLegacy<TJob>(Func<string, TJob?> parse, Func<TJob, string?>? jobId = null) where TJob : class
    {
        ArgumentNullException.ThrowIfNull(parse);
        Legacy.Add(new LegacyJob(typeof(TJob), text => parse(text), jobId is null ? null : job => jobId((TJob)job)));
        return this;
    }

    internal List<JobWireFormat> Formats { get; } = [];

    /// <summary>
    /// The form in which the jobs of this queue are sent, retries included; without it <see cref="JobWireFormat.Envelope"/>
    /// (SPEC J-16 to J-22). It can be changed with messages waiting. With <see cref="JobWireFormat.Additive"/> every job of the queue must
    /// serialize to a JSON object without a property <c>$job</c>, and what <see cref="SentinelStorageOptions.JsonOptions"/>
    /// makes of it must be what the other consumers parse. They cannot read the check messages of
    /// <see cref="IUnitOfWork.Enqueue{TJob}"/> either: set <see cref="SentinelStorageOptions.OutboxCheckQueue"/>.
    /// Several calls for one queue must agree.
    /// </summary>
    public JobQueueBuilder SendAs(JobWireFormat format)
    {
        Formats.Add(format);
        return this;
    }
}

/// <summary>How a queue reads messages without envelope as jobs of a type (J-12).</summary>
internal sealed record LegacyJob(Type Type, Func<string, object?> Parse, Func<object, string?>? JobId);

/// <summary>Options for one job.</summary>
public sealed record JobOptions
{
    /// <summary>Delivery after this delay, at most 7 days; null: at once.</summary>
    public TimeSpan? Delay { get; init; }

    /// <summary>After this time an undelivered job is dropped by the queue; null: never.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>The id handlers see, e.g. to recognise a job they have done; null: a new one. 1 to 100 characters.</summary>
    public string? JobId { get; init; }
}

/// <summary>What a handler knows about the job it runs.</summary>
/// <param name="JobId">Stays the same across attempts and repeated deliveries.</param>
/// <param name="Queue">The queue.</param>
/// <param name="Kind">The kind from <see cref="JobQueueBuilder.Job{TJob}"/>.</param>
/// <param name="Attempt">1 for the first attempt.</param>
/// <param name="MaxAttempts"><see cref="SentinelStorageOptions.JobMaxAttempts"/>.</param>
/// <param name="EnqueuedAt">When the job was first sent or committed.</param>
public sealed record JobContext(string JobId, string Queue, string Kind, int Attempt, int MaxAttempts, DateTimeOffset EnqueuedAt)
{
    /// <summary>A failure now is final.</summary>
    public bool IsLastAttempt => Attempt >= MaxAttempts;
}

/// <summary>Does one kind of job. Scoped: a new instance per job. Delivery is at least once, so handling must be repeatable.</summary>
public interface IJobHandler<TJob> where TJob : class
{
    /// <summary>Does the job. An exception means another attempt later; <see cref="PermanentJobException"/> means none.</summary>
    Task HandleAsync(TJob job, JobContext context, CancellationToken cancellationToken);

    /// <summary>Called once when the job has failed for the last time, before it is recorded in <see cref="IFailedJobs"/>, e.g. to mark a record failed.</summary>
    Task GiveUpAsync(TJob job, JobContext context, Exception exception, CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>Sends jobs. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>. See SPEC section J.</summary>
public interface IJobQueue
{
    /// <summary>
    /// Sends a job to the queue its type is declared for and returns its id. To send it only together with a write, use
    /// <see cref="IUnitOfWork.Enqueue{TJob}"/> instead.
    /// </summary>
    /// <exception cref="ArgumentException">the job's JSON has more than 30,000 characters or 40,000 bytes in UTF-8, the job id is invalid, or the queue is <see cref="JobWireFormat.Additive"/> and the job is not a JSON object or has a property <c>$job</c></exception>
    /// <exception cref="InvalidOperationException">the type is not declared with <see cref="SentinelStorageExtensions.AddJobQueue"/></exception>
    Task<string> EnqueueAsync<TJob>(TJob job, JobOptions? options = null, CancellationToken cancellationToken = default) where TJob : class;

    /// <summary>
    /// Sends a text as it is, without the library's envelope, e.g. to a consumer that does not use the library yet (SPEC J-15).
    /// To send it only together with a write, use <see cref="IUnitOfWork.EnqueueRaw"/>.
    /// </summary>
    /// <param name="queue">Queue name: 3 to 63 lower-case letters, digits and single hyphens.</param>
    /// <param name="message">The text; 1 to 49,152 bytes in UTF-8, and not readable as a message of the library.</param>
    /// <param name="options">Delay and time to live as for jobs (J-4); a job id is not allowed, the text is all that is sent.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The id the queue gave the message.</returns>
    /// <exception cref="ArgumentException">the queue name, text or options are invalid</exception>
    Task<string> SendRawAsync(string queue, string message, JobOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot send raw messages.");
}

/// <summary>What <see cref="IJobDispatcher"/> did with a message.</summary>
public enum JobOutcome
{
    /// <summary>The handler completed the job.</summary>
    Completed,

    /// <summary>The handler failed; the job was sent again with the next delay of <see cref="SentinelStorageOptions.JobRetryDelays"/>.</summary>
    RetryScheduled,

    /// <summary>The job failed for good and was recorded in <see cref="IFailedJobs"/>.</summary>
    Failed,

    /// <summary>A message of the library itself, which checks a committed outbox entry; no handler ran.</summary>
    OutboxChecked,
}

/// <summary>
/// Runs the handler for a queue message. Call it from a Functions queue trigger; one trigger can serve every kind of a queue.
/// The message can be deleted when it returns: it throws only when the outcome could not be recorded, or on cancellation,
/// so that the queue delivers the message again. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>.
/// </summary>
public interface IJobDispatcher
{
    /// <summary>Handles a message as the trigger binds it.</summary>
    Task<JobOutcome> DispatchAsync(QueueMessage message, CancellationToken cancellationToken = default);

    /// <summary>Handles a message by its text and the queue's delivery count (1 for the first delivery).</summary>
    Task<JobOutcome> DispatchAsync(string message, long dequeueCount, CancellationToken cancellationToken = default);
}

/// <summary>A job that failed for good, or a message that could not be read.</summary>
/// <param name="Id">Id of this entry.</param>
/// <param name="Queue">The queue the message came from; null when the message could not be read.</param>
/// <param name="Kind">The kind; null when the message could not be read.</param>
/// <param name="JobId">The job id; null when the message could not be read.</param>
/// <param name="Message">The message text as received.</param>
/// <param name="Reason">Why it failed.</param>
/// <param name="Error">The last exception as text, if any.</param>
/// <param name="Attempts">Attempts made.</param>
/// <param name="FailedAt">When it was recorded.</param>
public sealed record FailedJob(string Id, string? Queue, string? Kind, string? JobId, string Message, FailureReason Reason, string? Error, int Attempts, DateTimeOffset FailedAt);

/// <summary>Why a job is in <see cref="IFailedJobs"/>.</summary>
public enum FailureReason
{
    /// <summary>All attempts failed.</summary>
    AttemptsExhausted,

    /// <summary>The handler threw <see cref="PermanentJobException"/>.</summary>
    Permanent,

    /// <summary>No handler or job type is registered for the kind, e.g. after a rollback.</summary>
    UnknownKind,

    /// <summary>The message is not one of the library or its job cannot be deserialized.</summary>
    Unreadable,
}

/// <summary>One page of failed jobs; <paramref name="Cursor"/> is null on the last one.</summary>
public sealed record FailedJobPage(IReadOnlyList<FailedJob> Items, string? Cursor);

/// <summary>Jobs that failed for good, in <see cref="SentinelStorageOptions.FailedJobsTable"/>. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/>.</summary>
public interface IFailedJobs
{
    /// <summary>One page, most recently failed first.</summary>
    Task<FailedJobPage> ListAsync(int size, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends the job again as a first attempt with its job id and removes the entry; false when the entry does not exist. It is
    /// sent in the current format of its queue (SPEC J-14, J-19).
    /// </summary>
    /// <exception cref="InvalidOperationException">the message could not be read, so there is nothing to send</exception>
    Task<bool> RetryAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Removes an entry; false when it does not exist.</summary>
    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Removes entries recorded at or before <paramref name="failedBefore"/> and returns their number.</summary>
    Task<int> PurgeAsync(DateTimeOffset failedBefore, CancellationToken cancellationToken = default);
}
