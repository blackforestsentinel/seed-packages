using Azure;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class MigrationTests
{
    private sealed class Step(string id, Func<IMigrationContext, CancellationToken, Task> up) : IMigration
    {
        public string Id => id;

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => up(context, cancellationToken);
    }

    private readonly Env env = new(Setup.Users);
    private readonly List<string> log = [];

    private Env With(params IMigration[] steps) => env.Another(s =>
    {
        Setup.Users(s);
        foreach (var step in steps)
            s.AddScoped(_ => step);
    });

    private Step Log(string id) => new(id, (_, _) =>
    {
        log.Add(id);
        return Task.CompletedTask;
    });

    [Fact]
    public async Task Runs_in_order_and_once()
    {
        Assert.Equal(["B", "a", "c"], await With(Log("c"), Log("a"), Log("B")).Migrations.RunAsync());
        Assert.Equal(["b"], await With(Log("c"), Log("a"), Log("B"), Log("b")).Migrations.RunAsync());
        Assert.Equal(["B", "a", "c", "b"], log);
        await Assert.ThrowsAsync<InvalidOperationException>(() => With(Log("z"), Log("z")).Migrations.RunAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => With(Log("z"), Log(" ")).Migrations.RunAsync());
        Assert.Equal(4, log.Count);
    }

    [Fact]
    public async Task Failure_and_checkpoint()
    {
        var checkpoint = string.Concat(Enumerable.Repeat("\ud83d\ude00", 40_001));
        var fails = true;
        var runner = With(Log("a"), new Step("b", async (context, _) =>
        {
            log.Add(context.Checkpoint ?? "none");
            await context.SaveCheckpointAsync("x" + checkpoint);
            Assert.Equal("x" + checkpoint, context.Checkpoint);
            if (fails)
                throw new InvalidDataException("boom");
        }), Log("c")).Migrations;
        var exception = await Assert.ThrowsAsync<MigrationFailedException>(() => runner.RunAsync());
        Assert.Equal("b", exception.MigrationId);
        Assert.IsType<InvalidDataException>(exception.InnerException);
        fails = false;
        Assert.Equal(["b", "c"], await runner.RunAsync());
        Assert.Equal(["a", "none", "x" + checkpoint, "c"], log);
    }

    [Fact]
    public async Task Cancellation_releases_the_lock()
    {
        using var source = new CancellationTokenSource();
        var runner = With(new Step("a", async (_, token) =>
        {
            source.Cancel();
            await Task.Delay(-1, token);
        })).Migrations;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(source.Token));
        Assert.Equal(["b"], await With(Log("b")).Migrations.RunAsync());
    }

    [Fact]
    public async Task Waits_for_the_lock_and_takes_over_old_ones()
    {
        env.TrackFlow();
        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var slow = new Step("a", async (context, _) =>
        {
            started.TrySetResult();
            await gate.Task;
            await context.SaveCheckpointAsync("late");
        });
        var first = With(slow).Migrations.RunAsync();
        await started.Task;

        var waiting = With(Log("a")).Migrations.RunAsync();
        await AdvanceUntilAsync(waiting, TimeSpan.FromSeconds(1), 70);
        await Assert.ThrowsAsync<MigrationLockedException>(() => waiting);

        env.Time.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(["a"], await With(Log("a")).Migrations.RunAsync());
        gate.SetResult();
        Assert.IsType<MigrationLockedException>((await Assert.ThrowsAsync<MigrationFailedException>(() => first)).InnerException);
        Assert.Empty(await With(Log("a")).Migrations.RunAsync());
    }

    [Fact]
    public async Task Waiting_instance_continues_without_running_again()
    {
        env.TrackFlow();
        var gate = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var first = With(new Step("a", async (_, _) =>
        {
            started.SetResult();
            await gate.Task;
        })).Migrations.RunAsync();
        await started.Task;
        var second = With(Log("a")).Migrations.RunAsync();
        gate.SetResult();
        await first;
        await AdvanceUntilAsync(second, TimeSpan.FromSeconds(1), 30);
        Assert.Empty(await second);
        Assert.Empty(log);
    }

    /// <summary>Advances the clock in steps until the task is complete; before each step the waiting instance has come to rest in its wait on the clock.</summary>
    private async Task AdvanceUntilAsync(Task task, TimeSpan step, int times)
    {
        await env.SettleAsync();
        for (var i = 0; i < times && !task.IsCompleted; i++)
        {
            env.Time.Advance(step);
            await env.SettleAsync();
        }
    }

    [Fact]
    public async Task Faults_at_every_call_never_block_the_next_run()
    {
        for (var number = 0; ; number++)
        {
            foreach (var after in new[] { false, true })
            {
                var one = new Env(s => s.AddScoped<IMigration>(_ => new Step("a", (c, _) => c.SaveCheckpointAsync("1"))).AddScoped<IMigration>(_ => new Step("b", (_, _) => Task.CompletedTask)));
                var hit = false;
                Func<Call, Task> fault = call =>
                {
                    if (call.Number != number)
                        return Task.CompletedTask;
                    hit = true;
                    throw new LostException("x");
                };
                if (after)
                    one.Faults.After = fault;
                else
                    one.Faults.Before = fault;
                var failure = await Record.ExceptionAsync(() => one.Migrations.RunAsync());
                if (!hit)
                {
                    Assert.Null(failure);
                    return;
                }

                Assert.True(failure is null or LostException or MigrationFailedException { InnerException: LostException }, failure?.ToString());
                one.Faults.Reset();
                if (failure is null)
                    one.Time.Advance(TimeSpan.FromMinutes(11));
                await one.Migrations.RunAsync();
                Assert.Empty(await one.Migrations.RunAsync());
            }
        }
    }

    [Fact]
    public async Task Runs_at_the_start_of_the_host()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        builder.Services.AddSingleton<IStorageBackend>(env.Tables);
        builder.Services.AddSingleton<IFileBackend>(env.Blobs);
        builder.Services.AddSentinelStorage().AddMigrationsOnStartup().AddScoped<IMigration>(_ => new Step("bad", (_, _) => throw new InvalidDataException()));
        using var host = builder.Build();
        await Assert.ThrowsAsync<MigrationFailedException>(() => host.StartAsync());
    }

    [Fact]
    public async Task Unregistered_store()
    {
        var exception = await Assert.ThrowsAsync<MigrationFailedException>(() => With(new Step("a", (c, _) =>
        {
            c.Store<Plain>();
            return Task.CompletedTask;
        })).Migrations.RunAsync());
        Assert.IsType<InvalidOperationException>(exception.InnerException);
    }

    [Fact]
    public async Task Reindex_of_old_records()
    {
        // Written by an app that knew no index.
        var old = env.Another(s => s.AddStore<User>("users", b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id).Index(u => u.Bio)));
        for (var i = 0; i < 230; i++)
            await old.Store<User>().AddAsync(new User($"t{i % 3}", $"{i:D3}", i % 2 == 0 ? $"{i}@x" : null, $"n{i}", i % 10, i));
        await env.Store<User>().AddAsync(new User("t0", "young", "y@x"));

        // Leftovers of crashes
        await env.Tables.ExecuteAsync("users", [new RowOperation(RowOperationKind.Insert, "~u(User)Email,gone:40x", "~",
            new Dictionary<string, object> { ["_pk"] = "t0", ["_rk"] = "(User)gone", ["_at"] = env.Time.GetUtcNow().AddDays(-1) })]);
        await env.Tables.ExecuteAsync("users", [new RowOperation(RowOperationKind.Insert, "t9", "~(User)uName,x", new Dictionary<string, object> { ["_rk"] = "(User)gone" })]);
        await env.Tables.ExecuteAsync("users", [new RowOperation(RowOperationKind.Insert, "t1", "~(User)uName,n1", new Dictionary<string, object> { ["_rk"] = "(User)gone" })]);
        await env.Tables.ExecuteAsync("users", [new RowOperation(RowOperationKind.Insert, "~n(User)", "~00|t0)(User)gone", new Dictionary<string, object> { ["_pk"] = "t0", ["_rk"] = "(User)gone" })]);

        var count = 0;
        Step Reindex(string id) => new(id, async (c, token) => count = await c.ReindexAsync<User>(token));
        Assert.Single((await env.Store<User>().LatestAsync(1000)).Items);
        env.Tables.ShortPages = 100;
        await With(Reindex("1")).Migrations.RunAsync();
        Assert.Equal(231, count);
        Invariants.Check(env);
        var etags = env.Tables.Rows("users").Select(r => r.ETag).ToList();
        await With(Reindex("2")).Migrations.RunAsync();
        Assert.Equal(etags, env.Tables.Rows("users").Select(r => r.ETag));
        env.Tables.ShortPages = null;

        var all = (await env.Store<User>().LatestAsync(1000)).Items;
        Assert.Equal("young", all[0].Value.Id);
        Assert.Equal(all.Skip(1).OrderBy(u => u.Value.Tenant).ThenBy(u => u.Value.Id), all.Skip(1));
        Assert.Null(all[1].AddedAt);
        await env.Store<User>().UpsertAsync(all[^1].Value with { Age = 77 });
        Assert.Equal(all[^1].Value.Id, (await env.Store<User>().In("t2").LatestAsync(1000)).Items[^1].Value.Id);
        await env.Store<User>().In("t2").DeleteAsync(all[^1].Value.Id);
        Invariants.Check(env);
    }

    [Fact]
    public async Task Writes_to_records_older_than_the_index()
    {
        var old = env.Another(s => s.AddStore<User>("users", b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id)));
        for (var i = 0; i < 4; i++)
            await old.Store<User>().AddAsync(new User("t", $"{i}", $"{i}@x", $"n{i}", i));
        var users = env.Store<User>();
        await users.UpsertAsync(new User("t", "0", "00@x", "n00", 5));
        await users.In("t").ModifyAsync("1", u => u with { Name = null });
        Assert.True(await users.In("t").DeleteAsync("2"));
        await users.In("t").BeginUnitOfWork().Upsert(new User("t", "3", null, "n2")).CommitAsync();
        await With(new Step("r", (c, t) => c.ReindexAsync<User>(t))).Migrations.RunAsync();
        Invariants.Check(env);
        Assert.Equal(3, await users.In("t").Query().CountAsync());
    }

    [Fact]
    public async Task Reindex_reports_shared_values()
    {
        var old = env.Another(s => s.AddStore<User>("users", b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id)));
        await old.Store<User>().AddAsync(new User("t", "1", "same@x"));
        await old.Store<User>().AddAsync(new User("u", "2", "Same@x"));
        var failure = await Assert.ThrowsAsync<MigrationFailedException>(() => With(new Step("1", (c, t) => c.ReindexAsync<User>(t))).Migrations.RunAsync());
        Assert.Equal("Email", Assert.IsType<UniqueConstraintException>(failure.InnerException).IndexName);

        await old.Store<User>().In("u").DeleteAsync("2");
        await old.Store<User>().AddAsync(new User("t", "3", null, "n"));
        await old.Store<User>().AddAsync(new User("t", "4", null, "n"));
        failure = await Assert.ThrowsAsync<MigrationFailedException>(() => With(new Step("1", (c, t) => c.ReindexAsync<User>(t))).Migrations.RunAsync());
        Assert.Equal("Name", Assert.IsType<UniqueConstraintException>(failure.InnerException).IndexName);
    }

    [Fact]
    public async Task Reindex_while_others_write()
    {
        var old = env.Another(s => s.AddStore<User>("users", b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id)));
        for (var number = 0; ; number++)
        {
            var one = new Env(Setup.Users);
            var ancient = one.Another(s => s.AddStore<User>("users", b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id)));
            for (var i = 0; i < 4; i++)
                await ancient.Store<User>().AddAsync(new User("t", $"{i}", $"{i}@x", $"n{i}", i));
            var hit = false;
            one.Faults.Reset();
            one.Faults.Before = async call =>
            {
                if (call.Number != number || hit)
                    return;
                hit = true;
                var users = one.Store<User>();
                await users.In("t").DeleteAsync("0");
                await users.UpsertAsync(new User("t", "1", "new1@x", "new1", 9));
                await users.In("t").ModifyAsync("2", u => u with { Email = null, Name = "n0" });
                await users.AddAsync(new User("t", "5", "0@x", "n1"));
                await users.AddAsync(new User("a", "5", "a@x", "n1"));
            };
            var other = one.Another(s =>
            {
                Setup.Users(s);
                s.AddScoped<IMigration>(_ => new Step("r", (c, t) => c.ReindexAsync<User>(t)));
            });
            await other.Migrations.RunAsync();
            one.Faults.Reset();
            if (!hit)
                return;
            try
            {
                Invariants.Check(one);
            }
            catch (Exception exception)
            {
                Assert.Fail($"at {number}: {exception.Message}");
            }
        }
    }
}
