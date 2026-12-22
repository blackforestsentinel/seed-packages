using Azure;

namespace Bfs.Seed.Storage.ImplementationTests.LargeUnits;

/// <summary>
/// SPEC U-10 to U-19 against real tables and blobs (Azurite): conditional batches on gate and journal with real ETags, the real
/// order in which a batch is rejected, a journal blob that is really read back. Faults hit the calls of the protocol: the
/// answer is lost or the instance dies after the call. Only with SENTINEL_STORAGE_AZURITE=true; every case has tables of its own.
/// </summary>
[Trait("Area", "LargeUnits")]
[Trait("Category", "Robustness")]
[Trait("Category", "Azurite")]
public sealed class LargeUnitAzuriteTests
{
    private const int Items = 70;

    /// <summary>The Azure backend with a hook before and after every call.</summary>
    private sealed class Faulty(AzureStorageBackend inner, Hooks hooks) : IStorageBackend
    {
        public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
            hooks.RunAsync($"Get {partitionKey}|{rowKey}", () => inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken));

        public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            hooks.RunAsync("Query", () => inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken));

        // B-9: passed on, so that a query with Select reaches the service with its columns; to the hooks they are the same reads.
        public Task<TableRow?> GetColumnsAsync(string table, string partitionKey, string rowKey, IReadOnlyList<string> columns, CancellationToken cancellationToken = default) =>
            hooks.RunAsync($"Get {partitionKey}|{rowKey}", () => inner.GetColumnsAsync(table, partitionKey, rowKey, columns, cancellationToken));

        public Task<RowPage> QueryColumnsAsync(
            string table, TableFilter? filter, IReadOnlyList<string> columns, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            hooks.RunAsync("Query", () => inner.QueryColumnsAsync(table, filter, columns, maxRows, continuation, cancellationToken));

        public Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default) =>
            hooks.RunAsync(
                $"Execute {string.Join("; ", operations.Take(3).Select(o => $"{o.Kind} {o.PartitionKey}|{o.RowKey}{(o.Columns?.GetValueOrDefault("State") is string state ? " " + state : "")}"))}",
                () => inner.ExecuteAsync(table, operations, cancellationToken));

        public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
            hooks.RunAsync($"WriteBlob {name[..5]}", async () =>
            {
                await inner.WriteBlobAsync(container, name, content, cancellationToken);
                return true;
            });

        public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            hooks.RunAsync($"ReadBlob {name[..5]}", () => inner.ReadBlobAsync(container, name, cancellationToken));

        public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            hooks.RunAsync($"DeleteBlob {name[..5]}", () => inner.DeleteBlobAsync(container, name, cancellationToken));
    }

    private sealed class Hooks
    {
        private int count;

        public List<string> Calls { get; } = [];

        /// <summary>Number and description of the call and whether it has been made already; an exception it returns is thrown.</summary>
        public Func<int, string, bool, Exception?>? Fault { get; set; }

        public void Reset()
        {
            count = 0;
            Fault = null;
            lock (Calls)
                Calls.Clear();
        }

        public async Task<T> RunAsync<T>(string what, Func<Task<T>> call)
        {
            var number = Interlocked.Increment(ref count) - 1;
            lock (Calls)
                Calls.Add(what);
            if (Fault?.Invoke(number, what, false) is { } before)
                throw before;
            var result = await call();
            if (Fault?.Invoke(number, what, true) is { } after)
                throw after;
            return result;
        }
    }

    private sealed record World(Env Faulty, Env Clean, Hooks Hooks, string Table, string Overflow) : IAsyncDisposable
    {
        /// <summary>Deletes what the test created in Azurite.</summary>
        public ValueTask DisposeAsync() => Faulty.DisposeAsync();
    }

    private static string NewName(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    private static World Start(Action<SentinelStorageOptions>? options = null)
    {
        var connectionString = AzuriteTests.ConnectionString();
        var (table, bare, hooks) = (NewName("ledger"), NewName("bare"), new Hooks());
        var names = (NewName("mig"), NewName("files"), NewName("files"), NewName("over"), NewName("locks"), NewName("counters"), NewName("failed"));
        FakeQueues? queues = null;
        void Configure(IServiceCollection s)
        {
            Ledger.On(table, bare)(s);
            s.Configure<SentinelStorageOptions>(o =>
                (o.MigrationsTable, o.FilesTable, o.FilesContainer, o.OverflowContainer, o.LocksTable, o.CountersTable, o.FailedJobsTable) = names);
            if (options is not null)
                s.Configure(options);
            s.AddSingleton<IQueueBackend>(p => queues ??= new FakeQueues(new Faults(), p.GetRequiredService<TimeProvider>()));
        }

        var faulty = Env.OnAzurite(
            s =>
            {
                Configure(s);
                s.AddSingleton<AzureStorageBackend>();
                s.AddSingleton<IStorageBackend>(p => new Faulty(p.GetRequiredService<AzureStorageBackend>(), hooks));
            },
            connectionString);
        return new World(faulty, faulty.Another(Configure), hooks, table, names.Item4);
    }

    private static async Task SeedAsync(World world)
    {
        var unit = world.Clean.Store<Entry>().In("t").BeginUnitOfWork();
        for (var i = 0; i < Items; i++)
            unit.Add(Ledger.Item(i) with { Slot = $"slot{i}", Code = i % 7 == 0 ? $"code{i}" : null, Text = i == 61 ? new string('o', 40_000) : null });
        await unit.CommitAsync();
    }

    /// <summary>60 records replaced, 5 deleted with slots, codes and a blob, 5 created that take the slots over: some 240 row operations.</summary>
    private static async Task ChangeAsync(Env env)
    {
        var partition = env.Store<Entry>().In("t");
        var unit = partition.BeginUnitOfWork();
        foreach (var entry in await partition.GetManyAsync(Enumerable.Range(0, Items).Select(i => (Key)Ledger.Key(i))))
        {
            var number = int.Parse(entry.Value.Id[1..]);
            if (number < 60)
                unit.Replace(entry.Value with { Stamp = "s1", Text = number == 3 ? new string('n', 40_000) : null }, entry.ETag);
            else if (number < 65)
                unit.Delete<Entry>(entry.Value.Id, entry.ETag);
        }

        for (var i = 100; i < 105; i++)
            unit.Add(Ledger.Item(i, stamp: "s1") with { Slot = $"slot{i - 40}", Code = $"code{i}" });
        await unit.CommitAsync();
    }

    private static async Task<IReadOnlyList<TableRow>> RowsAsync(World world)
    {
        var backend = world.Clean.Services.GetRequiredService<IStorageBackend>();
        var rows = new List<TableRow>();
        string? continuation = null;
        do
        {
            var page = await backend.QueryRowsAsync(world.Table, null, 1000, continuation);
            rows.AddRange(page.Rows);
            continuation = page.Continuation;
        }
        while (continuation is not null);
        return rows;
    }

    private static async Task CheckSettledAsync(World world, int entries)
    {
        var rows = await RowsAsync(world);
        Assert.Equal("idle", rows.Single(r => r.PartitionKey == "t" && r.RowKey == "~wj").Columns["State"]);
        Assert.Single(rows, r => r.PartitionKey == "t" && r.RowKey == "~wg");
        Assert.DoesNotContain(rows, r => r.PartitionKey == "~w");
        Assert.Equal(entries, rows.Count(r => r.PartitionKey == "t" && r.RowKey.StartsWith("(Entry)")));

        // I-1: three index rows per record (run, stamp, creation order) and one per slot.
        var slots = rows.Count(r => r.PartitionKey == "t" && r.RowKey.StartsWith("(Entry)") && r.Columns.ContainsKey("Slot"));
        Assert.Equal(entries * 3 + slots, rows.Count(r => r.PartitionKey == "t" && r.RowKey.StartsWith("~(Entry)")));
    }

    [Fact]
    [Trait("Rule", "U-11")]
    [Trait("Rule", "U-9")]
    public async Task A_large_unit_commits_on_real_tables_and_single_writes_carry_the_gate()
    {
        await using var world = Start();
        await SeedAsync(world);
        await ChangeAsync(world.Faulty);

        var all = await world.Clean.Store<Entry>().In("t").Query().ToListAsync();
        Assert.Equal(Items, all.Count);
        Assert.Equal(60 + 5, all.Count(e => e.Value.Stamp == "s1"));
        Assert.Equal(40_000, all.Single(e => e.Value.Id == Ledger.Key(3)).Value.Text!.Length);
        Assert.Equal(Ledger.Key(100), (await world.Clean.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot60"))!.Value.Id);
        Assert.Null(await world.Clean.Store<Entry>().FindByUniqueAsync("Code", "code63"));
        await CheckSettledAsync(world, Items);
        Assert.Equal(2L, (await RowsAsync(world)).Single(r => r.PartitionKey == "t" && r.RowKey == "~wj").Columns["Gen"]);

        // A write of one batch: one call, the gate first. A read: the record, then the journal.
        world.Hooks.Reset();
        await world.Faulty.Store<RunHead>().AddAsync(new RunHead("t", "r1", "s1", 65));
        await world.Faulty.Store<RunHead>().In("t").GetAsync("r1");
        Assert.Equal(["Execute Replace t|~wg; Insert t|(Run)r1", "Get t|(Run)r1", "Get t|~wj"], world.Hooks.Calls);

        // The first write of another partition creates gate and journal there.
        await world.Faulty.Store<RunHead>().AddAsync(new RunHead("u", "r1", "s1", 0));
        Assert.Equal(
            ["Execute Replace u|~wg; Insert u|(Run)r1", "Get u|~wj", "Execute Insert u|~wg; Insert u|~wj idle; Insert u|(Run)r1"],
            world.Hooks.Calls.Skip(3));
    }

    public static TheoryData<int, bool> ProtocolCalls()
    {
        // Lock, confirm, blob, commit, three batches, reopen, cleanup: the calls of the protocol in the order they are made.
        var data = new TheoryData<int, bool>();
        for (var call = 0; call < 14; call++)
        {
            data.Add(call, false);
            data.Add(call, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ProtocolCalls))]
    [Trait("Rule", "U-14")]
    [Trait("Rule", "U-15")]
    [Trait("Rule", "U-19")]
    [Trait("Rule", "B-8")]
    public async Task A_lost_answer_or_a_crash_at_a_call_of_the_protocol_leaves_the_unit_complete_or_absent(int protocolCall, bool dies)
    {
        await using var world = Start();
        await SeedAsync(world);
        var (seen, dead, hit) = (0, false, "");
        world.Hooks.Fault = (_, what, made) =>
        {
            if (dead)
                return new LostException("dead");
            var isProtocol = what.Contains("~wj") || what.Contains("~w|") || what.Contains("Blob unit-");
            if (!isProtocol || what.StartsWith("Get"))
                return null;
            if (!made)
                return null;
            if (seen++ != protocolCall)
                return null;
            (dead, hit) = (dies, what);
            return new LostException("after " + what);
        };

        var failure = await Record.ExceptionAsync(() => ChangeAsync(world.Faulty));
        world.Hooks.Fault = null;
        Assert.True(failure is null or LostException, $"After a fault at {hit}: {failure}");
        if (hit == "")
        {
            // The unit made fewer calls of the protocol than this case numbers.
            Assert.Null(failure);
        }

        // Another instance reads at once: all of the unit or nothing of it, whatever lies in the table (U-15).
        var reader = world.Clean;
        var view = (await reader.Store<Entry>().In("t").Query().ToListAsync()).Select(e => $"{e.Value.Id}:{e.Value.Stamp}").ToList();
        // Complete: 60 replaced and 5 new with s1, 5 untouched, 5 gone. Absent: the 70 records as seeded.
        var isNew = view.Contains($"{Ledger.Key(100)}:s1");
        Assert.True(
            view.Count == Items && (isNew ? view.Count(v => v.EndsWith(":s1")) == 65 && !view.Contains($"{Ledger.Key(60)}:s0") : view.All(v => v.EndsWith(":s0"))),
            $"After a fault at {hit} a reader sees a unit half applied: {string.Join(" ", view)}");
        if (failure is null)
            Assert.True(isNew, $"The unit returned without an error after a fault at {hit} and is absent.");
        Assert.Equal(isNew ? Ledger.Key(100) : Ledger.Key(60), (await reader.Store<Entry>().In("t").FindByUniqueAsync("Slot", "slot60"))?.Value.Id);
        Assert.Equal(isNew ? null : Ledger.Key(63), (await reader.Store<Entry>().FindByUniqueAsync("Code", "code63"))?.Value.Id);
        Assert.Equal(isNew ? 65 : 0, await reader.Store<Entry>().In("t").Query().Where(e => e.Stamp == "s1").CountAsync());

        // Locks of a dead instance run out; then the unit can be repeated, and the sweep leaves nothing behind.
        reader.Time.Advance(TimeSpan.FromMinutes(2));
        if (!isNew)
            await ChangeAsync(reader);
        await reader.Services.GetRequiredService<IUnitRecovery>().RecoverAsync();
        await CheckSettledAsync(world, Items);
        Assert.Equal(65, await reader.Store<Entry>().In("t").Query().Where(e => e.Stamp == "s1").CountAsync());
    }

    [Fact]
    [Trait("Rule", "U-13")]
    [Trait("Rule", "U-16")]
    public async Task Two_instances_with_large_units_on_one_partition_both_get_through_one_after_the_other()
    {
        // Waiting and lease follow the clock of the test, which the loop below moves while the real calls run.
        await using var world = Start(o => (o.LargeUnitWait, o.LargeUnitLease) = (TimeSpan.FromHours(1), TimeSpan.FromHours(1)));
        await SeedAsync(world);
        async Task RewriteAsync(Env env, string stamp)
        {
            var unit = env.Store<Entry>().In("t").BeginUnitOfWork();
            for (var i = 0; i < Items; i++)
                unit.Upsert(Ledger.Item(i, stamp: stamp) with { Slot = $"slot{i}" });
            await unit.CommitAsync();
        }

        // Whoever waits looks again every 250 ms of that clock.
        var both = Task.WhenAll(RewriteAsync(world.Faulty, "a"), RewriteAsync(world.Clean, "b"), RewriteAsync(world.Faulty.Another(), "c"));
        while (!both.IsCompleted)
        {
            world.Clean.Time.Advance(TimeSpan.FromMilliseconds(50));
            await Task.WhenAny(both, Task.Delay(5));
        }

        await both;
        var stamps = (await world.Clean.Store<Entry>().In("t").Query().ToListAsync()).Select(e => e.Value.Stamp).Distinct().ToList();
        Assert.Single(stamps);
        await CheckSettledAsync(world, Items);
        Assert.Equal(4L, (await RowsAsync(world)).Single(r => r.PartitionKey == "t" && r.RowKey == "~wj").Columns["Gen"]);
    }
}
