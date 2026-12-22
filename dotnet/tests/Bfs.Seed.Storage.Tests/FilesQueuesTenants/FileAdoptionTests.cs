namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-22 to F-24: taking over blobs that an app wrote before it used the library.</summary>
[Trait("Area", "Files")]
public abstract class FileAdoptionTests(StorageEnvironment environment) : FileTestBase(environment)
{
    private FileAdoptOptions InNamed => new("Logo.png") { Container = Named };

    // F-22

    [StorageFact]
    [Trait("Rule", "F-22")]
    public async Task An_adopted_blob_gets_a_reference_and_can_be_attached_to_a_record()
    {
        var name = await PutBlobAsync(Named, "tenant/1/images/logo.png", "legacy content");
        Time.Advance(TimeSpan.FromMinutes(3));

        var file = await Files.AdoptAsync(name, "image/png", InNamed);

        Check.Equal((name, Named, 14L, "image/png", "Logo.png", (string?)null, Time.GetUtcNow()),
            (file.Name, file.Container, file.Size, file.ContentType, file.FileName, file.Sha256, file.UploadedAt), "Name, container, size, content type, file name, no SHA-256, time of the adoption.");
        await Docs.AddAsync(new Document("f", "1") { Main = file });
        Check.Equal("legacy content", await Files.ReadTextAsync((await Docs.In("f").GetAsync("1"))!.Value.Main!), "Read through the record.");
        Time.Advance(Grace * 2);
        Check.Equal(0, await Files.CleanupAsync(), "An attached adopted file is not cleaned up.");
        Assert.True(await BlobExistsAsync(Named, name), "The blob stays.");
    }

    [StorageFact]
    [Trait("Rule", "F-22")]
    public async Task A_blob_of_FilesContainer_can_be_adopted_too()
    {
        var name = await PutBlobAsync(Env.FilesContainer, "old/blob.txt", "x");

        var file = await Files.AdoptAsync(name, "text/plain");

        Check.Null(file.Container, "FilesContainer.");
        Check.Equal("x", await Files.ReadTextAsync(file), "Content.");
    }

    [StorageFact]
    [Trait("Rule", "F-22")]
    public async Task A_missing_blob_is_a_FileNotFoundException_and_nothing_is_tracked()
    {
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.AdoptAsync("tenant/1/missing.png", "image/png", InNamed), "Missing blob.");
        await PutBlobAsync(Other, "tenant/1/elsewhere.png", "x");
        await Check.ThrowsAsync<FileNotFoundException>(() => Files.AdoptAsync("tenant/1/elsewhere.png", "image/png", InNamed), "A blob of the same name in another container is another file.");

        Check.Equal(0, (await TrackingRowsAsync()).Count, "No tracking row.");
    }

    [StorageTheory]
    [Trait("Rule", "F-22")]
    [InlineData("")]
    [InlineData("a\nb")]
    [InlineData("a\u0001")]
    public async Task An_invalid_name_is_an_ArgumentException(string name)
    {
        await Check.ThrowsAsync<ArgumentException>(() => Files.AdoptAsync(name, "image/png", InNamed), $"Name '{name}'.");
        Check.Equal(0, (await TrackingRowsAsync()).Count, "No tracking row.");
    }

    [StorageFact]
    [Trait("Rule", "F-22")]
    public async Task Overlong_names_content_types_and_file_names_are_refused()
    {
        await Check.ThrowsAsync<ArgumentException>(() => Files.AdoptAsync(new string('a', 1025), "image/png", InNamed), "Name of 1,025 characters.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.AdoptAsync(string.Concat(Enumerable.Repeat("a/", 400)), "image/png", InNamed), "Name whose tracking key is too long.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.AdoptAsync("a", "png", InNamed), "Content type without subtype (F-2).");
        await Check.ThrowsAsync<ArgumentException>(() => Files.AdoptAsync("a", "image/png", new FileAdoptOptions(new string('n', 32_769)) { Container = Named }), "File name too long for a column.");
        await Check.ThrowsAsync<ArgumentNullException>(() => Files.AdoptAsync(null!, "image/png"), "Null name.");
    }

    // F-23

    [StorageFact]
    [Trait("Rule", "F-23")]
    public async Task Adopting_again_returns_an_equal_reference_and_starts_the_grace_period_anew()
    {
        var name = await PutBlobAsync(Named, "a.png", "x");
        var first = await Files.AdoptAsync(name, "image/png", InNamed);
        Time.Advance(Grace - TimeSpan.FromHours(1));

        var second = await Files.AdoptAsync(name, "image/png", InNamed);
        Time.Advance(TimeSpan.FromHours(2));

        Check.Equal(first, second, "Equal reference, with the time of the first adoption.");
        Check.Equal(0, await Files.CleanupAsync(), "Within the grace period of the second call.");
        await Docs.AddAsync(new Document("f", "1") { Main = second });
        Check.Equal("x", await Files.ReadTextAsync(second), "Attached and readable.");
    }

    [StorageFact]
    [Trait("Rule", "F-23")]
    public async Task Adopting_again_with_other_details_is_an_InvalidOperationException()
    {
        var name = await PutBlobAsync(Named, "a.png", "x");
        await Files.AdoptAsync(name, "image/png", InNamed);

        await Check.ThrowsAsync<InvalidOperationException>(() => Files.AdoptAsync(name, "image/jpeg", InNamed), "Other content type.");
        await Check.ThrowsAsync<InvalidOperationException>(() => Files.AdoptAsync(name, "image/png", InNamed with { FileName = "Other.png" }), "Other file name.");
        await Check.ThrowsAsync<InvalidOperationException>(() => Files.AdoptAsync(name, "image/png", InNamed with { DeleteWithRecord = false }), "Other DeleteWithRecord.");
    }

    [StorageFact]
    [Trait("Rule", "F-23")]
    [Trait("Rule", "F-8")]
    public async Task A_file_a_record_has_cannot_be_adopted_or_attached_to_a_second_record()
    {
        var name = await PutBlobAsync(Named, "a.png", "x");
        var file = await Files.AdoptAsync(name, "image/png", InNamed);
        await Docs.AddAsync(new Document("f", "1") { Main = file });

        await Check.ThrowsAsync<FileInUseException>(() => Files.AdoptAsync(name, "image/png", InNamed), "Adopting a file of a record.");
        await Check.ThrowsAsync<FileInUseException>(() => Docs.AddAsync(new Document("f", "2") { Main = file }), "Attaching it to a second record (F-8).");
        Check.Null(await Docs.In("f").GetAsync("2"), "The second record was not written.");
    }

    [StorageFact]
    [Trait("Rule", "F-23")]
    public async Task A_file_the_library_uploaded_cannot_be_adopted()
    {
        var file = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Container = Named });

        await Check.ThrowsAsync<InvalidOperationException>(() => Files.AdoptAsync(file.Name, "text/plain", new FileAdoptOptions { Container = Named }), "A free uploaded file.");
        await Docs.AddAsync(new Document("f", "1") { Main = file });
        await Check.ThrowsAsync<FileInUseException>(() => Files.AdoptAsync(file.Name, "text/plain", new FileAdoptOptions { Container = Named }), "An attached uploaded file.");
    }

    // F-24

    [StorageFact]
    [Trait("Rule", "F-24")]
    public async Task An_adopted_blob_no_record_takes_is_given_back_by_the_cleanup_not_deleted()
    {
        var name = await PutBlobAsync(Named, "a.png", "x");
        await Files.AdoptAsync(name, "image/png", InNamed);
        Time.Advance(Grace + TimeSpan.FromSeconds(1));

        Check.Equal(0, await Files.CleanupAsync(), "Nothing is deleted, so nothing is counted.");

        Assert.True(await BlobExistsAsync(Named, name), "The blob stays.");
        Check.Equal(0, (await TrackingRowsAsync()).Count, "Its tracking has ended.");
        var again = await Files.AdoptAsync(name, "image/jpeg", InNamed);
        Check.Equal(("image/jpeg", Time.GetUtcNow()), (again.ContentType, again.UploadedAt), "Adopting it again is a new adoption, with new details.");
    }

    [StorageFact]
    [Trait("Rule", "F-24")]
    [Trait("Rule", "F-9")]
    public async Task A_record_that_drops_an_adopted_file_deletes_the_blob_by_default()
    {
        var name = await PutBlobAsync(Named, "a.png", "x");
        var file = await Files.AdoptAsync(name, "image/png", InNamed);
        var added = await Docs.AddAsync(new Document("f", "1") { Main = file });

        await Docs.ReplaceAsync(added.Value with { Main = null }, added.ETag);

        Assert.False(await BlobExistsAsync(Named, name), "The record owned the blob.");
        Check.Equal(0, (await TrackingRowsAsync()).Count, "No tracking row is left.");
    }

    [StorageFact]
    [Trait("Rule", "F-24")]
    public async Task With_DeleteWithRecord_false_dropping_and_deleting_the_record_only_end_the_tracking()
    {
        var keep = InNamed with { DeleteWithRecord = false };
        var dropped = await Files.AdoptAsync(await PutBlobAsync(Named, "a.png", "a"), "image/png", keep);
        var withRecord = await Files.AdoptAsync(await PutBlobAsync(Named, "b.png", "b"), "image/png", keep);
        var added = await Docs.AddAsync(new Document("f", "1") { Main = dropped, Attachments = [withRecord] });

        await Docs.ReplaceAsync(added.Value with { Main = null }, added.ETag);
        await Docs.In("f").DeleteAsync("1");

        Assert.True(await BlobExistsAsync(Named, "a.png"), "The dropped blob stays.");
        Assert.True(await BlobExistsAsync(Named, "b.png"), "The blob of the deleted record stays.");
        Check.Equal(0, (await TrackingRowsAsync()).Count, "Their tracking has ended.");
        var again = await Files.AdoptAsync("a.png", "image/png", keep);
        await Docs.AddAsync(new Document("f", "2") { Main = again });
        Check.Equal("a", await Files.ReadTextAsync(again), "It can be adopted and attached again.");
    }

    [StorageFact]
    [Trait("Rule", "F-24")]
    [Trait("Rule", "F-9")]
    public async Task Deleting_the_record_deletes_an_adopted_blob_by_default()
    {
        var file = await Files.AdoptAsync(await PutBlobAsync(Named, "a.png", "x"), "image/png", InNamed);
        await Docs.AddAsync(new Document("f", "1") { Attachments = [file] });

        await Docs.In("f").DeleteAsync("1");

        Assert.False(await BlobExistsAsync(Named, "a.png"), "Deleted with the record.");
    }

    [StorageFact]
    [Trait("Rule", "F-24")]
    [Trait("Rule", "F-15")]
    public async Task DeleteAsync_deletes_a_free_adopted_blob_and_refuses_an_attached_one()
    {
        var free = await Files.AdoptAsync(await PutBlobAsync(Named, "free.png", "x"), "image/png", InNamed);
        var attached = await Files.AdoptAsync(await PutBlobAsync(Named, "attached.png", "x"), "image/png", InNamed);
        await Docs.AddAsync(new Document("f", "1") { Main = attached });

        Assert.True(await Files.DeleteAsync(free), "The free one is deleted.");
        Assert.False(await BlobExistsAsync(Named, "free.png"), "Its blob is gone.");
        await Check.ThrowsAsync<FileInUseException>(() => Files.DeleteAsync(attached), "The attached one is refused (F-15).");
        Assert.False(await Files.DeleteAsync(attached with { Name = "never-adopted.png" }), "A blob that is not tracked is not deleted.");
    }

    [StorageFact]
    [Trait("Rule", "F-20")]
    [Trait("Rule", "F-24")]
    public async Task Blobs_of_the_same_name_in_two_containers_are_two_files()
    {
        await PutBlobAsync(Named, "same.png", "named");
        await PutBlobAsync(Other, "same.png", "other");
        var inNamed = await Files.AdoptAsync("same.png", "image/png", InNamed);
        var inOther = await Files.AdoptAsync("same.png", "image/png", InNamed with { Container = Other });
        var added = await Docs.AddAsync(new Document("f", "1") { Main = inNamed, Attachments = [inOther] });

        await Docs.ReplaceAsync(added.Value with { Attachments = [] }, added.ETag);

        Assert.False(await BlobExistsAsync(Other, "same.png"), "The dropped one is deleted.");
        Check.Equal("named", await Files.ReadTextAsync(inNamed), "The other one stays.");
        Check.Equal(1, (await TrackingRowsAsync()).Count, "One tracking row is left.");
    }

    [StorageFact]
    [Trait("Rule", "F-24")]
    [Trait("Rule", "F-10")]
    public async Task A_record_write_that_fails_leaves_the_adopted_blob_free_and_the_cleanup_gives_it_back()
    {
        var file = await Files.AdoptAsync(await PutBlobAsync(Named, "a.png", "x"), "image/png", InNamed);
        await Docs.AddAsync(new Document("f", "1"));

        await Check.ThrowsAsync<DuplicateKeyException>(() => Docs.AddAsync(new Document("f", "1") { Main = file }), "The key is taken.");
        Time.Advance(Grace + TimeSpan.FromSeconds(1));
        Check.Equal(0, await Files.CleanupAsync(), "Nothing deleted.");

        Assert.True(await BlobExistsAsync(Named, "a.png"), "The legacy blob is never lost by a failed write.");
    }
}

public sealed class FileAdoptionTests_Fake() : FileAdoptionTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class FileAdoptionTests_Azurite() : FileAdoptionTests(new AzuriteEnvironment());
