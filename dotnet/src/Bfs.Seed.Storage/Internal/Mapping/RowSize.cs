using System.Buffers;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Estimates sizes as B-3 counts them, with some room below the limits of Table Storage.</summary>
internal static class RowSize
{
    public const int MaxTextLength = 32_768;
    public const int MaxBytesLength = 65_536;
    public const long MaxRow = 1_000_000;
    public const long MaxBatch = 4_000_000;
    public const int MaxOperations = 100;

    /// <summary>For the part of a batch around the content of one operation.</summary>
    private const int OperationOverhead = 500;

    private static readonly SearchValues<char> PlainJsonCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789 -_.,:;/()=");

    public static long OfRow(string partitionKey, string rowKey, IReadOnlyDictionary<string, object> columns) =>
        2L * (partitionKey.Length + rowKey.Length) + columns.Sum(c => 2L * c.Key.Length + OfValue(c.Value));

    public static long OfOperation(RowOperation operation) =>
        OperationOverhead + Json(operation.PartitionKey) + Json(operation.RowKey)
        + (operation.Columns?.Sum(c => Json(c.Key) + JsonOfValue(c.Value)) ?? 0);

    public static long OfValue(object value) => value switch
    {
        string text => 2L * text.Length,
        byte[] bytes => Base64(bytes),
        _ => 16,
    };

    public static long JsonOfValue(object value) => value switch
    {
        string text => Json(text),
        byte[] bytes => Base64(bytes),
        _ => 16,
    };

    private static long Json(string text)
    {
        long size = 2L * text.Length;
        var rest = text.AsSpan();
        while (rest.IndexOfAnyExcept(PlainJsonCharacters) is >= 0 and var index)
        {
            size += 4;
            rest = rest[(index + 1)..];
        }

        return size;
    }

    private static long Base64(byte[] bytes) => (bytes.Length + 2L) / 3 * 4;
}
