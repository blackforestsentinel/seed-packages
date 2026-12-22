using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;

namespace Bfs.Seed.Storage.Internal;

/// <summary>Converts between the types of the port and those of the SDK.</summary>
internal static class TableEntities
{
    private static readonly HashSet<string> SystemNames = ["odata.etag", "odata.metadata", "PartitionKey", "RowKey", "Timestamp"];

    public static TableRow ToRow(TableEntity entity) => new(
        entity.PartitionKey, entity.RowKey, entity.ETag,
        entity.Where(c => c.Value is not null && !SystemNames.Contains(c.Key)).ToDictionary(c => c.Key, c => FromSdk(c.Value)));

    /// <summary>The <c>$select</c> for these columns: the service returns the keys only if they are named too. The ETag always comes.</summary>
    public static IEnumerable<string> Select(IReadOnlyList<string> columns) =>
        new[] { "PartitionKey", "RowKey" }.Concat(columns.Where(c => !SystemNames.Contains(c))).Distinct(StringComparer.Ordinal);

    public static TableTransactionAction ToAction(RowOperation operation)
    {
        var entity = new TableEntity(operation.PartitionKey, operation.RowKey);
        foreach (var (name, value) in operation.Columns ?? new Dictionary<string, object>())
            entity[name] = value;
        return operation.Kind switch
        {
            RowOperationKind.Insert => new TableTransactionAction(TableTransactionActionType.Add, entity),
            RowOperationKind.Upsert => new TableTransactionAction(TableTransactionActionType.UpsertReplace, entity),
            RowOperationKind.Replace => new TableTransactionAction(TableTransactionActionType.UpdateReplace, entity, operation.IfMatch!.Value),
            _ => new TableTransactionAction(TableTransactionActionType.Delete, entity, operation.IfMatch!.Value),
        };
    }

    /// <summary>The service answers most of these mistakes with an error that names no operation (B-2).</summary>
    public static void CheckBatch(IReadOnlyList<RowOperation> operations)
    {
        if (operations.Count is 0 or > RowSize.MaxOperations)
            throw new ArgumentException($"A batch has 1 to {RowSize.MaxOperations} operations, not {operations.Count}.", nameof(operations));
        if (operations.Any(o => o.PartitionKey != operations[0].PartitionKey))
            throw new ArgumentException("All operations of a batch must be in one partition.", nameof(operations));
        if (operations.DistinctBy(o => o.RowKey).Count() != operations.Count)
            throw new ArgumentException("A batch names each row once.", nameof(operations));
        if (operations.Any(o => o.Kind is RowOperationKind.Replace or RowOperationKind.Delete && (o.IfMatch ?? default) == default))
            throw new ArgumentException("Replace and Delete need IfMatch.", nameof(operations));
        if (operations.SelectMany(o => o.Columns?.Values ?? []).FirstOrDefault(v => !IsSupported(v)) is { } value)
            throw new ArgumentException($"A column cannot hold {value.GetType().Name}.", nameof(operations));
    }

    /// <summary>The operation that was rejected because of the state of its row; null for every other failure.</summary>
    public static int? FindRejected(RequestFailedException exception, int count)
    {
        if (exception.Status is not (404 or 409 or 412) || exception.ErrorCode == TableErrorCode.TableNotFound || exception.ErrorCode == TableErrorCode.TableBeingDeleted)
            return null;
        return (exception as TableTransactionFailedException)?.FailedTransactionActionIndex ?? (count == 1 ? 0 : null);
    }

    private static bool IsSupported(object? value) => value is string or bool or int or long or double or Guid or DateTimeOffset or byte[];

    private static object FromSdk(object value) => value switch
    {
        BinaryData data => data.ToArray(),
        DateTime time => Utc.From(time),
        _ => value,
    };
}
