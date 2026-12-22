using Azure;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.Testing;

/// <summary>How query pages are cut (SPEC B-4: pages may be short or empty although a continuation follows).</summary>
/// <param name="MaxPageSize">Pages have at most this many rows, whatever maxRows asks for; 1 to 1,000.</param>
/// <param name="EmptyPages">Every second page is empty, the first and the last included.</param>
public sealed record InMemoryPaging(int MaxPageSize = 1000, bool EmptyPages = false)
{
    /// <summary>Full pages, as Azure returns them mostly.</summary>
    public static InMemoryPaging Full { get; } = new();

    /// <summary>Pages of 3 rows and empty pages in between: finds code that takes a short page for the end.</summary>
    public static InMemoryPaging ShortAndEmpty { get; } = new(3, true);
}

/// <summary>
/// One storage account in memory: tables, blobs for long values, files with signed links, and queues, with the
/// semantics and limits of Azure Storage that the library relies on (ETags, 404/409/412, short pages and continuations,
/// the limits of SPEC B-3 and J-1), and a clock the test controls. Several <see cref="Connect">connections</see> share
/// the data like several instances of an app; each has its own log and faults. Not for production: everything is lost
/// with the object.
/// </summary>
public sealed class InMemoryStorage : IDisposable
{
    /// <summary>Where <see cref="Clock"/> starts unless another clock is given: 2026-01-01 00:00 UTC.</summary>
    public static readonly DateTimeOffset DefaultStart = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly TableData tables = new();
    private readonly FileData files;
    private readonly QueueData queues;

    /// <summary>Creates an empty account.</summary>
    /// <param name="clock">The clock of the account and of the apps on it; default: a fake clock at <see cref="DefaultStart"/> that moves only when told.</param>
    /// <param name="paging">How query pages are cut; default <see cref="InMemoryPaging.Full"/>.</param>
    public InMemoryStorage(FakeTimeProvider? clock = null, InMemoryPaging? paging = null)
    {
        Clock = clock ?? new FakeTimeProvider(DefaultStart);
        Paging = paging ?? InMemoryPaging.Full;
        ArgumentOutOfRangeException.ThrowIfLessThan(Paging.MaxPageSize, 1, nameof(paging));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(Paging.MaxPageSize, 1000, nameof(paging));
        queues = new QueueData(Clock);
        files = new FileData(Clock);
    }

    /// <summary>The clock: queue delays, link expiry and, through <see cref="SentinelStorageTestingExtensions.AddSentinelStorageInMemory"/>, the TimeProvider of the library.</summary>
    public FakeTimeProvider Clock { get; }

    /// <summary>How query pages are cut.</summary>
    public InMemoryPaging Paging { get; }

    /// <summary>Names of the tables that have rows.</summary>
    public IReadOnlyList<string> TableNames => tables.TableNames;

    /// <summary>The blobs written through <see cref="IStorageBackend"/> (long values of SPEC M-6), as container/name.</summary>
    public IReadOnlyList<string> BlobNames => tables.BlobNames;

    /// <summary>Names of the queues that hold messages.</summary>
    public IReadOnlyList<string> QueueNames => queues.QueueNames;

    /// <summary>A new connection: the ports of one app instance, with a log and faults of its own.</summary>
    public InMemoryConnection Connect() => new(this, new StorageFaults());

    /// <summary>All rows of a table in key order, records and the library's own rows alike.</summary>
    public IReadOnlyList<TableRow> Rows(string table) => tables.Rows(table);

    /// <summary>Names of the files in a container.</summary>
    public IReadOnlyList<string> FileNames(string container) => files.Names(container);

    /// <summary>The messages of a queue, visible or not, in the order they will be received.</summary>
    public IReadOnlyList<InMemoryQueueMessage> Messages(string queue) => queues.Messages(queue);

    /// <summary>Receives the next visible message and hides it for <paramref name="visibilityTimeout"/>, as a queue trigger does; null when none is visible.</summary>
    public InMemoryQueueMessage? Receive(string queue, TimeSpan visibilityTimeout) => queues.Receive(queue, visibilityTimeout);

    /// <summary>Deletes a message; false when it is gone.</summary>
    public bool DeleteMessage(string queue, string id) => queues.Delete(queue, id);

    /// <summary>Makes a received message visible again after <paramref name="delay"/>, as a failed trigger does.</summary>
    public void ReleaseMessage(string queue, string id, TimeSpan delay) => queues.Release(queue, id, delay);

    /// <summary>When the next message of the queue becomes visible: now if one is; null when the queue is empty.</summary>
    public DateTimeOffset? NextVisible(string queue) => queues.NextVisible(queue);

    /// <summary>Removes all messages of a queue.</summary>
    public void ClearQueue(string queue) => queues.Clear(queue);

    /// <summary>A GET on a signed read link, as a browser does it, at the time of <see cref="Clock"/>.</summary>
    public LinkResponse GetLink(Uri link)
    {
        ArgumentNullException.ThrowIfNull(link);
        return files.Get(link, Clock.GetUtcNow());
    }

    /// <summary>A PUT on a signed upload link with the headers of an <see cref="UploadTicket"/>, as a client does it.</summary>
    public Task<LinkResponse> PutLinkAsync(Uri link, IReadOnlyDictionary<string, string> headers, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(link);
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(content);
        return files.PutAsync(link, headers, content, Clock.GetUtcNow());
    }

    /// <summary>Deletes the temporary files that hold large file contents.</summary>
    public void Dispose() => files.Dispose();

    internal TableData Tables => tables;

    internal FileData Files => files;

    internal QueueData Queues => queues;
}

/// <summary>The ports of one app instance on an <see cref="InMemoryStorage"/>, and its log and faults.</summary>
public sealed class InMemoryConnection
{
    internal InMemoryConnection(InMemoryStorage storage, StorageFaults faults)
    {
        Storage = storage;
        Faults = faults;
        Tables = new InMemoryTableBackend(storage, faults);
        Files = new InMemoryFileBackend(storage, faults);
        Queues = new InMemoryQueueBackend(storage, faults);
    }

    /// <summary>The account.</summary>
    public InMemoryStorage Storage { get; }

    /// <summary>The log and faults of this connection.</summary>
    public StorageFaults Faults { get; }

    /// <summary>Tables and blobs for long values.</summary>
    public IStorageBackend Tables { get; }

    /// <summary>Files.</summary>
    public IFileBackend Files { get; }

    /// <summary>Queues.</summary>
    public IQueueBackend Queues { get; }
}

/// <summary><see cref="IStorageBackend"/> on an <see cref="InMemoryStorage"/>; usually taken from <see cref="InMemoryConnection"/>. Calls go through <paramref name="faults"/>.</summary>
/// <param name="storage">The account.</param>
/// <param name="faults">Log and faults of the connection.</param>
public sealed class InMemoryTableBackend(InMemoryStorage storage, StorageFaults faults) : IStorageBackend
{
    /// <inheritdoc />
    public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
        GetAsync(table, partitionKey, rowKey, null, cancellationToken);

    /// <inheritdoc />
    public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
        QueryAsync(table, filter, null, maxRows, continuation, cancellationToken);

    /// <summary>Returns the row with the named columns only, as the service does for <c>$select</c> (SPEC T-8).</summary>
    /// <inheritdoc />
    public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return GetAsync(table, partitionKey, rowKey, [.. columns], cancellationToken);
    }

    /// <summary>Returns the rows with the named columns only, as the service does for <c>$select</c> (SPEC T-8).</summary>
    /// <inheritdoc />
    public Task<RowPage> QueryColumnsAsync(
        string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(columns);
        return QueryAsync(table, filter, [.. columns], maxRows, continuation, cancellationToken);
    }

    private Task<TableRow?> GetAsync(string table, string partitionKey, string rowKey, string[]? columns, CancellationToken cancellationToken)
    {
        var call = new StorageCall(StorageCallKind.GetRow, table) { PartitionKey = partitionKey, Name = rowKey, Columns = columns };
        return Run(call, () =>
        {
            var row = storage.Tables.Get(table, partitionKey, rowKey);
            call.RowsReturned = row is null ? 0 : 1;
            return row is null ? null : Only(row, columns);
        }, cancellationToken);
    }

    private Task<RowPage> QueryAsync(string table, TableFilter? filter, string[]? columns, int maxRows, string? continuation, CancellationToken cancellationToken)
    {
        var call = new StorageCall(StorageCallKind.QueryRows, table) { Filter = filter, Columns = columns };
        return Run(call, () =>
        {
            var page = storage.Tables.Query(table, filter, maxRows, continuation, storage.Paging);
            call.RowsReturned = page.Rows.Count;
            return columns is null ? page : page with { Rows = [.. page.Rows.Select(row => Only(row, columns))] };
        }, cancellationToken);
    }

    private static TableRow Only(TableRow row, string[]? columns) =>
        columns is null ? row : row with { Columns = row.Columns.Where(c => columns.Contains(c.Key, StringComparer.Ordinal)).ToDictionary() };

    /// <inheritdoc />
    public Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operations);

        // Copied at once: later changes of the caller to its list or arrays have no effect.
        RowOperation[] copy = [.. operations.Select(o => o with { Columns = o.Columns is null ? null : TableData.CopyColumns(o.Columns) })];
        var call = new StorageCall(StorageCallKind.Execute, table) { PartitionKey = copy.FirstOrDefault()?.PartitionKey ?? "", Operations = copy };
        return Run(call, () => storage.Tables.Execute(table, copy), cancellationToken);
    }

    /// <inheritdoc />
    public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.WriteBlob, container) { Name = name }, () =>
        {
            storage.Tables.WriteBlob(container, name, content);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.ReadBlob, container) { Name = name }, () => storage.Tables.ReadBlob(container, name), cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.DeleteBlob, container) { Name = name }, () => storage.Tables.DeleteBlob(container, name), cancellationToken);

    /// <summary>The account has every table: the probe succeeds unless a fault of the connection says otherwise (SPEC T-9).</summary>
    public Task ProbeTableAsync(string table, bool write, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.Probe, table) { Resource = StorageResourceKind.Table, Writes = write }, () => true, cancellationToken);

    /// <summary>The account has every container: the probe succeeds unless a fault of the connection says otherwise (SPEC T-9).</summary>
    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.Probe, container) { Resource = StorageResourceKind.Container, Writes = write }, () => true, cancellationToken);

    private Task<TResult> Run<TResult>(StorageCall call, Func<TResult> body, CancellationToken cancellationToken) =>
        faults.RunAsync(call, () => Task.FromResult(body()), cancellationToken);
}

/// <summary><see cref="IFileBackend"/> on an <see cref="InMemoryStorage"/>; usually taken from <see cref="InMemoryConnection"/>. Calls go through <paramref name="faults"/>.</summary>
/// <param name="storage">The account.</param>
/// <param name="faults">Log and faults of the connection.</param>
public sealed class InMemoryFileBackend(InMemoryStorage storage, StorageFaults faults) : IFileBackend
{
    /// <summary>Size of the parts read from the source of an upload.</summary>
    private const int PartSize = 1024 * 1024;

    /// <inheritdoc />
    public Task<long> UploadAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var call = new StorageCall(StorageCallKind.UploadFile, container) { Name = name };
        return faults.RunAsync(call, async () =>
        {
            TableData.ValidateBlob(container, name);
            if (string.IsNullOrWhiteSpace(contentType))
                throw TableData.Rejected("an upload without a content type");
            if (storage.Files.Exists(container, name))
                throw new IOException($"{container}/{name} exists.");

            var file = await ReceiveAsync(content, contentType, cancellationToken);
            var length = file.Length;
            if (!storage.Files.TryAdd(container, name, file))
            {
                file.Dispose();
                throw new IOException($"{container}/{name} exists.");
            }

            return length;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<long> ReplaceAsync(string container, string name, Stream content, string contentType, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        return faults.RunAsync(new StorageCall(StorageCallKind.ReplaceFile, container) { Name = name }, async () =>
        {
            TableData.ValidateBlob(container, name);
            if (string.IsNullOrWhiteSpace(contentType))
                throw TableData.Rejected("an upload without a content type");
            var file = await ReceiveAsync(content, contentType, cancellationToken);
            var length = file.Length;
            storage.Files.Put(container, name, file);
            return length;
        }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<BlobPart?> ReadPartAsync(string container, string name, long offset, int count, ETag? version, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.ReadFilePart, container) { Name = name }, () =>
        {
            if (offset < 0 || count <= 0)
                throw TableData.Rejected($"a read of {count} bytes at {offset}");
            return storage.Files.ReadPart(container, name, offset, count, version);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Uri> CreateFileUrlAsync(string container, string name, DateTimeOffset expiresAt, DateTimeOffset? windowStart, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.FileUrl, container) { Name = name }, () => storage.Files.Link("r", container, name, expiresAt), cancellationToken);

    /// <inheritdoc />
    public Task<long?> GetSizeAsync(string container, string name, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.FileSize, container) { Name = name }, () => storage.Files.Size(container, name), cancellationToken);

    /// <inheritdoc />
    public Task<BinaryData?> ReadRangeAsync(string container, string name, long offset, int count, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.ReadFile, container) { Name = name }, () =>
        {
            if (offset < 0 || count <= 0)
                throw TableData.Rejected($"a read of {count} bytes at {offset}");
            var part = storage.Files.Read(container, name, offset, count);
            return part is null ? null : new BinaryData(part);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<bool> DeleteAsync(string container, string name, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.DeleteFile, container) { Name = name }, () => storage.Files.Delete(container, name), cancellationToken);

    /// <inheritdoc />
    public Task<Uri> CreateReadUrlAsync(string container, string name, DateTimeOffset expiresAt, string contentType, string? contentDisposition, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.ReadUrl, container) { Name = name }, () =>
        {
            // Both become response headers.
            if ((contentType ?? "").Concat(contentDisposition ?? "").Any(c => c is < ' ' or > '~'))
                throw TableData.Rejected($"a response header with line breaks, control or non-ASCII characters: {contentType} / {contentDisposition}");
            return storage.Files.Link("r", container, name, expiresAt, contentType, contentDisposition);
        }, cancellationToken);

    /// <inheritdoc />
    public Task<Uri> CreateUploadUrlAsync(string container, string name, DateTimeOffset expiresAt, CancellationToken cancellationToken = default) =>
        Run(new StorageCall(StorageCallKind.UploadUrl, container) { Name = name }, () => storage.Files.Link("c", container, name, expiresAt), cancellationToken);

    /// <inheritdoc />
    public Task<ListedBlobPage> ListAsync(string container, string prefix, int maxBlobs, string? continuation, CancellationToken cancellationToken = default) =>
        faults.RunAsync(new StorageCall(StorageCallKind.ListFiles, container) { Name = prefix }, () =>
        {
            // A prefix is the start of a blob name; "" lists everything.
            TableData.ValidateBlob(container, prefix is { Length: 0 } ? "-" : prefix);
            return Task.FromResult(storage.Files.List(container, prefix, maxBlobs, continuation, storage.Paging));
        }, cancellationToken);

    /// <summary>The account has every container: the probe succeeds unless a fault of the connection says otherwise (SPEC T-9).</summary>
    public Task ProbeContainerAsync(string container, bool write, CancellationToken cancellationToken = default) =>
        faults.RunAsync(new StorageCall(StorageCallKind.Probe, container) { Resource = StorageResourceKind.Container, Writes = write }, () => Task.FromResult(true), cancellationToken);

    private static async Task<StoredFile> ReceiveAsync(Stream content, string contentType, CancellationToken cancellationToken)
    {
        var file = new StoredFile(contentType);
        try
        {
            var buffer = new byte[PartSize];
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await file.AppendAsync(buffer.AsMemory(0, read));
            }

            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    private Task<TResult> Run<TResult>(StorageCall call, Func<TResult> body, CancellationToken cancellationToken)
    {
        TableData.ValidateBlob(call.Target, call.Name!);
        return faults.RunAsync(call, () => Task.FromResult(body()), cancellationToken);
    }
}

/// <summary><see cref="IQueueBackend"/> on an <see cref="InMemoryStorage"/>; usually taken from <see cref="InMemoryConnection"/>. Calls go through <paramref name="faults"/>.</summary>
/// <param name="storage">The account.</param>
/// <param name="faults">Log and faults of the connection.</param>
public sealed class InMemoryQueueBackend(InMemoryStorage storage, StorageFaults faults) : IQueueBackend
{
    /// <inheritdoc />
    public Task<string> SendAsync(string queue, string message, TimeSpan? delay, TimeSpan? timeToLive, CancellationToken cancellationToken = default)
    {
        var call = new StorageCall(StorageCallKind.SendMessage, queue) { Message = message, Delay = delay };
        return faults.RunAsync(call, () => Task.FromResult(storage.Queues.Send(queue, message, delay, timeToLive)), cancellationToken);
    }

    /// <summary>The account has every queue: the probe succeeds unless a fault of the connection says otherwise (SPEC T-9).</summary>
    public Task ProbeQueueAsync(string queue, CancellationToken cancellationToken = default) =>
        faults.RunAsync(new StorageCall(StorageCallKind.Probe, queue) { Resource = StorageResourceKind.Queue }, () => Task.FromResult(true), cancellationToken);
}
