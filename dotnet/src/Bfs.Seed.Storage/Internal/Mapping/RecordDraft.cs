using System.Runtime.InteropServices;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The row of a record before it is written. Decides which values go to blobs (M-6, U-3).</summary>
internal sealed class RecordDraft
{
    /// <summary>Moving a smaller value gains nothing, because the row has to name the blob.</summary>
    private const int SmallestOverflow = 200;

    /// <summary>What a note holds besides the name of its column: two separators, the name of the blob and its format.</summary>
    private const int NoteSuffixLength = 35;

    private readonly StoreModel model;
    private readonly Dictionary<string, object> columns;
    private readonly List<OverflowNote> notes = [];

    /// <param name="model">The store.</param>
    /// <param name="partitionKey">PartitionKey.</param>
    /// <param name="rowKey">RowKey.</param>
    /// <param name="columns">The complete columns; the draft takes them over.</param>
    public RecordDraft(StoreModel model, string partitionKey, string rowKey, Dictionary<string, object> columns)
    {
        this.model = model;
        this.columns = columns;
        PartitionKey = partitionKey;
        RowKey = rowKey;

        foreach (var property in model.Properties.Where(p => p.Codec.CanOverflow))
        {
            if (!columns.TryGetValue(property.Column, out var value))
                continue;
            if (property.IsKey)
            {
                // Such a text cannot be sent, but the key holds it too (M-8).
                if (!IsWellFormed((string)value))
                    columns.Remove(property.Column);
            }
            else if (value is string text ? text.Length > RowSize.MaxTextLength || !IsWellFormed(text) : ((byte[])value).Length > RowSize.MaxBytesLength)
            {
                Overflow(property.Column);
            }
        }

        while (RowSize.OfRow(partitionKey, rowKey, columns) > RowSize.MaxRow && Largest(RowSize.OfValue) is { } largest)
            Overflow(largest.Column);
    }

    public string PartitionKey { get; }

    public string RowKey { get; }

    public IReadOnlyDictionary<string, object> Columns => columns;

    public List<OverflowBlob> Blobs { get; } = [];

    public void SetCreation(DateTimeOffset? addedAt, string? creation, DateTimeOffset? expires = null)
    {
        Set(RecordMapper.AddedAtColumn, addedAt);
        Set(RecordMapper.CreationColumn, creation);
        Set(ExpiryModel.Column, expires);

        void Set(string column, object? value)
        {
            if (value is null)
                columns.Remove(column);
            else
                columns[column] = value;
        }
    }

    /// <summary>The values that can still be moved, each with the room it takes in a batch (U-3). Keys stay: the row is found by them.</summary>
    public IEnumerable<(string Column, long Size)> MovableInBatch()
    {
        foreach (var property in model.Properties.Where(p => p.Codec.CanOverflow && !p.IsKey))
        {
            if (columns.TryGetValue(property.Column, out var value))
                yield return (property.Column, RowSize.JsonOfValue(value));
        }
    }

    /// <summary>
    /// By how much a batch shrinks if the value moves to a blob, as B-3 counts: the column goes, the note that names the blob
    /// comes. Not positive if moving gains nothing or the notes would no longer fit into their column.
    /// </summary>
    public long GainInBatch(string column)
    {
        var noted = notes.Count == 0 ? 0 : ((string)columns[RecordMapper.OverflowColumn]).Length + 1;
        var note = column.Length + NoteSuffixLength;
        if (noted + note > RowSize.MaxTextLength)
            return 0;

        // The first note brings the column of the notes, every later one a separator.
        var cost = RowSize.JsonOfValue(new string('x', note)) + RowSize.JsonOfValue(notes.Count == 0 ? RecordMapper.OverflowColumn : ";");
        return RowSize.JsonOfValue(column) + RowSize.JsonOfValue(columns[column]) - cost;
    }

    public void Overflow(string column)
    {
        var value = columns[column];
        var name = Guid.NewGuid().ToString("N");
        var (format, content) = value switch
        {
            byte[] bytes => (OverflowFormat.Bytes, new BinaryData(bytes)),
            string text when IsWellFormed(text) => (OverflowFormat.Text, new BinaryData(Encoding.UTF8.GetBytes(text))),
            // UTF-8 has no form for half a surrogate pair.
            _ => (OverflowFormat.RawText, new BinaryData(MemoryMarshal.AsBytes(((string)value).AsSpan()).ToArray())),
        };
        columns.Remove(column);
        notes.Add(new OverflowNote(column, name, format));
        Blobs.Add(new OverflowBlob(name, content));
        columns[RecordMapper.OverflowColumn] = OverflowNote.Format(notes);
    }

    private (string Column, long Size)? Largest(Func<object, long> size)
    {
        (string Column, long Size)? largest = null;
        foreach (var property in model.Properties.Where(p => p.Codec.CanOverflow && !p.IsKey))
        {
            if (columns.TryGetValue(property.Column, out var value) && size(value) is var bytes && bytes > SmallestOverflow && bytes > (largest?.Size ?? 0))
                largest = (property.Column, bytes);
        }

        return largest;
    }

    public static bool IsWellFormed(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
                continue;
            if (!char.IsHighSurrogate(text[i]) || i + 1 == text.Length || !char.IsLowSurrogate(text[i + 1]))
                return false;
            i++;
        }

        return true;
    }
}

internal sealed record OverflowBlob(string Name, BinaryData Content);

internal enum OverflowFormat
{
    Text,
    RawText,
    Bytes,
}

/// <summary>Which column is in which blob. A row lists its notes in one column, so a filter can find rows with any.</summary>
internal sealed record OverflowNote(string Column, string Blob, OverflowFormat Kind)
{
    public static string Format(IEnumerable<OverflowNote> notes) =>
        string.Join(';', notes.Select(n => $"{n.Column}:{n.Blob}:{n.Kind switch { OverflowFormat.Text => 't', OverflowFormat.RawText => 'r', _ => 'b' }}"));

    public static IReadOnlyList<OverflowNote> Parse(TableRow row)
    {
        if (!row.Columns.TryGetValue(RecordMapper.OverflowColumn, out var value) || value is not string text || text.Length == 0)
            return [];
        return [.. text.Split(';').Select(note => note.Split(':')).Select(parts => new OverflowNote(
            parts[0], parts[1], parts[2] switch { "t" => OverflowFormat.Text, "r" => OverflowFormat.RawText, _ => OverflowFormat.Bytes }))];
    }

    public object Read(BinaryData content) => Kind switch
    {
        OverflowFormat.Text => Encoding.UTF8.GetString(content.ToMemory().Span),
        OverflowFormat.RawText => MemoryMarshal.Cast<byte, char>(content.ToMemory().Span).ToString(),
        _ => content.ToArray(),
    };
}
