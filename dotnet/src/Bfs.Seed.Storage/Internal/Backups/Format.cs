using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Names of the objects of a repository (BACKUP-DESIGN section 6).</summary>
internal static class Layout
{
    public const int FormatVersion = 1;

    /// <summary>
    /// Of a manifest whose listings name append blobs (BK-68). A library that does not know the kind would restore them as
    /// block blobs; the higher number makes it refuse.
    /// </summary>
    public const int FormatWithAppendBlobs = 2;
    public const string RepositoryFile = "repository.json";
    public const string Locks = "locks/";
    public const string Snapshots = "snapshots/";
    public const string Segments = "segments/";
    public const string Blobs = "blobs/";
    public const string ManifestFile = "/manifest.json";

    public static string Manifest(string snapshotId) => $"{Snapshots}{snapshotId}{ManifestFile}";

    public static string Segment(string id) => $"{Segments}{id[..2]}/{id}.ndjson.gz";

    /// <summary>One object per version of a blob (BK-16).</summary>
    public static string Blob(string container, string name, ETag etag)
    {
        var id = Hex(SHA256.HashData(Encoding.UTF8.GetBytes($"{container}\n{name}\n{etag}")));
        return $"{Blobs}{container}/{id[..2]}/{id}";
    }

    public static string Folder(string objectName) => objectName[..(objectName.LastIndexOf('/') + 1)];

    public static string Hex(byte[] hash) => Convert.ToHexStringLower(hash);

    /// <summary>Ids order by time: yyyyMMddTHHmmssZ and eight hex digits.</summary>
    public static string NewSnapshotId(DateTimeOffset capturedAt) =>
        $"{capturedAt.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..8]}".ToLowerInvariant();

    public static bool IsSnapshotId(string? id) =>
        id is { Length: 25 } && id[16] == '-' && !id.AsSpan().ContainsAnyExcept("0123456789abcdeftz-");
}

/// <summary>A snapshot (BK-18). Its presence in the repository, complete, is the commit.</summary>
internal sealed record Manifest
{
    public int Format { get; init; } = Layout.FormatVersion;

    public string Library { get; init; } = "";

    public string SnapshotId { get; init; } = "";

    public string SourceId { get; init; } = "";

    public DateTimeOffset CapturedAt { get; init; }

    public DateTimeOffset WindowStart { get; init; }

    public DateTimeOffset WindowEnd { get; init; }

    public SnapshotConsistency Consistency { get; init; }

    public int Passes { get; init; }

    public bool Quiesced { get; init; }

    public string? Label { get; init; }

    public List<ManifestTable> Tables { get; init; } = [];

    public List<ManifestContainer> Containers { get; init; } = [];

    /// <summary>Ids of the migrations that had completed (BK-36).</summary>
    public List<string> CompletedMigrations { get; init; } = [];

    /// <summary>A digest of the declaration of every store, by table and kind (BK-38).</summary>
    public Dictionary<string, string> Stores { get; init; } = [];

    public List<string> Warnings { get; init; } = [];

    public SnapshotInfo ToInfo() => new(
        SnapshotId, CapturedAt, Consistency, Passes, Quiesced, Tables.Sum(t => t.Rows), Containers.Sum(c => c.Blobs), Containers.Sum(c => c.Bytes), Label,
        [
            .. Tables.Select(t => new SnapshotItem(t.Name, false, t.Role, t.IsVolatile, t.IsMissing, t.Rows, t.Segments.Sum(s => s.Size)) { StorageName = t.StorageName ?? t.Name }),
            .. Containers.Select(c => new SnapshotItem(c.Name, true, c.Role, false, c.IsMissing, c.Blobs, c.Bytes) { StorageName = c.StorageName ?? c.Name }),
        ],
        Warnings);
}

/// <param name="Name">The declared name (BK-59).</param>
/// <param name="Role">What the library uses it for.</param>
/// <param name="IsVolatile">Captured once (BK-4).</param>
/// <param name="IsMissing">It did not exist.</param>
/// <param name="Rows">Its rows.</param>
/// <param name="Segments">Where they are.</param>
/// <param name="StorageName">Its name in the storage account at the capture (BK-58); null in manifests from before: then it is <paramref name="Name"/>.</param>
internal sealed record ManifestTable(string Name, string Role, bool IsVolatile, bool IsMissing, long Rows, List<ManifestSegment> Segments, string? StorageName = null);

/// <summary>Its segments list the blobs, keyed by name. Names as for <see cref="ManifestTable"/>.</summary>
internal sealed record ManifestContainer(string Name, string Role, bool IsMissing, long Blobs, long Bytes, List<ManifestSegment> Segments, string? StorageName = null);

/// <param name="Id">SHA-256 of the uncompressed text.</param>
/// <param name="Rows">Lines.</param>
/// <param name="Size">Bytes of the object as stored.</param>
/// <param name="FirstP">PartitionKey of the first row, or the first blob name.</param>
/// <param name="FirstR">RowKey of the first row.</param>
internal sealed record ManifestSegment(string Id, int Rows, long Size, string FirstP, string FirstR);

/// <summary>Binds a repository to one source (BK-20).</summary>
internal sealed record RepositoryInfo(int Format, string RepositoryId, string SourceId, DateTimeOffset CreatedAt);

internal enum ManifestState
{
    Valid,

    /// <summary>Cut off or never completed: not a snapshot.</summary>
    Incomplete,

    /// <summary>Complete once, but its content no longer matches its digest.</summary>
    Damaged,
}

/// <summary>
/// Reads and writes manifests. The file is one JSON object: the manifest and the SHA-256 of its text. A store without
/// atomic writes can leave a part of the file behind; a part is not valid JSON and so can be told from damage.
/// </summary>
internal static class ManifestFile
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static byte[] Write(Manifest manifest)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(manifest, Json);
        using var stream = new MemoryStream();
        stream.Write("{\"manifest\":"u8);
        stream.Write(body);
        stream.Write(Encoding.ASCII.GetBytes($",\"sha256\":\"{Layout.Hex(SHA256.HashData(body))}\"}}"));
        return stream.ToArray();
    }

    public static (ManifestState State, Manifest? Manifest) Read(byte[] content)
    {
        try
        {
            using var document = JsonDocument.Parse(content);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("manifest", out var body)
                || !document.RootElement.TryGetProperty("sha256", out var digest) || digest.ValueKind != JsonValueKind.String)
                return (ManifestState.Incomplete, null);
            if (Layout.Hex(SHA256.HashData(Encoding.UTF8.GetBytes(body.GetRawText()))) != digest.GetString())
                return (ManifestState.Damaged, null);
            return body.Deserialize<Manifest>(Json) is { } manifest ? (ManifestState.Valid, manifest) : (ManifestState.Damaged, null);
        }
        catch (JsonException)
        {
            return (ManifestState.Incomplete, null);
        }
    }
}

/// <summary>A finished segment: its text compressed, and what the manifest says about it.</summary>
internal sealed record SegmentData(ManifestSegment Segment, byte[] Content);

/// <summary>
/// Cuts a sorted sequence of lines into segments (BK-15). A new segment starts before every line whose key hash is a
/// multiple of the average size, so boundaries depend only on the keys present: a line added or removed changes the
/// segment it falls in, not the ones after it.
/// </summary>
internal sealed class SegmentWriter(int averageRows, Func<SegmentData, CancellationToken, Task<long>> store)
{
    private const int MaxTextBytes = 64 * 1024 * 1024;
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly MemoryStream text = new();
    private readonly int average = Math.Max(1, averageRows);
    private int rows;
    private string firstP = "";
    private string firstR = "";

    public List<ManifestSegment> Segments { get; } = [];

    public long Rows { get; private set; }

    public async Task AddAsync(string keyP, string keyR, Action<Utf8JsonWriter> write, CancellationToken cancellationToken)
    {
        if (rows > 0 && (Hash(keyP, keyR) % (ulong)average == 0 || text.Length >= MaxTextBytes))
            await CutAsync(cancellationToken);
        if (rows == 0)
            (firstP, firstR) = (keyP, keyR);
        using (var writer = new Utf8JsonWriter(text, WriterOptions))
            write(writer);
        text.WriteByte((byte)'\n');
        rows++;
        Rows++;
    }

    public async Task CompleteAsync(CancellationToken cancellationToken)
    {
        if (rows > 0)
            await CutAsync(cancellationToken);
    }

    private async Task CutAsync(CancellationToken cancellationToken)
    {
        var id = Layout.Hex(SHA256.HashData(text.GetBuffer().AsSpan(0, (int)text.Length)));
        using var packed = new MemoryStream();
        await using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(text.GetBuffer(), 0, (int)text.Length);
        var content = packed.ToArray();
        var segment = new ManifestSegment(id, rows, content.Length, firstP, firstR);
        var stored = await store(new SegmentData(segment, content), cancellationToken);
        Segments.Add(segment with { Size = stored });
        text.SetLength(0);
        rows = 0;
    }

    /// <summary>FNV-1a over the characters of both keys: stable across processes and versions.</summary>
    private static ulong Hash(string keyP, string keyR)
    {
        var hash = 14695981039346656037UL;
        foreach (var c in keyP)
            hash = (hash ^ c) * 1099511628211UL;
        hash = (hash ^ '\n') * 1099511628211UL;
        foreach (var c in keyR)
            hash = (hash ^ c) * 1099511628211UL;

        // The low bits of FNV are weak; mix them.
        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        return hash;
    }
}

/// <summary>The lines of segments: rows with every column type intact, and blob entries.</summary>
internal static class SegmentCodec
{
    private const string AppendMark = "append";

    /// <summary>The lines of a stored segment; throws <see cref="InvalidDataException"/> when the content is not what its name promises.</summary>
    public static List<string> ReadLines(byte[] content, string id)
    {
        using var unpacked = new MemoryStream();
        using (var gzip = new GZipStream(new MemoryStream(content), CompressionMode.Decompress))
            gzip.CopyTo(unpacked);
        if (Layout.Hex(SHA256.HashData(unpacked.GetBuffer().AsSpan(0, (int)unpacked.Length))) != id)
            throw new InvalidDataException($"Segment {id} does not have the content its name promises.");
        var lines = Encoding.UTF8.GetString(unpacked.GetBuffer(), 0, (int)unpacked.Length).Split('\n');
        return [.. lines.Take(lines.Length - 1)];
    }

    public static void WriteRow(Utf8JsonWriter writer, TableRow row, string table)
    {
        writer.WriteStartObject();
        writer.WriteString("p", WellFormed(row.PartitionKey, table, row));
        writer.WriteString("r", WellFormed(row.RowKey, table, row));
        writer.WriteString("e", row.ETag.ToString());
        writer.WriteStartObject("c");
        foreach (var (name, value) in row.Columns.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            writer.WritePropertyName(WellFormed(name, table, row));
            switch (value)
            {
                case string text:
                    writer.WriteStringValue(WellFormed(text, table, row));
                    break;
                case bool flag:
                    writer.WriteBooleanValue(flag);
                    break;
                case int number:
                    Tagged(writer, "i", number.ToString(CultureInfo.InvariantCulture));
                    break;
                case long number:
                    Tagged(writer, "l", number.ToString(CultureInfo.InvariantCulture));
                    break;
                case double number:
                    Tagged(writer, "d", number.ToString("R", CultureInfo.InvariantCulture));
                    break;
                case Guid guid:
                    Tagged(writer, "g", guid.ToString("D"));
                    break;
                case DateTimeOffset time:
                    Tagged(writer, "t", time.UtcTicks.ToString(CultureInfo.InvariantCulture));
                    break;
                case byte[] bytes:
                    Tagged(writer, "b", Convert.ToBase64String(bytes));
                    break;
                default:
                    throw new InvalidOperationException(
                        $"{table}({row.PartitionKey}, {row.RowKey}): column {name} holds a {value?.GetType().Name ?? "null"}, which a backup cannot store.");
            }
        }

        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    public static TableRow ReadRow(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var columns = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var column in root.GetProperty("c").EnumerateObject())
        {
            columns[column.Name] = column.Value.ValueKind switch
            {
                JsonValueKind.String => column.Value.GetString()!,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => Untagged(column.Value.EnumerateObject().First()),
            };
        }

        return new TableRow(root.GetProperty("p").GetString()!, root.GetProperty("r").GetString()!, new ETag(root.GetProperty("e").GetString()!), columns);
    }

    public static void WriteBlob(Utf8JsonWriter writer, BlobEntry entry, string objectName)
    {
        writer.WriteStartObject();
        writer.WriteString("n", entry.Name);
        writer.WriteString("e", entry.ETag.ToString());
        writer.WriteNumber("s", entry.Size);
        writer.WriteString("o", objectName);

        // Block blobs without a mark, so that listings are the same as those of older versions.
        if (entry.Kind == BlobKind.Append)
            writer.WriteString("k", AppendMark);
        Optional("ct", entry.ContentType);
        Optional("ce", entry.ContentEncoding);
        Optional("cd", entry.ContentDisposition);
        Optional("cc", entry.CacheControl);
        if (entry.Metadata is { Count: > 0 } metadata)
        {
            writer.WriteStartObject("m");
            foreach (var (name, value) in metadata.OrderBy(m => m.Key, StringComparer.Ordinal))
                writer.WriteString(name, value);
            writer.WriteEndObject();
        }

        writer.WriteEndObject();

        void Optional(string name, string? value)
        {
            if (value is not null)
                writer.WriteString(name, value);
        }
    }

    public static (BlobEntry Entry, string ObjectName) ReadBlob(string line)
    {
        using var document = JsonDocument.Parse(line);
        var root = document.RootElement;
        var metadata = root.TryGetProperty("m", out var m) ? m.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!) : null;
        var entry = new BlobEntry(
            root.GetProperty("n").GetString()!, new ETag(root.GetProperty("e").GetString()!), root.GetProperty("s").GetInt64(), Text("ct"), Text("ce"), Text("cd"),
            Text("cc"), metadata)
        {
            Kind = Text("k") switch
            {
                null => BlobKind.Block,
                AppendMark => BlobKind.Append,
                var other => throw new InvalidDataException($"Unknown kind of blob '{other}' in a segment."),
            },
        };
        return (entry, root.GetProperty("o").GetString()!);

        string? Text(string name) => root.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    /// <summary>The columns of a row as one text, for comparing rows whatever their ETags.</summary>
    public static string Describe(TableRow row)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteRow(writer, row with { ETag = default }, "");
        return Encoding.UTF8.GetString(stream.GetBuffer(), 0, (int)stream.Length);
    }

    private static void Tagged(Utf8JsonWriter writer, string tag, string value)
    {
        writer.WriteStartObject();
        writer.WriteString(tag, value);
        writer.WriteEndObject();
    }

    private static object Untagged(JsonProperty tagged)
    {
        var text = tagged.Value.GetString()!;
        return tagged.Name switch
        {
            "i" => int.Parse(text, CultureInfo.InvariantCulture),
            "l" => long.Parse(text, CultureInfo.InvariantCulture),
            "d" => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
            "g" => Guid.ParseExact(text, "D"),
            "t" => new DateTimeOffset(long.Parse(text, CultureInfo.InvariantCulture), TimeSpan.Zero),
            "b" => Convert.FromBase64String(text),
            _ => throw new InvalidDataException($"Unknown column type '{tagged.Name}' in a segment."),
        };
    }

    /// <summary>JSON has no form for half a surrogate pair; writing one would silently change the value (BK-15).</summary>
    private static string WellFormed(string text, string table, TableRow row) => RecordDraft.IsWellFormed(text)
        ? text
        : throw new InvalidOperationException($"{table}({row.PartitionKey.Length} characters, {row.RowKey.Length} characters): a key, column name or text is not valid UTF-16, which a backup cannot store.");
}
