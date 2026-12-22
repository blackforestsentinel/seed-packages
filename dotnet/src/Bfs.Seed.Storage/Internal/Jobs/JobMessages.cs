using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A job message (J-3): self-contained, with the job as JSON as it was serialized when it was first sent.</summary>
internal sealed record JobEnvelope(string Queue, string Kind, string JobId, int Attempt, DateTimeOffset EnqueuedAt, TimeSpan? TimeToLive, string Job);

/// <summary>The message of J-9 that checks an outbox row after <see cref="SentinelStorageOptions.OutboxCheckDelay"/>.</summary>
internal sealed record OutboxCheck(string Table, string PartitionKey, string RowKey);

/// <summary>A job ready to be sent, validated as J-3 and J-4 require.</summary>
internal sealed record PreparedJob(JobType Type, JobEnvelope Envelope, string Text, TimeSpan? Delay, TimeSpan? TimeToLive);

/// <summary>A text ready to be sent as it is (J-15).</summary>
internal sealed record RawMessage(string Queue, string Text, TimeSpan? Delay, TimeSpan? TimeToLive);

/// <summary>Writes and reads the messages of the library and validates jobs before they are sent.</summary>
internal static class JobMessages
{
    public const int MaxJobIdLength = 100;
    public const int MaxJobCharacters = 30_000;
    public const int MaxJobBytes = 40_000;
    public static readonly TimeSpan MaxDelay = TimeSpan.FromDays(7);

    /// <summary>Base64 makes 64 KiB of it, the largest message of a queue.</summary>
    public const int MaxRawBytes = 48 * 1024;

    private const string Marker = "$sentinel";
    private const string JobMarker = "job";
    private const string CheckMarker = "outbox-check";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <exception cref="InvalidOperationException">the type is not declared</exception>
    /// <exception cref="ArgumentOutOfRangeException">delay or time to live out of range</exception>
    /// <exception cref="ArgumentException">delay not shorter than the time to live, an invalid job id, or a job too large</exception>
    public static PreparedJob Prepare(StorageCore core, Type declared, object job, JobOptions? options)
    {
        var type = core.Jobs.Find(declared) ?? core.Jobs.Find(job.GetType())
            ?? throw new InvalidOperationException($"{declared.Name} is not declared as a job; call AddJobQueue.");
        var (delay, timeToLive) = Timing(options);

        var jobId = options?.JobId ?? Guid.NewGuid().ToString("N");
        if (jobId.Length is 0 or > MaxJobIdLength)
            throw new ArgumentException($"A job id has 1 to {MaxJobIdLength} characters.", nameof(options));

        var json = JsonSerializer.Serialize(job, type.Type, JsonOptions(core));
        if (json.Length > MaxJobCharacters || Encoding.UTF8.GetByteCount(json) > MaxJobBytes)
        {
            throw new ArgumentException(
                $"The job has more than {MaxJobCharacters} characters or {MaxJobBytes} bytes as JSON; keep large data in a record or file.", nameof(job));
        }

        var envelope = new JobEnvelope(type.Queue, type.Kind, jobId, 1, core.Now, timeToLive, json);
        return new PreparedJob(type, envelope, Write(envelope), delay, timeToLive);
    }

    /// <summary>J-15: a text sent as it is.</summary>
    /// <exception cref="ArgumentOutOfRangeException">delay or time to live out of range</exception>
    /// <exception cref="ArgumentException">an invalid queue name or text, a job id, or delay not shorter than the time to live</exception>
    public static RawMessage PrepareRaw(string queue, string message, JobOptions? options)
    {
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(message);
        if (!JobRegistry.IsQueueName(queue))
            throw new ArgumentException($"'{queue}' is not a queue name: 3 to 63 lower-case letters, digits and single hyphens.", nameof(queue));
        if (message.Length == 0 || Encoding.UTF8.GetByteCount(message) > MaxRawBytes)
            throw new ArgumentException($"A raw message has 1 to {MaxRawBytes} bytes in UTF-8.", nameof(message));
        if (!RecordDraft.IsWellFormed(message))
            throw new ArgumentException("The message contains half of a surrogate pair, which UTF-8 cannot carry.", nameof(message));
        if (Read(message) is not null)
            throw new ArgumentException("The text reads as a message of the library; send jobs with EnqueueAsync.", nameof(message));
        if (options?.JobId is not null)
            throw new ArgumentException("A raw message has no job id; only the text is sent.", nameof(options));
        var (delay, timeToLive) = Timing(options);
        return new RawMessage(queue, message, delay, timeToLive);
    }

    /// <summary>J-15: where the check message of a raw text goes: its queue if a dispatcher reads it, else OutboxCheckQueue.</summary>
    /// <exception cref="InvalidOperationException">neither is there</exception>
    public static string CheckQueue(StorageCore core, string queue)
    {
        if (core.Jobs.IsDeclared(queue))
            return queue;
        var check = core.Options.OutboxCheckQueue;
        if (check is null)
        {
            throw new InvalidOperationException(
                $"The queue {queue} is not declared with AddJobQueue, so its consumer cannot read check messages; set SentinelStorageOptions.OutboxCheckQueue to a queue the dispatcher reads.");
        }

        return JobRegistry.IsQueueName(check)
            ? check
            : throw new InvalidOperationException($"SentinelStorageOptions.OutboxCheckQueue '{check}' is not a queue name.");
    }

    /// <summary>J-4: signs before rounding, then whole seconds (the queue's unit), then the limits on the rounded values.</summary>
    private static (TimeSpan? Delay, TimeSpan? TimeToLive) Timing(JobOptions? options)
    {
        if (options?.Delay is { } given && given < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), given, "The delay is 0 to 7 days.");
        if (options?.TimeToLive is { } living0 && living0 <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(options), living0, "The time to live must be positive.");
        var delay = RoundUp(options?.Delay);
        var timeToLive = RoundUp(options?.TimeToLive);
        if (delay is { } d && d > MaxDelay)
            throw new ArgumentOutOfRangeException(nameof(options), d, "The delay is 0 to 7 days.");
        if (delay is { } shown && timeToLive is { } living && shown >= living)
            throw new ArgumentException("The delay must be shorter than the time to live.", nameof(options));
        return (delay, timeToLive);
    }

    /// <summary>Up to whole seconds (J-4).</summary>
    public static TimeSpan? RoundUp(TimeSpan? value)
    {
        if (value is not { } given)
            return null;
        var remainder = given.Ticks % TimeSpan.TicksPerSecond;
        if (remainder == 0)
            return given;
        var ticks = given.Ticks - remainder + (remainder > 0 ? TimeSpan.TicksPerSecond : 0);
        return ticks < given.Ticks ? TimeSpan.MaxValue : TimeSpan.FromTicks(ticks);
    }

    /// <summary>J-8: positive and at most 7 days, otherwise the outbox cannot work.</summary>
    public static TimeSpan OutboxCheckDelay(StorageCore core)
    {
        var delay = core.Options.OutboxCheckDelay;
        var rounded = delay > TimeSpan.Zero ? RoundUp(delay)!.Value : delay;
        if (delay <= TimeSpan.Zero || rounded > MaxDelay)
            throw new InvalidOperationException($"OutboxCheckDelay is {delay}; it must be positive and at most 7 days.");
        return rounded;
    }

    public static JsonSerializerOptions JsonOptions(StorageCore core) => core.Options.JsonOptions ?? DefaultJson.Options;

    public static string Write(JobEnvelope envelope) => Write(writer =>
    {
        writer.WriteString(Marker, JobMarker);
        writer.WriteString("queue", envelope.Queue);
        writer.WriteString("kind", envelope.Kind);
        writer.WriteString("jobId", envelope.JobId);
        writer.WriteNumber("attempt", envelope.Attempt);
        writer.WriteString("enqueuedAt", envelope.EnqueuedAt.ToUniversalTime());
        if (envelope.TimeToLive is { } timeToLive)
            writer.WriteNumber("timeToLive", timeToLive.Ticks);
        else
            writer.WriteNull("timeToLive");
        writer.WritePropertyName("job");
        writer.WriteRawValue(envelope.Job);
    });

    public static string Write(OutboxCheck check) => Write(writer =>
    {
        writer.WriteString(Marker, CheckMarker);
        writer.WriteString("table", check.Table);
        writer.WriteString("partitionKey", check.PartitionKey);
        writer.WriteString("rowKey", check.RowKey);
    });

    /// <summary>The text as sent, then its Base64-decoded form if it has one, which a trigger that binds the raw text gives.</summary>
    public static IEnumerable<string> Texts(string text)
    {
        yield return text;
        if (Decode(text) is { } decoded)
            yield return decoded;
    }

    /// <summary>A <see cref="JobEnvelope"/>, an <see cref="OutboxCheck"/>, or null for a message that is not one of the library.</summary>
    public static object? Read(string text)
    {
        if (ReadText(text) is { } message)
            return message;

        // A trigger that binds the raw text instead of decoding it gives the Base64 form.
        return Decode(text) is { } decoded ? ReadText(decoded) : null;
    }

    private static object? ReadText(string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(Marker, out var marker) || marker.ValueKind != JsonValueKind.String)
                return null;

            switch (marker.GetString())
            {
                case JobMarker:
                    var envelope = new JobEnvelope(
                        RequiredString(root, "queue"),
                        RequiredString(root, "kind"),
                        RequiredString(root, "jobId"),
                        root.GetProperty("attempt").GetInt32(),
                        root.GetProperty("enqueuedAt").GetDateTimeOffset(),
                        root.TryGetProperty("timeToLive", out var timeToLive) && timeToLive.ValueKind == JsonValueKind.Number
                            ? TimeSpan.FromTicks(timeToLive.GetInt64()) : null,
                        root.GetProperty("job").GetRawText());
                    return envelope.Attempt < 1 || envelope.JobId.Length is 0 or > MaxJobIdLength ? null : envelope;
                case CheckMarker:
                    var check = new OutboxCheck(RequiredString(root, "table"), RequiredString(root, "partitionKey"), RequiredString(root, "rowKey"));
                    return Outbox.IsOutboxKey(check.RowKey) && IsKey(check.PartitionKey) && check.Table.Length is >= 3 and <= 63 && check.Table.All(char.IsAsciiLetterOrDigit)
                        ? check
                        : null;
                default:
                    return null;
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
        {
            return null;
        }
    }

    private static string RequiredString(JsonElement root, string name) =>
        root.GetProperty(name).GetString() ?? throw new FormatException($"{name} is null.");

    private static bool IsKey(string key) =>
        key.Length is >= 1 and <= KeyText.MaxLength && !key.Any(c => c is '/' or '\\' or '#' or '?' || char.IsControl(c));

    private static string? Decode(string text)
    {
        var bytes = new byte[text.Length];
        return Convert.TryFromBase64String(text.Trim(), bytes, out var length) ? TryDecodeUtf8(bytes.AsSpan(0, length)) : null;
    }

    private static string? TryDecodeUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string Write(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
