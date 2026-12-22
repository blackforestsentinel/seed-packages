namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// Everything at once, as an app uses it: records with files, a text that overflows, a plain index, a value unique
/// in the table and newest first across partitions, changed together in one unit of work with a second kind.
/// </summary>
[Trait("Area", "Combined")]
public abstract class CombinedTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    private TestHost NewHost() => Host(s => s.AddNewsroom(Table));

    private async Task<bool> ExistsAsync(FileRef file) => await RawFiles.GetSizeAsync(Env.FilesContainer, file.Name) is not null;

    [StorageFact]
    [Trait("Rule", "U-1")]
    [Trait("Rule", "I-9")]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "F-9")]
    [Trait("Rule", "N-7")]
    public async Task One_unit_of_work_changes_records_with_files_long_texts_global_values_and_creation_order()
    {
        var host = NewHost();
        var setup = await Newsroom.ArrangeAsync(host, Time);
        var articles = host.Store<Article>();
        Check.Sequence(setup.Before, await Newsroom.StateAsync(host), "Articles and remarks before the unit of work.");
        await Newsroom.AssertSoundAsync(host, "Before the unit of work");
        Check.Sequence(["other/1", "acme/2", "acme/1"], (await articles.LatestAsync(10)).Items.Select(Newsroom.Name), "Articles across partitions before the unit of work, newest first.");

        await Newsroom.PublishAsync(host, setup);

        var reader = NewHost();
        Check.Sequence(setup.After, await Newsroom.StateAsync(reader), "Articles and remarks after the unit of work, read by another instance.");
        await Newsroom.AssertSoundAsync(reader, "After the unit of work");
        Check.Sequence(["acme/3", "other/1", "acme/1"], (await reader.Store<Article>().LatestAsync(10)).Items.Select(Newsroom.Name), "Articles across partitions, newest first: the replaced one keeps its place, the deleted one is gone, the new one is first.");
        Check.Equal(setup.First.AddedAt, (await reader.Store<Article>().In("acme").GetAsync("1"))?.AddedAt, "AddedAt of the replaced article.");
        Check.Equal(setup.Foreign, await reader.Store<Article>().In("other").GetAsync("1"), "The article of the other tenant, with its ETag: it must be untouched.");

        foreach (var file in new[] { setup.New[0], setup.Old[2], setup.New[1], setup.New[2], setup.New[3], setup.New[4], setup.Old[4] })
        {
            Assert.True(await ExistsAsync(file), $"The file '{file.FileName}' belongs to an article and must exist.");
            await Check.ThrowsAsync<FileInUseException>(() => reader.Files.DeleteAsync(file), $"DeleteAsync of '{file.FileName}', which belongs to an article.");
        }

        foreach (var file in new[] { setup.Old[0], setup.Old[1], setup.Old[3] })
        {
            Assert.False(await ExistsAsync(file), $"The file '{file.FileName}' was replaced, dropped or belonged to the deleted article, so it must be deleted.");
        }

        if (Env is FakeEnvironment fake)
        {
            Check.Equal(3, fake.Storage.BlobNames.Count, $"Blobs for long texts: of the two articles of acme and of the other tenant. The one of the replaced text must be deleted. Blobs: {string.Join(", ", fake.Storage.BlobNames)}");
        }

        // The values given up are free at once (I-9), for any tenant.
        Check.Null(await reader.Store<Article>().FindByUniqueAsync("Slug", "first"), "No article has the slug 'first' any more.");
        Check.Null(await reader.Store<Article>().FindByUniqueAsync("Slug", "second"), "The article with the slug 'second' is deleted.");
        await reader.Store<Article>().AddAsync(new Article("other", "2") { Title = "takes first", Slug = "FIRST" });
        await reader.Store<Article>().In("other").BeginUnitOfWork().Add(new Article("other", "3") { Title = "takes second", Slug = "second" }).CommitAsync();
        await Check.ThrowsAsync<UniqueConstraintException>(() => reader.Store<Article>().AddAsync(new Article("other", "4") { Slug = " first-RENAMED" }), "The slug the replaced article has now, in another spelling that is the same after normalize.");
        await Check.ThrowsAsync<UniqueConstraintException>(() => reader.Store<Article>().In("other").BeginUnitOfWork().Add(new Article("other", "4") { Slug = "third" }).CommitAsync(), "The slug of the new article, taken in a unit of work of another tenant.");

        Time.Advance(Grace + TimeSpan.FromHours(1));
        Check.Equal(0, await reader.Files.CleanupAsync(), "Files deleted by cleanup a day later: every file belongs to an article, and those given up were deleted with the unit of work.");
        await Newsroom.AssertSoundAsync(reader, "After cleanup");
    }

    [StorageFact]
    [Trait("Rule", "U-2")]
    [Trait("Rule", "F-10")]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "M-6")]
    public async Task A_unit_of_work_that_fails_for_one_record_changes_nothing_at_all()
    {
        var host = NewHost();
        var setup = await Newsroom.ArrangeAsync(host, Time);

        // In between another instance changes the first article, so that the ETag of the unit of work is old.
        var changed = await NewHost().Store<Article>().In("acme").ModifyAsync("1", a => a with { Title = "changed in between" });
        var blobs = (Env as FakeEnvironment)?.Storage.BlobNames.ToArray();
        var rows = (await RawRowsAsync()).Count;
        var exception = await Check.ThrowsAsync<ConcurrencyException>(() => Newsroom.PublishAsync(host, setup), "The first article changed since it was read.");

        Check.Equal((Table, false), (exception.Table, exception.Deleted), "Table and Deleted of the exception.");
        var reader = NewHost();
        string[] expected = [changed!.Value.Describe(), .. setup.Before[1..]];
        Check.Sequence(expected, await Newsroom.StateAsync(reader), "Articles and remarks after the failed unit of work: as before.");
        await Newsroom.AssertSoundAsync(reader, "After the failed unit of work");
        Check.Equal(rows, (await RawRowsAsync()).Count, "Rows in the table of the records after the failed unit of work: no claim, index row or row across partitions may be left of it.");
        if (Env is FakeEnvironment fake)
        {
            Check.Sequence(blobs!, fake.Storage.BlobNames, "Blobs for long texts after the failed unit of work: those from before.");
        }

        foreach (var file in setup.Old.Concat(setup.New))
        {
            Assert.True(await ExistsAsync(file), $"After the failed unit of work the file '{file.FileName}' must still exist: old ones stay attached, new ones stay usable (F-10).");
        }

        // The values and files it wanted are free: another tenant takes a slug, and the same work succeeds with the current ETag.
        await reader.Store<Article>().AddAsync(new Article("other", "9") { Slug = "third" });
        await reader.Store<Article>().In("other").DeleteAsync("9");
        await Newsroom.PublishAsync(reader, setup with { First = changed });
        Check.Sequence((setup with { First = changed }).After, await Newsroom.StateAsync(reader), "Articles and remarks after the unit of work was repeated with the current ETag.");
        await Newsroom.AssertSoundAsync(reader, "After the repeated unit of work");
    }
}

public sealed class CombinedTests_Fake() : CombinedTests(new FakeEnvironment());

public sealed class CombinedTests_FakeWithShortPages() : CombinedTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class CombinedTests_Azurite() : CombinedTests(new AzuriteEnvironment());

/// <summary>
/// The unit of work of <see cref="Newsroom"/> with a fault at every single backend call: a crash, a failure, or a
/// lost answer. Needs the fake.
/// </summary>
[Trait("Area", "Combined")]
public sealed class CombinedFaultTests() : FakeStorageTest
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    private TestHost NewHost() => Host(s => s.AddNewsroom(Table));

    [StorageTheory]
    [InlineData("crash before")]
    [InlineData("crash after")]
    [InlineData("failure before")]
    [InlineData("lost answer")]
    [Trait("Rule", "U-1")]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "F-11")]
    [Trait("Rule", "N-7")]
    public async Task A_fault_at_any_call_of_the_unit_of_work_leaves_everything_sound_and_it_can_be_repeated(string fault)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 400, "More than 400 backend calls for one unit of work.");
            await using var test = new CombinedFaultTests();
            var setup = await Newsroom.ArrangeAsync(test.NewHost(), test.Time);
            var host = test.NewHost();
            var error = new InvalidDataException("injected");
            switch (fault)
            {
                case "crash before":
                    host.Fake.CrashBefore(_ => true, n);
                    break;
                case "crash after":
                    host.Fake.CrashAfter(_ => true, n);
                    break;
                case "failure before":
                    host.Fake.FailBefore(_ => true, error, n);
                    break;
                default:
                    host.Fake.FailAfter(_ => true, error, n);
                    break;
            }

            var exception = await Check.Capture(() => Newsroom.PublishAsync(host, setup));
            var call = host.Fake.Calls.Count >= n ? host.Fake.Calls[n - 1] : null;
            var what = $"A unit of work on articles with files, long texts, a global slug and TrackAdded across partitions, and remarks; {fault} call {n}: {call?.ToString() ?? "(none)"}. Outcome: {exception?.GetType().Name ?? "success"}. Calls:\n{host.Fake.Log}\n";

            // All or nothing, whatever the fault.
            var other = test.NewHost();
            var now = await Newsroom.StateAsync(other);
            var written = now.SequenceEqual(setup.After);
            Assert.True(written || now.SequenceEqual(setup.Before), $"{what}Articles and remarks must be all as before or all as after the unit of work, but are:\n{string.Join("\n", now)}");
            await Newsroom.AssertSoundAsync(other, what);
            if (exception is null)
            {
                Assert.True(written, $"{what}The commit reported success, but nothing was written.");
            }
            else if (!fault.StartsWith("crash", StringComparison.Ordinal))
            {
                var isCommit = call is { Kind: CallKind.Execute, IsRecordWrite: true } && call.Target == test.Table;
                Assert.True(ReferenceEquals(exception, error), $"{what}The exception of the backend must pass through (B-6), but was {exception}");
                Assert.True(!written || (fault == "lost answer" && isCommit), $"{what}The records were written, so a failure afterwards must not fail the commit (M-6, I-14, N-7, F-13).");
            }

            if (!written)
            {
                // Whatever the failed attempt left behind belongs to the same records, so the same work succeeds at once.
                var retry = await Check.Capture(() => Newsroom.PublishAsync(other, setup));
                Assert.True(retry is null, $"{what}Nothing was written, so another instance must be able to repeat the unit of work at once (I-12, F-8), but: {retry}");
                Check.Sequence(setup.After, await Newsroom.StateAsync(other), $"{what}Articles and remarks after the repeated unit of work.");
                await Newsroom.AssertSoundAsync(other, $"{what}After the repeated unit of work");
            }

            // A day later nothing is left of it: no file without an article, no claim on a slug that was given up.
            test.Time.Advance(Grace + TimeSpan.FromHours(1));
            var late = test.NewHost();
            await late.Files.CleanupAsync();
            var articles = await late.Store<Article>().QueryAllPartitions().AllowScan().ToListAsync();
            Check.Sequence(
                articles.SelectMany(a => a.Value.Files).Select(f => f.Name).Distinct().Order(StringComparer.Ordinal),
                test.FileStorage.Names(test.Env.FilesContainer),
                $"{what}After the grace period and cleanup exactly the files of the articles ({string.Join(", ", articles.SelectMany(a => a.Value.Files).Select(f => f.FileName))}) must be left.");
            var taken = await Check.Capture(async () =>
            {
                await late.Store<Article>().AddAsync(new Article("other", "8") { Slug = "first" });
                await late.Store<Article>().AddAsync(new Article("other", "9") { Slug = "second" });
            });
            Assert.True(taken is null, $"{what}A day later the slugs 'first' and 'second', which no article has any more, must be free for another tenant, but: {taken}");
            await Newsroom.AssertSoundAsync(late, $"{what}A day later, after cleanup");
            if (host.Fake.Calls.Count < n)
            {
                break;
            }
        }
    }

    [StorageTheory]
    [InlineData("the article it replaces was changed", typeof(ConcurrencyException), false)]
    [InlineData("the article it adds was added", typeof(DuplicateKeyException), false)]
    [InlineData("the article it replaces was changed", typeof(ConcurrencyException), true)]
    [InlineData("the article it adds was added", typeof(DuplicateKeyException), true)]
    [Trait("Rule", "U-2")]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "N-7")]
    [Trait("Rule", "M-6")]
    [Trait("Rule", "F-10")]
    public async Task A_unit_of_work_that_loses_at_the_commit_leaves_nothing_behind(string how, Type expected, bool sameTick)
    {
        var setup = await Newsroom.ArrangeAsync(NewHost(), Time);
        var (host, other) = (NewHost(), NewHost());
        var replaces = how == "the article it replaces was changed";
        int Reserved() => Storage.Rows(Table).Count(r => r.PartitionKey.StartsWith('~'));
        var (reserved, blobs) = (Reserved(), Storage.BlobNames.Count);
        Stored<Article>? theirs = null;

        // By now the unit of work has claimed its slugs and files and written its long texts; only the commit can notice.
        // The other instance writes a second later, or at the same tick: then both note the same creation time for the article both add,
        // and the loser must leave the row across partitions of the winner in place (N-7).
        var step = sameTick ? TimeSpan.Zero : TimeSpan.FromSeconds(1);
        host.Fake.RunBefore(c => c.IsRecordWrite && c.Target == Table, async () =>
        {
            Time.Advance(step);
            theirs = replaces
                ? await other.Store<Article>().In("acme").ModifyAsync("1", a => a with { Title = "changed in between" })
                : await other.Store<Article>().AddAsync(new Article("acme", "3") { Title = "theirs" });
            Time.Advance(step);
        });

        var exception = await Check.Capture(() => Newsroom.PublishAsync(host, setup));

        var what = $"A unit of work on articles with files, long texts, a global slug and TrackAdded across partitions; just before its commit another instance wrote{(sameTick ? " at the same tick of the clock" : "")}, so that {how}. Calls:\n{host.Fake.Log}\n";
        Assert.True(exception?.GetType() == expected, $"{what}Expected: {expected.Name}. Actual: {exception?.ToString() ?? "success"}");
        string[] state = replaces
            ? [theirs!.Value.Describe(), .. setup.Before[1..]]
            : [setup.Before[0], setup.Before[1], theirs!.Value.Describe(), setup.Before[2], setup.Before[3]];
        Check.Sequence(state, await Newsroom.StateAsync(other), $"{what}Articles and remarks afterwards: only what the other instance wrote has changed.");
        await Newsroom.AssertSoundAsync(other, what);
        Check.Equal(reserved + (replaces ? 0 : 1), Reserved(), $"{what}Rows in reserved partitions (claims of slugs, rows for newest first across partitions){(replaces ? "" : ", one more than before for the article of the other instance")}: those of the failed unit of work must be gone at once (I-11, N-7).");
        Check.Equal(blobs, Storage.BlobNames.Count, $"{what}Blobs of long texts: those of the failed unit of work must be deleted (M-6). Blobs: {string.Join(", ", Storage.BlobNames)}");
        foreach (var file in setup.Old.Concat(setup.New))
        {
            Assert.True(FileStorage.Names(Env.FilesContainer).Contains(file.Name), $"{what}The file '{file.FileName}' must still exist: old ones stay attached, new ones stay usable (F-10).");
        }

        // What it wanted is free at once, also for others.
        var taken = await Check.Capture(() => other.Store<Article>().AddAsync(new Article("other", "7") { Slug = "first-renamed", Attachment = setup.New[0] }));
        Assert.True(taken is null, $"{what}The unit of work failed, so the slug it wanted is free (I-11) and the new file it wanted belongs to no record (F-10): another tenant can use both at once, but: {taken}");
        await Newsroom.AssertSoundAsync(other, $"{what}After another tenant took a slug and a file of the failed unit of work");
    }

    [StorageFact]
    [Trait("Rule", "I-11")]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "U-1")]
    public async Task While_the_unit_of_work_is_under_way_others_cannot_take_what_it_takes()
    {
        var setup = await Newsroom.ArrangeAsync(NewHost(), Time);
        var (host, other) = (NewHost(), NewHost());
        Exception? slug = null, file = null;
        var commits = 0;
        host.Fake.RunBefore(c => c.IsRecordWrite && c.Target == Table, async () =>
        {
            commits++;
            slug = await Check.Capture(() => other.Store<Article>().AddAsync(new Article("other", "x") { Slug = "THIRD" }));
            file = await Check.Capture(() => other.Store<Article>().AddAsync(new Article("other", "y") { Attachment = setup.New[0] }));
        });

        await Newsroom.PublishAsync(host, setup);

        Check.Equal(1, commits, $"Batches in the partition of the records: all writes of the unit of work, of both kinds, in one (U-1). Calls:\n{host.Fake.Log}");
        Assert.True(slug is UniqueConstraintException, $"Just before the commit another tenant wants the slug of the article that is being added; its claim is written, so that must be a UniqueConstraintException, but: {slug?.ToString() ?? "it succeeded"}");
        Assert.True(file is FileInUseException, $"Just before the commit another tenant wants a file that the unit of work is attaching, so that must be a FileInUseException, but: {file?.ToString() ?? "it succeeded"}");
        Check.Sequence(setup.After, await Newsroom.StateAsync(other), "Articles and remarks afterwards.");
        await Newsroom.AssertSoundAsync(other, "After a unit of work that others tried to disturb");
    }
}
