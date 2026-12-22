using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>
/// A record that uses everything at once, as an app would: files, a text too long for a column, a plain index, a
/// value that is unique in the table, and its creation time across partitions. The partition is the tenant.
/// </summary>
public sealed record Article(string Tenant, string Id)
{
    public string Title { get; init; } = "";

    public string? Slug { get; init; }

    public string? Category { get; init; }

    public string? Body { get; init; }

    public FileRef? Attachment { get; init; }

    public ImageRef? Cover { get; init; }

    public IReadOnlyList<FileRef> Gallery { get; init; } = [];

    public IEnumerable<FileRef> Files => Gallery.Concat(new FileRef?[] { Attachment, Cover }.OfType<FileRef>());

    /// <summary>By value, also the gallery: a list has no value equality of its own.</summary>
    public bool Equals(Article? other) =>
        other is not null
        && (Tenant, Id, Title, Slug, Category, Body, Attachment, Cover) == (other.Tenant, other.Id, other.Title, other.Slug, other.Category, other.Body, other.Attachment, other.Cover)
        && Gallery.SequenceEqual(other.Gallery);

    public override int GetHashCode() => HashCode.Combine(Tenant, Id, Title, Slug);

    public override string ToString() => Describe();

    /// <summary>Everything a comparison needs; of the body its length and end.</summary>
    public string Describe() =>
        $"{Tenant}/{Id} '{Title}' slug={Slug ?? "null"} category={Category ?? "null"} body={Body?.Length.ToString() ?? "null"}:{Body?[^Math.Min(Body.Length, 12)..]} attachment={Attachment?.FileName ?? "null"} cover={Cover?.FileName ?? "null"} gallery=[{string.Join(", ", Gallery.Select(f => f.FileName))}]";
}

/// <summary>A second kind in the table and partition of <see cref="Article"/>.</summary>
public sealed record Remark(string Tenant, string Id, string ArticleId, string Text);

/// <summary>
/// The scenario of the combined tests: two tenants with articles, and one unit of work that replaces an article
/// (new slug, new long text, one file replaced, one dropped, one added), deletes one, adds one, and adds and
/// deletes remarks.
/// </summary>
public static class Newsroom
{
    /// <summary>What <see cref="ArrangeAsync"/> stored, and the files uploaded for the unit of work.</summary>
    public sealed record Setup(Stored<Article> First, Stored<Article> Second, Stored<Article> Foreign, FileRef[] Old, FileRef[] New)
    {
        /// <summary>The first article as the unit of work replaces it.</summary>
        public Article Changed => First.Value with { Title = "new", Slug = "first-renamed", Category = "tech", Body = Long("new", 60_000), Attachment = New[0], Gallery = [Old[2], New[1]] };

        /// <summary>The article the unit of work adds.</summary>
        public Article Third => new("acme", "3") { Title = "third", Slug = "Third", Category = "tech", Body = Long("third", 45_000), Cover = New[2].AsCover(), Gallery = [New[3], New[4]] };

        public string[] Before => [First.Value.Describe(), Second.Value.Describe(), Foreign.Value.Describe(), "remark c1"];

        public string[] After => [Changed.Describe(), Third.Describe(), Foreign.Value.Describe(), "remark c2"];
    }

    public static IServiceCollection AddNewsroom(this IServiceCollection services, string table) => services
        .AddStore<Article>(table, b => b.Kind("article").Partition(x => x.Tenant).Key(x => x.Id)
            .Index(x => x.Category)
            .UniqueIndex(x => x.Slug, IndexScope.Global, v => v.Trim().ToLowerInvariant())
            .TrackAdded(acrossPartitions: true))
        .AddStore<Remark>(table, b => b.Kind("remark").Partition(x => x.Tenant).Key(x => x.Id).Index(x => x.ArticleId).TrackAdded());

    /// <summary>A text that does not fit a column and can be told from others by its end.</summary>
    public static string Long(string name, int length) => new string('x', length - name.Length - 4) + $":{name}END";

    public static async Task<Setup> ArrangeAsync(TestHost host, Microsoft.Extensions.Time.Testing.FakeTimeProvider time)
    {
        var articles = host.Store<Article>();
        FileRef[] old = [await host.UploadAsync("old attachment"), await host.UploadAsync("gallery dropped"), await host.UploadAsync("gallery kept"), await host.UploadAsync("cover of second"), await host.UploadAsync("foreign")];
        var first = await articles.AddAsync(new Article("acme", "1") { Title = "old", Slug = "First", Category = "news", Body = Long("old", 40_000), Attachment = old[0], Gallery = [old[1], old[2]] });
        time.Advance(TimeSpan.FromSeconds(1));
        var second = await articles.AddAsync(new Article("acme", "2") { Title = "second", Slug = "second", Category = "news", Body = "short", Cover = old[3].AsCover() });
        time.Advance(TimeSpan.FromSeconds(1));
        var foreign = await articles.AddAsync(new Article("other", "1") { Title = "foreign", Slug = "theirs", Category = "news", Body = Long("foreign", 35_000), Attachment = old[4] });
        time.Advance(TimeSpan.FromSeconds(1));
        await host.Store<Remark>().AddAsync(new Remark("acme", "c1", "1", "first!"));
        time.Advance(TimeSpan.FromSeconds(1));
        FileRef[] fresh = [await host.UploadAsync("new attachment"), await host.UploadAsync("gallery added"), await host.UploadAsync("cover of third"), await host.UploadAsync("third a"), await host.UploadAsync("third b")];
        time.Advance(TimeSpan.FromSeconds(1));
        return new(first, second, foreign, old, fresh);
    }

    /// <summary>The unit of work: 5 writes to records of two kinds.</summary>
    public static Task PublishAsync(TestHost host, Setup setup) => host.Store<Article>().In("acme").BeginUnitOfWork()
        .Replace(setup.Changed, setup.First.ETag)
        .Delete<Article>("2")
        .Add(setup.Third)
        .Add(new Remark("acme", "c2", "3", "welcome"))
        .Delete<Remark>("c1")
        .CommitAsync();

    /// <summary>All articles by tenant and key, and the remarks of acme, as <see cref="Setup.Before"/> and <see cref="Setup.After"/> give them.</summary>
    public static async Task<string[]> StateAsync(TestHost host) =>
    [
        .. (await host.Store<Article>().QueryAllPartitions().AllowScan().ToListAsync()).Select(x => x.Value.Describe()),
        .. (await host.Store<Remark>().In("acme").Query().ToListAsync()).Select(x => $"remark {x.Value.Id}"),
    ];

    /// <summary>
    /// Whatever happened, what is stored must fit together: every article has its text and its files, is found by
    /// its slug, by its category and newest first, in its partition and across them, and no file has two owners.
    /// </summary>
    public static async Task AssertSoundAsync(TestHost host, string because)
    {
        var store = host.Store<Article>();
        var all = await store.QueryAllPartitions().AllowScan().ToListAsync();
        foreach (var article in all)
        {
            var what = $"{because}: article {article.Value.Tenant}/{article.Value.Id}";
            var partition = store.In(article.Value.Tenant);
            Check.Equal(article, await partition.GetAsync(article.Value.Id), $"{what} by GetAsync, compared with the scan.");
            foreach (var file in article.Value.Files)
            {
                string? content = null;
                var exception = await Check.Capture(async () => content = await host.Files.ReadTextAsync(file));
                Assert.True(exception is null, $"{what} has the file '{file.FileName}', but it cannot be read: {exception}");
                Check.Equal(file.FileName, content, $"{what}: content of its file '{file.FileName}'.");
            }

            if (article.Value.Slug is { } slug)
            {
                Check.Equal(article, await store.FindByUniqueAsync("Slug", $" {slug.ToUpperInvariant()} "), $"{what} has the slug '{slug}', so the global index must find it.");
                Check.Equal(article, await partition.FindByUniqueAsync("Slug", slug), $"{what} has the slug '{slug}', so the index must find it in its partition.");
            }
        }

        var slugs = all.Where(x => x.Value.Slug is not null).GroupBy(x => x.Value.Slug!.Trim().ToLowerInvariant()).Where(g => g.Count() > 1).Select(g => g.Key);
        Check.Sequence([], slugs, $"{because}: slugs that several articles have.");
        var shared = all.SelectMany(x => x.Value.Files.Select(f => f.Name).Distinct()).GroupBy(n => n).Where(g => g.Count() > 1).Select(g => g.Key);
        Check.Sequence([], shared, $"{because}: files that several articles have.");

        var newest = await store.QueryAllPartitions().NewestFirst().AllowScan().ToListAsync();
        Check.Sequence(all.Select(Name).Order(StringComparer.Ordinal), newest.Select(Name).Order(StringComparer.Ordinal), $"{because}: NewestFirst across partitions must find every article exactly once.");
        Check.Sequence(newest, await PagesAsync(store.LatestAsync), $"{because}: pages of 2 of LatestAsync on the store, compared with the list.");
        foreach (var tenant in all.GroupBy(x => x.Value.Tenant))
        {
            var partition = store.In(tenant.Key);
            Check.Sequence(tenant, await partition.Query().ToListAsync(), $"{because}: articles of tenant {tenant.Key} by a partition query, compared with the scan.");
            Check.Sequence(newest.Where(x => x.Value.Tenant == tenant.Key), await partition.Query().NewestFirst().ToListAsync(), $"{because}: NewestFirst in tenant {tenant.Key}, compared with the order across partitions.");
            foreach (var category in new[] { "news", "tech", null })
            {
                Check.Sequence(tenant.Where(x => x.Value.Category == category), await partition.Query().Where(x => x.Category == category).ToListAsync(), $"{because}: articles of tenant {tenant.Key} with the category {category ?? "null"}, by the index.");
            }
        }

        var remarks = host.Store<Remark>().In("acme");
        var allRemarks = await remarks.Query().ToListAsync();
        Check.Sequence(allRemarks.Select(x => x.Value.Id).Order(StringComparer.Ordinal), (await remarks.Query().NewestFirst().ToListAsync()).Select(x => x.Value.Id).Order(StringComparer.Ordinal), $"{because}: NewestFirst must find every remark exactly once.");
        foreach (var remark in allRemarks)
        {
            Assert.True((await remarks.Query().Where(x => x.ArticleId == remark.Value.ArticleId).ToListAsync()).Contains(remark), $"{because}: remark {remark.Value.Id} must be found by the index on its article.");
        }
    }

    public static string Name(Stored<Article> article) => $"{article.Value.Tenant}/{article.Value.Id}";

    private static async Task<List<Stored<Article>>> PagesAsync(Func<int, string?, CancellationToken, Task<Page<Article>>> latest)
    {
        var all = new List<Stored<Article>>();
        string? cursor = null;
        do
        {
            var page = await latest(2, cursor, CancellationToken.None);
            all.AddRange(page.Items);
            cursor = page.Cursor;
            Assert.True(all.Count < 1000, "The cursors of LatestAsync lead nowhere.");
        }
        while (cursor is not null);

        return all;
    }
}
