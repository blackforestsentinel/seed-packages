using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-22 to F-24 with B-7, B-8 and F-11: adoption under lost answers, races, crashes and cancellation. Needs the fake.</summary>
[Trait("Area", "Files")]
public sealed class FileAdoptionFaultTests() : FakeStorageTest
{
    private static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    private string Named => Env.FilesContainer + "-legacy";

    private TestHost NewApp() => Host<Document>(Document.Declare, o => o.FileContainers = [Named]);

    private FileAdoptOptions Options(bool deleteWithRecord = true) => new("a.png") { Container = Named, DeleteWithRecord = deleteWithRecord };

    private Task PutBlobAsync(string name) =>
        RawFiles.UploadAsync(Named, name, new MemoryStream(Encoding.UTF8.GetBytes("legacy " + name)), "image/png");

    private async Task<bool> BlobExistsAsync(string name) => await RawFiles.GetSizeAsync(Named, name) is not null;

    private bool IsTrackingWrite(BackendCall call) => call.Kind == CallKind.Execute && call.Target == Env.FilesTable;

    [StorageFact]
    [Trait("Rule", "F-23")]
    [Trait("Rule", "B-8")]
    public async Task After_a_lost_answer_adopting_again_returns_the_reference_of_the_first_call()
    {
        await PutBlobAsync("a.png");
        var app = NewApp();
        var error = new InvalidDataException("answer lost");
        app.Fake.FailAfter(IsTrackingWrite, error);
        var adoptedAt = Time.GetUtcNow();

        var exception = await Check.Capture(() => app.Files.AdoptAsync("a.png", "image/png", Options()));
        Time.Advance(TimeSpan.FromMinutes(1));
        var again = await app.Files.AdoptAsync("a.png", "image/png", Options());

        Assert.Same(error, exception);
        Check.Equal(adoptedAt, again.UploadedAt, "The adoption of the first call counts.");
        Check.Equal(again, await NewApp().Files.AdoptAsync("a.png", "image/png", Options()), "Every later call returns the same.");
    }

    [StorageFact]
    [Trait("Rule", "F-23")]
    public async Task Two_instances_that_adopt_at_once_get_equal_references()
    {
        await PutBlobAsync("a.png");
        var first = NewApp();
        var second = NewApp();
        FileRef? theirs = null;
        first.Fake.RunBefore(IsTrackingWrite, async () => theirs = await second.Files.AdoptAsync("a.png", "image/png", Options()));

        var mine = await first.Files.AdoptAsync("a.png", "image/png", Options());

        Check.Equal(theirs, mine, "Both get the reference of the adoption that came first.");
        Check.Equal(1, (await RawRowsAsync(Env.FilesTable)).Count, "One tracking row.");
    }

    [StorageFact]
    [Trait("Rule", "B-7")]
    [Trait("Rule", "F-22")]
    public async Task A_cancelled_adoption_writes_nothing()
    {
        await PutBlobAsync("a.png");
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Check.ThrowsAsync<OperationCanceledException>(() => NewApp().Files.AdoptAsync("a.png", "image/png", Options(), cancelled.Token), "Cancelled token.");

        Check.Equal(0, (await RawRowsAsync(Env.FilesTable)).Count, "No tracking row.");
    }

    [StorageTheory]
    [Trait("Rule", "F-24")]
    [Trait("Rule", "F-11")]
    [InlineData("crash before")]
    [InlineData("crash after")]
    public async Task A_crash_at_any_call_of_attaching_an_adopted_blob_never_loses_it(string fault)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 100, "More than 100 backend calls for one write.");
            await using var test = new FileAdoptionFaultTests();
            await test.PutBlobAsync("a.png");
            var file = await test.NewApp().Files.AdoptAsync("a.png", "image/png", test.Options());
            var app = test.NewApp();
            if (fault == "crash before")
                app.Fake.CrashBefore(_ => true, n);
            else
                app.Fake.CrashAfter(_ => true, n);

            var exception = await Check.Capture(() => app.Store<Document>().AddAsync(new Document("f", "1") { Main = file }));
            var what = $"{fault} call {n}:\n{app.Fake.Log}\n";
            test.Time.Advance(Grace + TimeSpan.FromSeconds(1));
            var after = test.NewApp();
            Check.Equal(0, await after.Files.CleanupAsync(), $"{what}The cleanup deletes no adopted blob before a record had it.");

            Assert.True(await test.BlobExistsAsync("a.png"), $"{what}The blob is never lost.");
            var record = await after.Store<Document>().In("f").GetAsync("1");
            if (record is not null)
            {
                Check.Equal("legacy a.png", await after.Files.ReadTextAsync(record.Value.Main!), $"{what}The record has the file.");
                await Check.ThrowsAsync<FileInUseException>(() => after.Files.DeleteAsync(file), $"{what}It is the record's.");
            }
            else
            {
                Check.Equal(0, (await test.RawRowsAsync(test.Env.FilesTable)).Count, $"{what}Without record the tracking has ended.");
            }

            if (exception is null)
            {
                Check.NotNull(record, $"{what}Success means the record is there.");
                return;
            }
        }
    }

    [StorageTheory]
    [Trait("Rule", "F-24")]
    [Trait("Rule", "F-11")]
    [InlineData("crash before", true)]
    [InlineData("crash after", true)]
    [InlineData("crash before", false)]
    [InlineData("crash after", false)]
    public async Task A_crash_at_any_call_of_deleting_the_record_ends_as_DeleteWithRecord_says(string fault, bool deleteWithRecord)
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 100, "More than 100 backend calls for one delete.");
            await using var test = new FileAdoptionFaultTests();
            await test.PutBlobAsync("a.png");
            var setup = test.NewApp();
            var file = await setup.Files.AdoptAsync("a.png", "image/png", test.Options(deleteWithRecord));
            await setup.Store<Document>().AddAsync(new Document("f", "1") { Main = file });
            var app = test.NewApp();
            if (fault == "crash before")
                app.Fake.CrashBefore(_ => true, n);
            else
                app.Fake.CrashAfter(_ => true, n);

            var exception = await Check.Capture(() => app.Store<Document>().In("f").DeleteAsync("1"));
            var what = $"{fault} call {n}, DeleteWithRecord {deleteWithRecord}:\n{app.Fake.Log}\n";
            test.Time.Advance(Grace + TimeSpan.FromSeconds(1));
            var after = test.NewApp();
            await after.Files.CleanupAsync();

            var record = await after.Store<Document>().In("f").GetAsync("1");
            if (record is not null)
            {
                Check.Equal("legacy a.png", await after.Files.ReadTextAsync(record.Value.Main!), $"{what}The record still has the file.");
            }
            else
            {
                Check.Equal(!deleteWithRecord, await test.BlobExistsAsync("a.png"), $"{what}Once the record is gone, the blob is deleted only with DeleteWithRecord.");
                Check.Equal(0, (await test.RawRowsAsync(test.Env.FilesTable)).Count, $"{what}No tracking row is left.");
            }

            if (exception is null)
            {
                Check.Null(record, $"{what}Success means the record is gone.");
                return;
            }
        }
    }

    [StorageFact]
    [Trait("Rule", "F-24")]
    [Trait("Rule", "F-11")]
    public async Task A_crash_at_any_call_of_DeleteAsync_of_an_adopted_blob_is_finished_by_the_cleanup()
    {
        for (var n = 1; ; n++)
        {
            Assert.True(n < 100, "More than 100 backend calls for one delete.");
            await using var test = new FileAdoptionFaultTests();
            await test.PutBlobAsync("a.png");
            var file = await test.NewApp().Files.AdoptAsync("a.png", "image/png", test.Options());
            var app = test.NewApp();
            app.Fake.CrashAfter(_ => true, n);

            var exception = await Check.Capture(() => app.Files.DeleteAsync(file));
            var what = $"crash after call {n}:\n{app.Fake.Log}\n";
            // The first tracking write of DeleteAsync marks the file as being deleted.
            var began = app.Fake.Calls.Any(test.IsTrackingWrite);
            test.Time.Advance(Grace + TimeSpan.FromSeconds(1));
            await test.NewApp().Files.CleanupAsync();

            Check.Equal(!began, await test.BlobExistsAsync("a.png"), $"{what}A delete that has begun is finished; one that has not leaves the blob, which the cleanup gives back.");
            Check.Equal(0, (await test.RawRowsAsync(test.Env.FilesTable)).Count, $"{what}No tracking row is left.");
            if (exception is null)
            {
                Assert.True(began, $"{what}Success means the delete began.");
                return;
            }
        }
    }
}
