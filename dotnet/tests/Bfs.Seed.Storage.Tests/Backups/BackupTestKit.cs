using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Azure;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

public enum RepositoryCallKind
{
    Write,
    Read,
    List,
    Delete,
}

/// <summary>A call the library made to a <see cref="FakeBackupRepository"/>.</summary>
public sealed record RepositoryCall(RepositoryCallKind Kind, string Name)
{
    public bool IsWrite => Kind == RepositoryCallKind.Write;

    public bool IsDelete => Kind == RepositoryCallKind.Delete;

    public override string ToString() => $"{Kind} {Name}";
}

/// <summary>
/// A repository in memory that is as dumb as BK-54 allows: it only creates, reads, lists and deletes, and rejects a write
/// to a name that exists, so that a test notices when the library relies on more. Calls can fail before or after they
/// took effect, a write can stop half way, and the process can crash at any call.
/// </summary>
public sealed class FakeBackupRepository(TimeProvider time) : IBackupRepository
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, (byte[] Content, DateTimeOffset At)> objects = new(StringComparer.Ordinal);
    private readonly List<RepositoryCall> calls = [];
    private readonly List<Rule> rules = [];
    private bool crashed;

    /// <summary>Writes to a name that existed. The library must never do that (BK-17).</summary>
    public int Overwrites { get; private set; }

    /// <summary>False: like a file server that does not tell modification times.</summary>
    public bool ReportsAge { get; set; } = true;

    public IReadOnlyList<RepositoryCall> Calls
    {
        get
        {
            lock (gate)
            {
                return [.. calls];
            }
        }
    }

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (gate)
            {
                return [.. objects.Keys.Order(StringComparer.Ordinal)];
            }
        }
    }

    public long Bytes
    {
        get
        {
            lock (gate)
            {
                return objects.Values.Sum(o => (long)o.Content.Length);
            }
        }
    }

    public string Log => string.Join(Environment.NewLine, Calls.Select((c, i) => $"  {i + 1}. {c}"));

    public void ClearLog()
    {
        lock (gate)
        {
            calls.Clear();
        }
    }

    /// <summary>A repository with the same objects, and no hooks or calls.</summary>
    public FakeBackupRepository Clone()
    {
        var copy = new FakeBackupRepository(time) { ReportsAge = ReportsAge };
        lock (gate)
        {
            foreach (var (name, value) in objects)
            {
                copy.objects[name] = value;
            }
        }

        return copy;
    }

    /// <summary>The process starts again after a crash; hooks that did not fire are gone.</summary>
    public void Restart()
    {
        lock (gate)
        {
            crashed = false;
            rules.Clear();
        }
    }

    public byte[]? Content(string name)
    {
        lock (gate)
        {
            return objects.TryGetValue(name, out var found) ? found.Content.ToArray() : null;
        }
    }

    /// <summary>Puts an object in place behind the library's back.</summary>
    public void Put(string name, byte[] content, DateTimeOffset? at = null)
    {
        lock (gate)
        {
            objects[name] = (content.ToArray(), at ?? time.GetUtcNow());
        }
    }

    public bool Remove(string name)
    {
        lock (gate)
        {
            return objects.Remove(name);
        }
    }

    public void FailBefore(Func<RepositoryCall, bool> match, int nth = 1, int times = 1) => Add(new(match, nth, times, RuleKind.FailBefore));

    /// <summary>The call takes effect, but its answer is lost (SPEC B-8).</summary>
    public void FailAfter(Func<RepositoryCall, bool> match, int nth = 1, int times = 1) => Add(new(match, nth, times, RuleKind.FailAfter));

    public void CrashBefore(Func<RepositoryCall, bool> match, int nth = 1) => Add(new(match, nth, 1, RuleKind.CrashBefore));

    public void CrashAfter(Func<RepositoryCall, bool> match, int nth = 1) => Add(new(match, nth, 1, RuleKind.CrashAfter));

    /// <summary>A write stores the first half of its content and fails.</summary>
    public void CutWrite(Func<RepositoryCall, bool> match, int nth = 1, int times = 1) => Add(new(match, nth, times, RuleKind.Cut));

    public void RunBefore(Func<RepositoryCall, bool> match, Action action, int nth = 1) => Add(new(match, nth, 1, RuleKind.Run) { Action = action });

    public async Task WriteAsync(string name, Stream content, CancellationToken cancellationToken = default)
    {
        var rule = Begin(new(RepositoryCallKind.Write, name));
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        var bytes = buffer.ToArray();
        lock (gate)
        {
            if (objects.ContainsKey(name))
            {
                Overwrites++;
                throw new IOException($"{name} exists. The library must not write a name twice (BK-54).");
            }

            objects[name] = (rule == RuleKind.Cut ? bytes[..(bytes.Length / 2)] : bytes, time.GetUtcNow());
        }

        End(rule);
    }

    public Task<Stream?> OpenReadAsync(string name, CancellationToken cancellationToken = default)
    {
        var rule = Begin(new(RepositoryCallKind.Read, name));
        Stream? stream;
        lock (gate)
        {
            stream = objects.TryGetValue(name, out var found) ? new MemoryStream(found.Content, writable: false) : null;
        }

        End(rule);
        return Task.FromResult(stream);
    }

    public async IAsyncEnumerable<BackupObject> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Assert.True(prefix.Length == 0 || prefix.EndsWith('/'), $"ListAsync was called with the prefix '{prefix}', which is neither empty nor ends with '/'.");
        var rule = Begin(new(RepositoryCallKind.List, prefix));
        List<BackupObject> found;
        lock (gate)
        {
            found = [.. objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal)).Select(o => new BackupObject(o.Key, o.Value.Content.Length, ReportsAge ? o.Value.At : null))];
        }

        End(rule);
        await Task.Yield();
        foreach (var item in found)
        {
            yield return item;
        }
    }

    public Task<bool> DeleteAsync(string name, CancellationToken cancellationToken = default)
    {
        var rule = Begin(new(RepositoryCallKind.Delete, name));
        bool removed;
        lock (gate)
        {
            removed = objects.Remove(name);
        }

        End(rule);
        return Task.FromResult(removed);
    }

    private void Add(Rule rule)
    {
        lock (gate)
        {
            rules.Add(rule);
        }
    }

    private RuleKind? Begin(RepositoryCall call)
    {
        Rule? fired = null;
        lock (gate)
        {
            if (crashed)
            {
                throw new SimulatedCrashException();
            }

            calls.Add(call);
            foreach (var rule in rules)
            {
                if (!rule.Match(call) || ++rule.Seen < rule.Nth || rule.Seen >= rule.Nth + rule.Times)
                {
                    continue;
                }

                fired = rule;
                break;
            }

            if (fired?.Kind == RuleKind.CrashBefore)
            {
                crashed = true;
            }
        }

        switch (fired?.Kind)
        {
            case RuleKind.Run:
                fired.Action!();
                return null;
            case RuleKind.CrashBefore:
                throw new SimulatedCrashException();
            case RuleKind.FailBefore:
                throw new IOException($"The repository does not answer (simulated, before {call}).");
            default:
                return fired?.Kind;
        }
    }

    private void End(RuleKind? rule)
    {
        switch (rule)
        {
            case RuleKind.CrashAfter:
                lock (gate)
                {
                    crashed = true;
                }

                throw new SimulatedCrashException();
            case RuleKind.FailAfter:
                throw new IOException("The answer of the repository was lost (simulated).");
            case RuleKind.Cut:
                throw new IOException("The connection to the repository broke during the write (simulated).");
        }
    }

    private enum RuleKind
    {
        FailBefore,
        FailAfter,
        CrashBefore,
        CrashAfter,
        Cut,
        Run,
    }

    private sealed record Rule(Func<RepositoryCall, bool> Match, int Nth, int Times, RuleKind Kind)
    {
        public int Seen { get; set; }

        public Action? Action { get; init; }
    }
}

/// <summary>
/// <see cref="IBackupSource"/> on the fakes. Files live in <see cref="FakeFiles"/>, all other blobs in
/// <see cref="FakeStorage"/>. The version of a blob is a digest of its content.
/// </summary>
public sealed class FakeBackupSource(FakeStorage storage, FakeFiles files, string filesContainer, params string[] containers) : IBackupSource
{
    /// <summary>Runs before a blob is opened for copying.</summary>
    public Action<string, string>? BeforeRead { get; set; }

    public int BlobsRead { get; private set; }

    /// <summary>Further containers of files, under their names in the account (SPEC F-20, S-1); every other container holds long values.</summary>
    public HashSet<string> FileContainers { get; } = new(StringComparer.Ordinal);

    public Task<IReadOnlyList<string>?> ListTablesAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>?>(storage.TableNames);

    public Task<IReadOnlyList<string>?> ListContainersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>?>(
        [.. storage.BlobNames.Select(n => n[..n.IndexOf('/', StringComparison.Ordinal)]).Concat(containers).Append(filesContainer)
            .Concat(FileContainers.Where(c => files.Names(c).Count > 0)).Distinct(StringComparer.Ordinal)]);

    public async IAsyncEnumerable<BlobEntry> ListBlobsAsync(string container, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        foreach (var name in NamesOf(container))
        {
            if (Read(container, name) is var (content, contentType) && content is not null)
            {
                yield return new BlobEntry(name, Version(content), content.Length, contentType);
            }
        }
    }

    public Task<Stream?> OpenReadAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default)
    {
        BeforeRead?.Invoke(container, name);
        BlobsRead++;
        var (content, _) = Read(container, name);
        return Task.FromResult<Stream?>(content is null || Version(content) != etag ? null : new MemoryStream(content, writable: false));
    }

    public Task<BlobCopySource?> GetCopySourceAsync(string container, string name, ETag etag, CancellationToken cancellationToken = default) =>
        Task.FromResult<BlobCopySource?>(null);

    public async Task WriteBlobAsync(string container, BlobEntry entry, Stream content, CancellationToken cancellationToken = default)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, cancellationToken);
        if (!IsFiles(container))
        {
            storage.WriteBlob(container, entry.Name, new BinaryData(buffer.ToArray()));
            return;
        }

        files.Delete(container, entry.Name);
        var file = new FakeFile(entry.ContentType ?? "application/octet-stream");
        await file.AppendAsync(buffer.ToArray());
        Assert.True(files.TryAdd(container, entry.Name, file), $"The file {entry.Name} could not be written.");
    }

    public IReadOnlyList<string> NamesOf(string container) => IsFiles(container)
        ? files.Names(container)
        : [.. storage.BlobNames.Where(n => n.StartsWith(container + "/", StringComparison.Ordinal)).Select(n => n[(container.Length + 1)..])];

    public (byte[]? Content, string? ContentType) Read(string container, string name)
    {
        if (!IsFiles(container))
        {
            return (storage.ReadBlob(container, name)?.ToArray(), null);
        }

        var response = files.Get(FakeFiles.Link("r", container, name, DateTimeOffset.MaxValue), DateTimeOffset.MinValue);
        return response.IsSuccess ? (response.Body, response.ContentType) : (null, null);
    }

    private bool IsFiles(string container) => container == filesContainer || FileContainers.Contains(container);

    private static ETag Version(byte[] content) => new($"\"{Convert.ToHexStringLower(SHA256.HashData(content))[..16]}\"");
}

/// <summary>Base of the backup tests: a host with backups, a repository, and a look at what the storage holds.</summary>
public abstract class BackupTestBase : StorageTest
{
    private readonly string stateTable;

    protected BackupTestBase(StorageEnvironment environment)
        : base(environment)
    {
        stateTable = environment.NewTable();
        Repository = new FakeBackupRepository(environment.Time);
        Source = environment switch
        {
            FakeEnvironment fake => new FakeBackupSource(fake.Storage, fake.Files, fake.FilesContainer, fake.OverflowContainer),
            AzuriteEnvironment azurite => new AzureBackupSource(azurite.Clients),
            _ => throw new NotSupportedException(),
        };
        FakeSource = (Source as FakeBackupSource)!;
    }

    protected FakeBackupRepository Repository { get; set; }

    protected IBackupSource Source { get; init; }

    protected FakeBackupSource FakeSource { get; }

    protected string StateTable => stateTable;

    /// <summary>The tables of the library in this environment.</summary>
    protected string[] LibraryTables => [Env.Table, Env.MigrationsTable, Env.FilesTable, Env.LocksTable, Env.CountersTable, Env.FailedJobsTable];

    protected virtual IBackupRepository CreateRepository() => Repository;

    /// <summary>A host with the newsroom stores and backups. By default without the write stop, with one copy at a time and no real delays.</summary>
    protected TestHost BackupHost(Action<BackupOptions>? configure = null, Action<IServiceCollection>? stores = null, Action<SentinelStorageOptions>? storage = null) =>
        Host(
            services =>
            {
                if (stores is null)
                {
                    services.AddNewsroom(Table);
                }
                else
                {
                    stores(services);
                }

                services.AddSingleton(CreateRepository());
                services.AddSingleton(Source);
                services.AddBackups(options =>
                {
                    options.SourceId = "test";
                    options.StateTable = stateTable;
                    options.RepositoryRetryDelay = TimeSpan.Zero;
                    options.MaxParallelism = 1;
                    options.Quiesce.Mode = BackupQuiesceMode.Off;
                    if (Env is AzuriteEnvironment)
                    {
                        // The account is shared with every other test.
                        options.Unlisted = UnlistedPolicy.Ignore;
                    }

                    configure?.Invoke(options);
                });
            },
            storage);

    protected static IBackups Backups(TestHost host) => host.Services.GetRequiredService<IBackups>();

    /// <summary>Runs a backup that must end with a snapshot and no warning.</summary>
    protected async Task<BackupResult> BackUpAsync(TestHost host, string? label = null)
    {
        // A repository on a real server takes real time; the timeout of the test bounds it.
        var run = Backups(host).RunAsync(new BackupRunOptions { Label = label });
        var result = CreateRepository() is FakeBackupRepository ? await run.WithinAsync("A backup of quiet storage needs no time to pass.") : await run;
        Check.Sequence([], result.Warnings.Select(w => $"{w.Code} {w.Subject}: {w.Message}"), "Warnings of a backup of quiet storage.");
        Check.Equal(BackupStatus.Succeeded, result.Status, "Status of a backup of quiet storage.");
        return result;
    }

    /// <summary>Every row of a table as text: keys, then the columns by name with type and value.</summary>
    protected async Task<List<string>> RowsOfAsync(string table) => [.. (await RawRowsAsync(table)).Select(Describe)];

    protected static string Describe(TableRow row) =>
        $"{row.PartitionKey} | {row.RowKey} | {string.Join(", ", row.Columns.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => $"{c.Key}={Text(c.Value)}"))}";

    /// <summary>Every blob of a container as text: name, content type, size and digest.</summary>
    protected async Task<List<string>> BlobsOfAsync(string container)
    {
        var blobs = new List<string>();
        await foreach (var entry in Source.ListBlobsAsync(container))
        {
            await using var content = Check.NotNull(await Source.OpenReadAsync(container, entry.Name, entry.ETag), $"The blob {container}/{entry.Name} was listed.");
            blobs.Add($"{entry.Name} | {entry.ContentType} | {entry.Size} | {Convert.ToHexStringLower(await SHA256.HashDataAsync(content))[..16]}");
        }

        blobs.Sort(StringComparer.Ordinal);
        return blobs;
    }

    /// <summary>The storage as text, by table and container, for comparing before and after.</summary>
    protected async Task<Dictionary<string, List<string>>> StorageStateAsync(params string[] without)
    {
        var state = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var table in LibraryTables.Except(without))
        {
            state[$"table {table}"] = await RowsOfAsync(table);
        }

        foreach (var container in new[] { Env.OverflowContainer, Env.FilesContainer }.Except(without))
        {
            state[$"container {container}"] = await BlobsOfAsync(container);
        }

        return state;
    }

    /// <summary>
    /// The whole account of the fake as text, by the names it has there: every table with rows and every container, whoever
    /// they belong to. For tests with several environments in one account (SPEC S-1).
    /// </summary>
    protected async Task<Dictionary<string, List<string>>> AccountStateAsync(Func<string, bool>? tables = null)
    {
        var fake = (FakeEnvironment)Env;
        var state = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var table in fake.Storage.TableNames.Where(t => tables?.Invoke(t) ?? true))
        {
            state[$"table {table}"] = await RowsOfAsync(table);
        }

        foreach (var container in (await Source.ListContainersAsync())!)
        {
            if (await BlobsOfAsync(container) is { Count: > 0 } blobs)
            {
                state[$"container {container}"] = blobs;
            }
        }

        return state;
    }

    /// <summary>Removes every row and blob of the tables and containers of the fake's account whose names match.</summary>
    protected async Task WipeAccountAsync(Func<string, bool> names)
    {
        var fake = (FakeEnvironment)Env;
        foreach (var table in fake.Storage.TableNames.Where(names))
        {
            foreach (var row in await RawRowsAsync(table))
            {
                await Raw.ExecuteAsync(table, [new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: ETag.All)]);
            }
        }

        foreach (var container in (await Source.ListContainersAsync())!.Where(names))
        {
            foreach (var name in FakeSource.NamesOf(container).ToList())
            {
                if (!await RawFiles.DeleteAsync(container, name))
                {
                    await Raw.DeleteBlobAsync(container, name);
                }
            }
        }
    }

    protected static void CheckSameState(Dictionary<string, List<string>> expected, Dictionary<string, List<string>> actual, string because)
    {
        foreach (var (name, rows) in expected)
        {
            Check.Sequence(rows, actual[name], $"{because}: {name}.");
        }
    }

    /// <summary>The disaster: every row and blob of the app is gone, and what backups know of their own state too.</summary>
    protected async Task WipeAsync()
    {
        foreach (var table in LibraryTables.Append(stateTable))
        {
            foreach (var row in await RawRowsAsync(table))
            {
                await Raw.ExecuteAsync(table, [new RowOperation(RowOperationKind.Delete, row.PartitionKey, row.RowKey, IfMatch: ETag.All)]);
            }
        }

        foreach (var container in new[] { Env.OverflowContainer, Env.FilesContainer })
        {
            var names = new List<string>();
            await foreach (var entry in Source.ListBlobsAsync(container))
            {
                names.Add(entry.Name);
            }

            foreach (var name in names)
            {
                if (!await RawFiles.DeleteAsync(container, name))
                {
                    await Raw.DeleteBlobAsync(container, name);
                }
            }
        }
    }

    protected static string Manifest(string snapshotId) => $"snapshots/{snapshotId}/manifest.json";

    private static string Text(object value) => value switch
    {
        byte[] bytes => $"bytes:{Convert.ToHexString(SHA256.HashData(bytes))[..12]}/{bytes.Length}",
        DateTimeOffset date => $"date:{date.UtcTicks}",
        string text when text.Length > 80 => $"string:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12]}/{text.Length}",
        IFormattable number => $"{value.GetType().Name}:{number.ToString(null, CultureInfo.InvariantCulture)}",
        _ => $"{value.GetType().Name}:{value}",
    };
}
