using System.Net;
using System.Net.Sockets;
using Azure;
using Bfs.Seed.Storage;
using Microsoft.Extensions.Options;

namespace Bfs.Seed.Storage.ImplementationTests;

/// <summary>
/// Only with SENTINEL_STORAGE_AZURITE=true, as in Bfs.Seed.Storage.Tests; then Azurite must run on its default ports, or on those
/// of the connection string in SENTINEL_STORAGE_AZURITE_CONNECTION.
/// </summary>
public sealed class AzuriteTests : IAsyncDisposable
{
    public static string ConnectionString()
    {
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable("SENTINEL_STORAGE_AZURITE"), "true", StringComparison.OrdinalIgnoreCase),
            "Needs Azurite: start it and set SENTINEL_STORAGE_AZURITE=true.");
        var connectionString = Environment.GetEnvironmentVariable("SENTINEL_STORAGE_AZURITE_CONNECTION") is { Length: > 0 } given ? given : "UseDevelopmentStorage=true";
        var tablePort = System.Text.RegularExpressions.Regex.Match(connectionString, @"TableEndpoint=https?://[^:;/]+:(\d+)") is { Success: true } match
            ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
            : 10002;
        try
        {
            using var client = new TcpClient();
            client.Connect(IPAddress.Loopback, tablePort);
        }
        catch (SocketException)
        {
            Assert.Fail("SENTINEL_STORAGE_AZURITE=true, but Azurite is not reachable. Start it with: azurite --skipApiVersionCheck");
        }

        return connectionString;
    }

    private static SeedStorageClients Clients() => new(Options.Create(new SeedStorageOptions { ConnectionString = ConnectionString() }));

    private static string NewName(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    private readonly string users = NewName("users");
    private readonly string every = NewName("every");
    private readonly Env env;

    // What the tests that use a backend directly create: the names are the test's own, deleted with the env.
    private readonly string rawTable = NewName("raw");
    private readonly string rawBlobs = NewName("rawblobs");
    private readonly string rawFiles = NewName("rawfiles");

    public AzuriteTests()
    {
        env = Env.OnAzurite(s =>
        {
            s.AddStore<User>(users, b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id).UniqueIndex(u => u.Email, IndexScope.Global, e => e.ToLowerInvariant())
                .UniqueIndex(u => u.Name).Index(u => u.Age).Index(u => u.Score, descending: true).TrackAdded(true));
            s.AddStore<Note>(users, b => b.Kind("Note").Partition(u => u.Tenant).Key(u => u.Id));
            s.AddStore<Everything>(every, b => b.Partition(u => u.Pk).Key(u => u.Id));
            s.AddStore<Plain>(NewName("plain"), b => b.Partition(u => u.Pk).Key(u => u.Id));
            s.Configure<SentinelStorageOptions>(o => (o.MigrationsTable, o.FilesTable, o.FilesContainer, o.OverflowContainer) = (NewName("mig"), NewName("files"), NewName("files"), NewName("over")));
        }, ConnectionString());
    }

    [Fact]
    public async Task Every_type()
    {
        var store = env.Store<Everything>();
        var value = new Everything
        {
            Id = long.MinValue, Text = "ü\ud83d\ude00'\r\n\u0001", Int = -1, Double = 1.0, Guid = Guid.NewGuid(), DateTime = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567),
            Offset = new DateTimeOffset(1601, 1, 1, 0, 0, 0, TimeSpan.Zero), Bytes = [0, 1, 255], Decimal = 1.10m, Color = Color.Green, Date = DateOnly.MaxValue, Span = TimeSpan.MaxValue,
            Preset = new string('ü', 50_000),
        };
        var added = await store.AddAsync(value);
        var read = (await store.In("p").GetAsync(long.MinValue))!;
        Assert.Equal(added.ETag, read.ETag);
        Assert.Equal((value.Text, value.Int, value.Double, value.Guid, value.DateTime, value.Offset, value.Decimal, value.Date, value.Span, value.Preset),
            (read.Value.Text, read.Value.Int, read.Value.Double, read.Value.Guid, read.Value.DateTime, read.Value.Offset, read.Value.Decimal, read.Value.Date, read.Value.Span, read.Value.Preset));
        Assert.Equal(value.Bytes, read.Value.Bytes);
        var listed = Assert.Single(await store.In("p").Query().Where(e => e.Guid == value.Guid && e.DateTime == value.DateTime && e.Double == 1.0 && e.Text == value.Text && e.Id < 0).ToListAsync());
        Assert.Equal(added.ETag, listed.ETag);
        var replaced = await store.ReplaceAsync(new Everything { Id = value.Id }, added.ETag);
        await Assert.ThrowsAsync<ConcurrencyException>(() => store.ReplaceAsync(value, added.ETag));
        await Assert.ThrowsAsync<DuplicateKeyException>(() => store.AddAsync(value));
        Assert.True(await store.In("p").DeleteAsync(value.Id, replaced.ETag));
        Assert.False(await store.In("p").DeleteAsync(value.Id));
    }

    [Fact]
    public async Task Any_key()
    {
        string[] keys = ["a/b", "a%2Fb", "a\\b", "#", "?", "%", "'", "''", "|", "~", "a\nb", "ü", "\ud83d\ude00", "(x)", "a b", "\0", "!", "+", "&=", ",;:", "{}", "a@b.c"];
        foreach (var key in keys)
        {
            await env.Store<Plain>().AddAsync(new Plain(key, key, 1));
            await env.Store<User>().AddAsync(new User(key, key, key + "@", key));
            Assert.Equal(1, (await env.Store<Plain>().In(key).GetAsync(key))!.Value.Number);
            Assert.Equal(key, (await env.Store<User>().FindByUniqueAsync("Email", key + "@"))!.Value.Id);
            Assert.Equal(key, (await env.Store<User>().In(key).FindByUniqueAsync("Name", key))!.Value.Id);
            await env.Store<User>().UpsertAsync(new User(key, key, key + "!", key + "2"));
        }

        Assert.Equal(keys.Reverse(), (await env.Store<User>().LatestAsync(100)).Items.Select(i => i.Value.Id));
        Assert.Equal(keys.Length, await env.Store<Plain>().QueryAllPartitions().AllowScan().CountAsync());
    }

    [Fact]
    public async Task Writes_with_everything()
    {
        FileRef[] files = [await env.Files.UploadTextAsync("a"), await env.Files.UploadTextAsync("b")];
        var store = env.Store<User>();
        var one = await store.AddAsync(new User("t", "1", "A@x", "n", 5, 5) { Bio = new string('x', 40_000), Photo = files[0] });
        Assert.Equal("Email", (await Assert.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new User("u", "2", "a@x")))).IndexName);
        Assert.Equal("Name", (await Assert.ThrowsAsync<UniqueConstraintException>(() => store.AddAsync(new User("t", "2", null, "n")))).IndexName);
        await store.In("t").BeginUnitOfWork().Replace(one.Value with { Name = "m", Email = null, Photo = files[1] }, one.ETag).Add(new User("t", "2", "b@x", "n")).Add(new Note("t", "1", "x")).CommitAsync();
        await store.AddAsync(new User("u", "2", "a@x"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => env.Files.OpenReadAsync(files[0]));
        Assert.Equal("b", await env.Files.ReadTextAsync(files[1]));
        await Assert.ThrowsAsync<FileInUseException>(() => env.Files.DeleteAsync(files[1]));
        Assert.Equal(["1", "2"], (await store.In("t").Query().OrderBy(u => u.Age).ToListAsync()).Select(u => u.Value.Id));
        Assert.True(await store.In("t").DeleteAsync("1"));
        Assert.Equal(["2", "2"], (await store.LatestAsync(10)).Items.Select(i => i.Value.Id));
        var big = store.In("big").BeginUnitOfWork();
        for (var i = 0; i < 100; i++)
            big.Add(new Note("big", $"{i:D3}", new string('ä', 32_000)));
        await big.CommitAsync();
        Assert.Equal(100, (await env.Store<Note>().In("big").Query().ToListAsync()).Count(n => n.Value.Text.Length == 32_000));
        var plain = env.Store<Plain>();
        for (var i = 0; i < 12; i++)
        {
            var work = plain.In("many").BeginUnitOfWork();
            for (var j = 0; j < 100; j++)
                work.Add(new Plain("many", $"{i:D2}{j:D2}", j));
            await work.CommitAsync();
        }

        Assert.Equal(1200, await plain.In("many").Query().CountAsync());
        Assert.Equal(12, await plain.In("many").Query().Where(p => p.Number == 7).CountAsync());
        var page = await plain.In("many").Query().PageAsync(1000);
        Assert.Equal(200, (await plain.In("many").Query().PageAsync(1000, page.Cursor)).Items.Count);
    }

    [Fact]
    public async Task Races()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => Record.ExceptionAsync(() => env.Store<User>().AddAsync(new User($"t{i}", "x", "same@x"))).AsTask()));
        Assert.Single(results, r => r is null);
        Assert.All(results.OfType<Exception>(), r => Assert.IsType<UniqueConstraintException>(r));
        results = await Task.WhenAll(Enumerable.Range(0, 5).Select(i => Record.ExceptionAsync(() => env.Store<User>().In("t").DeleteAsync("no")).AsTask()));
        Assert.All(results, Assert.Null);
        await env.Store<User>().AddAsync(new User("m", "x", Age: 0));
        var counts = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            for (var tries = 0; ; tries++)
            {
                try
                {
                    await env.Store<User>().In("m").ModifyAsync("x", u => u with { Age = u.Age + 1 });
                    return tries;
                }
                catch (ConcurrencyException)
                {
                }
            }
        }));
        Assert.Equal(8, (await env.Store<User>().In("m").GetAsync("x"))!.Value.Age);
        Assert.Single(await env.Store<User>().In("m").Query().Where(u => u.Age >= 0).ToListAsync());
    }

    [Fact]
    public async Task Backend()
    {
        var backend = new AzureStorageBackend(Clients());
        var table = rawTable;
        static RowOperation Insert(string key) => new(RowOperationKind.Insert, "p", key, new Dictionary<string, object> { ["A"] = 1L, ["B"] = 2.0 });
        var etags = await backend.ExecuteAsync(table, [Insert("1"), Insert("2")]);
        Assert.Equal(2, etags.Count);
        var row = (await backend.GetRowAsync(table, "p", "1"))!;
        Assert.Equal((etags[0], 1L, 2.0), (row.ETag, row.Columns["A"], row.Columns["B"]));
        Assert.Equal(2, row.Columns.Count);
        Assert.Null(await backend.GetRowAsync(table, "p", "x"));
        async Task Rejected(int status, int index, params RowOperation[] operations)
        {
            var exception = await Assert.ThrowsAsync<RowOperationException>(() => backend.ExecuteAsync(table, operations));
            Assert.Equal((status, index), (exception.Status, exception.FailedIndex));
        }

        // Azurite derives ETags from the time, so rows written together can have the same one.
        await Task.Delay(20);
        var stale = etags[0];
        await backend.ExecuteAsync(table, [new RowOperation(RowOperationKind.Replace, "p", "1", new Dictionary<string, object> { ["A"] = 1L }, stale)]);

        await Rejected(409, 1, Insert("3"), Insert("1"));
        await Rejected(409, 0, Insert("1"));
        await Rejected(412, 2, Insert("3"), Insert("4"), new RowOperation(RowOperationKind.Delete, "p", "1", IfMatch: stale));
        await Rejected(404, 1, Insert("3"), new RowOperation(RowOperationKind.Replace, "p", "9", new Dictionary<string, object>(), ETag.All));
        await Rejected(404, 0, new RowOperation(RowOperationKind.Delete, "p", "9", IfMatch: ETag.All));
        await Assert.ThrowsAsync<ArgumentException>(() => backend.ExecuteAsync(table, []));
        Assert.Equal(default, (await backend.ExecuteAsync(table, [new RowOperation(RowOperationKind.Delete, "p", "1", IfMatch: ETag.All)]))[0]);
        await backend.ExecuteAsync(table, [.. Enumerable.Range(0, 50).Select(i => Insert($"x{i:D2}"))]);
        var first = await backend.QueryRowsAsync(table, null, 10, null);
        var second = await backend.QueryRowsAsync(table, null, 1000, first.Continuation);
        Assert.Equal(51, first.Rows.Count + second.Rows.Count);
        Assert.Null(second.Continuation);

        await backend.WriteBlobAsync(rawBlobs, table, new BinaryData("1"));
        await backend.WriteBlobAsync(rawBlobs, table, new BinaryData("2"));
        Assert.Equal("2", (await backend.ReadBlobAsync(rawBlobs, table))!.ToString());
        Assert.True(await backend.DeleteBlobAsync(rawBlobs, table));
        Assert.False(await backend.DeleteBlobAsync(rawBlobs, table));
        Assert.Null(await backend.ReadBlobAsync(rawBlobs, table));
    }

    [Fact]
    public async Task Big_files()
    {
        var content = new byte[20_000_000];
        new Random(1).NextBytes(content);
        var file = await env.Files.UploadAsync(new MemoryStream(content), "a/b");
        Assert.Equal(content, await env.Files.ReadBytesAsync(file));
        var backend = new AzureFileBackend(Clients());
        Assert.Equal(0, await backend.UploadAsync(rawFiles, file.Name, new MemoryStream(), "a/b"));
        await Assert.ThrowsAsync<IOException>(() => backend.UploadAsync(rawFiles, file.Name, new MemoryStream([1]), "a/b"));
        await Assert.ThrowsAsync<IOException>(() => backend.UploadAsync(rawFiles, file.Name, new MemoryStream(content), "a/b"));
        Assert.Equal(0, await backend.GetSizeAsync(rawFiles, file.Name));
        Assert.Equal(0, (await backend.ReadRangeAsync(rawFiles, file.Name, 0, 10))!.ToMemory().Length);
        Assert.Equal(0, (await backend.ReadRangeAsync(rawFiles, file.Name, 50, 10))!.ToMemory().Length);
        Assert.Null(await backend.ReadRangeAsync(rawFiles, "nope", 0, 10));
        Assert.Null(await backend.GetSizeAsync(rawFiles, "nope"));
        Assert.True(await backend.DeleteAsync(rawFiles, file.Name));
        Assert.False(await backend.DeleteAsync(rawFiles, file.Name));
        await Assert.ThrowsAsync<FileTooLargeException>(() => env.Files.UploadAsync(new MemoryStream(content), "a/b", new FileUploadOptions(MaxBytes: 19_000_000)));
    }

    [Fact]
    public async Task Signed_links()
    {
        env.Time.SetUtcNow(DateTimeOffset.UtcNow);
        using var http = new HttpClient();
        var ticket = await env.Files.CreateUploadAsync("text/csv", TimeSpan.FromHours(1), new FileUploadOptions("grün \"1\".csv"));
        async Task<HttpResponseMessage> PutAsync()
        {
            var content = new ByteArrayContent("a;b"u8.ToArray());
            var request = new HttpRequestMessage(HttpMethod.Put, ticket.Url) { Content = content };
            foreach (var (name, value) in ticket.Headers)
                request.Headers.Add(name, value);
            return await http.SendAsync(request);
        }

        Assert.Equal(HttpStatusCode.Created, (await PutAsync()).StatusCode);
        Assert.False((await PutAsync()).IsSuccessStatusCode);
        Assert.False((await http.GetAsync(ticket.Url)).IsSuccessStatusCode);
        var file = await env.Files.CompleteUploadAsync(ticket.UploadId);
        Assert.Equal(3, file.Size);
        var response = await http.GetAsync(await env.Files.GetReadUrlAsync(file with { ContentType = "text/plain; charset=utf-8" }, TimeSpan.FromMinutes(5), asDownload: true));
        Assert.Equal("a;b", await response.Content.ReadAsStringAsync());
        Assert.Equal("text/plain; charset=utf-8", response.Content.Headers.ContentType!.ToString());
        Assert.Equal("grün \"1\".csv", response.Content.Headers.ContentDisposition!.FileNameStar);
        var other = await env.Files.GetReadUrlAsync(file, TimeSpan.FromMinutes(5));
        Assert.Null((await http.GetAsync(other)).Content.Headers.ContentDisposition);
        env.Time.Advance(TimeSpan.FromDays(3));
        Assert.Equal(1, await env.Files.CleanupAsync());
        Assert.False((await http.GetAsync(other)).IsSuccessStatusCode);
    }

    private sealed class Reindex : IMigration
    {
        public string Id => "2026-ü/'1";

        public async Task UpAsync(IMigrationContext context, CancellationToken cancellationToken)
        {
            await context.SaveCheckpointAsync(new string('ü', 70_000), cancellationToken);
            Assert.Equal(150, await context.ReindexAsync<User>(cancellationToken));
        }
    }

    [Fact]
    public async Task Migrations_and_cleanup()
    {
        var old = env.Another(s => s.AddStore<User>(users, b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id)));
        for (var i = 0; i < 150; i++)
            await old.Store<User>().AddAsync(new User($"t{i % 2}", $"{i:D3}", $"{i}@x", $"n{i}", i % 10, i));
        var runner = env.Another(s =>
        {
            s.AddStore<User>(users, b => b.Kind("User").Partition(u => u.Tenant).Key(u => u.Id).UniqueIndex(u => u.Email, IndexScope.Global, e => e.ToLowerInvariant())
                .UniqueIndex(u => u.Name).Index(u => u.Age).Index(u => u.Score, descending: true).TrackAdded(true));
            s.AddMigration<Reindex>();
            s.Configure<SentinelStorageOptions>(o => o.MigrationsTable = NewName("mig"));
        });
        Assert.Single(await runner.Migrations.RunAsync());
        Assert.Empty(await runner.Migrations.RunAsync());
        Assert.Equal(15, (await env.Store<User>().In("t1").Query().Where(u => u.Age == 3).ToListAsync()).Count);
        Assert.Equal(150, (await env.Store<User>().LatestAsync(500)).Items.Count);
        Assert.Equal("077", (await env.Store<User>().FindByUniqueAsync("Email", "77@X"))!.Value.Id);
        Assert.Equal(0, await env.Files.CleanupAsync());
    }

    /// <summary>Deletes what the test created in Azurite.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            var clients = Clients();
            await clients.Tables.DeleteTableAsync(rawTable);
            await clients.Blobs.GetBlobContainerClient(rawBlobs).DeleteIfExistsAsync();
            await clients.Blobs.GetBlobContainerClient(rawFiles).DeleteIfExistsAsync();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("Clean-up of Azurite failed: " + e.Message);
        }

        await env.DisposeAsync();
    }
}
