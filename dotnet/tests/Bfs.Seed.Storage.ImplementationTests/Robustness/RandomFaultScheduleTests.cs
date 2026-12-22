using System.Text.RegularExpressions;

namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>
/// System invariants after random schedules of faults. Three processes write the same few records in rounds; every call to
/// storage of a process may fail before it took effect, lose its answer, be cancelled, or be the last thing the process does.
/// Faults also hit the reads and the cleanup that follow a fault, which single-fault tests never reach (B-8: "if it cannot
/// find out, it leaves them in place"). A cleanup, a reindex or a reader runs alongside. Between rounds the clock moves by
/// seconds, by more than <c>ClaimTimeout</c> or by more than the grace period of files.
/// </summary>
[Trait("Category", "Robustness")]
public sealed partial class RandomFaultScheduleTests
{
    private const int Rounds = 6;
    private static readonly string Long = new('b', 40_000);

    [Fact]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-1")]
    [Trait("Rule", "I-10")]
    [Trait("Rule", "F-11")]
    public void Records_index_rows_claims_and_files_agree_after_any_schedule_of_faults() =>
        Sim.RunSeeds(Sim.Schedules(150), (sim, seed) => RunAsync(sim, seed, repeatsAdds: false));

    /// <summary>The same, and AddAsync also meets records that exist, as when a caller repeats an add whose answer it has lost.</summary>
    [Fact]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "F-11")]
    public void Records_index_rows_claims_and_files_agree_also_when_adds_are_repeated() =>
        Sim.RunSeeds(Sim.Schedules(500), (sim, seed) => RunAsync(sim, seed, repeatsAdds: true));

    /// <summary>One seed, to repeat a failure of the tests above.</summary>
    [Theory]
    [InlineData(0, false)]
    [Trait("Rule", "B-8")]
    public void One_schedule(int seed, bool repeatsAdds) => Sim.Run(seed, sim => RunAsync(sim, seed, repeatsAdds));

    private static async Task RunAsync(Sim sim, int seed, bool repeatsAdds)
    {
        var random = sim.Random;
        var env = new Env(Setup.Users);
        sim.Idle = () =>
        {
            env.Time.Advance(TimeSpan.FromSeconds(1));
            return true;
        };
        var log = new List<string>();

        // The cleanup meets files in the order of their names, which the library draws at random. All files are uploaded
        // first and used in the order of their names, so a seed gives the same schedule every time. Those that no record
        // took within a day are deleted by the cleanup, as F-11 says.
        var uploaded = new List<FileRef>();
        for (var i = 0; i < 8; i++)
            uploaded.Add(await env.Files.UploadTextAsync($"file {i}"));
        uploaded.Sort((x, y) => string.CompareOrdinal(x.Name, y.Name));
        var pool = uploaded[..3];
        var added = 0;

        var rate = 3 + random.Next(3) * 3;
        var dead = new HashSet<int>();
        var tokens = new Dictionary<int, CancellationTokenSource>();
        string? violation = null;
        var reindexing = false;
        env.Faults.Before = call =>
        {
            var actor = Sim.Actor;
            if (env.Faults.Calls.Count > 50_000)
                throw new InvalidOperationException("More than 50,000 calls to storage: something goes round in circles.");
            if (actor == 0)
                return Task.CompletedTask;
            log.Add($"    {actor}: {call.Method} {call.Table} {call.Detail}");
            var roll = dead.Contains(actor) ? 0 : random.Next(100);
            if (roll < rate + 2)
            {
                if (roll >= rate)
                    dead.Add(actor);
                log.Add($"  {actor}: {(dead.Contains(actor) ? "dead" : "fails")} before {call.Method} {call.Table} {call.Detail}");
                return Task.FromException(new LostException("before"));
            }

            if (roll < rate + 4 && tokens.TryGetValue(actor, out var source))
            {
                log.Add($"  {actor}: cancelled before {call.Method} {call.Table} {call.Detail}");
                source.Cancel();
            }

            return Task.CompletedTask;
        };
        env.Faults.After = call =>
        {
            var actor = Sim.Actor;
            if (call.Method is "Execute" or "DeleteBlob" or "DeleteFile")
                violation ??= Consistency.Always(env, reindexing) is { } problem ? $"after {call.Method} {call.Table} {call.Detail} of {actor}: {problem}" : null;
            if (actor == 0)
                return Task.CompletedTask;
            var roll = random.Next(100);
            if (roll < rate + 2)
            {
                if (roll >= rate)
                    dead.Add(actor);
                log.Add($"  {actor}: {(dead.Contains(actor) ? "dies after" : "answer lost of")} {call.Method} {call.Table} {call.Detail}");
                return Task.FromException(new LostException("after"));
            }

            if (roll < rate + 4 && tokens.TryGetValue(actor, out var source))
            {
                log.Add($"  {actor}: cancelled after {call.Method} {call.Table} {call.Detail}");
                source.Cancel();
                return Task.FromException(new OperationCanceledException(source.Token));
            }

            return Task.CompletedTask;
        };

        try
        {
            for (var round = 0; round < Rounds; round++)
            {
                if (random.Next(2) == 0 && pool.Count < uploaded.Count)
                    pool.Add(uploaded[pool.Count]);
                var running = new List<Task>();
                for (var actor = 1; actor <= 4; actor++)
                {
                    var (name, work) = actor < 4 ? Write(env.Another(), random, pool, repeatsAdds ? null : $"new{added++}") : Alongside(env, random, round);

                    // While ReindexAsync runs, and after it has crashed, rows of its own may lie beside those of the records.
                    reindexing |= name == "reindex";
                    var (number, source) = (actor, new CancellationTokenSource());
                    dead.Remove(number);
                    tokens[number] = source;
                    running.Add(sim.Start(number, async () =>
                    {
                        var failure = await Record.ExceptionAsync(() => work(source.Token));
                        log.Add($"{number}: {name}: {failure?.GetType().Name ?? "ok"}");
                        var expected = failure is null or LostException or OperationCanceledException or StorageConflictException or FileInUseException or FileNotFoundException
                            || failure is MigrationLockedException or MigrationFailedException { InnerException: LostException } && name == "reindex";
                        violation ??= expected ? null : $"{name} of {number} threw {failure}";
                    }));
                }

                await Task.WhenAll(running);
                Assert.True(violation is null, violation);
                Check(Consistency.Always(env, reindexing));
                var pause = random.Next(5) switch { 0 => TimeSpan.Zero, 1 => TimeSpan.FromSeconds(20), 2 => TimeSpan.FromMinutes(3), 3 => TimeSpan.FromMinutes(6), _ => TimeSpan.FromHours(25) };
                log.Add($"-- {pause} later");
                env.Time.Advance(pause);
            }

            // The faults are over. Other processes go on: claims and locks run out, the cleanup and a reindex catch up.
            env.Faults.Reset();
            env.Time.Advance(TimeSpan.FromHours(49));
            var later = env.Another();
            await later.Files.CleanupAsync();
            await later.Files.CleanupAsync();
            await WriteRobustnessTests.ReindexAsync(env);
            Check(Consistency.Always(env));
            Check(Consistency.Settled(env));
            await WriteRobustnessTests.CheckIndexesAsync(later);
        }
        catch (Exception problem)
        {
            throw new InvalidOperationException($"fault rate {rate}%: {problem.Message}\n{string.Join('\n', log)}", problem);
        }
    }

    private static void Check(string? problem) => Assert.True(problem is null, problem);

    /// <param name="fresh">The key for an add that must not meet a record; null: adds use the keys of the other writes.</param>
    private static (string Name, Func<CancellationToken, Task> Work) Write(Env env, Random random, List<FileRef> pool, string? fresh)
    {
        var users = env.Store<User>();
        var (tenant, id) = random.Next(3) switch { 0 => ("t", "1"), 1 => ("t", "2"), _ => ("u", "1") };
        FileRef? File() => random.Next(3) == 0 ? null : pool[random.Next(pool.Count)];
        User Make(string tenant, string id)
        {
            var photo = File();
            var document = File();
            return new User(
                tenant, id,
                random.Next(4) switch { 0 => null, 1 => "a@x", 2 => " A@X ", _ => "b@x" },
                random.Next(3) switch { 0 => null, 1 => "n1", _ => "n2" },
                random.Next(3) switch { 0 => null, 1 => 1, _ => 2 },
                random.Next(3))
            {
                Bio = random.Next(3) switch { 0 => null, 1 => "short", _ => Long + random.Next(10) },
                Photo = photo,
                Documents = document is null || document.Name == photo?.Name ? [] : [document],
            };
        }

        var value = Make(tenant, id);
        var second = Make("t", "2");
        var description = $"({tenant}, {id}) email {value.Email ?? "null"}, name {value.Name ?? "null"}, bio {value.Bio?.Length ?? 0}, files {string.Join("+", value.Documents.Append(value.Photo).OfType<FileRef>().Select(f => pool.IndexOf(f)))}";
        return random.Next(7) switch
        {
            0 => ($"add {description}{(fresh is null ? "" : " as " + fresh)}", token => users.AddAsync(fresh is null ? value : value with { Id = fresh }, token)),
            1 or 2 => ($"upsert {description}", token => users.UpsertAsync(value, token)),
            3 => ($"replace {description}", async token =>
            {
                if (await users.In(tenant).GetAsync(id, token) is { } read)
                    await users.ReplaceAsync(value, read.ETag, token);
            }),
            4 => ($"modify {description}", token => users.In(tenant).ModifyAsync(id, u => u with { Email = value.Email, Photo = value.Photo, Bio = value.Bio, Score = u.Score + 1 }, token)),
            5 => ($"delete ({tenant}, {id})", token => users.In(tenant).DeleteAsync(id, cancellationToken: token)),
            _ => ($"work: upsert {description} as (t, 1), {(second.Age == 1 ? "delete" : "upsert")} (t, 2), note", token =>
            {
                var work = users.In("t").BeginUnitOfWork().Upsert(value with { Tenant = "t", Id = "1" });
                work = second.Age == 1 || Names(value).Overlaps(Names(second)) ? work.Delete<User>("2") : work.Upsert(second with { Email = second.Email == value.Email ? null : second.Email, Name = second.Name == value.Name ? null : second.Name });
                return work.Upsert(new Note("t", "n", Long)).CommitAsync(token);
            }),
        };

        static HashSet<string> Names(User user) => [.. user.Documents.Append(user.Photo).OfType<FileRef>().Select(f => f.Name)];
    }

    private static (string Name, Func<CancellationToken, Task> Work) Alongside(Env env, Random random, int round)
    {
        switch (random.Next(4))
        {
            case 0:
                return ("cleanup", token => env.Another().Files.CleanupAsync(token));
            case 1:
                var migrating = env.Another(s =>
                {
                    Setup.Users(s);
                    s.AddScoped<IMigration>(_ => new Reindex($"reindex-{round}"));
                });
                return ("reindex", token => migrating.Migrations.RunAsync(token));
            case 2:
                return ("read", async token =>
                {
                    var users = env.Another().Store<User>();
                    var latest = (await users.LatestAsync(100, cancellationToken: token)).Items;
                    Assert.Equal(latest.Count, latest.Select(u => (u.Value.Tenant, u.Value.Id)).Distinct().Count());
                    if (await users.FindByUniqueAsync("Email", "a@x", token) is { } found)
                        Assert.Equal("a@x", found.Value.Email!.Trim().ToLowerInvariant());
                    Assert.All(await users.In("t").Query().Where(u => u.Age == 1).ToListAsync(token), u => Assert.Equal(1, u.Value.Age));
                });
            default:
                return ("nothing", _ => Task.CompletedTask);
        }
    }

    private sealed class Reindex(string id) : IMigration
    {
        public string Id => id;

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => context.ReindexAsync<User>(cancellationToken);
    }

    /// <summary>What must hold for the rows and files of <see cref="Setup.Users"/>, read from the fakes directly.</summary>
    internal static partial class Consistency
    {
        /// <summary>At every moment, also in the middle of writes and after crashes; null if it holds.</summary>
        /// <param name="env">Storage.</param>
        /// <param name="reindexing">ReindexAsync writes rows for records as it has read them and removes them again if the record has changed (G-5).</param>
        public static string? Always(Env env, bool reindexing = false)
        {
            var rows = env.Tables.Rows("users");
            var users = rows.Where(r => r.RowKey.StartsWith("(User)", StringComparison.Ordinal) && !r.PartitionKey.StartsWith('~')).ToList();
            var index = rows.Where(r => r.RowKey.StartsWith("~(User)", StringComparison.Ordinal) && !r.PartitionKey.StartsWith('~')).ToList();

            // I-1: index rows change in the batch of their record.
            if (!reindexing && index.FirstOrDefault(i => !users.Any(u => u.PartitionKey == i.PartitionKey && u.RowKey == (string)i.Columns["_rk"])) is { } orphan)
                return $"I-1: index row {orphan.PartitionKey}|{orphan.RowKey} without its record";
            foreach (var user in users)
            {
                var own = index.Where(i => i.PartitionKey == user.PartitionKey && (string)i.Columns["_rk"] == user.RowKey).ToList();
                var name = user.Columns.GetValueOrDefault("Name") as string;
                var needed = name is null ? 3 : 4;
                if (own.Count < needed || own.Count > needed && !reindexing || name is not null && !own.Any(o => o.RowKey == "~(User)uName," + name))
                    return $"I-1: {Id(user)} has the index rows {string.Join(", ", own.Select(o => o.RowKey))}";

                // I-10, I-11: the claim is written before the record, and a claim whose record has the value is never taken over.
                if (user.Columns.GetValueOrDefault("Email") is string email
                    && !rows.Any(r => r.PartitionKey == "~u(User)Email," + Normal(email).Replace("@", ":40", StringComparison.Ordinal) && Owns(r, user)))
                    return $"I-10: {Id(user)} has the email {email} without the claim";

                // M-6: the blob is written before the row and deleted after it.
                if (user.Columns.GetValueOrDefault("_overflow") is string notes
                    && notes.Split(';').Select(n => n.Split(':')[1]).FirstOrDefault(n => !env.Tables.Blobs.ContainsKey("sentinel-overflow/" + n)) is { } blob)
                    return $"M-6: {Id(user)} refers to the blob {blob}, which does not exist";

                // F-11: no file a record has is lost.
                if (Files(user).FirstOrDefault(f => !env.Blobs.Names.Contains(f)) is { } file)
                    return $"F-11: {Id(user)} has the file {file}, which does not exist";
            }

            // I-4, I-8, F-8: one record per value and per file.
            if (users.Where(u => u.Columns.ContainsKey("Email")).GroupBy(u => Normal((string)u.Columns["Email"])).FirstOrDefault(g => g.Count() > 1) is { } twins)
                return $"I-8: {string.Join(" and ", twins.Select(Id))} have the email {twins.Key}";
            if (users.Where(u => u.Columns.ContainsKey("Name")).GroupBy(u => (u.PartitionKey, u.Columns["Name"])).FirstOrDefault(g => g.Count() > 1) is { } namesakes)
                return $"I-4: {string.Join(" and ", namesakes.Select(Id))} have the name {namesakes.Key.Item2}";
            if (users.SelectMany(u => Files(u).Select(f => (File: f, User: u))).GroupBy(f => f.File).FirstOrDefault(g => g.Count() > 1) is { } shared)
                return $"F-8: {string.Join(" and ", shared.Select(s => Id(s.User)))} have the file {shared.Key}";
            return null;
        }

        /// <summary>Once no write runs, everything has timed out, and cleanup and reindex have run without faults; null if it holds.</summary>
        public static string? Settled(Env env)
        {
            var rows = env.Tables.Rows("users");
            var users = rows.Where(r => r.RowKey.StartsWith("(User)", StringComparison.Ordinal) && !r.PartitionKey.StartsWith('~')).ToList();

            // I-11, G-5: no claim is left that no record needs.
            var claims = rows.Where(r => r.PartitionKey.StartsWith("~u", StringComparison.Ordinal)).ToList();
            if (claims.Count != users.Count(u => u.Columns.ContainsKey("Email")))
                return $"I-11: {claims.Count} claims for {users.Count(u => u.Columns.ContainsKey("Email"))} records with an email: {string.Join(", ", claims.Select(c => c.PartitionKey))}";

            // N-7, N-9: one row per record, and no leftover.
            var listed = rows.Where(r => r.PartitionKey.StartsWith("~n", StringComparison.Ordinal)).ToList();
            if (listed.Count != users.Count || users.FirstOrDefault(u => !listed.Any(l => Owns(l, u))) is not null)
                return $"N-7: {listed.Count} rows list {users.Count} records";

            // F-11: no file is left behind for good, and none that a record has is gone. (Rows of the tracking table are not
            // compared: a write that lost a conflict can leave one for a file that is gone, which the spec does not rule out.)
            var used = users.SelectMany(Files).Order().ToList();
            return used.SequenceEqual(env.Blobs.Names.Order()) ? null : $"F-11: the records have {used.Count} files, storage holds {env.Blobs.Names.Count}";
        }

        private static string Id(TableRow user) => $"({user.PartitionKey}, {user.RowKey})";

        private static string Normal(string email) => email.Trim().ToLowerInvariant();

        private static bool Owns(TableRow row, TableRow user) =>
            row.Columns.GetValueOrDefault("_pk") as string == user.PartitionKey && row.Columns.GetValueOrDefault("_rk") as string == user.RowKey;

        private static IEnumerable<string> Files(TableRow user) =>
            new[] { "Photo", "Documents" }.SelectMany(c => FileName().Matches(user.Columns.GetValueOrDefault(c) as string ?? "").Select(m => m.Groups[1].Value)).Distinct();

        [GeneratedRegex("\"name\":\"([0-9a-f]{32})\"")]
        private static partial Regex FileName();
    }
}
