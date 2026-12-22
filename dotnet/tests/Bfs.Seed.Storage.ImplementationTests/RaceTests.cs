using Azure;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>A second instance does its whole work between any two calls of the first.</summary>
public sealed class RaceTests
{
    public static TheoryData<string, string, int> Cases()
    {
        var data = new TheoryData<string, string, int>();
        foreach (var first in CrashTests.Scenarios.Keys)
        {
            foreach (var second in CrashTests.Scenarios.Keys.Concat(["take value", "take file", "cleanup", "reindex", "delete new", "latest"]))
            {
                data.Add(first, second, 0);
                data.Add(first, second, 6);
                if (second is "cleanup" or "take file")
                    data.Add(first, second, 60 * 25);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Second_instance_between_calls(string first, string second, int minutes)
    {
        for (var number = 0; ; number++)
        {
            var env = await CrashTests.StartAsync();
            FileRef[] files = [await env.Files.UploadTextAsync("f0"), await env.Files.UploadTextAsync("f1")];
            var other = env.Another();
            env.Faults.Reset();
            var hit = false;
            var atCommit = false;
            Exception? secondFailure = null;
            env.Faults.Before = async call =>
            {
                if (call.Number != number || hit)
                    return;
                hit = true;
                atCommit = call.Operations?[0].RowKey.StartsWith("(User)") == true;
                env.Faults.Calls.Add(new Call(-1, "---- second", "", ""));
                env.Time.Advance(TimeSpan.FromMinutes(minutes));
                secondFailure = await Record.ExceptionAsync(() => RunSecondAsync(other, second, files));
                env.Faults.Calls.Add(new Call(-1, "---- end", "", secondFailure?.Message ?? "ok"));
            };
            var firstFailure = await Record.ExceptionAsync(() => CrashTests.Scenarios[first](env, files, CancellationToken.None));
            var calls = string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Table} {c.Detail}"));
            env.Faults.Reset();
            if (!hit)
                return;

            // Nothing can help if the commit itself takes longer than a claim lives and somebody uses that.
            if (atCommit && (second == "take value" && minutes > 0 || second == "cleanup" && minutes > 60 && first != "delete"))
                continue;
            try
            {
                foreach (var failure in new[] { firstFailure, secondFailure })
                    Assert.True(failure is null or StorageConflictException or FileInUseException or FileNotFoundException, failure?.ToString());
                if (second is "latest" or "reindex" or "cleanup")
                    Assert.Null(secondFailure);
                if (second is "latest" or "reindex" || second == "cleanup" && minutes < 60)
                    Assert.Null(firstFailure);
                Invariants.Check(env, strict: false);
                await CrashTests.CheckFilesAsync(env, files, keepsNew: false);
                await CheckIndexesAsync(env);

                env.Time.Advance(TimeSpan.FromHours(49));
                await other.Files.CleanupAsync();
                await other.Files.CleanupAsync();
                var used = await CrashTests.UsedAsync(env);
                Assert.Equal(used.Order(), env.Blobs.Names.Order());
                Assert.Equal(used.Order(), env.Tables.Rows("sentinelfiles").Select(r => (string)r.Columns["Name"]).Order());
                Invariants.Check(env, strict: true);
            }
            catch (Exception problem)
            {
                throw new InvalidOperationException($"{first}/{second} at {number}: {firstFailure?.GetType().Name}, {secondFailure?.GetType().Name} {problem.Message}\n{calls}", problem);
            }
        }
    }

    private static async Task CheckIndexesAsync(Env env)
    {
        var users = env.Store<User>();
        foreach (var user in await users.In("t").Query().ToListAsync())
        {
            if (user.Value.Email is { } email)
                Assert.Equal(user.Value.Id, (await users.FindByUniqueAsync("Email", email))!.Value.Id);
            if (user.Value.Name is { } name)
                Assert.Equal(user.Value.Id, (await users.In("t").FindByUniqueAsync("Name", name))!.Value.Id);
        }

        Assert.Equal((await users.QueryAllPartitions().AllowScan().CountAsync()), (await users.LatestAsync(100)).Items.Count);
    }

    private static Task RunSecondAsync(Env env, string name, FileRef[] files) => name switch
    {
        "take value" => env.Store<User>().AddAsync(new User("t2", "x", "new@x")),
        "take file" => env.Store<User>().AddAsync(new User("t2", "x") { Photo = files[0] }),
        "cleanup" => env.Files.CleanupAsync(),
        "reindex" => env.Migrations.RunAsync(),
        "delete new" => env.Store<User>().In("t").DeleteAsync("new"),
        "latest" => env.Store<User>().LatestAsync(10),
        _ => CrashTests.Scenarios[name](env, files, CancellationToken.None),
    };
}
