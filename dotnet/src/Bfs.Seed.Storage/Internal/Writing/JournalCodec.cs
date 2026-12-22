using System.Text.Json;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The blob of a large unit of work (U-11): its row operations, batch by batch, as JSON. An operation is a row key and, unless
/// it deletes, the columns with their types: s string, b bool, i int, l long, d double, g Guid, t DateTimeOffset (UTC ticks),
/// x byte[]. All operations are unconditional.
/// </summary>
internal static class JournalCodec
{
    public static BinaryData Write(IReadOnlyList<List<RowOperation>> chunks)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var chunk in chunks)
            {
                writer.WriteStartArray();
                foreach (var operation in chunk)
                {
                    writer.WriteStartObject();
                    writer.WriteString("r", operation.RowKey);
                    if (operation.Columns is { } columns)
                    {
                        writer.WriteStartObject("c");
                        foreach (var (name, value) in columns)
                        {
                            writer.WriteStartArray(name);
                            WriteValue(writer, value);
                            writer.WriteEndArray();
                        }

                        writer.WriteEndObject();
                    }

                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
            }

            writer.WriteEndArray();
        }

        return new BinaryData(stream.ToArray());
    }

    public static IReadOnlyList<List<RowOperation>> Read(string partitionKey, BinaryData content)
    {
        using var document = JsonDocument.Parse(content.ToMemory());
        var chunks = new List<List<RowOperation>>();
        foreach (var chunk in document.RootElement.EnumerateArray())
        {
            var operations = new List<RowOperation>();
            foreach (var operation in chunk.EnumerateArray())
            {
                var rowKey = operation.GetProperty("r").GetString()!;
                if (!operation.TryGetProperty("c", out var columns))
                {
                    operations.Add(new RowOperation(RowOperationKind.Delete, partitionKey, rowKey, IfMatch: ETag.All));
                    continue;
                }

                var values = new Dictionary<string, object>();
                foreach (var column in columns.EnumerateObject())
                    values[column.Name] = ReadValue(column.Value[0].GetString()!, column.Value[1]);
                operations.Add(new RowOperation(RowOperationKind.Upsert, partitionKey, rowKey, values));
            }

            chunks.Add(operations);
        }

        return chunks;
    }

    private static void WriteValue(Utf8JsonWriter writer, object value)
    {
        switch (value)
        {
            case string text:
                writer.WriteStringValue("s");
                writer.WriteStringValue(text);
                break;
            case bool flag:
                writer.WriteStringValue("b");
                writer.WriteBooleanValue(flag);
                break;
            case int number:
                writer.WriteStringValue("i");
                writer.WriteNumberValue(number);
                break;
            case long number:
                writer.WriteStringValue("l");
                writer.WriteNumberValue(number);
                break;
            case double number:
                writer.WriteStringValue("d");
                writer.WriteNumberValue(number);
                break;
            case Guid guid:
                writer.WriteStringValue("g");
                writer.WriteStringValue(guid);
                break;
            case DateTimeOffset time:
                writer.WriteStringValue("t");
                writer.WriteNumberValue(time.UtcTicks);
                break;
            case byte[] bytes:
                writer.WriteStringValue("x");
                writer.WriteBase64StringValue(bytes);
                break;
            default:
                throw new InvalidOperationException($"A column of type {value.GetType().Name} cannot be written to a journal.");
        }
    }

    private static object ReadValue(string type, JsonElement value) => type switch
    {
        "s" => value.GetString()!,
        "b" => value.GetBoolean(),
        "i" => value.GetInt32(),
        "l" => value.GetInt64(),
        "d" => value.GetDouble(),
        "g" => value.GetGuid(),
        "t" => new DateTimeOffset(value.GetInt64(), TimeSpan.Zero),
        "x" => value.GetBytesFromBase64(),
        _ => throw new InvalidOperationException($"The journal holds a column of the unknown type '{type}'."),
    };
}
