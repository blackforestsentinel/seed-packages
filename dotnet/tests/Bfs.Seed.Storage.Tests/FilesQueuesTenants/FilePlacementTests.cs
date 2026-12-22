using System.Text.Json;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-20, F-21, F-25: folders, further containers and the existence check.</summary>
[Trait("Area", "Files")]
public abstract class FilePlacementTests(StorageEnvironment environment) : FileTestBase(environment)
{
    // F-21

    [StorageFact]
    [Trait("Rule", "F-21")]
    public async Task An_upload_with_a_folder_lies_in_that_folder_under_a_random_name()
    {
        var file = await Files.UploadAsync(Text("hello"), "text/plain", new FileUploadOptions("a.txt") { Folder = "tenant/42/images" });

        Assert.StartsWith("tenant/42/images/", file.Name, StringComparison.Ordinal);
        var random = file.Name["tenant/42/images/".Length..];
        Assert.True(random.Length == 32 && random.All(char.IsAsciiHexDigitLower), $"The name ends in 32 random hex digits (F-3), not '{random}'.");
        Check.Null(file.Container, "FilesContainer: no container in the reference.");
        Assert.True(await BlobExistsAsync(Env.FilesContainer, file.Name), "The blob has the name of the reference.");
        Check.Equal("hello", await Files.ReadTextAsync(file), "Content.");
    }

    [StorageFact]
    [Trait("Rule", "F-21")]
    public async Task A_folder_may_have_spaces_umlauts_and_dots_within_segments_and_records_keep_and_drop_such_files()
    {
        var file = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = "Kunden Ä/v1.2/ü ß" });
        await Docs.AddAsync(new Document("f", "1") { Main = file });

        Check.Equal(file, (await Docs.In("f").GetAsync("1"))!.Value.Main, "The record keeps the reference.");
        await Docs.In("f").DeleteAsync("1");
        Assert.False(await BlobExistsAsync(Env.FilesContainer, file.Name), "Deleting the record deletes the file (F-9).");
        Check.Equal(0, (await TrackingRowsAsync()).Count, "No tracking row is left.");
    }

    [StorageTheory]
    [Trait("Rule", "F-21")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("/tenant")]
    [InlineData("tenant/")]
    [InlineData("tenant//images")]
    [InlineData("tenant/ /images")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("tenant/../other")]
    [InlineData("tenant/./images")]
    [InlineData("tenant\\images")]
    [InlineData("tenant\nimages")]
    [InlineData("tenant\0")]
    public async Task An_invalid_folder_is_refused_before_anything_is_written(string folder)
    {
        var options = new FileUploadOptions { Folder = folder };

        await Check.ThrowsAsync<ArgumentException>(() => Files.UploadAsync(Text("x"), "text/plain", options), $"UploadAsync with folder '{folder}'.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1), options), $"CreateUploadAsync with folder '{folder}'.");
        Check.Equal(0, (await TrackingRowsAsync()).Count, "No tracking row.");
    }

    [StorageFact]
    [Trait("Rule", "F-21")]
    [Trait("Rule", "K-2")]
    public async Task The_tracking_key_of_the_name_may_have_up_to_1024_characters_but_not_more()
    {
        // The '/' takes three characters in the key: 989 + 3 + 32 = 1,024. Azurite allows keys of 512 characters only, the service 1,024.
        var longest = new string('a', 989);
        var stored = Env is FakeEnvironment ? longest : new string('a', 477);

        var file = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = stored });
        Check.Equal(stored.Length + 33, file.Name.Length, "Name length.");
        Check.Equal("x", await Files.ReadTextAsync(file), "Content.");
        await Docs.AddAsync(new Document("f", "1") { Main = file });
        await Docs.In("f").DeleteAsync("1");
        Assert.False(await BlobExistsAsync(Env.FilesContainer, file.Name), "Tracked, so deleted with the record.");

        await Check.ThrowsAsync<ArgumentException>(
            () => Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = longest + "c" }), "One character more.");
        await Check.ThrowsAsync<ArgumentException>(
            () => Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = new string('a', 992) }), "A name of more than 1,024 characters.");
    }

    [StorageFact]
    [Trait("Rule", "F-21")]
    public async Task A_folder_whose_tracking_key_would_be_too_long_is_refused()
    {
        // Every '/' and space takes three characters in the tracking key (K-2).
        var folder = string.Join('/', Enumerable.Repeat("a b", 200));

        await Check.ThrowsAsync<ArgumentException>(
            () => Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Folder = folder }), "A name of 832 characters with a key of 1,632.");
        Check.Equal(0, (await TrackingRowsAsync()).Count, "No tracking row.");
    }

    [StorageFact]
    [Trait("Rule", "F-21")]
    [Trait("Rule", "F-6")]
    public async Task A_direct_upload_with_a_folder_lies_in_the_folder_and_completes_with_its_upload_id()
    {
        var ticket = await Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1), new FileUploadOptions("a.txt") { Folder = "tenant/1" });
        var put = await Env.PutLinkAsync(ticket.Url, ticket.Headers, "direct"u8.ToArray());
        Assert.True(put.IsSuccess, $"PUT answered {put.Status}.");

        var file = await Files.CompleteUploadAsync(ticket.UploadId);

        Assert.StartsWith("tenant/1/", file.Name, StringComparison.Ordinal);
        Check.Equal(("a.txt", 6L), (file.FileName, file.Size), "File name and size.");
        Check.Equal("direct", await Files.ReadTextAsync(file), "Content.");
        Check.Equal(file, await Files.CompleteUploadAsync(ticket.UploadId), "A repeated call returns an equal reference (F-6).");
    }

    [StorageFact]
    [Trait("Rule", "F-6")]
    [Trait("Rule", "F-20")]
    public async Task Without_folder_and_container_the_upload_id_is_still_the_name()
    {
        var ticket = await Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1));
        await Env.PutLinkAsync(ticket.Url, ticket.Headers, "x"u8.ToArray());

        var file = await Files.CompleteUploadAsync(ticket.UploadId);

        Check.Equal(ticket.UploadId, file.Name, "Upload ids of before keep working: they are the name.");
    }

    [StorageFact]
    [Trait("Rule", "F-21")]
    public async Task Media_uploads_take_the_folder_too()
    {
        var image = await Files.UploadImageAsync(new MemoryStream(MediaFiles.Png(4, 3)), new FileUploadOptions { Folder = "tenant/9/images", Container = Named });

        Assert.StartsWith("tenant/9/images/", image.Name, StringComparison.Ordinal);
        Check.Equal((Named, 4, 3), (image.Container, image.Width, image.Height), "Container and size of the image.");
        Assert.True(await BlobExistsAsync(Named, image.Name), "The blob is in the further container.");
        Check.Equal(image.Container, (await Files.AsImageAsync(image)).Container, "AsImageAsync keeps the container (F-19).");
    }

    // F-20

    [StorageFact]
    [Trait("Rule", "F-20")]
    public async Task An_upload_to_a_declared_container_is_read_linked_and_cleaned_up_there()
    {
        var file = await Files.UploadAsync(Text("in named"), "text/plain", new FileUploadOptions("n.txt") { Container = Named });

        Check.Equal(Named, file.Container, "The reference names the container.");
        Assert.True(await BlobExistsAsync(Named, file.Name), "The blob is in the further container.");
        Assert.False(await BlobExistsAsync(Env.FilesContainer, file.Name), "Not in FilesContainer.");
        Check.Equal("in named", await Files.ReadTextAsync(file), "OpenReadAsync reads from it.");
        var link = await Env.GetLinkAsync(await Files.GetReadUrlAsync(file, TimeSpan.FromMinutes(5)));
        Check.Equal("in named", System.Text.Encoding.UTF8.GetString(link.Body), "The read link points into it.");

        Time.Advance(Grace + TimeSpan.FromSeconds(1));
        Check.Equal(1, await Files.CleanupAsync(), "The cleanup deletes the orphan in the further container (F-11).");
        Assert.False(await BlobExistsAsync(Named, file.Name), "The blob is gone.");
    }

    [StorageFact]
    [Trait("Rule", "F-20")]
    [Trait("Rule", "F-9")]
    public async Task A_record_attaches_and_drops_files_of_several_containers()
    {
        var inNamed = await Files.UploadAsync(Text("n"), "text/plain", new FileUploadOptions { Container = Named });
        var inOther = await Files.UploadAsync(Text("o"), "text/plain", new FileUploadOptions { Container = Other });
        var inDefault = await Files.UploadAsync(Text("d"), "text/plain");
        var added = await Docs.AddAsync(new Document("f", "1") { Main = inNamed, Attachments = [inOther, inDefault] });

        Time.Advance(Grace + TimeSpan.FromSeconds(1));
        Check.Equal(0, await Files.CleanupAsync(), "Attached files stay, whatever their container.");

        await Docs.ReplaceAsync(added.Value with { Attachments = [inDefault] }, added.ETag);
        Assert.False(await BlobExistsAsync(Other, inOther.Name), "The dropped file is deleted from its container (F-9).");
        Assert.True(await BlobExistsAsync(Named, inNamed.Name), "The kept one stays.");
        Check.Equal("n", await Files.ReadTextAsync(inNamed), "And is readable.");
    }

    [StorageFact]
    [Trait("Rule", "F-20")]
    public async Task Naming_FilesContainer_is_the_same_as_naming_none()
    {
        var file = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Container = Env.FilesContainer });

        Check.Null(file.Container, "A reference to FilesContainer has no container.");
        var named = file with { Container = Env.FilesContainer };
        Check.Equal("x", await Files.ReadTextAsync(named), "A reference naming FilesContainer reads the same file.");
        await Docs.AddAsync(new Document("f", "1") { Main = named });
        await Check.ThrowsAsync<FileInUseException>(() => Files.DeleteAsync(file), "Both references are the same file: it belongs to the record.");
    }

    [StorageFact]
    [Trait("Rule", "F-20")]
    public async Task A_container_that_is_not_declared_is_refused_everywhere_and_nothing_is_written()
    {
        var undeclared = Env.FilesContainer + "-x";
        var file = await Files.UploadAsync(Text("x"), "text/plain");
        var foreign = file with { Container = undeclared };
        await RawFiles.UploadAsync(undeclared, file.Name, Text("foreign"), "text/plain");
        var rows = (await TrackingRowsAsync()).Count;

        await Check.ThrowsAsync<ArgumentException>(() => Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Container = undeclared }), "UploadAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.CreateUploadAsync("text/plain", TimeSpan.FromHours(1), new FileUploadOptions { Container = undeclared }), "CreateUploadAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.OpenReadAsync(foreign), "OpenReadAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.ExistsAsync(foreign), "ExistsAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.GetReadUrlAsync(foreign, TimeSpan.FromMinutes(1)), "GetReadUrlAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.DeleteAsync(foreign), "DeleteAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => Files.AdoptAsync(file.Name, "text/plain", new FileAdoptOptions { Container = undeclared }), "AdoptAsync.");
        await Check.ThrowsAsync<ArgumentException>(() => Docs.AddAsync(new Document("f", "1") { Main = foreign }), "A record write that attaches it.");

        Check.Null(await Docs.In("f").GetAsync("1"), "The record was not written.");
        Check.Equal(rows, (await TrackingRowsAsync()).Count, "No tracking row was written.");
        Assert.True(await BlobExistsAsync(undeclared, file.Name), "The foreign blob is untouched.");
        if (Env is AzuriteEnvironment azurite)
        {
            await azurite.Clients.Blobs.GetBlobContainerClient(undeclared).DeleteIfExistsAsync();
        }
    }

    [StorageTheory]
    [Trait("Rule", "F-20")]
    [InlineData("ab")]
    [InlineData("Upper")]
    [InlineData("-lead")]
    [InlineData("trail-")]
    [InlineData("dou--ble")]
    [InlineData("under_score")]
    public async Task Invalid_declared_containers_are_an_InvalidOperationException_at_the_first_use(string name)
    {
        var files = Host<Document>(Document.Declare, o => o.FileContainers = [name]).Files;

        await Check.ThrowsAsync<InvalidOperationException>(() => files.UploadAsync(Text("x"), "text/plain"), $"FileContainers with '{name}'.");
    }

    [StorageFact]
    [Trait("Rule", "F-20")]
    public async Task The_overflow_container_cannot_be_declared_for_files()
    {
        var files = Host<Document>(Document.Declare, o => o.FileContainers = [Env.OverflowContainer]).Files;

        await Check.ThrowsAsync<InvalidOperationException>(() => files.UploadAsync(Text("x"), "text/plain"), "The OverflowContainer belongs to the library.");
    }

    [StorageFact]
    [Trait("Rule", "F-20")]
    [Trait("Rule", "M-2")]
    public void The_container_is_left_out_of_the_JSON_when_it_is_null_so_old_references_stay_valid()
    {
        var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var plain = new FileRef { Name = "n", Size = 1, ContentType = "text/plain", UploadedAt = at };
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var json = JsonSerializer.Serialize(plain, options);
        Assert.DoesNotContain("container", json, StringComparison.OrdinalIgnoreCase);
        Check.Equal(plain, JsonSerializer.Deserialize<FileRef>(json, options), "Round trip without container.");
        var named = plain with { Container = "legacy" };
        Check.Equal(named, JsonSerializer.Deserialize<FileRef>(JsonSerializer.Serialize(named, options), options), "Round trip with container.");
        Check.Equal(plain, JsonSerializer.Deserialize<FileRef>("""{"name":"n","size":1,"contentType":"text/plain","uploadedAt":"2026-01-01T00:00:00+00:00"}""", options), "JSON of before.");
    }

    // F-25

    [StorageFact]
    [Trait("Rule", "F-25")]
    public async Task ExistsAsync_tells_whether_the_content_is_there()
    {
        var file = await Files.UploadAsync(Text("x"), "text/plain", new FileUploadOptions { Container = Named, Folder = "a" });

        Assert.True(await Files.ExistsAsync(file), "After the upload.");
        Assert.True(await Files.DeleteAsync(file), "Deleted.");
        Assert.False(await Files.ExistsAsync(file), "After the delete.");
        Assert.False(await Files.ExistsAsync(file with { Name = "never-there" }), "A name that never existed.");
        await Check.ThrowsAsync<ArgumentNullException>(() => Files.ExistsAsync(null!), "Null.");
    }
}

public sealed class FilePlacementTests_Fake() : FilePlacementTests(new FakeEnvironment());

[Trait("Backend", "Azurite")]
public sealed class FilePlacementTests_Azurite() : FilePlacementTests(new AzuriteEnvironment());
