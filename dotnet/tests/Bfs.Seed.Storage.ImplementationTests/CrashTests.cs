using Azure;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>Every scenario with a fault at every single backend call.</summary>
public sealed class CrashTests
{
    public enum Fault
    {
        FailBefore,
        LoseAnswer,
        CancelBefore,
        CancelAfter,
        DieBefore,
        DieAfter,
        DisguisedSuccess,
    }

    public sealed class Reindex : IMigration
    {
        public string Id => "reindex";

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => context.ReindexAsync<User>(cancellationToken);
    }

    private static readonly string Long = new('b', 40_000);

    public static async Task<Env> StartAsync()
    {
        var env = new Env(s =>
        {
            Setup.Users(s);
            s.AddMigration<Reindex>();
        });
        var users = env.Store<User>();
        await users.AddAsync(new User("t", "old", "old@x", "old", 1, 1)
        {
            Bio = Long, Photo = await env.Files.UploadTextAsync("photo"), Documents = [await env.Files.UploadTextAsync("d1"), await env.Files.UploadTextAsync("d2")],
        });
        await users.AddAsync(new User("t", "other", "other@x", "other", 2, 2));
        return env;
    }

    public static readonly Dictionary<string, Func<Env, FileRef[], CancellationToken, Task>> Scenarios = new()
    {
        ["add"] = (env, files, token) => env.Store<User>().AddAsync(New(files), token),
        ["upsert new"] = (env, files, token) => env.Store<User>().UpsertAsync(New(files), token),
        ["upsert old"] = (env, files, token) => env.Store<User>().UpsertAsync(New(files) with { Id = "old" }, token),
        ["replace"] = async (env, files, token) =>
        {
            if (await env.Store<User>().In("t").GetAsync("old", token) is { } old)
                await env.Store<User>().ReplaceAsync(New(files) with { Id = "old", Documents = [.. old.Value.Documents.Take(1), files[0]] }, old.ETag, token);
        },
        ["modify"] = (env, files, token) => env.Store<User>().In("t").ModifyAsync("old", u => u with { Email = "new@x", Photo = files[0], Documents = [.. u.Documents.Skip(1)] }, token),
        ["delete"] = (env, _, token) => env.Store<User>().In("t").DeleteAsync("old", cancellationToken: token),
        ["work"] = async (env, files, token) => await env.Store<User>().In("t").BeginUnitOfWork()
            .Add(New(files) with { Name = "old" })
            .Delete<User>("old")
            .Upsert(new User("t", "other", "another@x", "new"))
            .Add(new Note("t", "n", Long))
            .CommitAsync(token),
    };

    private static User New(FileRef[] files) => new("t", "new", "new@x", "new", 5, 5) { Bio = Long + "n", Photo = files[0], Documents = [files[1], files[1]] };

    public static TheoryData<string, Fault> Cases()
    {
        var data = new TheoryData<string, Fault>();
        foreach (var name in Scenarios.Keys)
        {
            foreach (var fault in Enum.GetValues<Fault>())
                data.Add(name, fault);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Fault_at_every_call(string scenario, Fault fault)
    {
        var run = Scenarios[scenario];
        for (var number = 0; ; number++)
        {
            var env = await StartAsync();
            FileRef[] files = [await env.Files.UploadTextAsync("f0"), await env.Files.UploadTextAsync("f1")];
            var before = await SnapshotAsync(env);

            env.Faults.Reset();
            using var source = new CancellationTokenSource();
            var hit = false;
            var committed = false;
            var wasAfterCommit = false;
            env.Faults.Before = call =>
            {
                if (call.Number == number)
                {
                    wasAfterCommit = committed;
                    hit = true;
                    if (fault == Fault.CancelBefore)
                        source.Cancel();
                }

                return (fault, call.Number - number) switch
                {
                    (Fault.FailBefore or Fault.DieBefore, 0) or (Fault.DieBefore or Fault.DieAfter, > 0) => throw new LostException($"before {call.Number}"),
                    _ => Task.CompletedTask,
                };
            };
            env.Faults.After = call =>
            {
                committed |= call.Operations?.Any(o => o.RowKey.StartsWith("(User)")) == true;
                if (call.Number != number)
                    return Task.CompletedTask;
                switch (fault)
                {
                    case Fault.CancelAfter:
                        source.Cancel();
                        throw new OperationCanceledException(source.Token);
                    case Fault.LoseAnswer or Fault.DieAfter:
                        throw new LostException("after");
                    case Fault.DisguisedSuccess when call.Method == "Execute":
                        var kind = call.Operations![0].Kind;
                        throw new RowOperationException(kind == RowOperationKind.Insert ? 409 : kind == RowOperationKind.Delete ? 404 : 412, 0);
                    default:
                        return Task.CompletedTask;
                }
            };

            Exception? exception = null;
            try
            {
                await run(env, files, source.Token);
            }
            catch (Exception caught)
            {
                exception = caught;
            }

            var calls = string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Table} {c.Detail}"));
            env.Faults.Reset();
            if (!hit)
            {
                Assert.Null(exception);
                return;
            }

            try
            {
                var context = env.Another();
                if (fault is not (Fault.CancelBefore or Fault.CancelAfter or Fault.DisguisedSuccess) && exception is not null)
                    Assert.IsType<LostException>(exception);
                if (fault is Fault.CancelBefore or Fault.CancelAfter && exception is not null)
                    Assert.IsType<OperationCanceledException>(exception, exactMatch: false);
                if (wasAfterCommit && fault != Fault.DisguisedSuccess)
                    Assert.Null(exception);

                var now = await SnapshotAsync(context);
                if (exception is null)
                    Assert.NotEqual(before, now);
                var dies = fault is Fault.DieAfter or Fault.DieBefore;
                Invariants.Check(env, strict: !dies && !wasAfterCommit && fault != Fault.DisguisedSuccess);
                await CheckFilesAsync(context, files, keepsNew: now == before);

                // Another process goes on.
                env.Time.Advance(TimeSpan.FromMinutes(6));
                if (now == before)
                    await run(context, files, CancellationToken.None);
                Assert.NotEqual(before, await SnapshotAsync(context));
                await CheckFilesAsync(context, files, keepsNew: false);

                env.Time.Advance(TimeSpan.FromHours(48));
                await context.Files.CleanupAsync();
                await context.Files.CleanupAsync();
                var used = await UsedAsync(context);
                Assert.Equal(used.Order(), env.Blobs.Names.Order());
                Assert.Equal(used.Order(), env.Tables.Rows("sentinelfiles").Select(r => (string)r.Columns["Name"]).Order());
                await context.Migrations.RunAsync();
                if (!dies && !wasAfterCommit)
                    Invariants.Check(env, strict: fault != Fault.DisguisedSuccess);
                else
                    Invariants.Check(env, strict: false);
                Assert.Equal(env.Tables.Rows("users").Count(r => r.RowKey.StartsWith("(User)")), env.Tables.Rows("users").Count(r => r.PartitionKey == "~n(User)"));
            }
            catch (Exception problem)
            {
                throw new InvalidOperationException($"{scenario}, {fault} at {number}: {exception?.GetType().Name} {problem.Message}\n{calls}", problem);
            }
        }
    }

    public static async Task<string> SnapshotAsync(Env env) => System.Text.Json.JsonSerializer.Serialize(
        (await env.Store<User>().In("t").Query().ToListAsync()).Select(u => u.Value).ToList())
        + string.Join(",", (await env.Store<Note>().In("t").Query().ToListAsync()).Select(u => u.Value));

    public static async Task<List<string>> UsedAsync(Env env) =>
        [.. (await env.Store<User>().QueryAllPartitions().AllowScan().ToListAsync())
            .SelectMany(u => u.Value.Documents.Append(u.Value.Photo).OfType<FileRef>()).Select(f => f.Name).Distinct()];

    internal static async Task CheckFilesAsync(Env env, FileRef[] files, bool keepsNew)
    {
        var used = await UsedAsync(env);
        if (keepsNew)
            used.AddRange(files.Select(f => f.Name));
        Assert.All(used, name => Assert.Contains(name, env.Blobs.Names));
    }
}
