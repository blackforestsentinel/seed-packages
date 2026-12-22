using System.Text;

namespace Bfs.Seed.Storage.Tests;

/// <summary>A record of a tenant with everything that belongs to a record: indexes of every scope, newest first, files and overflow.</summary>
public sealed record TenantDoc(string TenantId, string UserId, string Id)
{
    public string? City { get; init; }

    public string? Email { get; init; }

    public string? Passport { get; init; }

    public int Rank { get; init; }

    public string? Text { get; init; }

    public FileRef? Photo { get; init; }

    public static void Declare(StoreBuilder<TenantDoc> store) => store
        .Partition(x => x.TenantId, x => x.UserId)
        .Key(x => x.Id)
        .Index(x => x.City)
        .UniqueIndex(x => x.Email)
        .UniqueIndex(x => x.Passport, IndexScope.Global)
        .TrackAdded(acrossPartitions: true);

    public string Name => $"{TenantId}/{UserId}/{Id}";
}

/// <summary>Arranges tenants whose ids share prefixes or need encoding (K-3), so that a range that is too wide shows.</summary>
public abstract class TenantTestBase(StorageEnvironment environment) : StorageTest(environment)
{
    /// <summary>"t1x" starts with "t1"; "Müller &amp; Co" is stored encoded.</summary>
    protected static readonly string[] Tenants = ["t1", "t1x", "t2", "Müller & Co"];

    protected TestHost App => field ??= Host<TenantDoc>(TenantDoc.Declare);

    protected IStore<TenantDoc> Docs => App.Store<TenantDoc>();

    /// <summary>Adds records of a tenant for two users; every third has a file, every fifth overflows, every one has unique values.</summary>
    protected async Task<List<TenantDoc>> AddTenantAsync(string tenant, int count, TestHost? host = null)
    {
        host ??= App;
        var added = new List<TenantDoc>();
        for (var i = 0; i < count; i++)
        {
            var doc = new TenantDoc(tenant, i % 2 == 0 ? "u1" : "u2", $"d{i:D3}")
            {
                City = i % 4 == 0 ? "Freiburg" : "Basel",
                Email = $"{i}@{tenant}",
                Passport = $"P-{tenant}-{i}",
                Rank = i,
                Text = i % 5 == 0 ? new string('x', 32_769) : "short",
                Photo = i % 3 == 0 ? await host.Files.UploadAsync(new MemoryStream(Encoding.UTF8.GetBytes($"{tenant} {i}")), "text/plain") : null,
            };
            added.Add((await host.Store<TenantDoc>().AddAsync(doc)).Value);
            Time.Advance(TimeSpan.FromSeconds(1));
        }

        return added;
    }

    /// <summary>Every row of the table, the files table and the blobs, by key: what a tenant leaves behind.</summary>
    protected async Task<HashSet<string>> FootprintAsync()
    {
        var rows = (await RawRowsAsync()).Select(r => $"{Table}|{r.PartitionKey}|{r.RowKey}")
            .Concat((await RawRowsAsync(Env.FilesTable)).Select(r => $"files|{r.PartitionKey}|{r.RowKey}"));
        return [.. rows, .. await BlobsAsync(Env.OverflowContainer), .. await BlobsAsync(Env.FilesContainer)];
    }

    private async Task<IEnumerable<string>> BlobsAsync(string container)
    {
        if (Env is FakeEnvironment fake)
        {
            return container == Env.OverflowContainer
                ? fake.Storage.BlobNames.Select(n => "blob|" + n)
                : fake.Files.Names(container).Select(n => $"blob|{container}/{n}");
        }

        var names = new List<string>();
        var client = ((AzuriteEnvironment)Env).Clients.Blobs.GetBlobContainerClient(container);
        if (!await client.ExistsAsync())
        {
            return names;
        }

        await foreach (var blob in client.GetBlobsAsync())
        {
            names.Add($"blob|{container}/{blob.Name}");
        }

        return names;
    }
}
