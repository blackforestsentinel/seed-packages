using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Where a file is on its way into or out of a record.</summary>
internal enum FileState
{
    /// <summary>Belongs to no record. Also while the upload runs, and for a direct upload until it is completed.</summary>
    Free,

    /// <summary>A write attaches it to the owner or takes it away; whether the owner has it shows its record.</summary>
    Claimed,

    /// <summary>The owner has it.</summary>
    Attached,

    /// <summary>Its blob is being deleted; nobody can use it any more.</summary>
    Deleting,

    /// <summary>Deleted, but its upload URL still works and could bring the blob back.</summary>
    Deleted,
}

/// <summary>The record a file belongs to.</summary>
internal sealed record FileOwner(string Table, string? Kind, string PartitionKey, string RowKey);

/// <summary>
/// One row of <see cref="SentinelStorageOptions.FilesTable"/>; each file has its own partition. <see cref="Since"/> is the
/// time the age of the file counts from (F-12). Attached files have none, so that the cleanup does not read them.
/// </summary>
internal sealed record FileRow
{
    public required string Name { get; init; }

    /// <summary>Null for <see cref="SentinelStorageOptions.FilesContainer"/> (F-20).</summary>
    public string? Container { get; init; }

    /// <summary>Set for a blob taken over with <see cref="IFileStore.AdoptAsync"/> (F-22).</summary>
    public FileAdoption? Adoption { get; init; }

    public FileId Id => new(Container, Name);

    public ETag ETag { get; init; }

    public required FileState State { get; init; }

    public DateTimeOffset? Since { get; init; }

    public FileOwner? Owner { get; init; }

    public DateTimeOffset? ClaimedAt { get; init; }

    /// <summary>Identifies the write that claimed the file.</summary>
    public string? Token { get; init; }

    /// <summary>Set for direct uploads.</summary>
    public FileTicket? Ticket { get; init; }

    /// <summary>The age starts at the expiry of the upload URL at the earliest.</summary>
    public FileRow WithSince(DateTimeOffset time) => this with { Since = Ticket is { } ticket && ticket.ExpiresAt > time ? ticket.ExpiresAt : time };
}

/// <summary>What <see cref="IFileStore.AdoptAsync"/> gives the reference, and whether a record that drops the file deletes the blob (F-24).</summary>
/// <remarks><paramref name="Owned"/>: a record has had the file, so dropping it is up to <paramref name="DeleteWithRecord"/>; before that the blob is only given back.</remarks>
internal sealed record FileAdoption(string ContentType, string? FileName, long Size, DateTimeOffset AdoptedAt, bool DeleteWithRecord, bool Owned = false);

/// <summary>What has to be remembered between CreateUploadAsync and CompleteUploadAsync. Size and time are set by the latter.</summary>
internal sealed record FileTicket(string ContentType, string? FileName, long? MaxBytes, DateTimeOffset ExpiresAt, long? Size = null, DateTimeOffset? UploadedAt = null);

/// <summary>Reads and writes <see cref="FileRow"/>.</summary>
internal sealed class FileRows(StorageCore core)
{
    private const string RowKey = "file";
    private const string SinceColumn = "Since";
    private const string StateColumn = "State";

    private static readonly string[] StateOnly = [StateColumn];

    private string Table => core.Options.FilesTable;

    /// <summary>Null also for names that the library cannot have given.</summary>
    public Task<FileRow?> GetAsync(FileId file, CancellationToken cancellationToken) => GetByKeyAsync(file.Key, cancellationToken);

    /// <summary>The row of a key as <see cref="FileId.Key"/> makes them, e.g. an upload id; null for any other text.</summary>
    public async Task<FileRow?> GetByKeyAsync(string key, CancellationToken cancellationToken) =>
        FilePlaces.IsKey(key) && await core.Backend.GetRowAsync(Table, key, RowKey, cancellationToken) is { } row
            ? FromRow(row)
            : null;

    /// <summary>Writes the row if it is unchanged (or new, without an ETag); null if it is not.</summary>
    public async Task<FileRow?> TryWriteAsync(FileRow row, CancellationToken cancellationToken)
    {
        var isNew = row.ETag == default;
        var operation = new RowOperation(
            isNew ? RowOperationKind.Insert : RowOperationKind.Replace, row.Id.Key, RowKey, ToColumns(row), isNew ? null : row.ETag);
        return await core.TryExecuteAsync(Table, operation, cancellationToken) is { } etag ? row with { ETag = etag } : null;
    }

    /// <summary>Deletes the row if it is unchanged; false if it is not.</summary>
    public async Task<bool> TryDeleteAsync(FileRow row, CancellationToken cancellationToken) =>
        await core.TryExecuteAsync(Table, new RowOperation(RowOperationKind.Delete, row.Id.Key, RowKey, IfMatch: row.ETag), cancellationToken) is not null;

    /// <summary>All files whose age counts from before <paramref name="limit"/>.</summary>
    public async IAsyncEnumerable<FileRow> OlderThanAsync(
        DateTimeOffset limit, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string? continuation = null;
        do
        {
            var filter = new TableFilter.Compare(SinceColumn, CompareOperator.LessThan, limit);
            var page = await core.Backend.QueryRowsAsync(Table, filter, 1000, continuation, cancellationToken);
            foreach (var row in page.Rows)
                yield return FromRow(row);
            continuation = page.Continuation;
        }
        while (continuation is not null);
    }

    /// <summary>
    /// The keys (<see cref="FileId.Key"/>) between <paramref name="first"/> and <paramref name="last"/> of files that are tracked
    /// and not being deleted (F-30). Keys keep the order of the names, so the files of one page of a listing lie in one range.
    /// </summary>
    public async Task<HashSet<string>> TrackedKeysAsync(string first, string last, CancellationToken cancellationToken)
    {
        var filter = new TableFilter.And([
            new TableFilter.Compare("PartitionKey", CompareOperator.GreaterThanOrEqual, first),
            new TableFilter.Compare("PartitionKey", CompareOperator.LessThanOrEqual, last)]);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        string? continuation = null;
        do
        {
            var page = await core.Backend.QueryColumnsAsync(Table, filter, StateOnly, 1000, continuation, cancellationToken);
            foreach (var row in page.Rows)
            {
                if (row.RowKey == RowKey && row.Columns.GetValueOrDefault(StateColumn) is string state
                    && state is not (nameof(FileState.Deleting) or nameof(FileState.Deleted)))
                    keys.Add(row.PartitionKey);
            }

            continuation = page.Continuation;
        }
        while (continuation is not null);
        return keys;
    }

    private static Dictionary<string, object> ToColumns(FileRow row)
    {
        var columns = new Dictionary<string, object> { ["Name"] = row.Name, ["State"] = row.State.ToString() };
        Set("Container", row.Container);
        Set(SinceColumn, row.Since);
        Set("ClaimedAt", row.ClaimedAt);
        Set("Token", row.Token);
        Set("OwnerTable", row.Owner?.Table);
        Set("OwnerKind", row.Owner?.Kind);
        Set("OwnerPartitionKey", row.Owner?.PartitionKey);
        Set("OwnerRowKey", row.Owner?.RowKey);
        Set("ContentType", row.Ticket?.ContentType);
        Set("FileName", row.Ticket?.FileName);
        Set("MaxBytes", row.Ticket?.MaxBytes);
        Set("ExpiresAt", row.Ticket?.ExpiresAt);
        Set("Size", row.Ticket?.Size);
        Set("UploadedAt", row.Ticket?.UploadedAt);
        Set("AdoptedContentType", row.Adoption?.ContentType);
        Set("AdoptedFileName", row.Adoption?.FileName);
        Set("AdoptedSize", row.Adoption?.Size);
        Set("AdoptedAt", row.Adoption?.AdoptedAt);
        Set("DeleteWithRecord", row.Adoption?.DeleteWithRecord);
        Set("AdoptionOwned", row.Adoption?.Owned);
        return columns;

        void Set(string column, object? value)
        {
            if (value is not null)
                columns[column] = value;
        }
    }

    private static FileRow FromRow(TableRow row)
    {
        return new FileRow
        {
            Name = Text("Name")!,
            Container = Text("Container"),
            ETag = row.ETag,
            State = Enum.Parse<FileState>(Text("State")!),
            Since = Value<DateTimeOffset>(SinceColumn),
            ClaimedAt = Value<DateTimeOffset>("ClaimedAt"),
            Token = Text("Token"),
            Owner = Text("OwnerTable") is { } table ? new FileOwner(table, Text("OwnerKind"), Text("OwnerPartitionKey")!, Text("OwnerRowKey")!) : null,
            Ticket = Value<DateTimeOffset>("ExpiresAt") is { } expiresAt
                ? new FileTicket(Text("ContentType")!, Text("FileName"), Value<long>("MaxBytes"), expiresAt, Value<long>("Size"), Value<DateTimeOffset>("UploadedAt"))
                : null,
            Adoption = Value<DateTimeOffset>("AdoptedAt") is { } adoptedAt
                ? new FileAdoption(Text("AdoptedContentType")!, Text("AdoptedFileName"), Value<long>("AdoptedSize") ?? 0, adoptedAt, Value<bool>("DeleteWithRecord") ?? true, Value<bool>("AdoptionOwned") ?? false)
                : null,
        };

        string? Text(string column) => row.Columns.GetValueOrDefault(column) as string;

        T? Value<T>(string column) where T : struct => row.Columns.GetValueOrDefault(column) is T value ? value : null;
    }
}
