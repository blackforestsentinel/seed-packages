namespace Bfs.Seed.Storage.Internal;

/// <summary>One write within an attempt to commit, with everything it has put in place outside the batch.</summary>
internal sealed class RecordWrite(WriteRequest request)
{
    public WriteRequest Request => request;

    public StoreModel Model => request.Model;

    /// <summary>The record before the write; null if there is none or it was not read.</summary>
    public LoadedRecord? Current { get; set; }

    /// <summary>The write does not depend on the state of the record and was sent without reading it.</summary>
    public bool IsBlind { get; set; }

    /// <summary>A delete of a record that does not exist.</summary>
    public bool IsNoOp { get; set; }

    public RecordDraft? Draft { get; set; }

    public DateTimeOffset? AddedAt { get; set; }

    /// <summary>Identifies the creation of the record in its row of N-7; null without such rows.</summary>
    public string? Creation { get; set; }

    /// <summary>The row, as it is now, comes from the creation this write stands for.</summary>
    public bool IsSameCreation(TableRow row) => RecordMapper.AddedAt(row) == AddedAt && RecordMapper.Creation(row) == Creation;

    public bool Creates => request.Kind is WriteKind.Add || request.Kind is WriteKind.Upsert && Current is null && !IsBlind;

    /// <summary>N-13: the creation time comes from a property and this write changes it, so the record moves in NewestFirst.</summary>
    public bool Moves => Model.AddedAtProperty is not null && Current is not null && request.Kind != WriteKind.Delete && AddedAt != Current.AddedAt;

    public List<UniqueClaim> NewClaims { get; } = [];

    public List<UniqueClaim> OldClaims { get; } = [];

    public List<FileClaim> FileClaims { get; } = [];

    public FileOwner FileOwner { get; } = new(request.Model.Table, request.Model.Kind, request.PartitionKey, request.RowKey);

    public IReadOnlySet<FileId> OldFiles { get; set; } = new HashSet<FileId>();

    public IReadOnlySet<FileId> NewFiles { get; set; } = new HashSet<FileId>();

    /// <summary>The row of N-7 may exist.</summary>
    public bool IsListed { get; set; }

    public bool BlobsWritten { get; set; }

    /// <summary>E-1: the expiry the record gets; null: never.</summary>
    public DateTimeOffset? Expires { get; set; }

    /// <summary>E-4: when this write listed the record by its expiry; null if it did not have to.</summary>
    public DateTimeOffset? ExpiryListedAt { get; set; }

    /// <summary>Something outside the batch has to be finished or undone.</summary>
    public bool HasTraces => NewClaims.Count > 0 || FileClaims.Count > 0 || IsListed || BlobsWritten || GlobalRows.Count > 0;

    public object? OldValue(IndexModel index) => Current?.IndexedValue(Model, index);

    public object? NewValue(IndexModel index) =>
        index.IsNewest ? AddedAt : request.Values is { } values ? index.ValueOf(property => values[property.Ordinal]) : null;

    public IEnumerable<object?> OldValues(IndexModel index) => Current?.IndexedValues(Model, index) ?? [];

    public IEnumerable<object?> NewValues(IndexModel index) =>
        index.IsNewest ? [AddedAt] : request.Values is { } values ? index.ValuesOf(property => values[property.Ordinal]) : [];

    /// <summary>The rows of non-unique indexes of scope Global this write has read or written (I-26).</summary>
    public List<GlobalIndexRow> GlobalRows { get; } = [];
}
