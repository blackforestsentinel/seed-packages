using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Converts between rows and the value arrays of <see cref="StoreModel"/>.</summary>
internal sealed class RecordMapper(IStorageBackend backend, SentinelStorageOptions options)
{
    public const string OverflowColumn = "_overflow";
    public const string NullColumn = "_null";
    public const string AddedAtColumn = "_added";

    /// <summary>Tells apart records that were created with the same key at the same tick (N-7).</summary>
    public const string CreationColumn = "_creation";

    private static readonly string[] LibraryColumns = [OverflowColumn, NullColumn, AddedAtColumn, CreationColumn, ExpiryModel.Column];

    private readonly JsonSerializerOptions json = options.JsonOptions is { } given ? StrictJson.For(given) : DefaultJson.Columns;

    public static DateTimeOffset? AddedAt(TableRow row) =>
        row.Columns.TryGetValue(AddedAtColumn, out var value) && value is DateTimeOffset time ? time : null;

    public static string? Creation(TableRow row) => row.Columns.GetValueOrDefault(CreationColumn) as string;

    /// <summary>The columns of a record without its creation time. Throws <see cref="ArgumentException"/> for values that cannot be stored.</summary>
    public Dictionary<string, object> ToColumns(StoreModel model, object?[] values)
    {
        var columns = new Dictionary<string, object>(values.Length + 2);
        List<string>? nulls = null;
        foreach (var property in model.Properties)
        {
            if (values[property.Ordinal] is { } value)
                columns[property.Column] = property.Codec.ToColumn(value, property.Name, json);
            else if (model.DefaultOf(property) is not null)
                (nulls ??= []).Add(property.Column);
        }

        if (nulls is not null)
            columns[NullColumn] = string.Join(',', nulls);
        return columns;
    }

    /// <summary>
    /// A copy of a value of the property, made as storing and reading it makes one, so that nobody shares what can be changed
    /// (Q-26). The value itself if it cannot be stored.
    /// </summary>
    public object CopyOf(PropertyModel property, object value)
    {
        try
        {
            return property.Codec.FromColumn(property.Codec.ToColumn(value, property.Name, json), property.Name, json) ?? value;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or NotSupportedException or InvalidOperationException or FormatException)
        {
            return value;
        }
    }

    /// <summary>The columns of a row that belong to no property (W-4).</summary>
    public static IReadOnlyDictionary<string, object> ForeignColumns(StoreModel model, TableRow row) =>
        row.Columns.Where(c => !LibraryColumns.Contains(c.Key) && model.Properties.All(p => p.Column != c.Key)).ToDictionary();

    /// <summary>
    /// Reads the values of a row, with those in blobs. A concurrent write deletes the blobs of the row it replaces; then the
    /// record is read again. Null if it is gone.
    /// </summary>
    /// <param name="model">The store.</param>
    /// <param name="row">The row as read.</param>
    /// <param name="only">The properties needed; null: all.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<LoadedRecord?> LoadAsync(StoreModel model, TableRow row, Func<PropertyModel, bool>? only, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (await TryLoadAsync(model, row, only, cancellationToken) is { } values)
                return new LoadedRecord(row, values);

            var current = await backend.GetRowAsync(model.Table, row.PartitionKey, row.RowKey, cancellationToken);
            if (current is null)
                return null;
            if (current.ETag == row.ETag)
                throw new UnreadableRecordException($"{model.Table}({row.PartitionKey}, {row.RowKey}) refers to a blob in {options.OverflowContainer} that does not exist.");
            row = current;
        }
    }

    public async Task<LoadedRecord?> GetAsync(StoreModel model, string partitionKey, string rowKey, CancellationToken cancellationToken) =>
        await backend.GetRowAsync(model.Table, partitionKey, rowKey, cancellationToken) is { } row
            ? await LoadAsync(model, row, null, cancellationToken)
            : null;

    /// <summary>Reads only what <paramref name="selection"/> names (Q-27); null: the whole record.</summary>
    public async Task<LoadedRecord?> GetAsync(StoreModel model, string partitionKey, string rowKey, RowSelection? selection, CancellationToken cancellationToken)
    {
        if (selection is null)
            return await GetAsync(model, partitionKey, rowKey, cancellationToken);
        return await backend.GetColumnsAsync(model.Table, partitionKey, rowKey, selection.Columns, cancellationToken) is { } row
            ? await LoadAsync(model, row, selection.Includes, cancellationToken)
            : null;
    }

    /// <summary>
    /// The columns to ask for when only these properties are needed: theirs, and those that tell what the row is, whatever is
    /// selected: nulls, long values, creation and expiry (M-5, M-6, N-1, E-2). Keys and ETag always come (B-9).
    /// </summary>
    public static IReadOnlyList<string> ColumnsOf(StoreModel model, IEnumerable<PropertyModel> properties)
    {
        IEnumerable<PropertyModel?> expiry = [model.Expiry?.At, model.Expiry?.From];
        return [.. LibraryColumns.Concat(properties.Concat(expiry.OfType<PropertyModel>()).Select(p => p.Column)).Distinct(StringComparer.Ordinal)];
    }

    private async Task<object?[]?> TryLoadAsync(StoreModel model, TableRow row, Func<PropertyModel, bool>? only, CancellationToken cancellationToken)
    {
        var values = new object?[model.Properties.Count];
        Array.Fill(values, StoreModel.Missing);
        var nulls = row.Columns.TryGetValue(NullColumn, out var list) && list is string text ? text.Split(',') : [];
        var notes = OverflowNote.Parse(row);

        foreach (var property in model.Properties)
        {
            if (only is not null && !only(property))
                continue;
            if (row.Columns.TryGetValue(property.Column, out var column))
            {
                values[property.Ordinal] = property.Codec.FromColumn(column, property.Name, json);
            }
            else if (notes.FirstOrDefault(n => n.Column == property.Column) is { } note)
            {
                if (await backend.ReadBlobAsync(options.OverflowContainer, note.Blob, cancellationToken) is not { } content)
                    return null;
                values[property.Ordinal] = property.Codec.FromColumn(note.Read(content), property.Name, json);
            }
            else if (nulls.Contains(property.Column))
            {
                values[property.Ordinal] = null;
            }
            else if (property.IsKey)
            {
                values[property.Ordinal] = FromKey(model, row, property) ?? StoreModel.Missing;
            }
        }

        return values;
    }

    /// <summary>The value of a key or partition property as the keys of the row give it (M-8); null if they do not.</summary>
    public static object? FromKey(StoreModel model, TableRow row, PropertyModel property) =>
        FromKey(model.KeyLayout, row.RowKey, property) ?? FromKey(model.PartitionLayout, row.PartitionKey, property);

    private static object? FromKey(KeyLayout layout, string key, PropertyModel property)
    {
        for (var i = 0; i < layout.Parts.Count; i++)
        {
            if (layout.Parts[i] == property)
                return layout.Decode(key)?[i];
        }

        return null;
    }
}

/// <summary>The part of a record that a query with Select reads (Q-27): the properties to restore and the columns to ask for.</summary>
internal sealed record RowSelection(IReadOnlySet<PropertyModel> Properties, IReadOnlyList<string> Columns)
{
    public static RowSelection Of(StoreModel model, IReadOnlySet<PropertyModel> properties) => new(properties, RecordMapper.ColumnsOf(model, properties));

    public bool Includes(PropertyModel property) => Properties.Contains(property);
}

/// <summary>A row that other code wrote or damaged.</summary>
internal sealed class UnreadableRecordException(string message, Exception? innerException = null) : InvalidOperationException(message, innerException);

/// <summary>A row and its values. The row is the one the values come from, which can be newer than the one first read.</summary>
internal sealed record LoadedRecord(TableRow Row, object?[] Values)
{
    public DateTimeOffset? AddedAt => RecordMapper.AddedAt(Row);

    /// <summary>The value the index holds for this record.</summary>
    public object? IndexedValue(StoreModel model, IndexModel index) =>
        index.IsNewest ? AddedAt : index.ValueOf(property => model.ValueOf(Values, property));

    /// <summary>All values the index holds for this record; several for an index over elements.</summary>
    public IEnumerable<object?> IndexedValues(StoreModel model, IndexModel index) =>
        index.IsNewest ? [AddedAt] : index.ValuesOf(property => model.ValueOf(Values, property));
}
