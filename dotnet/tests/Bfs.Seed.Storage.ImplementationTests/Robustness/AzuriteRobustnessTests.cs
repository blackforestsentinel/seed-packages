using Azure;

namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>
/// Lost answers and crashes against real tables (Azurite): what the library reads again after a fault is then a real ETag,
/// a real 409 for a row that its own lost write has inserted, a real 412 for one it has replaced. Only with
/// SENTINEL_STORAGE_AZURITE=true. Every test has tables of its own.
/// </summary>
[Trait("Category", "Robustness")]
[Trait("Category", "Azurite")]
public sealed class AzuriteRobustnessTests
{
    private static readonly string Long = new('b', 40_000);

    /// <summary>The Azure backend with a hook before and after every call. The other backends stay as they are.</summary>
    private sealed class Faulty(AzureStorageBackend inner, Hooks hooks) : IStorageBackend
    {
        public Task<TableRow?> GetRowAsync(string table, string partitionKey, string rowKey, CancellationToken cancellationToken = default) =>
            hooks.RunAsync($"Get {partitionKey}|{rowKey}", () => inner.GetRowAsync(table, partitionKey, rowKey, cancellationToken));

        public Task<RowPage> QueryRowsAsync(string table, TableFilter? filter, int maxRows, string? continuation, CancellationToken cancellationToken = default) =>
            hooks.RunAsync("Query", () => inner.QueryRowsAsync(table, filter, maxRows, continuation, cancellationToken));

        public Task<IReadOnlyList<ETag>> ExecuteAsync(string table, IReadOnlyList<RowOperation> operations, CancellationToken cancellationToken = default) =>
            hooks.RunAsync($"Execute {string.Join("; ", operations.Select(o => $"{o.Kind} {o.PartitionKey}|{o.RowKey}"))}", () => inner.ExecuteAsync(table, operations, cancellationToken));

        public Task WriteBlobAsync(string container, string name, BinaryData content, CancellationToken cancellationToken = default) =>
            hooks.RunAsync("WriteBlob", async () =>
            {
                await inner.WriteBlobAsync(container, name, content, cancellationToken);
                return true;
            });

        public Task<BinaryData?> ReadBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            hooks.RunAsync("ReadBlob", () => inner.ReadBlobAsync(container, name, cancellationToken));

        public Task<bool> DeleteBlobAsync(string container, string name, CancellationToken cancellationToken = default) =>
            hooks.RunAsync("DeleteBlob", () => inner.DeleteBlobAsync(container, name, cancellationToken));
    }

    private sealed class Hooks
    {
        private int count;

        public List<string> Calls { get; } = [];

        /// <summary>Number of the call and whether it has been made already; an exception it returns is thrown.</summary>
        public Func<int, bool, Exception?>? Fault { get; set; }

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
                Calls.Add($"{number} {what}");
            if (Fault?.Invoke(number, false) is { } before)
                throw before;
            var result = await call();
            if (Fault?.Invoke(number, true) is { } after)
                throw after;
            return result;
        }
    }

    private static string NewName(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    private sealed record World(Env Faulty, Env Clean, Hooks Hooks, FakeQueues Queues, JobLog Jobs, string Plain);

    /// <summary>Two instances on tables of this test: one whose table calls go through <see cref="Hooks"/>, one without faults.</summary>
    private static World Start()
    {
        var connectionString = AzuriteTests.ConnectionString();
        var (users, plain, hooks, jobs) = (NewName("users"), NewName("plain"), new Hooks(), new JobLog());
        var names = (NewName("mig"), NewName("files"), NewName("files"), NewName("over"), NewName("locks"), NewName("counters"), NewName("failed"));
        FakeQueues? queues = null;
        void Configure(IServiceCollection s)
        {
            s.AddStore<User>(users, b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id).UniqueIndex(u => u.Email, IndexScope.Global, e => e.Trim().ToLowerInvariant())
                .UniqueIndex(u => u.Name).Index(u => u.Age).Index(u => u.Score, descending: true).TrackAdded(true));
            s.AddStore<Plain>(plain, b => b.Partition(u => u.Pk).Key(u => u.Id));
            s.Configure<SentinelStorageOptions>(o =>
                (o.MigrationsTable, o.FilesTable, o.FilesContainer, o.OverflowContainer, o.LocksTable, o.CountersTable, o.FailedJobsTable) = names);

            // The queue stays in memory: these tests are about the outbox rows, which are in the table.
            s.AddSingleton<IQueueBackend>(p => queues ??= new FakeQueues(new Faults(), p.GetRequiredService<TimeProvider>()));
            s.AddSingleton(jobs);
            s.AddJobQueue("mail", q => q.Job<SendMail>("send-mail"));
            s.AddJobHandler<SendMail, MailHandler>();
        }

        var faulty = Env.OnAzurite(
            s =>
            {
                Configure(s);
                s.AddSingleton<AzureStorageBackend>();
                s.AddSingleton<IStorageBackend>(p => new Faulty(p.GetRequiredService<AzureStorageBackend>(), hooks));
            },
            connectionString);
        var clean = faulty.Another(Configure);
        _ = clean.Services.GetRequiredService<IQueueBackend>();
        return new World(faulty, clean, hooks, queues!, jobs, plain);
    }

    private sealed record State(string? Email, string? Name, int? Age, long Score, int? Bio)
    {
        public static State? Of(Stored<User>? user) => user is null ? null : new State(user.Value.Email, user.Value.Name, user.Value.Age, user.Value.Score, user.Value.Bio?.Length);
    }

    /// <summary>
    /// B-8 on real tables: the answer of one call of a write is lost, or the process dies after it. The record is then as before
    /// or as written (U-1 for a unit of work), lookups and queries agree with it (I-1, I-8), the caller can repeat the write,
    /// and a value the record gave up is free for others while the one it has is not (I-11).
    /// </summary>
    [Theory]
    [InlineData("add", false)]
    [InlineData("upsert", false)]
    [InlineData("modify", false)]
    [InlineData("delete", false)]
    [InlineData("work", false)]
    [InlineData("add", true)]
    [InlineData("upsert", true)]
    [InlineData("modify", true)]
    [InlineData("delete", true)]
    [InlineData("work", true)]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "U-1")]
    public async Task A_lost_answer_or_a_crash_at_every_call_of_a_write_on_real_tables(string scenario, bool dies)
    {
        var (faulty, clean, hooks, _, _, _) = Start();
        await using var cleanup = faulty;
        for (var number = 0; ; number++)
        {
            var tenant = $"{scenario}{(dies ? "x" : "")}{number}";
            var (e1, e2) = ($"old-{tenant}@x", $"new-{tenant}@x");
            var before = new User(tenant, "1", e1, "n1", 1, 5) { Bio = Long };
            if (scenario != "add")
                await clean.Store<User>().AddAsync(before);
            var old = scenario == "add" ? null : new State(e1, "n1", 1, 5, Long.Length);
            var written = scenario switch
            {
                "add" => new State(e2, "n2", 2, 7, Long.Length),
                "modify" => new State(e2, "n1", 2, 5, Long.Length),
                "delete" => null,
                _ => new State(e2, "n2", 2, 7, null),
            };
            Task Write(Env env)
            {
                var users = env.Store<User>();
                return scenario switch
                {
                    "add" => users.AddAsync(new User(tenant, "1", e2, "n2", 2, 7) { Bio = Long }),
                    "upsert" => users.UpsertAsync(new User(tenant, "1", e2, "n2", 2, 7)),
                    "modify" => users.In(tenant).ModifyAsync("1", u => u with { Email = e2, Age = 2 }),
                    "delete" => users.In(tenant).DeleteAsync("1"),
                    _ => users.In(tenant).BeginUnitOfWork().Upsert(new User(tenant, "1", e2, "n2", 2, 7)).Add(new User(tenant, "2", null, "n3", 3)).CommitAsync(),
                };
            }

            hooks.Reset();
            var hit = false;
            hooks.Fault = (n, made) =>
            {
                if (!(n == number && made || n > number && dies))
                    return null;
                hit = true;
                return new LostException("lost");
            };
            var failure = await Record.ExceptionAsync(() => Write(faulty));
            string calls;
            lock (hooks.Calls)
                calls = $"{scenario}, {(dies ? "dies after" : "answer lost of")} call {number}: {failure?.GetType().Name ?? "no exception"}\n{string.Join("\n", hooks.Calls)}";
            hooks.Reset();
            if (!hit)
            {
                Assert.True(failure is null && number > 1, calls);
                return;
            }

            Assert.True(failure is null or LostException, calls + "\n" + failure);
            var users = clean.Store<User>();
            var state = State.Of(await users.In(tenant).GetAsync("1"));
            Assert.True(state == old || state == written, $"B-8: the record is {state}\n{calls}");
            Assert.True(failure is not null || state == written, $"The write returned, the record is {state}\n{calls}");
            if (scenario == "work")
                Assert.True(await users.In(tenant).GetAsync("2") is not null == (state == written), $"U-1: half of the unit of work is there\n{calls}");

            // I-1, I-8: whatever the write left behind, lookups and queries show the record as it is.
            foreach (var email in new[] { e1, e2 })
                Assert.True((await users.FindByUniqueAsync("Email", email))?.Value.Id == (state?.Email == email ? "1" : null), $"I-8: lookup of {email}, the record is {state}\n{calls}");
            foreach (var name in new[] { "n1", "n2" })
                Assert.True((await users.In(tenant).FindByUniqueAsync("Name", name))?.Value.Id == (state?.Name == name ? "1" : null), $"I-4: lookup of {name}, the record is {state}\n{calls}");
            foreach (var age in new int?[] { 1, 2 })
                Assert.True((await users.In(tenant).Query().Where(u => u.Age == age).ToListAsync()).Count == (state?.Age == age ? 1 : 0), $"I-1: query for age {age}, the record is {state}\n{calls}");

            // The caller repeats the write: at once after an exception it got, and once claims have timed out after a crash (I-12).
            if (dies)
                clean.Time.Advance(TimeSpan.FromMinutes(6));
            var repeated = await Record.ExceptionAsync(() => Write(clean));
            Assert.True(repeated is null || repeated is DuplicateKeyException && state == written && scenario is "add" or "work", $"The repeated write: {repeated}\n{calls}");
            Assert.True(State.Of(await users.In(tenant).GetAsync("1")) == written, $"After the repeated write the record is not as written\n{calls}");

            // I-11: the value the record has now is taken, the one it gave up is free once claims have timed out.
            clean.Time.Advance(TimeSpan.FromMinutes(6));
            if (scenario != "delete")
                await Assert.ThrowsAsync<UniqueConstraintException>(() => users.AddAsync(new User(tenant, "8", e2)));
            var free = await Record.ExceptionAsync(() => users.AddAsync(new User(tenant, "9", scenario == "delete" ? e2 : e1)));
            Assert.True(free is null, $"I-11: a value no record has cannot be taken: {free}\n{calls}");
        }
    }

    /// <summary>
    /// L-2, L-7, L-11 on real tables, with the answer of one call lost while a lock is taken, renewed and given back: there are
    /// never two holders, a renewal that returned holds until the new expiry, and tokens grow.
    /// </summary>
    [Fact]
    [Trait("Rule", "L-2")]
    [Trait("Rule", "L-7")]
    [Trait("Rule", "L-11")]
    public async Task A_lost_answer_at_every_call_of_taking_renewing_and_releasing_a_lock_on_real_tables()
    {
        var (faulty, clean, hooks, _, _, _) = Start();
        await using var cleanup = faulty;
        for (var number = 0; ; number++)
        {
            var name = $"lock {number}";
            hooks.Reset();
            var hit = false;
            hooks.Fault = (n, made) => n == number && made && (hit = true) ? new LostException("lost") : null;
            string Calls()
            {
                lock (hooks.Calls)
                    return $"answer lost of call {number}\n{string.Join("\n", hooks.Calls)}";
            }

            ILockHandle? handle = null;
            var taking = await Record.ExceptionAsync(async () => handle = await faulty.Locks.TryAcquireAsync(name));
            Assert.True(taking is null or LostException, Calls() + "\n" + taking);
            var start = clean.Time.GetUtcNow();
            long token = 0;
            if (handle is not null)
            {
                // L-2: nobody else gets it. L-3: it is held for LockLease.
                token = handle.FencingToken;
                Assert.Equal(start + TimeSpan.FromMinutes(1), handle.ExpiresAt);
                Assert.True(await clean.Locks.TryAcquireAsync(name) is null, "L-2: a second holder\n" + Calls());

                clean.Time.Advance(TimeSpan.FromSeconds(30));
                var renewing = await Record.ExceptionAsync(() => handle.RenewAsync());
                Assert.True(renewing is null or LostException, Calls() + "\n" + renewing);

                // Read before the clock moves on: the renewals that the timer starts below answer at any moment and extend it further.
                var renewed = handle.ExpiresAt;
                clean.Time.Advance(TimeSpan.FromSeconds(45));
                if (renewing is null)
                {
                    // L-11: it holds the lock with the new expiry, 15 seconds after the first one has passed.
                    Assert.Equal(start + TimeSpan.FromSeconds(90), renewed);
                    Assert.True(handle.ExpiresAt >= renewed, "L-4: a renewal never shortens the lease\n" + Calls());
                    Assert.False(handle.Lost.IsCancellationRequested, "L-5: lost before ExpiresAt\n" + Calls());
                    Assert.True(await clean.Locks.TryAcquireAsync(name) is null, "L-11: a second holder after a renewal that returned\n" + Calls());
                }

                await handle.DisposeAsync();
            }

            var made = hit;
            hooks.Reset();

            // L-3, L-7: once every lease has run out anybody gets it, with a greater token.
            clean.Time.Advance(TimeSpan.FromSeconds(91));
            var next = await clean.Locks.TryAcquireAsync(name);
            Assert.True(next is not null && next.FencingToken > token, $"L-7: the next holder has token {next?.FencingToken} after {token}\n" + Calls());
            await next!.DisposeAsync();
            if (!made)
            {
                Assert.True(handle is not null && number > 2, Calls());
                return;
            }
        }
    }

    /// <summary>
    /// C-3, C-6 on real tables under real contention: 8 callers add with operation ids, every fifth call to the table loses its
    /// answer, the callers repeat with their ids. Exactly as many are accepted as the limit allows, and each counts once.
    /// </summary>
    [Fact]
    [Trait("Rule", "C-3")]
    [Trait("Rule", "C-6")]
    public async Task Limited_adds_repeated_after_lost_answers_count_once_on_real_tables()
    {
        var (faulty, clean, hooks, _, _, _) = Start();
        await using var cleanup = faulty;
        var key = new CounterKey("requests", "tenant");
        hooks.Fault = (n, made) => made && n % 5 == 3 ? new LostException("lost") : null;

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(caller => Task.Run(async () =>
        {
            var accepted = new List<string>();
            for (var call = 0; call < 5; call++)
            {
                var id = $"{caller}/{call}";
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        if ((await faulty.Counters.TryAddAsync(key, 1, 30, id)).Accepted)
                            accepted.Add(id);
                        break;
                    }
                    catch (LostException) when (attempt < 50)
                    {
                    }
                }
            }

            return accepted;
        })));

        hooks.Reset();
        var all = results.SelectMany(r => r).ToList();
        Assert.Equal(30, await clean.Counters.GetAsync(key));
        Assert.Equal(30, all.Count);

        // C-6: repeating accepted calls is accepted again and adds nothing; a new one is refused (C-5).
        foreach (var id in all)
            Assert.Equal((true, 30L), await clean.Counters.TryAddAsync(key, 1, 30, id) is var again ? (again.Accepted, again.Value) : default);
        Assert.False((await clean.Counters.TryAddAsync(key, 1, 30, "new")).Accepted);
        Assert.Equal(30, await clean.Counters.GetAsync(key));
    }

    /// <summary>
    /// J-9 on real tables: the answer of one table call of a commit with a job is lost, or the process dies after it. The job
    /// runs if and only if the record is there, and no outbox row stays once the check message has been dispatched.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "J-9")]
    public async Task A_lost_answer_or_a_crash_at_every_table_call_of_a_commit_with_a_job_on_real_tables(bool dies)
    {
        var (faulty, clean, hooks, queues, jobs, plain) = Start();
        await using var cleanup = faulty;
        for (var number = 0; ; number++)
        {
            var id = $"{(dies ? "x" : "j")}{number}";
            hooks.Reset();
            var hit = false;
            hooks.Fault = (n, made) =>
            {
                if (!(n == number && made || n > number && dies))
                    return null;
                hit = true;
                return new LostException("lost");
            };
            var failure = await Record.ExceptionAsync(() => faulty.Store<Plain>().In("p").BeginUnitOfWork()
                .Add(new Plain("p", id)).Enqueue(new SendMail(id), new JobOptions { JobId = id }).CommitAsync());
            string calls;
            lock (hooks.Calls)
                calls = $"{(dies ? "dies after" : "answer lost of")} call {number}: {failure?.GetType().Name ?? "no exception"}\n{string.Join("\n", hooks.Calls)}";
            hooks.Reset();
            Assert.True(failure is null or LostException, calls + "\n" + failure);
            var committed = await clean.Store<Plain>().In("p").GetAsync(id) is not null;
            Assert.True(committed || failure is not null, "U-1: the commit returned without its record\n" + calls);

            // The queue delivers everything, the check message after OutboxCheckDelay.
            clean.Time.Advance(TimeSpan.FromMinutes(6));
            while (queues.Take("mail", clean.Time.GetUtcNow()) is { } message)
                await clean.Dispatcher.DispatchAsync(message.Text, 1);
            Assert.True(jobs.Handled.Any(h => h.Context.JobId == id) == committed, $"J-9: the record is {(committed ? "there" : "missing")}, the job ran {jobs.Handled.Count(h => h.Context.JobId == id)} times\n{calls}");
            var rows = (await clean.Services.GetRequiredService<IStorageBackend>().QueryRowsAsync(plain, null, 1000, null)).Rows;
            Assert.True(rows.All(r => !r.RowKey.StartsWith('~')), $"J-9: an outbox row stays: {string.Join(", ", rows.Select(r => r.RowKey))}\n{calls}");
            if (!hit)
            {
                Assert.True(failure is null && number > 0, calls);
                return;
            }
        }
    }
}
