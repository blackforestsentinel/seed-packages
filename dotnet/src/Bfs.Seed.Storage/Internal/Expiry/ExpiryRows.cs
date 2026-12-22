using System.Security.Cryptography;
using System.Text;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The rows that list records by expiry (E-4), in the partition "~x(Kind)" of the table of the records. Their RowKeys start with
/// the instant, so everything due is one range. A write lists a record before it commits it; only purging removes rows (E-5),
/// so every record with an expiry is listed at least until it has gone or expires later. Stores that purge by scan have none (E-10).
/// </summary>
internal static class ExpiryRows
{
    public const string ListedAt = LibraryKeys.ClaimedAt;

    public static string RowKey(DateTimeOffset expires, string partitionKey, string rowKey) =>
        expires.UtcTicks.ToString("D19", System.Globalization.CultureInfo.InvariantCulture) + "," + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(partitionKey + "\n" + rowKey)), 0, 16);

    public static RowOperation Upsert(StoreModel model, string partitionKey, string rowKey, DateTimeOffset expires, DateTimeOffset now) =>
        new(RowOperationKind.Upsert, model.ExpiryPartition, RowKey(expires, partitionKey, rowKey), new Dictionary<string, object>
        {
            [LibraryKeys.OwnerPartitionKey] = partitionKey,
            [LibraryKeys.OwnerRowKey] = rowKey,
            [ExpiryModel.Column] = expires,
            [ListedAt] = now,
        });

    /// <summary>The rows due at <paramref name="now"/>.</summary>
    public static TableFilter Due(StoreModel model, DateTimeOffset now) => new TableFilter.And(
    [
        new TableFilter.Compare("PartitionKey", CompareOperator.Equal, model.ExpiryPartition),
        new TableFilter.Compare("RowKey", CompareOperator.LessThan, (now.UtcTicks + 1).ToString("D19", System.Globalization.CultureInfo.InvariantCulture)),
    ]);

    /// <summary>
    /// Deletes a record that has expired, as a delete through the write pipeline does: with its index rows, claims, rows of N-7, long
    /// values and files. Only if it still has <paramref name="version"/>; false if it has changed or is gone. The handler of the type
    /// runs first, for that version (E-9); if it throws, nothing is deleted. The caller holds no lock on the partition.
    /// </summary>
    public static async Task<bool> PurgeAsync(StorageCore core, RecordId record, ETag version, CancellationToken cancellationToken)
    {
        // Outside the try: a conflict in the code of the handler is a failure, not a record that has changed.
        if (core.Registry.ExpiryHandlerOf(record.Model.Type) is { } handler && !await RunHandlerAsync(core, handler, record, version, cancellationToken))
            return false;

        try
        {
            return (await core.Writes.CommitAsync(WriteRequest.Purge(record, version), cancellationToken)).Existed;
        }
        catch (ConcurrencyException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads the whole record, behind a large unit of work that is about to change it (U-18), and gives it to the handler. False
    /// if it is gone, has changed, or has not expired: then there is nothing to purge and the handler has not run.
    /// </summary>
    private static async Task<bool> RunHandlerAsync(StorageCore core, ExpiryHandler handler, RecordId id, ETag version, CancellationToken cancellationToken)
    {
        var (model, partitionKey, rowKey) = id;
        var record = await core.Units.ReadAsync(
            model.Table, partitionKey, () => core.Mapper.GetAsync(model, partitionKey, rowKey, cancellationToken), cancellationToken);
        if (record is null || record.Row.ETag != version || model.IsLive(record.Row, core.Now))
            return false;
        await core.ExpiryHandlers.RunAsync(handler, id, model.Create(record.Values), cancellationToken);
        return true;
    }
}

/// <summary>A write found an expired record in its way (E-3); the pipeline purges it and tries again.</summary>
internal sealed class ExpiredRecordException(RecordId record, ETag version)
    : Exception($"{record.Model.Table}({record.PartitionKey}, {record.RowKey}) has expired.")
{
    public RecordId Record { get; } = record;

    public ETag Version { get; } = version;
}
