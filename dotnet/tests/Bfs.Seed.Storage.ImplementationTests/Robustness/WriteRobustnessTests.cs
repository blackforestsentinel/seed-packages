namespace Bfs.Seed.Storage.ImplementationTests.Robustness;

/// <summary>
/// SPEC B-8 and M-6 where a fault and another instance come together: the write of one instance took effect but its answer
/// is lost, and before the library reads the row again, a second instance has done its whole work.
/// </summary>
[Trait("Category", "Robustness")]
public sealed class WriteRobustnessTests
{
    public enum Fault
    {
        LoseAnswer,
        CancelAfter,
    }

    private static readonly string Long = new('b', 40_000);

    private static readonly string[] Seconds = ["add", "upsert old", "modify", "delete", "work", "take value", "take file", "cleanup", "reindex", "delete new", "latest"];

    /// <summary>
    /// The cases of one of three groups, which run side by side. By default every pair with a lost answer, and the slower
    /// variants (a clock that moves on by more than ClaimTimeout, a cancellation) for the seconds that write the same record
    /// or want its value; with SENTINEL_STORAGE_ROBUST_SCHEDULES above 1 the whole matrix.
    /// </summary>
    public static TheoryData<string, string, Fault, int> Cases(int group)
    {
        var all = Sim.Schedules(1) > 1;
        var data = new TheoryData<string, string, Fault, int>();
        foreach (var first in CrashTests.Scenarios.Keys.Where((_, i) => i % 3 == group))
        {
            foreach (var second in Seconds)
            {
                data.Add(first, second, Fault.LoseAnswer, 0);
                if (all || second is "take value" or "upsert old")
                    data.Add(first, second, Fault.LoseAnswer, 6);
                if (all || second is "delete new" or "delete")
                    data.Add(first, second, Fault.CancelAfter, 0);
            }
        }

        return data;
    }

    /// <summary>
    /// B-8: after the lost answer the library decides by the row as it is then, which the second instance may have replaced or
    /// deleted. Whatever it finds, records, index rows, claims, rows of N-7 and files agree afterwards.
    /// </summary>
    internal static async Task SecondInstanceBetweenLostAnswerAndReadingAgainAsync(string first, string second, Fault fault, int minutes)
    {
        for (var number = 0; ; number++)
        {
            var env = await CrashTests.StartAsync();
            FileRef[] files = [await env.Files.UploadTextAsync("f0"), await env.Files.UploadTextAsync("f1")];
            var other = env.Another();
            env.Faults.Reset();
            using var source = new CancellationTokenSource();
            var hit = false;
            Exception? secondFailure = null;
            env.Faults.After = async call =>
            {
                if (call.Number != number || hit)
                    return;
                hit = true;
                env.Faults.Calls.Add(new Call(-1, "---- answer lost, second", "", ""));
                env.Time.Advance(TimeSpan.FromMinutes(minutes));
                secondFailure = await Record.ExceptionAsync(() => RunSecondAsync(other, second, files));
                env.Faults.Calls.Add(new Call(-1, "---- end", "", secondFailure?.Message ?? "ok"));
                if (fault == Fault.CancelAfter)
                {
                    source.Cancel();
                    throw new OperationCanceledException(source.Token);
                }

                throw new LostException($"answer of call {number}");
            };
            var firstFailure = await Record.ExceptionAsync(() => CrashTests.Scenarios[first](env, files, source.Token));
            var calls = string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Table} {c.Detail}"));
            env.Faults.Reset();
            if (!hit)
                return;

            try
            {
                // B-6: the exception of the backend passes through unchanged, or the call was part of the cleanup after the commit.
                if (fault == Fault.LoseAnswer)
                    Assert.True(firstFailure is null or LostException, firstFailure?.ToString());
                else
                    Assert.True(firstFailure is null or OperationCanceledException, firstFailure?.ToString());
                Assert.True(secondFailure is null or StorageConflictException or FileInUseException or FileNotFoundException, secondFailure?.ToString());
                if (second is "latest" or "reindex" or "cleanup")
                    Assert.Null(secondFailure);

                Invariants.Check(env, strict: false);
                await CrashTests.CheckFilesAsync(env, files, keepsNew: false);
                await CheckIndexesAsync(env);

                // Another process goes on much later: claims have run out, the cleanup and a reindex have caught up.
                env.Time.Advance(TimeSpan.FromHours(49));
                await other.Files.CleanupAsync();
                await other.Files.CleanupAsync();
                var used = await CrashTests.UsedAsync(env);
                Assert.Equal(used.Order(), env.Blobs.Names.Order());
                Assert.Equal(used.Order(), env.Tables.Rows("sentinelfiles").Select(r => (string)r.Columns["Name"]).Order());
                await ReindexAsync(env);
                Invariants.Check(env, strict: true);
                await CheckIndexesAsync(env);
            }
            catch (Exception problem)
            {
                throw new InvalidOperationException($"{first}/{second}, {fault} at {number}, {minutes} min: {firstFailure?.GetType().Name}, {secondFailure?.GetType().Name} {problem.Message}\n{calls}", problem);
            }
        }
    }

    /// <summary>
    /// A caller repeats an add, say after a timeout, although the first one took effect. The batch is rejected (I-7), and the
    /// read that follows it fails once. Nothing else goes wrong.
    /// </summary>
    private static async Task<Exception?> RepeatAddWithOneFailedReadAsync(Env env, User user)
    {
        var rejected = false;
        env.Faults.Before = call =>
        {
            if (call.Method == "Execute" && call.Operations!.Any(o => o.RowKey == "(User)" + user.Id))
            {
                rejected = true;
            }
            else if (rejected && call is { Method: "Get", Table: "users" } && call.Detail == $"{user.Tenant}|(User){user.Id}")
            {
                rejected = false;
                return Task.FromException(new LostException("read after the rejected batch"));
            }

            return Task.CompletedTask;
        };
        var failure = await Record.ExceptionAsync(() => env.Store<User>().AddAsync(user));
        var calls = string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Table} {c.Detail}"));
        env.Faults.Reset();
        Assert.True(failure is DuplicateKeyException or LostException, $"{failure}\n{calls}");
        return failure;
    }

    [Fact]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "B-8")]
    public async Task An_add_of_an_existing_record_that_cannot_read_again_keeps_the_claim_of_the_record()
    {
        var env = new Env(Setup.Users);
        var users = env.Store<User>();
        var user = new User("t", "1", "a@x");
        await users.AddAsync(user);

        // The claim is older than ClaimTimeout, so the add may use it again for this record (I-12).
        env.Time.Advance(TimeSpan.FromMinutes(6));
        await RepeatAddWithOneFailedReadAsync(env, user);

        // B-8: what cannot be found out is left in place. I-11: a claim whose record has the value is never taken over.
        var taken = await Record.ExceptionAsync(() => env.Another().Store<User>().AddAsync(new User("t2", "x", "a@x")));
        Assert.True(taken is UniqueConstraintException, $"I-8: another record got the email of (t, 1): {taken?.ToString() ?? "no exception"}");
        Assert.Equal("1", (await users.FindByUniqueAsync("Email", "a@x"))?.Value.Id);
    }

    [Fact]
    [Trait("Rule", "F-11")]
    [Trait("Rule", "B-8")]
    public async Task An_add_of_an_existing_record_that_cannot_read_again_keeps_the_files_of_the_record()
    {
        var env = new Env(Setup.Users);
        var users = env.Store<User>();
        var photo = await env.Files.UploadTextAsync("photo");
        var user = new User("t", "1") { Photo = photo };
        await users.AddAsync(user);
        await RepeatAddWithOneFailedReadAsync(env, user);

        // F-11: the cleanup never deletes a file a record has.
        var state = env.Tables.Rows("sentinelfiles").Single().Columns["State"];
        env.Time.Advance(TimeSpan.FromHours(25));
        await env.Another().Files.CleanupAsync();
        Assert.True(env.Blobs.Names.Contains(photo.Name), $"F-11: the cleanup deleted the file of (t, 1); after the add its tracking row said {state}.");
        Assert.Equal("photo", await env.Files.ReadTextAsync((await users.In("t").GetAsync("1"))!.Value.Photo!));

        // F-8, F-15: and it still belongs to that record.
        await Assert.ThrowsAsync<FileInUseException>(() => users.AddAsync(new User("t", "2") { Photo = photo }));
        await Assert.ThrowsAsync<FileInUseException>(() => env.Files.DeleteAsync(photo));
    }

    /// <summary>Runs ReindexAsync once more, by another process.</summary>
    internal static async Task ReindexAsync(Env env)
    {
        var again = env.Another(s =>
        {
            Setup.Users(s);
            s.AddMigration<ReindexAgain>();
        });
        Assert.Single(await again.Migrations.RunAsync());
    }

    internal static async Task CheckIndexesAsync(Env env)
    {
        var users = env.Store<User>();
        var all = await users.QueryAllPartitions().AllowScan().ToListAsync();
        foreach (var user in all)
        {
            if (user.Value.Email is { } email)
                Assert.Equal((user.Value.Tenant, user.Value.Id), (await users.FindByUniqueAsync("Email", email)) is { } found ? (found.Value.Tenant, found.Value.Id) : default);
            if (user.Value.Name is { } name)
                Assert.Equal(user.Value.Id, (await users.In(user.Value.Tenant).FindByUniqueAsync("Name", name))?.Value.Id);
        }

        Assert.Equal(all.Count, all.Select(u => u.Value.Email ?? u.Value.Tenant + "/" + u.Value.Id).Distinct().Count());
        Assert.Equal(all.Select(u => (u.Value.Tenant, u.Value.Id)).Order(), (await users.LatestAsync(100)).Items.Select(u => (u.Value.Tenant, u.Value.Id)).Order());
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

    public sealed class ReindexAgain : IMigration
    {
        public string Id => "reindex-again";

        public Task UpAsync(IMigrationContext context, CancellationToken cancellationToken) => context.ReindexAsync<User>(cancellationToken);
    }

    public static TheoryData<string, string> Reads()
    {
        var data = new TheoryData<string, string>();
        foreach (var read in new[] { "get", "get many", "scan", "index", "ordered by index", "unique in partition", "unique in table", "latest", "latest in partition", "all partitions", "page", "first", "count", "modify", "modify to null" })
        {
            foreach (var change in new[] { "another long text", "a short text", "deleted", "another long text and index value" })
                data.Add(read, change);
        }

        return data;
    }

    /// <summary>
    /// M-6 for every way to read: the reader has the row, and before it gets the blob another instance writes the record and
    /// so deletes that blob. The reader returns the record as it is now, complete, or leaves it out if it is gone or matches no more (Q-12).
    /// </summary>
    [Theory]
    [MemberData(nameof(Reads))]
    [Trait("Rule", "M-6")]
    public async Task A_read_whose_blob_a_concurrent_write_deleted_returns_the_record_as_it_is_now(string read, string change)
    {
        var env = new Env(Setup.Users);
        var users = env.Store<User>();
        var theirs = env.Another().Store<User>();
        var old = new User("t", "1", "a@x", "n", 1, 5) { Bio = Long + "old" };
        await users.AddAsync(old);
        await users.AddAsync(new User("t", "2", "b@x", "m", 1, 6) { Bio = Long + "two" });
        var now = change switch
        {
            "another long text" => old with { Bio = Long + "new" },
            "a short text" => old with { Bio = "short" },
            "another long text and index value" => old with { Bio = Long + "new", Age = 2, Score = 7 },
            _ => null,
        };

        // Readers load several records at a time, so the other instance must come in at the blob of this record.
        var blob = ((string)env.Tables.Rows("users").Single(r => r.RowKey == "(User)1").Columns["_overflow"]).Split(':')[1];
        env.Faults.Reset();
        var done = false;
        Azure.ETag? written = null;
        env.Faults.Before = async call =>
        {
            if (done || call.Method != "ReadBlob" || call.Detail != blob)
                return;
            done = true;
            env.Faults.Calls.Add(new Call(-1, "---- the other instance writes", "", ""));
            if (now is null)
                await theirs.In("t").DeleteAsync("1");
            else
                written = (await theirs.UpsertAsync(now)).ETag;
            env.Faults.Calls.Add(new Call(-1, "---- end", "", ""));
        };

        var partition = users.In("t");
        var count = -1;
        IEnumerable<Stored<User>?> result = [];
        var failure = await Record.ExceptionAsync(async () => result = read switch
        {
            "get" => [await partition.GetAsync("1")],
            "get many" => await partition.GetManyAsync(["1", "2"]),
            "scan" => await partition.Query().ToListAsync(),
            "index" => await partition.Query().Where(u => u.Age == 1).ToListAsync(),
            "ordered by index" => await partition.Query().OrderBy(u => u.Age).ToListAsync(),
            "unique in partition" => [await partition.FindByUniqueAsync("Name", "n")],
            "unique in table" => [await users.FindByUniqueAsync("Email", "a@x")],
            "latest" => (await users.LatestAsync(10)).Items,
            "latest in partition" => (await partition.LatestAsync(10)).Items,
            "all partitions" => await users.QueryAllPartitions().AllowScan().ToListAsync(),
            "page" => (await partition.Query().PageAsync(2)).Items,
            "first" => [await partition.Query().Where(u => u.Score < 6).FirstOrDefaultAsync()],
            "count" => Count(count = await partition.Query().Where(u => u.Age == 1).CountAsync()),
            "modify" => [await partition.ModifyAsync("1", u => u with { Score = u.Score + 100 })],
            _ => [await partition.ModifyAsync("1", _ => null)],
        });
        var calls = string.Join("\n", env.Faults.Calls.Select(c => $"{c.Number} {c.Method} {c.Table} {c.Detail}"));
        env.Faults.Reset();
        var what = $"{read}, record {change} while the reader had its row:\n{calls}\n";
        Assert.True(done, $"{what}The read was expected to need the blob.");
        Assert.True(failure is null, $"{what}M-6: the caller notices nothing of blobs, but: {failure}");

        // Q-12 and the conditions of the queries: what the record is now decides whether it is returned.
        var matches = now is not null && read switch
        {
            "index" or "count" => now.Age == 1,
            "first" => now.Score < 6,
            _ => true,
        };
        if (read == "count")
        {
            Assert.True(count == (matches ? 2 : 1), $"{what}Q-15: {count} matches counted");
            return;
        }

        var found = result.Where(r => r?.Value.Id == "1").ToList();
        if (read == "first" && !matches)
        {
            Assert.True(found.Count == 0, $"{what}The record matches no more.");
            return;
        }

        Assert.True(found.Count == (matches ? 1 : 0), $"{what}The record was returned {found.Count} times.");
        if (!matches)
            return;
        var expected = read == "modify" ? now! with { Score = now.Score + 100 } : now!;
        var actual = found[0]!.Value;
        Assert.True((expected.Bio, expected.Age, expected.Score, expected.Email, expected.Name) == (actual.Bio, actual.Age, actual.Score, actual.Email, actual.Name),
            $"{what}M-6: the old text is gone with its blob, so only the record as it is now can be returned, complete. Bio has {actual.Bio?.Length} characters ending in {actual.Bio?[^3..]}, age {actual.Age}, score {actual.Score}.");

        // W-1, Q-8: the ETag is that of the record as it is in storage.
        var stored = (await theirs.In("t").GetAsync("1"))!;
        Assert.True(stored.ETag == found[0]!.ETag, $"{what}The ETag returned is not that of the record.");
        if (read != "modify")
            Assert.Equal(written, found[0]!.ETag);
        Invariants.Check(env);

        static IEnumerable<Stored<User>?> Count(int _) => [];
    }
}

/// <summary>SPEC B-8 with a second instance, see <see cref="WriteRobustnessTests.SecondInstanceBetweenLostAnswerAndReadingAgainAsync"/>.</summary>
[Trait("Category", "Robustness")]
public sealed class LostAnswerRaceTests1
{
    [Theory]
    [MemberData(nameof(WriteRobustnessTests.Cases), 0, MemberType = typeof(WriteRobustnessTests))]
    [Trait("Rule", "B-8")]
    public Task A_second_instance_between_a_lost_answer_and_reading_again(string first, string second, WriteRobustnessTests.Fault fault, int minutes) =>
        WriteRobustnessTests.SecondInstanceBetweenLostAnswerAndReadingAgainAsync(first, second, fault, minutes);
}

/// <summary>SPEC B-8 with a second instance, see <see cref="WriteRobustnessTests.SecondInstanceBetweenLostAnswerAndReadingAgainAsync"/>.</summary>
[Trait("Category", "Robustness")]
public sealed class LostAnswerRaceTests2
{
    [Theory]
    [MemberData(nameof(WriteRobustnessTests.Cases), 1, MemberType = typeof(WriteRobustnessTests))]
    [Trait("Rule", "B-8")]
    public Task A_second_instance_between_a_lost_answer_and_reading_again(string first, string second, WriteRobustnessTests.Fault fault, int minutes) =>
        WriteRobustnessTests.SecondInstanceBetweenLostAnswerAndReadingAgainAsync(first, second, fault, minutes);
}

/// <summary>SPEC B-8 with a second instance, see <see cref="WriteRobustnessTests.SecondInstanceBetweenLostAnswerAndReadingAgainAsync"/>.</summary>
[Trait("Category", "Robustness")]
public sealed class LostAnswerRaceTests3
{
    [Theory]
    [MemberData(nameof(WriteRobustnessTests.Cases), 2, MemberType = typeof(WriteRobustnessTests))]
    [Trait("Rule", "B-8")]
    public Task A_second_instance_between_a_lost_answer_and_reading_again(string first, string second, WriteRobustnessTests.Fault fault, int minutes) =>
        WriteRobustnessTests.SecondInstanceBetweenLostAnswerAndReadingAgainAsync(first, second, fault, minutes);
}
