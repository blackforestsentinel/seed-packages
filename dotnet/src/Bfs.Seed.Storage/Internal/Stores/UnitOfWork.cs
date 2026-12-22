using Azure;

namespace Bfs.Seed.Storage.Internal;

internal sealed class UnitOfWork(StorageCore core, string table, string partitionKey) : IUnitOfWork
{
    private readonly List<WriteRequest> requests = [];
    private readonly HashSet<string> rowKeys = new(StringComparer.Ordinal);
    private readonly List<OutboxJob> jobs = [];
    private bool isFinished;

    public IUnitOfWork Add<T>(T value) where T : class => Put(WriteKind.Add, value, null);

    public IUnitOfWork Replace<T>(T value, ETag etag) where T : class
    {
        CheckOpen();
        ArgumentNullException.ThrowIfNull(value);
        return Put(WriteKind.Replace, value, ETags.Expected(etag));
    }

    public IUnitOfWork Upsert<T>(T value) where T : class => Put(WriteKind.Upsert, value, null);

    public IUnitOfWork Enqueue<TJob>(TJob job, JobOptions? options = null) where TJob : class
    {
        CheckOpen();
        ArgumentNullException.ThrowIfNull(job);
        JobMessages.OutboxCheckDelay(core);
        var outboxJob = OutboxJob.Of(core, JobMessages.Prepare(core, typeof(TJob), job, options), Outbox.NewRowKey());
        rowKeys.Add(outboxJob.RowKey);
        jobs.Add(outboxJob);
        return this;
    }

    public IUnitOfWork EnqueueRaw(string queue, string message, JobOptions? options = null)
    {
        CheckOpen();
        var raw = JobMessages.PrepareRaw(queue, message, options);
        JobMessages.OutboxCheckDelay(core);
        var outboxJob = new OutboxJob(raw.Queue, raw.Text, raw.Delay, raw.TimeToLive, JobMessages.CheckQueue(core, raw.Queue), Outbox.NewRowKey());
        rowKeys.Add(outboxJob.RowKey);
        jobs.Add(outboxJob);
        return this;
    }

    public IUnitOfWork Delete<T>(Key key, ETag? etag = null) where T : class
    {
        CheckOpen();
        var model = ModelOf(typeof(T));
        model.Scope.Check(partitionKey, typeof(T));
        var expected = etag is { } given ? ETags.Expected(given) : null;
        return Enlist(WriteRequest.Delete(model, partitionKey, model.RowKeyOf(key), expected, missingIsFine: etag is null));
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        CheckOpen();
        isFinished = true;
        cancellationToken.ThrowIfCancellationRequested();
        if (requests.Count == 0 && jobs.Count == 0)
            return;

        var outbox = jobs.Count == 0 ? null : new Outbox(core, table, partitionKey, jobs);
        await core.Writes.CommitAsync(table, partitionKey, requests, isUnitOfWork: true, cancellationToken, outbox);
        if (outbox is not null)
            await outbox.AfterCommitAsync();
    }

    private UnitOfWork Put<T>(WriteKind kind, T value, ETag? expected) where T : class
    {
        CheckOpen();
        ArgumentNullException.ThrowIfNull(value);
        var request = WriteRequest.Put(core, ModelOf(typeof(T)), kind, value, expected);
        if (request.PartitionKey != partitionKey)
            throw new ArgumentException($"The value belongs to partition {request.PartitionKey}, the unit of work to {partitionKey}.", nameof(value));
        return Enlist(request);
    }

    private UnitOfWork Enlist(WriteRequest request)
    {
        if (!rowKeys.Add(request.RowKey))
            throw new InvalidOperationException($"The unit of work already writes {table}({partitionKey}, {request.RowKey}).");
        requests.Add(request);
        return this;
    }

    private StoreModel ModelOf(Type type)
    {
        var model = core.Require(type);
        return StoreRegistry.IsSameTable(model.Table, table)
            ? model
            : throw new InvalidOperationException($"{type.Name} is stored in {model.Table}, the unit of work writes to {table}.");
    }

    private void CheckOpen()
    {
        if (isFinished)
            throw new InvalidOperationException("The unit of work is finished; begin a new one.");
    }
}
