using System.Security.Cryptography;
using System.Text;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The rows that list records by expiry (E-4), in the partition "~x(Kind)" of the table of the records. Their RowKeys start with
/// the instant, so everything due is one range. A write lists a record before it commits it; only purging removes rows (E-5),
/// so every record with an expiry is listed at least until it has gone or expires later.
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
    /// values and files. Only if it still has <paramref name="version"/>; false if it has changed or is gone.
    /// </summary>
    public static async Task<bool> PurgeAsync(StorageCore core, RecordId record, ETag version, CancellationToken cancellationToken)
    {
        try
        {
            return (await core.Writes.CommitAsync(WriteRequest.Purge(record, version), cancellationToken)).Existed;
        }
        catch (ConcurrencyException)
        {
            return false;
        }
    }
}

/// <summary>A write found an expired record in its way (E-3); the pipeline purges it and tries again.</summary>
internal sealed class ExpiredRecordException(RecordId record, ETag version)
    : Exception($"{record.Model.Table}({record.PartitionKey}, {record.RowKey}) has expired.")
{
    public RecordId Record { get; } = record;

    public ETag Version { get; } = version;
}
