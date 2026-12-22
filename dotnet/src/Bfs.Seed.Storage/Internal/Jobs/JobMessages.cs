using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

/// <summary>A job message (J-3): self-contained, with the job as JSON as it was serialized when it was first sent.</summary>
internal sealed record JobEnvelope(string Queue, string Kind, string JobId, int Attempt, DateTimeOffset EnqueuedAt, TimeSpan? TimeToLive, string Job)
{
    /// <summary>The form of the message it was read from; null: one without envelope (J-12), or not read from a message.</summary>
    public JobWireFormat? Form { get; init; }
}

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

    /// <summary>The property of an additive message that belongs to the library (J-17).</summary>
    public const string AdditiveProperty = "$job";

    /// <summary>
    /// The largest job of an additive message. The rest holds the metadata, which take less than 1 KiB even with a job id of 100
    /// characters that JSON escapes; so the job also fits the envelope.
    /// </summary>
    private const int MaxAdditiveJobBytes = MaxRawBytes - 1024;

    private const string Marker = "$sentinel";
    private const string JobMarker = "job";
    private const string CheckMarker = "outbox-check";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <exception cref="InvalidOperationException">the type is not declared</exception>
    /// <exception cref="ArgumentOutOfRangeException">delay or time to live out of range</exception>
    /// <exception cref="ArgumentException">delay not shorter than the time to live, an invalid job id, a job too large, or one the format of its queue cannot carry</exception>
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
        var text = Write(envelope, core.Jobs.FormatOf(type.Queue), out var problem)
            ?? throw new ArgumentException($"{type.Type.Name} cannot be sent to queue {type.Queue}: {problem}", nameof(job));
        return new PreparedJob(type, envelope, text, delay, timeToLive);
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

    /// <summary>
    /// J-9, J-15, J-21: where the check message of a job or raw text goes: its queue if only dispatchers read it, else
    /// OutboxCheckQueue. An additive queue takes it itself if there is no other.
    /// </summary>
    /// <exception cref="InvalidOperationException">neither is there</exception>
    public static string CheckQueue(StorageCore core, string queue)
    {
        var format = core.Jobs.FormatOf(queue);
        var check = core.Options.OutboxCheckQueue;
        if (format == JobWireFormat.Envelope || format == JobWireFormat.Additive && check is null)
            return queue;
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

    /// <summary>
    /// J-16, J-18: the message of a job in the format of its queue; for a queue that is not declared (null), in the form it had. A
    /// job the additive form cannot carry stays in the envelope if it came in one; otherwise the result is null, and why.
    /// </summary>
    public static string? Write(JobEnvelope envelope, JobWireFormat? format, out string? problem)
    {
        problem = null;
        if ((format ?? envelope.Form) != JobWireFormat.Additive)
            return Write(envelope);
        return WriteAdditive(envelope, out problem) ?? (envelope.Form == JobWireFormat.Envelope ? Write(envelope) : null);
    }

    /// <summary>J-17: the job's JSON as it is, with the metadata as its last property; null if that is not possible, and why.</summary>
    private static string? WriteAdditive(JobEnvelope envelope, out string? problem)
    {
        var job = envelope.Job.Trim();
        problem = AdditiveProblem(envelope, job, out var isEmpty);
        if (problem is not null)
            return null;

        var metadata = Write(writer =>
        {
            writer.WriteString("queue", envelope.Queue);
            writer.WriteString("kind", envelope.Kind);
            writer.WriteString("id", envelope.JobId);
            writer.WriteNumber("attempt", envelope.Attempt);
            writer.WriteString("enqueuedAt", envelope.EnqueuedAt.ToUniversalTime());
            if (envelope.TimeToLive is { } timeToLive)
                writer.WriteNumber("timeToLive", timeToLive.Ticks);
            else
                writer.WriteNull("timeToLive");
        });
        return $"{job[..^1]}{(isEmpty ? "" : ",")}\"{AdditiveProperty}\":{metadata}}}";
    }

    private static string? AdditiveProblem(JobEnvelope envelope, string job, out bool isEmpty)
    {
        isEmpty = false;
        if (!JobRegistry.IsQueueName(envelope.Queue) || !JobRegistry.IsKind(envelope.Kind))
            return $"kind '{envelope.Kind}' in queue '{envelope.Queue}' is not one JobWireFormat.Additive can name.";
        if (Encoding.UTF8.GetByteCount(job) > MaxAdditiveJobBytes)
            return $"JobWireFormat.Additive carries at most {MaxAdditiveJobBytes} bytes of JSON.";
        try
        {
            using var document = JsonDocument.Parse(job);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return $"JobWireFormat.Additive needs a job that serializes to a JSON object, not {document.RootElement.ValueKind}.";
            if (document.RootElement.TryGetProperty(AdditiveProperty, out _))
                return $"the job has a property {AdditiveProperty}, which JobWireFormat.Additive reserves for the library.";
            isEmpty = !document.RootElement.EnumerateObject().Any();
            return null;
        }
        catch (JsonException exception)
        {
            return $"JobWireFormat.Additive needs a job that serializes to a JSON object: {exception.Message}";
        }
    }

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

    /// <summary>A <see cref="JobEnvelope"/> (enveloped or additive), an <see cref="OutboxCheck"/>, or null for a message that is not one of the library.</summary>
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
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            // First, since the envelope never has this property, but a job may have one named like the marker of the envelope.
            if (root.TryGetProperty(AdditiveProperty, out var metadata) && ReadAdditive(text, metadata) is { } additive)
                return additive;
            if (!root.TryGetProperty(Marker, out var marker) || marker.ValueKind != JsonValueKind.String)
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
                        root.GetProperty("job").GetRawText()) { Form = JobWireFormat.Envelope };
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

    /// <summary>J-17: the job of an additive message, without the metadata; null if they are not valid metadata of the library.</summary>
    private static JobEnvelope? ReadAdditive(string text, JsonElement metadata)
    {
        if (metadata.ValueKind != JsonValueKind.Object
            || StringOf(metadata, "queue") is not { } queue || !JobRegistry.IsQueueName(queue)
            || StringOf(metadata, "kind") is not { } kind || !JobRegistry.IsKind(kind)
            || StringOf(metadata, "id") is not { Length: >= 1 and <= MaxJobIdLength } jobId
            || !metadata.TryGetProperty("attempt", out var number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out var attempt) || attempt < 1
            || !metadata.TryGetProperty("enqueuedAt", out var time) || time.ValueKind != JsonValueKind.String || !time.TryGetDateTimeOffset(out var enqueuedAt))
        {
            return null;
        }

        TimeSpan? timeToLive = null;
        if (metadata.TryGetProperty("timeToLive", out var living) && living.ValueKind != JsonValueKind.Null)
        {
            if (living.ValueKind != JsonValueKind.Number || !living.TryGetInt64(out var ticks) || ticks <= 0)
                return null;
            timeToLive = TimeSpan.FromTicks(ticks);
        }

        return WithoutMetadata(text) is { } job
            ? new JobEnvelope(queue, kind, jobId, attempt, enqueuedAt, timeToLive, job) { Form = JobWireFormat.Additive }
            : null;
    }

    private static string? StringOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// The JSON object without its property <see cref="AdditiveProperty"/>, wherever it stands, and otherwise byte for byte; null if
    /// it has that property twice.
    /// </summary>
    private static string? WithoutMetadata(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var reader = new Utf8JsonReader(bytes);
        reader.Read();
        int from = -1, to = -1, previousEnd = -1;
        var isFirst = false;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var start = (int)reader.TokenStartIndex;
            if (isFirst && previousEnd == to)
                to = start; // The first property goes together with the comma behind it.
            var isMetadata = reader.ValueTextEquals(AdditiveProperty);
            reader.Read();
            reader.Skip();
            var end = (int)reader.BytesConsumed;
            if (isMetadata)
            {
                if (from >= 0)
                    return null;
                isFirst = previousEnd < 0;
                (from, to) = (isFirst ? start : previousEnd, end);
            }

            previousEnd = end;
        }

        return Encoding.UTF8.GetString([.. bytes.AsSpan(0, from), .. bytes.AsSpan(to)]);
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
