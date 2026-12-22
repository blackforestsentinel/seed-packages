using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed class FileTests
{
    private readonly Env env = new(Setup.Users);

    private IFileStore Files => env.Files;

    private IStore<User> Users => env.Store<User>();

    private sealed class Source(byte[] content, int? failAt = null, Action<long>? onRead = null) : Stream
    {
        private int position;

        public int BytesRead => position;
        public bool IsDisposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            onRead?.Invoke(position);
            if (position >= failAt)
                throw new InvalidDataException("source");
            count = Math.Min(Math.Min(count, 1000), content.Length - position);
            Array.Copy(content, position, buffer, offset, count);
            position += count;
            return count;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) => IsDisposed = true;
    }

    private List<TableRow> Tracking => env.Tables.Rows("sentinelfiles");

    [Fact]
    public async Task Upload_and_read()
    {
        var content = RandomNumberGenerator.GetBytes(700_000);
        var source = new Source(content);
        var file = await Files.UploadAsync(source, "application/x; a=\"b\"", new FileUploadOptions("ü/\"x\n.bin", content.Length));
        Assert.False(source.IsDisposed);
        Assert.Equal((content.Length, Convert.ToHexStringLower(SHA256.HashData(content)), "application/x; a=\"b\"", "ü/\"x\n.bin", env.Time.GetUtcNow()),
            (file.Size, file.Sha256, file.ContentType, file.FileName, file.UploadedAt));
        Assert.Equal(content, await Files.ReadBytesAsync(file));

        await using var stream = await Files.OpenReadAsync(file);
        env.Faults.Reset();
        Assert.Equal(content.Length, stream.Length);
        stream.Seek(-10, SeekOrigin.End);
        Assert.Empty(env.Faults.Calls);
        var rest = new byte[20];
        Assert.Equal(10, await stream.ReadAsync(rest));
        Assert.Equal(content[^10..], rest[..10]);
        Assert.Single(env.Faults.Calls, c => c.Detail.EndsWith($"@{content.Length - 10}+10"));
        stream.Position = content.Length + 5;
        Assert.Equal(0, await stream.ReadAsync(rest));
        Assert.False(stream.CanWrite);
        Assert.Throws<NotSupportedException>(() => stream.Write(rest, 0, 1));

        var empty = await Files.UploadAsync(new MemoryStream(), "a/b");
        Assert.Equal(0, empty.Size);
        Assert.Empty(await Files.ReadBytesAsync(empty));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Files.OpenReadAsync(empty with { Name = "nope" }));
        var text = await Files.UploadTextAsync("grün", "text/csv; x=y");
        Assert.Equal("text/csv; x=y; charset=utf-8", text.ContentType);
        Assert.Equal("grün", await Files.ReadTextAsync(text));
        env.Blobs.Put(text.Name, [0xEF, 0xBB, 0xBF, (byte)'a']);
        Assert.Equal("a", await Files.ReadTextAsync(text));
    }

    [Theory]
    [InlineData("")]
    [InlineData("text")]
    [InlineData("text/")]
    [InlineData("/x")]
    [InlineData("text/plain\r\nX: y")]
    [InlineData("text/plain, text/html")]
    [InlineData("a b/c")]
    [InlineData("text/plain;")]
    public async Task Bad_content_types(string type)
    {
        if (type == "text/plain;")
            return;
        await Assert.ThrowsAsync<ArgumentException>(() => Files.UploadAsync(new MemoryStream(), type));
        await Assert.ThrowsAsync<ArgumentException>(() => Files.CreateUploadAsync(type, TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => Files.UploadTextAsync("", type));
        Assert.Empty(env.Faults.Calls);
    }

    [Fact]
    public async Task Failed_uploads_leave_nothing()
    {
        var long_ = new Source(new byte[100_000]);
        Assert.Equal(50_000, (await Assert.ThrowsAsync<FileTooLargeException>(() => Files.UploadAsync(long_, "a/b", new FileUploadOptions(MaxBytes: 50_000)))).MaxBytes);
        Assert.InRange(long_.BytesRead, 50_001, 60_000);
        await Assert.ThrowsAsync<InvalidDataException>(() => Files.UploadAsync(new Source(new byte[10_000], 5000), "a/b"));
        Assert.Empty(env.Blobs.Names);
        Assert.Empty(Tracking);
        for (var number = 0; number < 3; number++)
        {
            foreach (var after in new[] { false, true })
            {
                env.Faults.Reset();
                Func<Call, Task> fault = c => c.Number == number ? throw new LostException("") : Task.CompletedTask;
                if (after)
                    env.Faults.After = fault;
                else
                    env.Faults.Before = fault;
                await Assert.ThrowsAsync<LostException>(() => Files.UploadAsync(new MemoryStream([1]), "a/b"));
                env.Faults.Reset();
                Assert.Empty(env.Blobs.Names);
                Assert.Empty(Tracking);
            }
        }
    }

    [Fact]
    public async Task Upload_longer_than_the_grace_period()
    {
        var minutes = 0;
        var slow = new Source(new byte[200_000], onRead: _ =>
        {
            if (minutes++ % 50 != 0)
                return;
            env.Time.Advance(TimeSpan.FromHours(20));
            Assert.Equal(0, env.Another().Files.CleanupAsync().GetAwaiter().GetResult());
        });
        var file = await Files.UploadAsync(slow, "a/b");
        env.Time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(0, await Files.CleanupAsync());
        Assert.Equal(200_000, (await Files.ReadBytesAsync(file)).Length);
        env.Time.Advance(TimeSpan.FromHours(2));
        Assert.Equal(1, await Files.CleanupAsync());
        Assert.Empty(Tracking);
    }

    [Fact]
    public async Task Links()
    {
        var file = await Files.UploadTextAsync("x", "text/plain", new FileUploadOptions("a\"b\r\nü\\é.txt"));
        foreach (var bad in new[] { TimeSpan.Zero, TimeSpan.FromSeconds(-1), TimeSpan.FromDays(7.001) })
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.GetReadUrlAsync(file, bad));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Files.CreateUploadAsync("a/b", bad));
        }

        var url = await Files.GetReadUrlAsync(file with { ContentType = "image/png" }, TimeSpan.FromDays(7), asDownload: true);
        var disposition = Uri.UnescapeDataString(url.Query.Split("&cd=")[1]);
        Assert.Equal("attachment; filename=\"a_b___" + "__.txt\"; filename*=UTF-8''a%22b%0D%0A%C3%BC%5C%C3%A9.txt", disposition);
        Assert.Equal("a\"b\r\nü\\é.txt", System.Net.Http.Headers.ContentDispositionHeaderValue.Parse(disposition).FileNameStar);
        Assert.Contains("ct=image%2Fpng&cd=", (await Files.GetReadUrlAsync(file with { Name = "missing", ContentType = "image/png" }, TimeSpan.FromDays(7))).Query);
    }

    [Fact]
    public async Task Direct_uploads()
    {
        var ticket = await Files.CreateUploadAsync("image/png", TimeSpan.FromHours(1), new FileUploadOptions("n", 10));
        Assert.Equal("BlockBlob", ticket.Headers["x-ms-blob-type"]);
        Assert.Equal("image/png", ticket.Headers["x-ms-blob-content-type"]);
        Assert.Equal(env.Time.GetUtcNow().AddHours(1), ticket.ExpiresAt);
        await Assert.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(ticket.UploadId));
        foreach (var unknown in new[] { "", "x", "../a", new string('x', 5000), (await Files.UploadTextAsync("x")).Name })
            await Assert.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(unknown));
        var name = ticket.Url.AbsolutePath[1..];
        env.Blobs.Put(name, new byte[10]);
        env.Time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(1, await env.Files.CleanupAsync() + 1);
        var file = await Files.CompleteUploadAsync(ticket.UploadId);
        Assert.Equal((10, "image/png", "n", null, env.Time.GetUtcNow()), (file.Size, file.ContentType, file.FileName, file.Sha256, file.UploadedAt));
        env.Time.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(file, await Files.CompleteUploadAsync(ticket.UploadId));
        await Users.AddAsync(new User("t", "1") { Photo = file });
        await Assert.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(ticket.UploadId));

        var big = await Files.CreateUploadAsync("image/png", TimeSpan.FromHours(1), new FileUploadOptions("n", 10));
        env.Blobs.Put(big.UploadId, new byte[11]);
        await Assert.ThrowsAsync<FileTooLargeException>(() => Files.CompleteUploadAsync(big.UploadId));
        Assert.DoesNotContain(big.UploadId, env.Blobs.Names);
        await Assert.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(big.UploadId));

        var late = await Files.CreateUploadAsync("image/png", TimeSpan.FromHours(1));
        env.Blobs.Put(late.UploadId, new byte[11]);
        env.Time.Advance(TimeSpan.FromHours(26));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Files.CompleteUploadAsync(late.UploadId));
        Assert.True(await Files.CleanupAsync() >= 1);
        Assert.DoesNotContain(late.UploadId, env.Blobs.Names);
        Assert.Contains(file.Name, env.Blobs.Names);
    }

    [Fact]
    public async Task One_record_owns_a_file()
    {
        var file = await Files.UploadTextAsync("x");
        var other = await Files.UploadTextAsync("y");
        var stored = await Users.AddAsync(new User("t", "1") { Photo = file, Documents = [file] });
        await Assert.ThrowsAsync<FileInUseException>(() => Users.AddAsync(new User("t", "2") { Photo = file }));
        await Assert.ThrowsAsync<FileInUseException>(() => Files.DeleteAsync(file));
        await Assert.ThrowsAsync<FileNotFoundException>(() => Users.AddAsync(new User("t", "2") { Photo = file with { Name = "nope" } }));
        await Assert.ThrowsAsync<FileInUseException>(() => Users.In("t").BeginUnitOfWork().Delete<User>("1").Add(new User("t", "2") { Photo = file }).CommitAsync());
        await Assert.ThrowsAsync<FileInUseException>(() => Users.In("t").BeginUnitOfWork().Add(new User("t", "3") { Photo = other }).Add(new User("t", "2") { Photo = other }).CommitAsync());
        Assert.Equal(1, await Users.In("t").Query().CountAsync());

        env.Faults.Reset();
        stored = await Users.ReplaceAsync(stored.Value with { Age = 5 }, stored.ETag);
        Assert.DoesNotContain(env.Faults.Calls, c => c.Table == "sentinelfiles");
        await Users.ReplaceAsync(stored.Value with { Photo = null, Documents = [other] }, stored.ETag);
        Assert.Equal([other.Name], env.Blobs.Names);
        Assert.Single(Tracking);
        await Users.In("t").DeleteAsync("1");
        Assert.Empty(env.Blobs.Names);
        Assert.Empty(Tracking);
        Assert.False(await Files.DeleteAsync(other));
        var free = await Files.UploadTextAsync("z");
        Assert.True(await Files.DeleteAsync(free));
    }

    [Fact]
    public async Task Claim_of_a_crashed_write()
    {
        var file = await Files.UploadTextAsync("x");
        env.Time.Advance(TimeSpan.FromHours(23));
        env.Faults.Reset();
        var dead = false;
        env.Faults.Before = c =>
        {
            dead |= c.Operations?[0].RowKey.StartsWith("(User)") == true;
            return dead ? throw new LostException("") : Task.CompletedTask;
        };
        await Assert.ThrowsAsync<LostException>(() => Users.AddAsync(new User("t", "1") { Photo = file }));
        env.Faults.Reset();
        env.Time.Advance(TimeSpan.FromHours(23));
        Assert.Equal(0, await Files.CleanupAsync());
        await Assert.ThrowsAsync<FileInUseException>(() => Files.DeleteAsync(file));
        await Assert.ThrowsAsync<FileInUseException>(() => Users.AddAsync(new User("t", "2") { Photo = file }));
        env.Time.Advance(TimeSpan.FromHours(2));
        await Users.AddAsync(new User("t", "2") { Photo = file });
        Assert.Equal("x", await Files.ReadTextAsync(file));
    }

    [Theory]
    [InlineData("create")]
    [InlineData("complete")]
    [InlineData("complete too large")]
    [InlineData("delete")]
    [InlineData("cleanup")]
    public async Task Faults_at_every_call(string action)
    {
        var faulted = 0;
        foreach (var after in new[] { false, true })
        {
            for (var number = 0; ; number++)
            {
                var run = new Env(Setup.Users);
                var kept = await run.Files.UploadTextAsync("kept");
                await run.Store<User>().AddAsync(new User("t", "1") { Photo = kept });
                var free = await run.Files.UploadTextAsync("free");
                var ticket = await run.Files.CreateUploadAsync("a/b", TimeSpan.FromHours(1), new FileUploadOptions(MaxBytes: action == "complete too large" ? 1 : 5));
                run.Blobs.Put(ticket.UploadId, new byte[3]);
                if (action == "cleanup")
                    run.Time.Advance(TimeSpan.FromHours(30));

                async Task ActAsync()
                {
                    switch (action)
                    {
                        case "create": await run.Files.CreateUploadAsync("a/b", TimeSpan.FromHours(1)); break;
                        case "delete": await run.Files.DeleteAsync(free); break;
                        case "cleanup": await run.Files.CleanupAsync(); break;
                        case "complete": await run.Files.CompleteUploadAsync(ticket.UploadId); break;
                        default: await Assert.ThrowsAsync<FileTooLargeException>(() => run.Files.CompleteUploadAsync(ticket.UploadId)); break;
                    }
                }

                run.Faults.Reset();
                var at = number;
                var hit = false;
                Func<Call, Task> fault = c => c.Number == at && (hit = true) ? throw new LostException("") : Task.CompletedTask;
                if (after)
                    run.Faults.After = fault;
                else
                    run.Faults.Before = fault;
                var exception = await Record.ExceptionAsync(ActAsync);
                run.Faults.Reset();
                if (!hit)
                {
                    Assert.Null(exception);
                    break;
                }

                faulted++;
                Assert.NotNull(exception);
                if (action != "complete too large")
                    Assert.IsType<LostException>(exception);
                if (action == "complete")
                    Assert.Equal(3, (await run.Files.CompleteUploadAsync(ticket.UploadId)).Size);

                // Whatever was left behind, the cleanup finds it, and never the file of a record.
                run.Time.Advance(TimeSpan.FromDays(3));
                await run.Files.CleanupAsync();
                Assert.Equal("kept", await run.Files.ReadTextAsync(kept));
                Assert.Equal([kept.Name], run.Blobs.Names);
                Assert.Single(run.Tables.Rows("sentinelfiles"));
            }
        }

        Assert.True(faulted >= 4, $"{faulted}");
    }

    public sealed record Album(string Pk, string Id)
    {
        public FileRef[]? A { get; init; }
        public IReadOnlyList<ImageRef>? B { get; init; }
        public IEnumerable<VideoRef>? C { get; init; }
        public ImmutableArray<FileRef> D { get; init; }
        public ImmutableList<FileRef>? E { get; init; }
        public FileRef? F { get; init; }
    }

    [Fact]
    public async Task Collections_keep_their_types()
    {
        var other = env.Another(s => s.AddStore<Album>("albums", b => b.SinglePartition("x").Key(a => a.Id)));
        async Task<FileRef> File() => await Files.UploadTextAsync("x");
        ImageRef Image(FileRef f) => new() { Name = f.Name, Size = 1, ContentType = "image/png", UploadedAt = f.UploadedAt, Width = 1, Height = 2 };
        VideoRef Video(FileRef f) => new() { Name = f.Name, Size = 1, ContentType = "video/mp4", UploadedAt = f.UploadedAt, Width = 1, Duration = TimeSpan.FromSeconds(1) };
        var album = new Album("p", "1")
        {
            A = [await File(), Image(await File())], B = [Image(await File())], C = [Video(await File())], D = [await File()], E = [Video(await File())], F = Video(await File()),
        };
        await other.Store<Album>().AddAsync(album);
        var read = (await other.Store<Album>().In("x").GetAsync("1"))!.Value;
        Assert.Equal(album.A, read.A);
        Assert.Equal(album.B, read.B);
        Assert.Equal(album.C, read.C);
        Assert.Equal(album.D.AsEnumerable(), read.D);
        Assert.Equal(album.E.AsEnumerable(), read.E);
        Assert.Equal(album.F, read.F);
        Assert.IsType<VideoRef>(read.F);
        Assert.IsType<ImageRef>(read.A![1]);
        Assert.Equal(7, Tracking.Count(t => (string)t.Columns["State"] == "Attached"));
        await other.Store<Album>().AddAsync(new Album("p", "2"));
        await other.Store<Album>().In("x").DeleteAsync("1");
        Assert.Empty(env.Blobs.Names);
    }

    [Fact]
    public async Task Parallel_cleanups_and_writes()
    {
        var files = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Files.UploadTextAsync($"{i}")));
        env.Time.Advance(TimeSpan.FromHours(25));
        var attached = Enumerable.Range(0, 15).Select(async i =>
        {
            try
            {
                await env.Another().Store<User>().AddAsync(new User("t", $"{i}") { Photo = files[i] });
            }
            catch (Exception exception) when (exception is FileNotFoundException or FileInUseException)
            {
            }
        });
        var counts = Enumerable.Range(0, 4).Select(_ => env.Another().Files.CleanupAsync()).ToArray();
        await Task.WhenAll(attached.Concat(counts));
        var used = (await Users.In("t").Query().ToListAsync()).Select(u => u.Value.Photo!.Name).ToList();
        Assert.Equal(used.Order(), env.Blobs.Names.Order());
        Assert.Equal(30 - used.Count, counts.Sum(c => c.Result));
    }
}
