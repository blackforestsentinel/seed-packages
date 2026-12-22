using System.Collections.Immutable;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC F-7 to F-10, F-12, F-15: files of records.</summary>
[Trait("Area", "Files")]
public abstract class FileRecordTests(StorageEnvironment environment) : StorageTest(environment)
{
    private TestHost App => field ??= Host<Document>(Document.Declare);

    private IStore<Document> Store => App.Store<Document>();

    /// <summary>Ways to write a record, the first two for new ones only.</summary>
    private static readonly Dictionary<string, Func<IStore<Document>, Document, Task>> Writes = new()
    {
        ["AddAsync"] = (s, d) => s.AddAsync(d),
        ["unit of work, Add"] = (s, d) => s.In("f").BeginUnitOfWork().Add(d).CommitAsync(),
        ["UpsertAsync"] = (s, d) => s.UpsertAsync(d),
        ["unit of work, Upsert"] = (s, d) => s.In("f").BeginUnitOfWork().Upsert(d).CommitAsync(),
        ["ReplaceAsync"] = async (s, d) => await s.ReplaceAsync(d, (await s.In("f").GetAsync(d.Id))!.ETag),
        ["ReplaceAsync with ETag.All"] = (s, d) => s.ReplaceAsync(d, Azure.ETag.All),
        ["ModifyAsync"] = (s, d) => s.In("f").ModifyAsync(d.Id, _ => d),
        ["unit of work, Replace"] = async (s, d) => await s.In("f").BeginUnitOfWork().Replace(d, (await s.In("f").GetAsync(d.Id))!.ETag).CommitAsync(),
    };

    public static TheoryData<string> WriteNames => [.. Writes.Keys];

    public static TheoryData<string> Changes => [.. Writes.Keys.Skip(2)];

    private async Task<bool> ExistsAsync(FileRef file) => await RawFiles.GetSizeAsync(Env.FilesContainer, file.Name) is not null;

    private async Task ExpectAsync(string because, FileRef[] present, FileRef[] gone)
    {
        foreach (var file in present)
        {
            Assert.True(await ExistsAsync(file), $"{because}: the file '{file.FileName}' must exist.");
        }

        foreach (var file in gone)
        {
            Assert.False(await ExistsAsync(file), $"{because}: the file '{file.FileName}' must be deleted.");
        }
    }

    // F-7

    public sealed record Shelf(string Id)
    {
        public FileRef? Single { get; init; }

        public ImageRef? Image { get; init; }

        public VideoRef? Video { get; init; }

        public FileRef[] Array { get; init; } = [];

        public List<ImageRef> List { get; init; } = [];

        public IReadOnlyList<VideoRef> ReadOnlyList { get; init; } = [];

        public IEnumerable<FileRef> Enumerable { get; init; } = [];

        public ImmutableArray<FileRef> ImmutableArray { get; init; } = [];

        public ImmutableList<ImageRef> ImmutableList { get; init; } = [];
    }

    [StorageFact]
    [Trait("Rule", "F-7")]
    public async Task File_properties_of_every_kind_survive_and_keep_their_files()
    {
        var host = Host<Shelf>(s => s.SinglePartition("p").Key(x => x.Id));
        var files = new List<FileRef>();
        for (var i = 0; i < 12; i++)
        {
            files.Add(await host.UploadAsync($"file {i} ü"));
        }

        var shelf = new Shelf("a")
        {
            Single = files[0].AsCover(640, 480),
            Image = files[1].AsCover(),
            Video = files[2].AsClip(TimeSpan.FromMilliseconds(12_345)),
            Array = [files[3], files[4].AsClip()],
            List = [files[5].AsCover()],
            ReadOnlyList = [files[6].AsClip(), files[7].AsClip()],
            Enumerable = [files[8], files[9].AsCover()],
            ImmutableArray = [files[10]],
            ImmutableList = [files[11].AsCover()],
        };
        await host.Store<Shelf>().AddAsync(shelf);
        var read = (await host.Store<Shelf>().In("p").GetAsync("a"))!.Value;

        Check.Equal(shelf.Single, read.Single, "A FileRef property keeps an ImageRef with all its values.");
        Check.Equal((shelf.Image, shelf.Video), (read.Image, read.Video), "ImageRef and VideoRef properties.");
        Check.Sequence(shelf.Array, read.Array, "FileRef[], with a VideoRef in it.");
        Check.Sequence(shelf.List, read.List, "List<ImageRef>.");
        Check.Sequence(shelf.ReadOnlyList, read.ReadOnlyList, "IReadOnlyList<VideoRef>.");
        Check.Sequence(shelf.Enumerable, read.Enumerable, "IEnumerable<FileRef>, with an ImageRef in it.");
        Check.Sequence(shelf.ImmutableArray, read.ImmutableArray, "ImmutableArray<FileRef>.");
        Check.Sequence(shelf.ImmutableList, read.ImmutableList, "ImmutableList<ImageRef>.");

        Time.Advance(TimeSpan.FromDays(3));
        Check.Equal(0, await host.Files.CleanupAsync(), "Files deleted by cleanup although a record has them.");
        await ExpectAsync("After cleanup", [.. files], []);
        Check.Equal(true, await host.Store<Shelf>().In("p").DeleteAsync("a"), "DeleteAsync of the record.");
        await ExpectAsync("After deleting the record", [], [.. files]);
    }

    public sealed record Wrapper(string Name, FileRef? File);

    public sealed record Outer(string Name, Wrapper Inner);

    public sealed record InObject(string Id, Wrapper? Value);

    public sealed record InListOfObjects(string Id, List<Wrapper> Value);

    public sealed record InNestedList(string Id, List<List<FileRef>> Value);

    public sealed record InDictionary(string Id, Dictionary<string, ImageRef> Value);

    public sealed record InDeepObject(string Id, Outer[] Value);

    public sealed record Tree(string Id, Branch? Value);

    public sealed record Branch(string Name, List<Branch> Children, Branch? Parent);

    [StorageFact]
    [Trait("Rule", "F-7")]
    public async Task File_references_deeper_in_a_property_are_an_invalid_declaration()
    {
        Rejected<InObject>(s => s.SinglePartition("p").Key(x => x.Id), "a property in an object");
        Rejected<InListOfObjects>(s => s.SinglePartition("p").Key(x => x.Id), "objects in a list");
        Rejected<InNestedList>(s => s.SinglePartition("p").Key(x => x.Id), "a list of lists");
        Rejected<InDictionary>(s => s.SinglePartition("p").Key(x => x.Id), "a dictionary");
        Rejected<InDeepObject>(s => s.SinglePartition("p").Key(x => x.Id), "two objects deep in an array");

        var store = Host<Tree>(s => s.SinglePartition("p").Key(x => x.Id)).Store<Tree>();
        await store.AddAsync(new Tree("a", new Branch("root", [new Branch("child", [], null)], null)));
        Check.Equal("child", (await store.In("p").GetAsync("a"))!.Value.Value!.Children[0].Name, "A type that contains itself but no files can be stored.");

        void Rejected<T>(Action<StoreBuilder<T>> declare, string what) where T : class =>
            Check.Throws<StoreConfigurationException>(() => Host(s => s.AddStore(Table, declare)), $"A file reference in {what}.");
    }

    // F-8

    [StorageTheory, MemberData(nameof(WriteNames))]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-11")]
    public async Task Every_write_attaches_the_files_of_the_record(string how)
    {
        var isNew = how is "AddAsync" or "unit of work, Add";
        if (!isNew)
        {
            await Store.AddAsync(new Document("f", "a"));
        }

        FileRef[] files = [await App.UploadAsync("main"), await App.UploadAsync("cover"), await App.UploadAsync("one"), await App.UploadAsync("two")];
        await Writes[how](Store, new Document("f", "a") { Main = files[0], Cover = files[1].AsCover(), Attachments = [files[2], files[3]] });

        foreach (var file in files)
        {
            var exception = await Check.ThrowsAsync<FileInUseException>(() => App.Files.DeleteAsync(file), $"{how}: deleting '{file.FileName}', which belongs to the record now.");
            Check.Equal(file.Name, exception.Name, "Name of the exception.");
        }

        Time.Advance(TimeSpan.FromDays(2));
        Check.Equal(0, await App.Files.CleanupAsync(), $"{how}: files deleted by cleanup.");
        await Documents.AssertReadableAsync(App, await Documents.AllAsync(App), how);
    }

    [StorageTheory, MemberData(nameof(WriteNames))]
    [Trait("Rule", "F-8")]
    public async Task A_file_of_another_record_is_rejected_and_nothing_is_written(string how)
    {
        var (taken, own, unused) = (await App.UploadAsync("taken"), await App.UploadAsync("own"), await App.UploadAsync("unused"));
        await Store.AddAsync(new Document("f", "owner") { Attachments = [taken] });
        var isNew = how is "AddAsync" or "unit of work, Add";
        if (!isNew)
        {
            await Store.AddAsync(new Document("f", "a") { Title = "before", Main = own });
        }

        var exception = await Check.ThrowsAsync<FileInUseException>(() => Writes[how](Store, new Document("f", "a") { Title = "after", Main = unused, Cover = taken.AsCover() }), $"{how}: another record has the file of Cover.");

        Check.Equal(taken.Name, exception.Name, "Name of the exception.");
        var stored = await Store.In("f").GetAsync("a");
        Check.Equal(isNew ? null : "before", stored?.Value.Title, $"{how}: title of the record, which must not have been written.");
        await ExpectAsync($"{how}, afterwards", [taken, own, unused], []);
        Check.Equal(true, await App.Files.DeleteAsync(unused), $"{how}: the other new file stays without a record and can be deleted.");
    }

    [StorageTheory, MemberData(nameof(WriteNames))]
    [Trait("Rule", "F-8")]
    public async Task A_file_that_does_not_exist_is_rejected_and_nothing_is_written(string how)
    {
        var (missing, own) = (await App.UploadAsync("missing"), await App.UploadAsync("own"));
        await App.Files.DeleteAsync(missing);
        var isNew = how is "AddAsync" or "unit of work, Add";
        if (!isNew)
        {
            await Store.AddAsync(new Document("f", "a") { Title = "before", Main = own });
        }

        await Check.ThrowsAsync<FileNotFoundException>(() => Writes[how](Store, new Document("f", "a") { Title = "after", Attachments = [missing] }), $"{how}: the file was deleted.");
        await Check.ThrowsAsync<FileNotFoundException>(() => Writes[how](Store, new Document("f", "a") { Title = "after", Main = own with { Name = "invented" } }), $"{how}: the file never existed.");

        Check.Equal(isNew ? null : "before", (await Store.In("f").GetAsync("a"))?.Value.Title, $"{how}: title of the record, which must not have been written.");
        await ExpectAsync($"{how}, afterwards", [own], []);
    }

    [StorageFact]
    [Trait("Rule", "F-8")]
    public async Task A_file_belongs_to_one_record_also_across_partitions_kinds_and_tables()
    {
        var host = Host(s => s
            .AddStore<Document>(Table, b => b.Kind("doc").Partition(x => x.Folder).Key(x => x.Id))
            .AddStore<Shelf>(Table, b => b.Kind("shelf").SinglePartition("f").Key(x => x.Id)));
        var other = Host(s => s.AddStore<Document>(Env.OtherTable, Document.Declare));
        var file = await host.UploadAsync("file");
        await host.Store<Document>().AddAsync(new Document("f", "a") { Main = file });

        await Check.ThrowsAsync<FileInUseException>(() => host.Store<Document>().AddAsync(new Document("g", "a") { Main = file }), "The same key in another partition.");
        await Check.ThrowsAsync<FileInUseException>(() => host.Store<Shelf>().AddAsync(new Shelf("a") { Single = file }), "The same key of another kind.");
        await Check.ThrowsAsync<FileInUseException>(() => other.Store<Document>().AddAsync(new Document("f", "a") { Main = file }), "The same key in another table.");

        Check.Equal((null, null, null), ((await host.Store<Document>().In("g").GetAsync("a"))?.Value, (await host.Store<Shelf>().In("f").GetAsync("a"))?.Value, (await other.Store<Document>().In("f").GetAsync("a"))?.Value), "None of the three was written.");
    }

    [StorageFact]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-9")]
    public async Task The_same_file_twice_in_one_record_stays_until_the_last_reference_goes()
    {
        var file = await App.UploadAsync("file");
        var first = await Store.AddAsync(new Document("f", "a") { Main = file, Cover = file.AsCover(), Attachments = [file, file] });

        var second = await Store.ReplaceAsync(new Document("f", "a") { Attachments = [file] }, first.ETag);
        await ExpectAsync("One of four references is left", [file], []);
        await Store.ReplaceAsync(new Document("f", "a"), second.ETag);
        await ExpectAsync("No reference is left", [], [file]);
    }

    [StorageFact]
    [Trait("Rule", "F-8")]
    public async Task One_file_in_two_records_of_a_unit_of_work_is_rejected_also_when_one_gives_it_up()
    {
        var (moved, fresh) = (await App.UploadAsync("moved"), await App.UploadAsync("fresh"));
        var owner = await Store.AddAsync(new Document("f", "owner") { Main = moved });
        var partition = Store.In("f");

        await Check.ThrowsAsync<FileInUseException>(() => partition.BeginUnitOfWork().Add(new Document("f", "a") { Main = fresh }).Add(new Document("f", "b") { Main = fresh }).CommitAsync(), "Two new records with the same file.");
        await Check.ThrowsAsync<FileInUseException>(() => partition.BeginUnitOfWork().Replace(new Document("f", "owner"), owner.ETag).Add(new Document("f", "a") { Main = moved }).CommitAsync(), "The owner gives the file up, another takes it.");
        await Check.ThrowsAsync<FileInUseException>(() => partition.BeginUnitOfWork().Add(new Document("f", "a") { Main = moved }).Delete<Document>("owner").CommitAsync(), "The owner is deleted, another takes the file.");

        Check.Sequence([owner.ETag], (await partition.Query().ToListAsync()).Select(x => x.ETag), "ETags of all records afterwards: the owner, unchanged.");
        await ExpectAsync("Afterwards", [moved, fresh], []);
        await Store.AddAsync(new Document("f", "a") { Main = fresh });
    }

    [StorageFact]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-9")]
    [Trait("Rule", "U-1")]
    public async Task A_unit_of_work_attaches_and_gives_up_files_of_several_records()
    {
        FileRef[] f = [await App.UploadAsync("0"), await App.UploadAsync("1"), await App.UploadAsync("2"), await App.UploadAsync("3"), await App.UploadAsync("4")];
        var a = await Store.AddAsync(new Document("f", "a") { Main = f[0], Attachments = [f[1]] });
        await Store.AddAsync(new Document("f", "b") { Main = f[2] });

        await Store.In("f").BeginUnitOfWork()
            .Replace(new Document("f", "a") { Attachments = [f[1], f[3]] }, a.ETag)
            .Delete<Document>("b")
            .Add(new Document("f", "c") { Main = f[4] })
            .CommitAsync();

        await ExpectAsync("Kept by a: 1; new in a: 3; new in c: 4; given up by a: 0; of the deleted b: 2", [f[1], f[3], f[4]], [f[0], f[2]]);
        Time.Advance(TimeSpan.FromDays(2));
        Check.Equal(0, await App.Files.CleanupAsync(), "Files left for cleanup.");
        await Documents.AssertReadableAsync(App, await Documents.AllAsync(App), "After cleanup");
    }

    [StorageFact]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-14")]
    public async Task A_record_can_have_more_files_than_a_batch_has_operations()
    {
        var files = await Task.WhenAll(Enumerable.Range(0, 130).Select(i => App.UploadAsync($"file {i}")));

        var stored = await Store.AddAsync(new Document("f", "a") { Attachments = files });
        Time.Advance(TimeSpan.FromDays(2));
        Check.Equal(0, await App.Files.CleanupAsync(), "Files deleted by cleanup while the record has them.");
        Check.Sequence(files, (await Store.In("f").GetAsync("a"))!.Value.Attachments, "Attachments read back.");
        await Store.ReplaceAsync(new Document("f", "a") { Attachments = files[..3] }, stored.ETag);

        await ExpectAsync("After dropping 127 of 130 files", files[..3], files[3..]);
    }

    // F-9

    [StorageTheory, MemberData(nameof(Changes))]
    [Trait("Rule", "F-9")]
    public async Task Files_a_write_drops_are_deleted_and_those_that_stay_are_not(string how)
    {
        FileRef[] f = [await App.UploadAsync("replaced"), await App.UploadAsync("set to null"), await App.UploadAsync("dropped"), await App.UploadAsync("kept"), await App.UploadAsync("moved to another property"), await App.UploadAsync("new")];
        await Store.AddAsync(new Document("f", "a") { Main = f[0], Cover = f[1].AsCover(), Attachments = [f[2], f[3], f[4]] });

        await Writes[how](Store, new Document("f", "a") { Main = f[5], Clip = f[4].AsClip(), Attachments = [f[3]] });

        await ExpectAsync(how, f[3..], f[..3]);
        await Documents.AssertReadableAsync(App, await Documents.AllAsync(App), how);
        await Check.ThrowsAsync<FileNotFoundException>(() => Store.AddAsync(new Document("f", "b") { Main = f[0] }), $"{how}: a file that was given up cannot be used again.");
    }

    [StorageFact]
    [Trait("Rule", "F-9")]
    public async Task A_reference_with_the_same_name_is_the_same_file()
    {
        var file = await App.UploadAsync("file");
        var stored = await Store.AddAsync(new Document("f", "a") { Main = file });

        await Store.ReplaceAsync(new Document("f", "a") { Main = file.AsCover(800, 600) with { FileName = "new name.png" } }, stored.ETag);

        await ExpectAsync("The reference is now an ImageRef with another file name", [file], []);
        var read = (await Store.In("f").GetAsync("a"))!.Value.Main;
        Check.Equal((800, "new name.png"), ((read as ImageRef)?.Width, read?.FileName), "Width and file name of the stored reference.");
    }

    [StorageTheory]
    [InlineData("DeleteAsync")]
    [InlineData("DeleteAsync with ETag")]
    [InlineData("unit of work")]
    [InlineData("unit of work with ETag")]
    [Trait("Rule", "F-9")]
    public async Task Deleting_a_record_deletes_its_files(string how)
    {
        var (file, other) = (await App.UploadAsync("file"), await App.UploadAsync("other"));
        var stored = await Store.AddAsync(new Document("f", "a") { Main = file });
        await Store.AddAsync(new Document("f", "b") { Main = other });
        var partition = Store.In("f");

        await (how switch
        {
            "DeleteAsync" => partition.DeleteAsync("a"),
            "DeleteAsync with ETag" => partition.DeleteAsync("a", stored.ETag),
            "unit of work" => partition.BeginUnitOfWork().Delete<Document>("a").CommitAsync(),
            _ => partition.BeginUnitOfWork().Delete<Document>("a", stored.ETag).CommitAsync(),
        });

        await ExpectAsync(how, [other], [file]);
    }

    // F-10

    [StorageTheory]
    [InlineData("AddAsync, key exists")]
    [InlineData("AddAsync, unique value taken")]
    [InlineData("ReplaceAsync, old ETag")]
    [InlineData("UpsertAsync, unique value taken")]
    [InlineData("ModifyAsync, unique value taken")]
    [InlineData("ModifyAsync, callback throws")]
    [InlineData("DeleteAsync, old ETag")]
    [InlineData("unit of work, one write fails")]
    [Trait("Rule", "F-10")]
    public async Task After_a_failed_write_old_and_new_files_are_readable_and_the_new_ones_usable(string how)
    {
        var host = Host<Document>(Document.DeclareWithUniqueNumber);
        var store = host.Store<Document>();
        FileRef[] f = [await host.UploadAsync("old"), await host.UploadAsync("other"), await host.UploadAsync("new 1"), await host.UploadAsync("new 2")];
        var outdated = await store.AddAsync(new Document("f", "a") { Main = f[0] });
        await store.UpsertAsync(new Document("f", "a") { Main = f[0], Title = "current" });
        await store.AddAsync(new Document("f", "b") { Main = f[1], Number = "1" });
        var change = new Document("f", "a") { Main = f[2], Attachments = [f[3]] };
        var partition = store.In("f");

        await Check.ThrowsAsync<Exception>(() => how switch
        {
            "AddAsync, key exists" => store.AddAsync(change),
            "AddAsync, unique value taken" => store.AddAsync(change with { Id = "c", Number = "1" }),
            "ReplaceAsync, old ETag" => store.ReplaceAsync(change, outdated.ETag),
            "UpsertAsync, unique value taken" => store.UpsertAsync(change with { Number = "1" }),
            "ModifyAsync, unique value taken" => partition.ModifyAsync("a", _ => change with { Number = "1" }),
            "ModifyAsync, callback throws" => partition.ModifyAsync("a", _ => throw new InvalidDataException()),
            "DeleteAsync, old ETag" => partition.DeleteAsync("a", outdated.ETag),
            _ => partition.BeginUnitOfWork().Upsert(change).Delete<Document>("b").Replace(new Document("f", "c"), outdated.ETag).CommitAsync(),
        }, $"{how}.");

        await ExpectAsync($"{how}, afterwards", f, []);
        Check.Sequence(["current", null], (await Documents.AllAsync(host)).Select(d => d.Title), $"{how}: titles of the records a and b, which must be unchanged.");
        await store.AddAsync(new Document("f", "d") { Main = f[2], Attachments = [f[3]] });
        await Documents.AssertReadableAsync(host, await Documents.AllAsync(host), $"{how}, after using the new files in another record");
        Time.Advance(TimeSpan.FromDays(2));
        await host.Files.CleanupAsync();
        await ExpectAsync($"{how}, after the new files were used and cleanup ran", f, []);
    }

    // F-6, F-15

    [StorageFact]
    [Trait("Rule", "F-6")]
    [Trait("Rule", "F-8")]
    [Trait("Rule", "F-12")]
    public async Task A_directly_uploaded_file_can_be_attached()
    {
        var ticket = await App.Files.CreateUploadAsync("text/plain", TimeSpan.FromMinutes(5), new FileUploadOptions("content"));
        await Env.PutLinkAsync(ticket.Url, ticket.Headers, "content"u8.ToArray());
        var file = await App.Files.CompleteUploadAsync(ticket.UploadId);

        Check.Equal(file, await App.Files.CompleteUploadAsync(ticket.UploadId), "A repeated CompleteUploadAsync while the file belongs to no record (F-6).");
        await Store.AddAsync(new Document("f", "a") { Main = file });
        await Check.ThrowsAsync<FileNotFoundException>(() => App.Files.CompleteUploadAsync(ticket.UploadId), "CompleteUploadAsync after a record attached the file: the upload is done with (F-6).");
        Time.Advance(TimeSpan.FromDays(2));

        Check.Equal(0, await App.Files.CleanupAsync(), "Files deleted by cleanup.");
        await Documents.AssertReadableAsync(App, await Documents.AllAsync(App), "After cleanup");
        await Store.In("f").DeleteAsync("a");
        await ExpectAsync("After deleting the record", [], [file]);
        await Check.ThrowsAsync<FileNotFoundException>(() => App.Files.CompleteUploadAsync(ticket.UploadId), "CompleteUploadAsync after the record and its file were deleted.");
    }

    [StorageFact]
    [Trait("Rule", "F-15")]
    public async Task A_file_of_a_record_cannot_be_deleted()
    {
        var file = await App.UploadAsync("file");
        await Store.AddAsync(new Document("f", "a") { Attachments = [file] });

        await Check.ThrowsAsync<FileInUseException>(() => App.Files.DeleteAsync(file), "DeleteAsync of a file of a record.");

        Check.Equal("file", await App.Files.ReadTextAsync(file), "Content afterwards.");
    }
}

public sealed class FileRecordTests_Fake() : FileRecordTests(new FakeEnvironment());

public sealed class FileRecordTests_FakeWithShortPages() : FileRecordTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class FileRecordTests_Azurite() : FileRecordTests(new AzuriteEnvironment());
