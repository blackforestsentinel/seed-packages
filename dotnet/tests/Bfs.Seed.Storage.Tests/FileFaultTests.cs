namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// SPEC F-10, F-11, F-13, F-14: crashes, failures and other instances at every single backend call of an
/// operation, on tables and files alike. Afterwards no record may miss a file, and after the grace period no file
/// without a record may be left.
/// </summary>
[Trait("Area", "Files")]
public sealed class FileFaultTests() : FakeStorageTest
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    /// <summary>The records every scenario starts with, and the files for the change.</summary>
    private sealed record Setup(TestHost Host, Document A, Document B, FileRef[] New);

    /// <summary>A change on an instance, and the records it must lead to.</summary>
    private sealed record Scenario(Func<TestHost, Setup, Task> Run, Func<Setup, Document[]> After);

    private static Document Changed(Setup s) => s.A with { Title = "after", Main = s.New[0], Attachments = [s.A.Attachments[0], s.New[1]] };

    private static readonly Dictionary<string, Scenario> Scenarios = new()
    {
        ["AddAsync"] = new((h, s) => h.Store<Document>().AddAsync(New(s)), s => [s.A, s.B, New(s)]),
        ["ReplaceAsync"] = new(async (h, s) => await h.Store<Document>().ReplaceAsync(Changed(s), Azure.ETag.All), s => [Changed(s), s.B]),
        ["UpsertAsync"] = new((h, s) => h.Store<Document>().UpsertAsync(Changed(s)), s => [Changed(s), s.B]),
        ["ModifyAsync"] = new((h, s) => h.Store<Document>().In("f").ModifyAsync("a", _ => Changed(s)), s => [Changed(s), s.B]),
        ["DeleteAsync"] = new((h, s) => h.Store<Document>().In("f").DeleteAsync("a"), s => [s.B]),
        ["unit of work"] = new((h, s) => h.Store<Document>().In("f").BeginUnitOfWork().Upsert(Changed(s)).Delete<Document>("b").Add(New(s) with { Main = s.New[2], Attachments = [] }).CommitAsync(), s => [Changed(s), New(s) with { Main = s.New[2], Attachments = [] }]),
    };

    public static TheoryData<string, string, bool> Faults
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var scenario in Scenarios.Keys)
            {
                foreach (var fault in new[] { "crash before", "crash after", "failure before", "lost answer" })
                {
                    data.Add(scenario, fault, false);
                    data.Add(scenario, fault, true);
                }
            }

            return data;
        }
    }

    private static Document New(Setup s) => new("f", "c") { Title = "after", Main = s.New[0], Attachments = [s.New[1], s.New[2]] };

    private async Task<Setup> ArrangeAsync(FileFaultTests test, bool oldFiles)
    {
        var host = test.Host<Document>(Document.Declare);
        var a = new Document("f", "a") { Title = "before", Main = await host.UploadAsync("a main"), Cover = (await host.UploadAsync("a cover")).AsCover(), Attachments = [await host.UploadAsync("a kept"), await host.UploadAsync("a dropped")] };
        var b = new Document("f", "b") { Title = "before", Main = await host.UploadAsync("b main") };
        await host.Store<Document>().AddAsync(a);
        await host.Store<Document>().AddAsync(b);
        FileRef[] files = [await host.UploadAsync("new 0"), await host.UploadAsync("new 1"), await host.UploadAsync("new 2")];
        test.Time.Advance(oldFiles ? Grace * 2 : TimeSpan.FromMinutes(1));
        return new(host, a, b, files);
    }

    private static string[] Describe(IEnumerable<Document> documents) => [.. documents.OrderBy(d => d.Id, StringComparer.Ordinal).Select(d => d.Describe())];

    /// <summary>F-11: after the grace period exactly the files of the records are left.</summary>
    private async Task AssertCleanAsync(string because)
    {
        // The link of a direct upload is valid for one hour, and the age counts from its end.
        Time.Advance(Grace + TimeSpan.FromHours(2));
        var host = Host<Document>(Document.Declare);
        await host.Files.CleanupAsync();
        var documents = await Documents.AllAsync(host);
        await Documents.AssertReadableAsync(host, documents, $"{because}, after the grace period and cleanup");
        Check.Sequence(
            documents.SelectMany(d => d.Files).Select(f => f.Name).Distinct().Order(StringComparer.Ordinal),
            FileStorage.Names(Env.FilesContainer),
            $"{because}: after the grace period and cleanup exactly the files of the records ({string.Join(", ", documents.SelectMany(d => d.Files).Select(f => f.FileName))}) must be left. Unexpected ones are orphans.");
    }

    [StorageTheory, MemberData(nameof(Faults))]
    [Trait("Rule", "F-10")]
    [Trait("Rule", "F-11")]
    [Trait("Rule", "F-13")]
    public async Task A_fault_at_any_call_of_a_write_loses_no_file_and_leaves_none_behind(string scenario, string fault, bool oldFiles)
    {
        var (run, after) = Scenarios[scenario];
        for (var n = 1; ; n++)
        {
            Assert.True(n < 200, $"{scenario}: more than 200 backend calls for one write.");
            await using var test = new FileFaultTests();
            var setup = await test.ArrangeAsync(test, oldFiles);
            var host = test.Host<Document>(Document.Declare);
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

            var exception = await Check.Capture(() => run(host, setup));
            var call = host.Fake.Calls.Count >= n ? host.Fake.Calls[n - 1].ToString() : "(none)";
            var what = $"{scenario}, files {(oldFiles ? "older" : "younger")} than the grace period, {fault} call {n}: {call}. Calls:\n{host.Fake.Log}\n";

            // The records are all as before or all as after.
            var (before, then) = (Describe([setup.A, setup.B]), Describe(after(setup)));
            var other = test.Host<Document>(Document.Declare);
            var now = Describe(await Documents.AllAsync(other));
            var written = now.SequenceEqual(then);
            Assert.True(written || now.SequenceEqual(before), $"{what}The records must be as before or as after the write, but are:\n{string.Join("\n", now)}");
            await Documents.AssertReadableAsync(other, await Documents.AllAsync(other), what);
            if (exception is null)
            {
                Assert.True(written, $"{what}The write reported success, but was not done.");
            }
            else if (!fault.StartsWith("crash", StringComparison.Ordinal))
            {
                var isCommit = host.Fake.Calls[n - 1] is { Kind: CallKind.Execute } c && c.Target == Table(test);
                Assert.True(ReferenceEquals(exception, error), $"{what}The exception of the backend must pass through (B-6), but was {exception}");
                Assert.True(!written || (fault == "lost answer" && isCommit), $"{what}The records were written, so a failure afterwards must not fail the write (F-13).");
            }

            if (!written)
            {
                // F-10: new files stay usable, so the same write works in another instance.
                foreach (var file in setup.New)
                {
                    Assert.True((await test.RawFiles.GetSizeAsync(test.Env.FilesContainer, file.Name)) is not null, $"{what}The write did not happen, so the new file '{file.FileName}' must still be there.");
                }

                var retry = await Check.Capture(() => run(other, setup));
                Assert.True(retry is null, $"{what}The write did not happen, so it must be possible to repeat it, but: {retry}");
                Check.Sequence(then, Describe(await Documents.AllAsync(other)), $"{what}Records after the repeated write.");
            }

            await test.AssertCleanAsync(what);

            // Nothing is left when the records go, so the files that stayed are still tracked.
            foreach (var document in await Documents.AllAsync(other))
            {
                await other.Store<Document>().In("f").DeleteAsync(document.Id);
            }

            await test.AssertCleanAsync($"{what}After deleting all records");
            if (host.Fake.Calls.Count < n)
            {
                break;
            }
        }

        static string Table(FileFaultTests test) => test.Env.Table;
    }

    [StorageTheory]
    [InlineData("crash before")]
    [InlineData("crash after")]
    [Trait("Rule", "F-11")]
    public async Task A_crash_without_a_repeated_write_leaves_no_file_behind_either(string fault)
    {
        foreach (var (name, (run, _)) in Scenarios)
        {
            for (var n = 1; ; n++)
            {
                await using var test = new FileFaultTests();
                var setup = await test.ArrangeAsync(test, oldFiles: n % 2 == 0);
                var host = test.Host<Document>(Document.Declare);
                if (fault == "crash before")
                {
                    host.Fake.CrashBefore(_ => true, n);
                }
                else
                {
                    host.Fake.CrashAfter(_ => true, n);
                }

                await Check.Capture(() => run(host, setup));
                var what = $"{name}, {fault} call {n}. Calls:\n{host.Fake.Log}\n";

                // Cleanup may run at any time, so also right now.
                await test.Host<Document>(Document.Declare).Files.CleanupAsync();
                var other = test.Host<Document>(Document.Declare);
                await Documents.AssertReadableAsync(other, await Documents.AllAsync(other), $"{what}After an immediate cleanup");
                await test.AssertCleanAsync(what);
                if (host.Fake.Calls.Count < n)
                {
                    break;
                }
            }
        }
    }

    [StorageTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-11")]
    [Trait("Rule", "F-15")]
    public async Task After_a_crash_the_files_a_record_has_cannot_be_taken_or_deleted(bool longAfter)
    {
        foreach (var (name, (run, _)) in Scenarios)
        {
            for (var n = 1; ; n++)
            {
                await using var test = new FileFaultTests();
                var setup = await test.ArrangeAsync(test, oldFiles: false);
                var host = test.Host<Document>(Document.Declare);
                host.Fake.CrashAfter(_ => true, n);
                await Check.Capture(() => run(host, setup));
                if (longAfter)
                {
                    test.Time.Advance(Grace * 2);
                }

                var other = test.Host<Document>(Document.Declare);
                var what = $"{name}, crash after call {n}, {(longAfter ? "two days" : "a moment")} later, without a cleanup. Calls:\n{host.Fake.Log}\n";
                foreach (var document in await Documents.AllAsync(other))
                {
                    foreach (var file in document.Files)
                    {
                        await Check.ThrowsAsync<FileInUseException>(() => other.Store<Document>().AddAsync(new Document("f", "x") { Main = file }), $"{what}Record {document.Id} has the file '{file.FileName}', so no other record can take it, even if its tracking was not finished.");
                        await Check.ThrowsAsync<FileInUseException>(() => other.Files.DeleteAsync(file), $"{what}Record {document.Id} has the file '{file.FileName}', so it cannot be deleted.");
                    }
                }

                await Documents.AssertReadableAsync(other, await Documents.AllAsync(other), what);
                await test.AssertCleanAsync(what);
                if (host.Fake.Calls.Count < n)
                {
                    break;
                }
            }
        }
    }

    [StorageTheory]
    [InlineData("UploadAsync")]
    [InlineData("direct upload")]
    [InlineData("DeleteAsync")]
    [InlineData("CleanupAsync")]
    [Trait("Rule", "F-11")]
    public async Task A_crash_at_any_call_of_a_file_operation_leaves_no_file_behind(string operation)
    {
        for (var n = 1; ; n++)
        {
            var calls = 0;
            foreach (var afterwards in new[] { false, true })
            {
                await using var test = new FileFaultTests();
                var setup = await test.ArrangeAsync(test, oldFiles: operation == "CleanupAsync");
                var host = test.Host<Document>(Document.Declare);
                if (afterwards)
                {
                    host.Fake.CrashAfter(_ => true, n);
                }
                else
                {
                    host.Fake.CrashBefore(_ => true, n);
                }

                await Check.Capture(async () =>
                {
                    switch (operation)
                    {
                        case "UploadAsync":
                            await host.UploadAsync("uploaded");
                            break;
                        case "DeleteAsync":
                            await host.Files.DeleteAsync(setup.New[0]);
                            break;
                        case "CleanupAsync":
                            await host.Files.CleanupAsync();
                            break;
                        default:
                            var ticket = await host.Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1));
                            await test.Env.PutLinkAsync(ticket.Url, ticket.Headers, [1]);
                            await host.Files.CompleteUploadAsync(ticket.UploadId);
                            break;
                    }
                });

                await test.AssertCleanAsync($"{operation}, crash {(afterwards ? "after" : "before")} call {n}. Calls:\n{host.Fake.Log}\n");
                Check.Sequence(["a", "b"], (await Documents.AllAsync(test.Host<Document>(Document.Declare))).Select(d => d.Id), $"{operation}: records.");
                calls = host.Fake.Calls.Count;
            }

            if (calls < n)
            {
                break;
            }
        }
    }

    /// <summary>What another instance does in the middle of a write.</summary>
    private static readonly Dictionary<string, Func<TestHost, Setup, Task>> Others = new()
    {
        ["cleanup"] = (h, _) => h.Files.CleanupAsync(),
        ["the same files in another record"] = (h, s) => h.Store<Document>().AddAsync(new Document("f", "x") { Title = "other", Main = s.New[0], Attachments = [s.New[1]] }),
        ["the same files in the same record"] = (h, s) => h.Store<Document>().UpsertAsync(new Document("f", "a") { Title = "other", Main = s.New[0], Attachments = [s.New[1]] }),
        ["a file of the record in another record"] = (h, s) => h.Store<Document>().AddAsync(new Document("f", "x") { Title = "other", Main = s.A.Main, Attachments = [s.A.Attachments[0]] }),
        ["delete the record"] = (h, _) => h.Store<Document>().In("f").DeleteAsync("a"),
        ["drop all files"] = (h, _) => h.Store<Document>().UpsertAsync(new Document("f", "a") { Title = "other" }),
        ["delete the new file"] = (h, s) => h.Files.DeleteAsync(s.New[0]),
        ["delete a file of the record"] = (h, s) => h.Files.DeleteAsync(s.A.Main!),
    };

    public static TheoryData<string, string> Races
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var scenario in Scenarios.Keys)
            {
                foreach (var other in Others.Keys)
                {
                    data.Add(scenario, other);
                }
            }

            return data;
        }
    }

    [StorageTheory, MemberData(nameof(Races))]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-11")]
    public async Task Another_instance_at_any_call_of_a_write_takes_no_file_from_a_record(string scenario, string other)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 300, $"{scenario}: more than 300 backend calls for one write.");
            await using var test = new FileFaultTests();
            var setup = await test.ArrangeAsync(test, oldFiles: true);
            var (host, second) = (test.Host<Document>(Document.Declare), test.Host<Document>(Document.Declare));
            Exception? fromOther = null;
            host.Fake.RunBefore(_ => true, async () => fromOther = await Check.Capture(() => Others[other](second, setup)), n);

            var exception = await Check.Capture(() => Scenarios[scenario].Run(host, setup));

            var what = $"{scenario}, another instance does '{other}' just before call {n}. Outcome of the write: {exception?.GetType().Name ?? "success"}, of the other: {fromOther?.GetType().Name ?? "success"}. Calls:\n{host.Fake.Log}\n";
            foreach (var e in new[] { exception, fromOther }.OfType<Exception>())
            {
                Assert.True(e is FileInUseException or FileNotFoundException or DuplicateKeyException or ConcurrencyException, $"{what}Unexpected exception: {e}");
            }

            var reader = test.Host<Document>(Document.Declare);
            var documents = await Documents.AllAsync(reader);
            await Documents.AssertReadableAsync(reader, documents, what);
            var shared = documents.SelectMany(d => d.Files.Select(f => f.Name).Distinct()).GroupBy(f => f).Where(g => g.Count() > 1).ToArray();
            Check.Equal(0, shared.Length, $"{what}Files that several records have.");
            await test.AssertCleanAsync(what);
            if (host.Fake.Calls.Count < n)
            {
                break;
            }
        }
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("UpsertAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-12")]
    public async Task A_file_claimed_by_a_crashed_write_counts_as_its_records_until_the_grace_period_after_the_claim_ends(string scenario)
    {
        // The new files are two days old, so only the claim of the write keeps cleanup from them.
        var setup = await ArrangeAsync(this, oldFiles: true);
        var crashing = Host<Document>(Document.Declare);
        crashing.Fake.CrashBefore(c => c.Kind == CallKind.Execute && c.Target == Table);
        await Check.ThrowsAsync<SimulatedCrashException>(() => Scenarios[scenario].Run(crashing, setup), $"{scenario}: the process dies just before it writes the record.");
        var other = Host<Document>(Document.Declare);
        var file = setup.New[0];
        var what = $"{scenario} wanted to attach the file '{file.FileName}' and died just before it wrote its record. Calls:\n{crashing.Fake.Log}\n";
        var before = Describe(await Documents.AllAsync(other));
        FileRef[] claimed = [.. setup.New.Where(f => Scenarios[scenario].After(setup).Any(d => d.Files.Any(x => x.Name == f.Name)))];

        foreach (var hours in new[] { 0, 23 })
        {
            Time.Advance(TimeSpan.FromHours(hours));
            Check.Equal(hours == 0 ? setup.New.Length - claimed.Length : 0, await other.Files.CleanupAsync(), $"{what}Files deleted by cleanup {hours} hours later. All new files are two days old, but the age of the {claimed.Length} that the write wanted to attach counts from its claim (F-12); only the others are deleted.");
            var exception = await Check.ThrowsAsync<FileInUseException>(() => other.Store<Document>().AddAsync(new Document("f", "x") { Main = file }), $"{what}{hours} hours later another record wants the file. Until the grace period after the claim is over it counts as that of the record of the crashed write (F-8).");
            Check.Equal(file.Name, exception.Name, "Name of the exception.");
            await Check.ThrowsAsync<FileInUseException>(() => other.Files.DeleteAsync(file), $"{what}{hours} hours later the file is to be deleted, but it counts as that of a record (F-8, F-15).");
        }

        Check.Sequence(before, Describe(await Documents.AllAsync(other)), $"{what}Records after the rejected attempts of another record.");
        foreach (var fresh in claimed)
        {
            Assert.True(await RawFiles.GetSizeAsync(Env.FilesContainer, fresh.Name) is not null, $"{what}23 hours later the file '{fresh.FileName}', which the write wanted to attach, must still be there.");
        }

        Time.Advance(TimeSpan.FromHours(2));
        if (claimed.FirstOrDefault(f => f.Name != file.Name) is { } second)
        {
            var deleted = false;
            var refused = await Check.Capture(async () => deleted = await other.Files.DeleteAsync(second));
            Assert.True(refused is null && deleted, $"{what}25 hours later the grace period after the claim is over and the record was never written, so the file '{second.FileName}' belongs to no record and DeleteAsync deletes it (F-8, F-15), but: {refused?.ToString() ?? "it returned false"}");
        }

        var taken = await Check.Capture(() => other.Store<Document>().AddAsync(new Document("f", "x") { Main = file }));
        Assert.True(taken is null, $"{what}25 hours later the grace period after the claim is over and the record was never written, so the file belongs to no record and another one can attach it, but: {taken}");
        await AssertCleanAsync($"{what}After another record attached the file 25 hours later");
        Assert.True(await RawFiles.GetSizeAsync(Env.FilesContainer, file.Name) is not null, $"{what}The file belongs to record x now and must have survived the cleanup.");
    }

    [StorageTheory]
    [InlineData("AddAsync")]
    [InlineData("ReplaceAsync")]
    [InlineData("ModifyAsync")]
    [InlineData("DeleteAsync")]
    [InlineData("unit of work")]
    [Trait("Rule", "B-8")]
    [Trait("Rule", "F-11")]
    public async Task A_write_whose_answer_is_lost_while_nothing_can_be_read_loses_no_file(string scenario)
    {
        var setup = await ArrangeAsync(this, oldFiles: true);
        var host = Host<Document>(Document.Declare);
        var error = new InvalidDataException("answer lost");
        var written = false;
        host.Fake.RunAfter(c => c.Kind == CallKind.Execute && c.Target == Table, () => Task.FromResult(written = true));
        host.Fake.FailAfter(c => c.Kind == CallKind.Execute && c.Target == Table, error);
        host.Fake.FailBefore(c => written && c.IsRead, new InvalidDataException("cannot read"), times: int.MaxValue);

        var exception = await Check.Capture(() => Scenarios[scenario].Run(host, setup));

        var what = $"{scenario}: the write of the record took effect, but threw, and every read of a table after it fails, so the library cannot find out. Calls:\n{host.Fake.Log}\n";
        Assert.True(ReferenceEquals(exception, error), $"{what}The exception of the write must pass through (B-8), but was: {exception?.ToString() ?? "none"}");
        var other = Host<Document>(Document.Declare);
        Check.Sequence(Describe(Scenarios[scenario].After(setup)), Describe(await Documents.AllAsync(other)), $"{what}Records afterwards: the write took effect.");
        await other.Files.CleanupAsync();
        await Documents.AssertReadableAsync(other, await Documents.AllAsync(other), $"{what}After an immediate cleanup, which must not delete what a record has, although the files are two days old");
        foreach (var document in await Documents.AllAsync(other))
        {
            foreach (var file in document.Files)
            {
                await Check.ThrowsAsync<FileInUseException>(() => other.Store<Document>().AddAsync(new Document("f", "x") { Main = file }), $"{what}Record {document.Id} has the file '{file.FileName}', so no other record can take it.");
            }
        }

        await AssertCleanAsync(what);
    }

    [StorageFact]
    [Trait("Rule", "F-11")]
    public async Task Cleanups_can_run_in_parallel()
    {
        var setup = await ArrangeAsync(this, oldFiles: true);

        var deleted = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Host<Document>(Document.Declare).Files.CleanupAsync()));

        Assert.True(deleted.Sum() >= setup.New.Length, $"Three files had to be deleted, the five instances report {string.Join(" + ", deleted)}.");
        await AssertCleanAsync("Five cleanups at once");
    }

    [StorageTheory]
    [InlineData("deleting the file")]
    [InlineData("tracking")]
    [Trait("Rule", "F-12")]
    [Trait("Rule", "F-13")]
    public async Task A_failure_after_the_commit_does_not_fail_the_write_and_cleanup_catches_up(string failing)
    {
        var setup = await ArrangeAsync(this, oldFiles: true);
        var host = Host<Document>(Document.Declare);
        var committed = false;
        host.Fake.RunAfter(c => c.Kind == CallKind.Execute && c.Target == Table, () => Task.FromResult(committed = true));
        host.Fake.FailBefore(c => committed && (failing == "tracking" ? c.Target == Env.FilesTable : c.Kind == CallKind.FileDelete), new InvalidDataException("injected"), times: int.MaxValue);

        await Scenarios["ReplaceAsync"].Run(host, setup);

        var other = Host<Document>(Document.Declare);
        Check.Sequence(Describe([Changed(setup), setup.B]), Describe(await Documents.AllAsync(other)), $"Failure in {failing}: records.");
        await Documents.AssertReadableAsync(other, await Documents.AllAsync(other), failing);
        if (failing != "tracking")
        {
            var left = FileStorage.Names(Env.FilesContainer);
            Time.Advance(Grace - TimeSpan.FromHours(1));
            await other.Files.CleanupAsync();
            Assert.True(setup.A.Files.Where(f => left.Contains(f.Name)).All(f => FileStorage.Names(Env.FilesContainer).Contains(f.Name)), "The age of a file that was given up counts from the write that gave it up, so cleanup within the grace period must leave it.");
        }

        await AssertCleanAsync($"Failure in {failing}");
    }

    // F-14

    [StorageFact]
    [Trait("Rule", "F-14")]
    public async Task A_write_that_changes_no_reference_writes_no_tracking_rows()
    {
        var setup = await ArrangeAsync(this, oldFiles: false);
        var host = Host<Document>(Document.Declare);
        var partition = host.Store<Document>().In("f");

        await host.Store<Document>().UpsertAsync(setup.A with { Title = "1" });
        await partition.ModifyAsync("a", d => d with { Title = "2" });
        await host.Store<Document>().ReplaceAsync(setup.A with { Title = "3", Main = setup.A.Main! with { FileName = "a main" } }, Azure.ETag.All);
        await partition.BeginUnitOfWork().Upsert(setup.A with { Title = "4" }).CommitAsync();
        await host.Store<Document>().AddAsync(new Document("f", "without files"));
        await partition.DeleteAsync("without files");

        Assert.True(!host.Fake.Calls.Any(c => c.Target == Env.FilesTable && c.Kind == CallKind.Execute), $"No tracking rows may be written. Calls:\n{host.Fake.Log}");
        await AssertCleanAsync("After writes that change no reference");
    }

    [StorageFact]
    [Trait("Rule", "F-14")]
    [Trait("Rule", "U-1")]
    [Trait("Rule", "U-3")]
    public async Task Tracking_does_not_count_for_the_limit_of_a_unit_of_work()
    {
        var host = Host<Document>(Document.Declare);
        var files = new List<FileRef>();
        for (var i = 0; i < 100; i++)
        {
            files.Add(await host.UploadAsync($"file {i}"));
        }

        host.Fake.ClearLog();
        var unit = host.Store<Document>().In("f").BeginUnitOfWork();
        for (var i = 0; i < 100; i++)
        {
            unit.Add(new Document("f", $"{i:D3}") { Main = files[i] });
        }

        await unit.CommitAsync();

        Check.Equal(1, host.Fake.Calls.Count(c => c.Kind == CallKind.Execute && c.Target == Table), $"Writes to the table of the records. Calls:\n{host.Fake.Log}");
        await AssertCleanAsync("100 records with a file each");
        Check.Equal(100, FileStorage.Names(Env.FilesContainer).Count, "Files left.");
    }

    [StorageFact]
    [Trait("Rule", "F-1")]
    public async Task Storing_a_record_does_not_read_its_files()
    {
        var setup = await ArrangeAsync(this, oldFiles: false);
        var host = Host<Document>(Document.Declare);

        await Scenarios["ReplaceAsync"].Run(host, setup);
        await Documents.AllAsync(host);

        Assert.True(!host.Fake.Calls.Any(c => c.Kind == CallKind.FileRead), $"The content is only loaded through IFileStore. Calls:\n{host.Fake.Log}");
    }
}
