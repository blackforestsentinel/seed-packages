using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Queues.Models;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Sends jobs, runs their handlers and keeps the jobs that failed for good. Failed jobs lie in one partition of
/// <see cref="SentinelStorageOptions.FailedJobsTable"/>, their RowKey (the id) starting with the inverted time of the failure,
/// so that key order is most recently failed first and old entries lie together at the end.
/// </summary>
internal sealed class JobService(StorageCore core, IServiceScopeFactory scopes) : IJobQueue, IJobDispatcher, IFailedJobs
{
    private const string FailedPartition = "failed";
    private const int IdLength = 19 + 32;
    private const int MaxErrorLength = 30_000;
    private const int MessagePartBytes = 64_000;
    private const int MaxMessageParts = 12;
    private const string CursorPrefix = "failed-jobs:";
    private const int ChecksumLength = 4;

    private bool handlersValidated;

    internal StorageCore Core => core;

    private string FailedTable => core.Options.FailedJobsTable;

    public async Task<string> EnqueueAsync<TJob>(TJob job, JobOptions? options = null, CancellationToken cancellationToken = default) where TJob : class
    {
        ArgumentNullException.ThrowIfNull(job);
        var prepared = JobMessages.Prepare(core, typeof(TJob), job, options);
        await core.Queues.SendAsync(prepared.Type.Queue, prepared.Text, prepared.Delay, prepared.TimeToLive, cancellationToken);
        return prepared.Envelope.JobId;
    }

    public async Task<string> SendRawAsync(string queue, string message, JobOptions? options = null, CancellationToken cancellationToken = default)
    {
        var raw = JobMessages.PrepareRaw(queue, message, options);
        cancellationToken.ThrowIfCancellationRequested();
        return await core.Queues.SendAsync(raw.Queue, raw.Text, raw.Delay, raw.TimeToLive, cancellationToken);
    }

    public Task<JobOutcome> DispatchAsync(QueueMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return DispatchAsync(message.Body?.ToString() ?? "", message.DequeueCount, message.InsertedOn, cancellationToken);
    }

    public Task<JobOutcome> DispatchAsync(string message, long dequeueCount, CancellationToken cancellationToken = default) =>
        DispatchAsync(message, dequeueCount, null, cancellationToken);

    private async Task<JobOutcome> DispatchAsync(string message, long dequeueCount, DateTimeOffset? insertedOn, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        ValidateHandlers();
        cancellationToken.ThrowIfCancellationRequested();
        var deliveries = (int)Math.Clamp(dequeueCount, 1, int.MaxValue);

        switch (JobMessages.Read(message))
        {
            case OutboxCheck check:
                await Outbox.CheckAsync(core, check, cancellationToken);
                return JobOutcome.OutboxChecked;
            case JobEnvelope envelope:
                return await RunAsync(message, envelope, deliveries, cancellationToken);
        }

        if (core.Jobs.LegacyJobs.Count == 0)
        {
            await RecordAsync(message, null, FailureReason.Unreadable, "The message is not one of Bfs.Seed.Storage.", deliveries, cancellationToken);
            return JobOutcome.Failed;
        }

        // J-12: a message without envelope runs as the first legacy job that takes it, with the delivery count as attempt.
        var (legacy, error) = ReadLegacy(message);
        if (legacy is null)
        {
            await RecordAsync(message, null, FailureReason.Unreadable, error, deliveries, cancellationToken);
            return JobOutcome.Failed;
        }

        var envelope0 = legacy with { EnqueuedAt = insertedOn ?? core.Now };
        return await RunAsync(message, envelope0, deliveries, cancellationToken);
    }

    public async Task<FailedJobPage> ListAsync(int size, string? cursor = null, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(size, 1000);
        var after = cursor is null ? null : DecodeCursor(cursor);

        TableFilter filter = new TableFilter.Compare("PartitionKey", CompareOperator.Equal, FailedPartition);
        if (after is not null)
            filter = new TableFilter.And([filter, new TableFilter.Compare("RowKey", CompareOperator.GreaterThan, after)]);

        var rows = new List<TableRow>();
        string? continuation = null;
        do
        {
            var page = await core.Backend.QueryRowsAsync(FailedTable, filter, Math.Min(1000, size + 1 - rows.Count), continuation, cancellationToken);
            rows.AddRange(page.Rows.Where(r => IsId(r.RowKey)));
            continuation = page.Continuation;
        }
        while (continuation is not null && rows.Count <= size);

        var items = rows.Take(size).Select(ToFailedJob).ToList();
        return new FailedJobPage(items, rows.Count > size ? EncodeCursor(items[^1].Id) : null);
    }

    public async Task<bool> RetryAsync(string id, CancellationToken cancellationToken = default)
    {
        if (id is null || !IsId(id) || await core.Backend.GetRowAsync(FailedTable, FailedPartition, id, cancellationToken) is not { } row)
            return false;

        var failed = ToFailedJob(row);
        if (failed.Reason == FailureReason.Unreadable)
            throw new InvalidOperationException("The message of this failed job could not be read, so there is nothing to send.");
        if (JobMessages.Read(failed.Message) is JobEnvelope envelope)
        {
            // J-7: a fresh start: attempt 1, enqueued now, no time to live. If sending fails, the entry stays.
            var first = envelope with { Attempt = 1, EnqueuedAt = core.Now, TimeToLive = null };
            // J-16, J-18: in the format of its queue; what that cannot carry goes back in the envelope it came in.
            var text = JobMessages.Write(first, core.Jobs.FormatOf(first.Queue), out var problem)
                ?? throw new InvalidOperationException($"The job cannot be sent to queue {first.Queue}: {problem}");
            await core.Queues.SendAsync(first.Queue, text, null, null, cancellationToken);
        }
        else if (failed.Queue is { } queue && JobRegistry.IsQueueName(queue))
        {
            // J-14: a legacy message goes back as it was; the dispatcher reads it as at first, starting again at attempt 1.
            // J-19: to an additive queue with its metadata, if it still reads as the job it was.
            var text = core.Jobs.FormatOf(queue) == JobWireFormat.Additive ? LegacyAsAdditive(failed) : null;
            await core.Queues.SendAsync(queue, text ?? failed.Message, null, null, cancellationToken);
        }
        else
        {
            throw new InvalidOperationException("The message of this failed job could not be read, so there is nothing to send.");
        }
        try
        {
            await core.Backend.ExecuteAsync(FailedTable, [new RowOperation(RowOperationKind.Delete, FailedPartition, id, IfMatch: row.ETag)], cancellationToken);
        }
        catch (RowOperationException)
        {
            // Removed meanwhile.
        }

        return true;
    }

    public async Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        if (id is null || !IsId(id))
            return false;
        return await core.TryExecuteAsync(FailedTable, new RowOperation(RowOperationKind.Delete, FailedPartition, id, IfMatch: ETag.All), cancellationToken) is not null;
    }

    public async Task<int> PurgeAsync(DateTimeOffset failedBefore, CancellationToken cancellationToken = default)
    {
        var filter = new TableFilter.And([
            new TableFilter.Compare("PartitionKey", CompareOperator.Equal, FailedPartition),
            new TableFilter.Compare("RowKey", CompareOperator.GreaterThanOrEqual, InvertedTime(failedBefore < DateTimeOffset.MaxValue.AddSeconds(-1) ? failedBefore.AddSeconds(1) : failedBefore))]);
        var count = 0;
        var pending = new List<string>();
        string? continuation = null;
        do
        {
            var page = await core.Backend.QueryRowsAsync(FailedTable, filter, 1000, continuation, cancellationToken);
            // The key may run a few ticks ahead of the time of the failure.
            foreach (var row in page.Rows.Where(r => IsId(r.RowKey) && (r.Columns.GetValueOrDefault("FailedAt") is not DateTimeOffset at || at <= failedBefore)))
            {
                pending.Add(row.RowKey);
                if (pending.Count == RowSize.MaxOperations)
                    count += await DeleteAllAsync(pending, cancellationToken);
            }

            continuation = page.Continuation;
        }
        while (continuation is not null);

        return count + await DeleteAllAsync(pending, cancellationToken);
    }

    private async Task<JobOutcome> RunAsync(string message, JobEnvelope envelope, int deliveries, CancellationToken cancellationToken)
    {
        // J-5: a delivery after a crash counts as an attempt.
        var attempt = (int)Math.Min(int.MaxValue, (long)envelope.Attempt + deliveries - 1);
        var type = core.Jobs.Find(envelope.Queue, envelope.Kind);
        if (type is null || !core.Jobs.HasHandler(type))
        {
            await RecordAsync(message, envelope, FailureReason.UnknownKind,
                $"No job type with a handler is declared for kind {envelope.Kind} in queue {envelope.Queue}.", attempt, cancellationToken);
            return JobOutcome.Failed;
        }

        object job;
        try
        {
            job = JsonSerializer.Deserialize(envelope.Job, type.Type, JobMessages.JsonOptions(core))
                ?? throw new JsonException("The job is null.");
        }
        catch (Exception exception) when (exception is JsonException or NotSupportedException or ArgumentException or InvalidOperationException)
        {
            await RecordAsync(message, envelope, FailureReason.Unreadable, exception.ToString(), attempt, cancellationToken);
            return JobOutcome.Failed;
        }

        var context = new JobContext(envelope.JobId, envelope.Queue, envelope.Kind, attempt, core.Options.JobMaxAttempts, envelope.EnqueuedAt);
        await using var scope = scopes.CreateAsyncScope();
        if (type.ResolveHandler(scope.ServiceProvider) is not { } handler)
        {
            await RecordAsync(message, envelope, FailureReason.UnknownKind, $"No handler is registered for {type.Type.Name}.", attempt, cancellationToken);
            return JobOutcome.Failed;
        }

        try
        {
            await type.HandleAsync(handler, job, context, cancellationToken);
            return JobOutcome.Completed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            var isPermanent = exception is PermanentJobException;
            var delay = RetryDelay(attempt);
            // J-6: a retry that would only arrive after the job's time to live is not sent; the job has failed for good.
            var canRetry = !isPermanent && !context.IsLastAttempt && !(envelope.TimeToLive is { } living && (delay ?? TimeSpan.Zero) >= living);
            string? problem = null;
            if (canRetry)
            {
                // The same job id, enqueue time and time to live; if sending fails, the queue delivers this message again.
                var next = envelope with { Attempt = attempt + 1 };
                if (JobMessages.Write(next, core.Jobs.FormatOf(next.Queue), out problem) is { } text)
                {
                    await core.Queues.SendAsync(next.Queue, text, delay, next.TimeToLive, cancellationToken);
                    return JobOutcome.RetryScheduled;
                }

                // J-18: a legacy job the additive form cannot carry. Its text sent again would start over at attempt 1, forever.
            }

            Exception? giveUpFailure = null;
            try
            {
                await type.GiveUpAsync(handler, job, context, exception, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception failure)
            {
                // J-6: does not prevent recording.
                giveUpFailure = failure;
            }

            var error = problem is null ? exception.ToString() : $"No retry could be sent: {problem}{Environment.NewLine}{exception}";
            if (giveUpFailure is not null)
            {
                // Each gets its share, so that a long exception of the handler does not cut off the other.
                var note = Clean($"{Environment.NewLine}GiveUpAsync failed too: {giveUpFailure}", MaxErrorLength / 2);
                error = Clean(error, MaxErrorLength - note.Length) + note;
            }

            await RecordAsync(message, envelope, isPermanent ? FailureReason.Permanent : FailureReason.AttemptsExhausted, error, attempt, cancellationToken);
            return JobOutcome.Failed;
        }
    }

    /// <summary>
    /// J-12, J-13: the envelope a message without one stands for, from the first parser that takes the text as sent or its
    /// Base64-decoded form; otherwise why none did. A parser that throws does not stop the others, but its error is kept.
    /// </summary>
    private (JobEnvelope? Envelope, string Error) ReadLegacy(string message)
    {
        var errors = new List<string>();
        foreach (var text in JobMessages.Texts(message))
        {
            foreach (var (type, legacy) in core.Jobs.LegacyJobs)
            {
                object? job;
                try
                {
                    job = legacy.Parse(text);
                }
                catch (Exception exception)
                {
                    errors.Add($"AcceptLegacy<{type.Type.Name}> threw: {exception}");
                    continue;
                }

                if (job is null)
                    continue;
                try
                {
                    if (!type.Type.IsInstanceOfType(job))
                        throw new InvalidCastException($"The parser returned a {job.GetType().Name}, not a {type.Type.Name}.");
                    var json = JsonSerializer.Serialize(job, type.Type, JobMessages.JsonOptions(core));
                    var envelope = new JobEnvelope(type.Queue, type.Kind, LegacyJobId(legacy, job, text), 1, core.Now, null, json);
                    return (envelope, "");
                }
                catch (Exception exception)
                {
                    return (null, $"The message was read as {type.Type.Name}, but: {exception}");
                }
            }
        }

        errors.Insert(0, "The message is not one of Bfs.Seed.Storage, and no AcceptLegacy parser took it.");
        return (null, string.Join(Environment.NewLine, errors));
    }

    /// <summary>J-19: the additive message for an entry recorded from a message without envelope; null if it no longer reads as that job.</summary>
    private string? LegacyAsAdditive(FailedJob failed)
    {
        if (ReadLegacy(failed.Message).Envelope is not { } read || read.Queue != failed.Queue || read.Kind != failed.Kind)
            return null;
        var jobId = failed.JobId is { Length: >= 1 and <= JobMessages.MaxJobIdLength } recorded ? recorded : read.JobId;
        return JobMessages.Write(read with { JobId = jobId }, JobWireFormat.Additive, out _);
    }

    /// <summary>J-13: the producer's id if the selector gives one, else one derived from the text, so a repeated text has the same id.</summary>
    private static string LegacyJobId(LegacyJob legacy, object job, string text)
    {
        var selected = legacy.JobId?.Invoke(job);
        if (string.IsNullOrEmpty(selected))
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
        return selected.Length <= JobMessages.MaxJobIdLength ? selected : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(selected)));
    }

    /// <summary>J-6: <see cref="SentinelStorageOptions.JobRetryDelays"/>[attempt - 1], the last one when the list is shorter.</summary>
    private TimeSpan? RetryDelay(int attempt)
    {
        var delays = core.Options.JobRetryDelays;
        if (delays is not { Count: > 0 })
            return null;
        var delay = JobMessages.RoundUp(delays[Math.Min(Math.Max(attempt, 1) - 1, delays.Count - 1)])!.Value;
        return delay <= TimeSpan.Zero ? null : delay > JobMessages.MaxDelay ? JobMessages.MaxDelay : delay;
    }

    /// <summary>Inserts an entry. After a lost answer the entry decides (B-8); if it is not there, the exception passes through.</summary>
    private async Task RecordAsync(string message, JobEnvelope? envelope, FailureReason reason, string? error, int attempts, CancellationToken cancellationToken)
    {
        var now = core.Now;
        // Ordered by a clock that grows with every entry of this instance, so that entries of one tick keep their order.
        var id = InvertedTime(core.Clock.Next()) + Guid.NewGuid().ToString("N");
        var columns = new Dictionary<string, object>
        {
            ["Reason"] = reason.ToString(),
            ["Attempts"] = attempts,
            ["FailedAt"] = now,
        };
        if (envelope is not null)
        {
            columns["Queue"] = Clean(envelope.Queue, 100);
            columns["Kind"] = Clean(envelope.Kind, 200);
            columns["JobId"] = Clean(envelope.JobId, 200);
        }

        if (error is not null)
            columns["Error"] = Clean(error, MaxErrorLength);
        var bytes = Encoding.UTF8.GetBytes(message);
        var parts = (int)Math.Min(MaxMessageParts, (bytes.Length + MessagePartBytes - 1) / MessagePartBytes);
        columns["MessageParts"] = parts;
        for (var i = 0; i < parts; i++)
            columns["Message" + i.ToString(CultureInfo.InvariantCulture)] = bytes.AsSpan(i * MessagePartBytes, Math.Min(MessagePartBytes, bytes.Length - i * MessagePartBytes)).ToArray();

        try
        {
            await core.Backend.ExecuteAsync(FailedTable, [new RowOperation(RowOperationKind.Insert, FailedPartition, id, columns)], cancellationToken);
        }
        catch (Exception exception) when (exception is not RowOperationException)
        {
            if (await Quietly.GetAsync(() => core.Backend.GetRowAsync(FailedTable, FailedPartition, id, CancellationToken.None)) is null)
                throw;
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private async Task<int> DeleteAllAsync(List<string> ids, CancellationToken cancellationToken)
    {
        var remaining = ids.ToList();
        ids.Clear();
        while (remaining.Count > 0)
        {
            try
            {
                await core.Backend.ExecuteAsync(
                    FailedTable, [.. remaining.Select(id => new RowOperation(RowOperationKind.Delete, FailedPartition, id, IfMatch: ETag.All))], cancellationToken);
                return remaining.Count;
            }
            catch (RowOperationException exception) when (exception.FailedIndex >= 0 && exception.FailedIndex < remaining.Count)
            {
                remaining.RemoveAt(exception.FailedIndex);
            }
        }

        return 0;
    }

    private void ValidateHandlers()
    {
        if (handlersValidated)
            return;
        core.Jobs.ValidateHandlers();
        handlersValidated = true;
    }

    private static FailedJob ToFailedJob(TableRow row)
    {
        var parts = row.Columns.GetValueOrDefault("MessageParts") is int count ? count : 0;
        var bytes = Enumerable.Range(0, parts).SelectMany(i => row.Columns.GetValueOrDefault("Message" + i.ToString(CultureInfo.InvariantCulture)) as byte[] ?? []).ToArray();
        return new FailedJob(
            row.RowKey,
            row.Columns.GetValueOrDefault("Queue") as string,
            row.Columns.GetValueOrDefault("Kind") as string,
            row.Columns.GetValueOrDefault("JobId") as string,
            Encoding.UTF8.GetString(bytes),
            Enum.TryParse<FailureReason>(row.Columns.GetValueOrDefault("Reason") as string, out var reason) ? reason : FailureReason.Unreadable,
            row.Columns.GetValueOrDefault("Error") as string,
            row.Columns.GetValueOrDefault("Attempts") is int attempts ? attempts : 0,
            row.Columns.GetValueOrDefault("FailedAt") is DateTimeOffset failedAt ? failedAt : default);
    }

    /// <summary>Descending time as ascending text: 19 digits.</summary>
    private static string InvertedTime(DateTimeOffset time) =>
        (DateTimeOffset.MaxValue.UtcTicks - time.UtcTicks).ToString("D19", CultureInfo.InvariantCulture);

    private static bool IsId(string id) =>
        id.Length == IdLength && !id.AsSpan(0, 19).ContainsAnyExcept("0123456789") && !id.AsSpan(19).ContainsAnyExcept("0123456789abcdef");

    /// <summary>Valid UTF-16 that fits a column.</summary>
    private static string Clean(string text, int maxLength)
    {
        if (text.Length > maxLength)
            text = text[..(char.IsHighSurrogate(text[maxLength - 1]) ? maxLength - 1 : maxLength)];
        return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
    }

    /// <summary>Q-16 for failed jobs: the id of the last entry with a checksum. Self-contained, never expires.</summary>
    private static string EncodeCursor(string lastId)
    {
        var content = Encoding.UTF8.GetBytes(CursorPrefix + lastId);
        return Base64Url.EncodeToString([.. SHA256.HashData(content).AsSpan(0, ChecksumLength), .. content]);
    }

    private static string DecodeCursor(string cursor)
    {
        var bytes = new byte[Base64Url.GetMaxDecodedLength(cursor.Length)];
        if (cursor.Length == 0 || !Base64Url.IsValid(cursor) || !Base64Url.TryDecodeFromChars(cursor, bytes, out var length) || length <= ChecksumLength)
            throw new ArgumentException("The cursor is malformed.", nameof(cursor));
        var content = bytes.AsSpan(ChecksumLength, length - ChecksumLength);
        if (!SHA256.HashData(content).AsSpan(0, ChecksumLength).SequenceEqual(bytes.AsSpan(0, ChecksumLength)))
            throw new ArgumentException("The cursor is malformed.", nameof(cursor));
        var text = Encoding.UTF8.GetString(content);
        return text.StartsWith(CursorPrefix, StringComparison.Ordinal) && IsId(text[CursorPrefix.Length..])
            ? text[CursorPrefix.Length..]
            : throw new ArgumentException("The cursor is malformed.", nameof(cursor));
    }
}
