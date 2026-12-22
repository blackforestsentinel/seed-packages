using Azure;

namespace Bfs.Seed.Storage;

/// <summary>
/// The narrow port to the storage account. Everything the library does goes through it, so tests can
/// replace it. Registered by <see cref="SentinelStorageExtensions.AddSentinelStorage"/> as
/// <see cref="AzureStorageBackend"/> unless one is registered already. See SPEC section B.
/// </summary>
public interface IStorageBackend
{
    /// <summary>Reads one row; null when it does not exist.</summary>
    Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads rows in ascending ordinal (PartitionKey, RowKey) order. May return fewer rows than
    /// <paramref name="maxRows"/>, even none, together with a continuation: only a null continuation is the end.
    /// </summary>
    /// <param name="table">Table name.</param>
    /// <param name="filter">Null reads every row.</param>
    /// <param name="maxRows">1 to 1000.</param>
    /// <param name="continuation">From the previous <see cref="RowPage"/> of the same query, or null.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetRowAsync"/> for a caller that needs only some columns: the row may come without the columns that
    /// <paramref name="columns"/> does not name. Keys and ETag always come; a named column the row does not have is absent.
    /// The default returns the whole row, which is always correct. See SPEC B-9.
    /// </summary>
    /// <param name="table">Table name.</param>
    /// <param name="partitionKey">PartitionKey.</param>
    /// <param name="rowKey">RowKey.</param>
    /// <param name="columns">Names of the columns needed; empty: keys and ETag are enough.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
        GetRowAsync(table, partitionKey, rowKey, cancellationToken);

    /// <summary>
    /// <see cref="QueryRowsAsync"/> for a caller that needs only some columns: the same rows, order, pages and continuations, but
    /// the rows may come without the columns that <paramref name="columns"/> does not name. Keys and ETags always come; the filter
    /// sees every column. A continuation belongs to the query with the same columns. The default returns whole rows, which is
    /// always correct. See SPEC B-9.
    /// </summary>
    /// <param name="table">Table name.</param>
    /// <param name="filter">Null reads every row.</param>
    /// <param name="columns">Names of the columns needed; empty: keys and ETags are enough.</param>
    /// <param name="maxRows">1 to 1000.</param>
    /// <param name="continuation">From the previous <see cref="RowPage"/> of the same query, or null.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken);

    /// <summary>
    /// Executes 1 to 100 operations on one partition atomically: all or none. Returns one ETag per
    /// operation, in order (default for deletes).
    /// </summary>
    /// <exception cref="RowOperationException">an operation was rejected; nothing was written</exception>
    Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default);

    /// <summary>Writes a blob, replacing an existing one.</summary>
    Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default);

    /// <summary>Reads a blob; null when it does not exist.</summary>
    Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default);

    /// <summary>Deletes a blob; false when it did not exist.</summary>
    Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// For <see cref="IStorageHealth"/>: completes if the table exists and can be read, and with <paramref name="write"/> also
    /// written to. Creates no table and changes no row. Throws what the service answers otherwise: a
    /// <see cref="RequestFailedException"/> with status 404 if the table does not exist, 401 or 403 if the identity may not.
    /// See SPEC H-3.
    /// </summary>
    /// <exception cref="NotSupportedException">this backend cannot check (the default)</exception>
    Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot probe tables.");

    /// <summary><see cref="ProbeTableAsync"/> for the blob container of <see cref="WriteBlobAsync"/>: creates no container and changes no blob.</summary>
    /// <exception cref="NotSupportedException">this backend cannot check (the default)</exception>
    Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException($"{GetType().Name} cannot probe containers.");
}

/// <summary>One row. Column values are string, bool, int, long, double, Guid, DateTimeOffset (UTC) or byte[]; a null is an absent column.</summary>
public sealed record TableRow(string PartitionKey, string RowKey, ETag ETag, IReadOnlyDictionary<string, object> Columns);

/// <summary>One page of rows.</summary>
public sealed record RowPage(IReadOnlyList<TableRow> Rows, string? Continuation);

/// <summary>What a <see cref="RowOperation"/> does.</summary>
public enum RowOperationKind
{
    /// <summary>Creates the row; 409 when it exists.</summary>
    Insert,

    /// <summary>Replaces all columns; 404 when missing, 412 when IfMatch is stale.</summary>
    Replace,

    /// <summary>Creates the row or replaces all its columns, unconditionally.</summary>
    Upsert,

    /// <summary>Deletes the row; 404 when missing, 412 when IfMatch is stale.</summary>
    Delete,
}

/// <summary>One write. IfMatch is required for Replace and Delete (<see cref="ETag.All"/>: unconditional) and null otherwise.</summary>
public sealed record RowOperation(RowOperationKind Kind, string PartitionKey, string RowKey, IReadOnlyDictionary<string, object>? Columns = null, ETag? IfMatch = null);

/// <summary>An operation in <see cref="IStorageBackend.ExecuteAsync"/> was rejected; nothing was written.</summary>
public sealed class RowOperationException(int status, int failedIndex, Exception? innerException = null)
    : Exception($"Operation {failedIndex} was rejected with status {status}.", innerException)
{
    /// <summary>404 missing, 409 exists, 412 changed.</summary>
    public int Status { get; } = status;

    /// <summary>Zero-based index of the rejected operation.</summary>
    public int FailedIndex { get; } = failedIndex;
}

/// <summary>Server-side filter. A comparison with a column the row does not have is false, for every operator.</summary>
public abstract record TableFilter
{
    private TableFilter()
    {
    }

    /// <summary>Compares a column (or PartitionKey/RowKey) with a value of the same type; strings compare ordinally.</summary>
    public sealed record Compare(string Column, CompareOperator Operator, object Value) : TableFilter;

    /// <summary>All filters must match.</summary>
    public sealed record And(IReadOnlyList<TableFilter> Filters) : TableFilter;

    /// <summary>At least one filter must match.</summary>
    public sealed record Or(IReadOnlyList<TableFilter> Filters) : TableFilter;
}

/// <summary>Comparison operators of Table Storage.</summary>
public enum CompareOperator
{
    /// <summary>eq</summary>
    Equal,

    /// <summary>ne</summary>
    NotEqual,

    /// <summary>gt</summary>
    GreaterThan,

    /// <summary>ge</summary>
    GreaterThanOrEqual,

    /// <summary>lt</summary>
    LessThan,

    /// <summary>le</summary>
    LessThanOrEqual,
}
