namespace Bfs.Seed.Storage.Tests.EdgeCases;

/// <summary>SPEC F: lifetimes and sizes at their limits, to the tick and to the byte.</summary>
[Trait("Area", "Files")]
[Trait("Category", "EdgeCase")]
public sealed class FileEdgeCaseTests() : FakeStorageTest
{
    [StorageFact]
    [Trait("Rule", "F-5")]
    public async Task Lifetimes_of_links_are_checked_to_the_tick()
    {
        var files = Host(_ => { }).Files;
        var file = await files.UploadTextAsync("x");

        foreach (var validFor in new[] { TimeSpan.FromTicks(1), TimeSpan.FromDays(7) - TimeSpan.FromTicks(1) })
        {
            await files.GetReadUrlAsync(file, validFor);
            Check.Equal(Time.GetUtcNow() + validFor, (await files.CreateUploadAsync("text/plain", validFor)).ExpiresAt, $"ExpiresAt of a ticket for {validFor} (F-5: positive and at most 7 days).");
        }

        foreach (var validFor in new[] { TimeSpan.FromDays(7) + TimeSpan.FromTicks(1), -TimeSpan.FromTicks(1), TimeSpan.MinValue })
        {
            await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => files.GetReadUrlAsync(file, validFor), $"GetReadUrlAsync for {validFor} (F-5).");
            await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => files.CreateUploadAsync("text/plain", validFor), $"CreateUploadAsync for {validFor} (F-5).");
        }
    }

    [StorageFact]
    [Trait("Rule", "F-2")]
    public async Task MaxBytes_of_zero_allows_only_an_empty_file()
    {
        var files = Host(_ => { }).Files;

        var empty = await files.UploadAsync(new MemoryStream(), "application/octet-stream", new FileUploadOptions(MaxBytes: 0));
        var exception = await Check.ThrowsAsync<FileTooLargeException>(() => files.UploadAsync(new MemoryStream([0]), "application/octet-stream", new FileUploadOptions(MaxBytes: 0)), "One byte with MaxBytes 0.");

        Check.Equal(0L, empty.Size, "An empty file with MaxBytes 0 (F-2: an empty file is valid).");
        Check.Equal(0, exception.MaxBytes, "MaxBytes of the exception.");
        Check.Sequence([empty.Name], FileStorage.Names(Env.FilesContainer), "Only the empty file remains (F-2: no file remains of a rejected upload).");
    }

    [StorageFact]
    [Trait("Rule", "F-2")]
    public async Task MaxBytes_of_text_counts_its_UTF8_bytes()
    {
        var files = Host(_ => { }).Files;

        await Check.ThrowsAsync<FileTooLargeException>(() => files.UploadTextAsync("ü", options: new FileUploadOptions(MaxBytes: 1)), "'ü' is two bytes in UTF-8, more than MaxBytes 1.");
        await Check.ThrowsAsync<FileTooLargeException>(() => files.UploadTextAsync("😀", options: new FileUploadOptions(MaxBytes: 3)), "'😀' is four bytes in UTF-8, more than MaxBytes 3.");
        var umlaut = await files.UploadTextAsync("ü", options: new FileUploadOptions(MaxBytes: 2));
        var emoji = await files.UploadTextAsync("😀", options: new FileUploadOptions(MaxBytes: 4));

        Check.Equal((2L, "ü"), (umlaut.Size, await files.ReadTextAsync(umlaut)), "'ü' with MaxBytes 2.");
        Check.Equal((4L, "😀"), (emoji.Size, await files.ReadTextAsync(emoji)), "'😀' with MaxBytes 4.");
        Check.Equal(2, FileStorage.Names(Env.FilesContainer).Count, "No file remains of the rejected uploads (F-2).");
    }
}
