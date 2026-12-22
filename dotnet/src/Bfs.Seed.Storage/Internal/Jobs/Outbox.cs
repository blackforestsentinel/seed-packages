using System.Text;
using Azure;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// A message of a unit of work: a row of the batch (J-8) and the message it stands for, a job or a raw text (J-15).
/// <paramref name="CheckQueue"/> gets the check message of J-9; a dispatcher must read it.
/// </summary>
internal sealed record OutboxJob(string Queue, string Text, TimeSpan? Delay, TimeSpan? TimeToLive, string CheckQueue, string RowKey)
{
    public static OutboxJob Of(StorageCore core, PreparedJob job, string rowKey) =>
        new(job.Type.Queue, job.Text, job.Delay, job.TimeToLive, JobMessages.CheckQueue(core, job.Type.Queue), rowKey);
}

/// <summary>
/// The outbox of J-8 and J-9. Its rows lie in the partition of the unit of work with RowKeys behind "~o", outside the keys of
/// records, index rows ("~(") and their layouts, so neither queries nor <c>ReindexAsync</c> see them. The order makes every
/// committed job be sent: check messages first, then the batch, then the jobs, then the rows are deleted. A check message
/// finds the row only if the batch committed.
/// </summary>
internal sealed class Outbox(StorageCore core, string table, string partitionKey, IReadOnlyList<OutboxJob> jobs)
{
    public const string Prefix = "~o";
    public const string Queue = "Queue";
    public const string Message = "Message";
    public const string Delay = "Delay";
    public const string TimeToLive = "TimeToLive";

    private bool checksSent;

    public IReadOnlyList<RowOperation> Operations { get; } = [.. jobs.Select(j => Insert(partitionKey, j))];

    public static string NewRowKey() => Prefix + Guid.NewGuid().ToString("N");

    public static bool IsOutboxKey(string rowKey) =>
        rowKey.Length == Prefix.Length + 32 && rowKey.StartsWith(Prefix, StringComparison.Ordinal) && !rowKey.AsSpan(Prefix.Length).ContainsAnyExcept("0123456789abcdef");

    /// <summary>True for the row of a job, by its key and the columns a check message needs to send it.</summary>
    public static bool IsJob(string rowKey, IReadOnlyDictionary<string, object>? columns) =>
        IsOutboxKey(rowKey) && columns is not null && columns.ContainsKey(Queue) && columns.ContainsKey(Message);

    /// <summary>Right before the batch, once for all attempts. A failure passes through and nothing is committed (J-9).</summary>
    public async Task BeforeBatchAsync(CancellationToken cancellationToken)
    {
        if (checksSent)
            return;
        var delay = JobMessages.OutboxCheckDelay(core);
        foreach (var job in jobs)
            await core.Queues.SendAsync(job.CheckQueue, JobMessages.Write(new OutboxCheck(table, partitionKey, job.RowKey)), delay, null, cancellationToken);
        checksSent = true;
    }

    /// <summary>After the commit: send and delete; a failure leaves the row to the check message and does not fail the commit.</summary>
    public async Task AfterCommitAsync()
    {
        foreach (var job in jobs)
        {
            try
            {
                await core.Queues.SendAsync(job.Queue, job.Text, job.Delay, job.TimeToLive, CancellationToken.None);
            }
            catch (Exception)
            {
                continue;
            }

            await Quietly.RunAsync(() => core.Backend.ExecuteAsync(
                table, [new RowOperation(RowOperationKind.Delete, partitionKey, job.RowKey, IfMatch: ETag.All)], CancellationToken.None));
        }
    }

    /// <summary>
    /// J-9 when a check message arrives: sends the job if its row still exists, then deletes the row. Send and delete failures
    /// pass through so that the check is delivered again.
    /// </summary>
    public static async Task CheckAsync(StorageCore core, OutboxCheck check, CancellationToken cancellationToken)
    {
        // U-18: the row may still lie in the journal of a committed large unit of work.
        var row = await core.Units.ReadAsync(
            check.Table, check.PartitionKey, () => core.Backend.GetRowAsync(check.Table, check.PartitionKey, check.RowKey, cancellationToken), cancellationToken);
        if (row is null || row.Columns.GetValueOrDefault(Queue) is not string queue || row.Columns.GetValueOrDefault(Message) is not byte[] message)
            return;

        await core.Queues.SendAsync(queue, Encoding.UTF8.GetString(message), Ticks(row, Delay), Ticks(row, TimeToLive), cancellationToken);
        try
        {
            await core.Backend.ExecuteAsync(
                check.Table, [new RowOperation(RowOperationKind.Delete, check.PartitionKey, check.RowKey, IfMatch: row.ETag)], cancellationToken);
        }
        catch (RowOperationException)
        {
            // Deleted meanwhile, by the commit or another delivery of the check.
        }
    }

    private static RowOperation Insert(string partitionKey, OutboxJob job)
    {
        var columns = new Dictionary<string, object>
        {
            [Queue] = job.Queue,
            [Message] = Encoding.UTF8.GetBytes(job.Text),
        };
        if (job.Delay is { } delay)
            columns[Delay] = delay.Ticks;
        if (job.TimeToLive is { } timeToLive)
            columns[TimeToLive] = timeToLive.Ticks;
        return new RowOperation(RowOperationKind.Insert, partitionKey, job.RowKey, columns);
    }

    private static TimeSpan? Ticks(TableRow row, string column) => row.Columns.GetValueOrDefault(column) is long ticks ? TimeSpan.FromTicks(ticks) : null;
}
