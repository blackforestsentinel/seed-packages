using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A record with files in every kind of property a form would have.</summary>
public sealed record Document(string Folder, string Id)
{
    public string? Title { get; init; }

    public string? Number { get; init; }

    public FileRef? Main { get; init; }

    public ImageRef? Cover { get; init; }

    public VideoRef? Clip { get; init; }

    public IReadOnlyList<FileRef> Attachments { get; init; } = [];

    public IEnumerable<FileRef> Files => Attachments.Concat(new FileRef?[] { Main, Cover, Clip }.OfType<FileRef>());

    public static void Declare(StoreBuilder<Document> store) => store.Partition(x => x.Folder).Key(x => x.Id);

    public static void DeclareWithUniqueNumber(StoreBuilder<Document> store) => store.Partition(x => x.Folder).Key(x => x.Id).UniqueIndex(x => x.Number);

    /// <summary>Everything a comparison needs: the list property has no value equality.</summary>
    public string Describe() => $"{Folder}/{Id} '{Title}' main={Main} cover={Cover} clip={Clip} attachments=[{string.Join(", ", Attachments)}]";
}

public static class Documents
{
    /// <summary>Uploads a small file whose content is its file name.</summary>
    public static Task<FileRef> UploadAsync(this TestHost host, string content) =>
        host.Files.UploadAsync(new MemoryStream(Encoding.UTF8.GetBytes(content)), "text/plain", new FileUploadOptions(content));

    public static ImageRef AsCover(this FileRef file, int width = 4, int height = 3) =>
        new() { Name = file.Name, Size = file.Size, ContentType = "image/png", FileName = file.FileName, Sha256 = file.Sha256, UploadedAt = file.UploadedAt, Width = width, Height = height };

    public static VideoRef AsClip(this FileRef file, TimeSpan? duration = null) =>
        new() { Name = file.Name, Size = file.Size, ContentType = "video/mp4", FileName = file.FileName, Sha256 = file.Sha256, UploadedAt = file.UploadedAt, Width = 4, Height = 3, Duration = duration };

    public static async Task<Document[]> AllAsync(TestHost host, string folder = "f") =>
        [.. (await host.Store<Document>().In(folder).Query().ToListAsync()).Select(x => x.Value)];

    /// <summary>F-11: every file of every record is there with its content.</summary>
    public static async Task AssertReadableAsync(TestHost host, IEnumerable<Document> documents, string because)
    {
        foreach (var document in documents)
        {
            foreach (var file in document.Files)
            {
                string? content = null;
                var exception = await Check.Capture(async () => content = await host.Files.ReadTextAsync(file));
                Assert.True(exception is null, $"{because}: record {document.Id} has the file '{file.FileName}', but it cannot be read: {exception}");
                Check.Equal(file.FileName, content, $"{because}: content of the file '{file.FileName}' of record {document.Id}.");
            }
        }
    }
}
