namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>A record with narrow and wide properties, for Select (Q-26 to Q-28) and MaxScanned (Q-29 to Q-31).</summary>
public sealed record Article(string Shelf, string Id)
{
    /// <summary>Stored in the column Headline.</summary>
    public string? Title { get; init; }

    /// <summary>Wide: for some records longer than a column holds (M-6).</summary>
    public string? Body { get; init; }

    /// <summary>Wide: for one record more bytes than a column holds (M-6).</summary>
    public byte[]? Scan { get; init; }

    public int Words { get; init; }

    public int? Rating { get; init; }

    public string? Author { get; init; }

    /// <summary>A default that is not null, so a stored null is noted by the library (M-5).</summary>
    public string? Language { get; init; } = "en";

    public string? Isbn { get; init; }

    public List<string> Labels { get; init; } = [];

    /// <summary>Stored as a number (M-12).</summary>
    public Status State { get; init; } = Status.Open;

    public decimal Price { get; init; }

    public DateTimeOffset? Until { get; init; }

    /// <summary>Ignored by the declarations.</summary>
    public string? Draft { get; init; }

    /// <summary>Computed, not stored.</summary>
    public string Summary => $"{Title} ({Words})";

    /// <summary>Every kind of index and newest first.</summary>
    public static StoreBuilder<Article> Declare(StoreBuilder<Article> store) => DeclarePlain(store)
        .Index(x => x.Author)
        .Index(x => x.Rating, descending: true)
        .Index(x => x.Language, new IndexOptions { Scope = IndexScope.Global })
        .IndexEach(x => x.Labels)
        .UniqueIndex(x => x.Isbn)
        .TrackAdded(acrossPartitions: true);

    public static StoreBuilder<Article> DeclareExpiring(StoreBuilder<Article> store) => Declare(store).ExpiresAt(x => x.Until);

    /// <summary>No index: rows written past the library are records of it.</summary>
    public static StoreBuilder<Article> DeclarePlain(StoreBuilder<Article> store) => store
        .Partition(x => x.Shelf).Key(x => x.Id)
        .Column(x => x.Title, "Headline")
        .Column(x => x.State, ColumnEncoding.EnumAsInt)
        .Ignore(x => x.Draft);

    /// <summary>All stored values as text: lists and byte arrays have no value equality.</summary>
    public string Describe() =>
        $"{Shelf}/{Id} '{Title}' body={Body?.Length}:{Body?.GetHashCode(StringComparison.Ordinal)} scan={Scan?.Length} words={Words} rating={Rating} "
        + $"author={Author?.Length}:{Author?[^1]} language={Language ?? "null"} isbn={Isbn} labels=[{string.Join(",", Labels)}] state={State} price={Price} until={Until:O}";
}

public static class Articles
{
    /// <summary>The body of every tenth record of a shelf, from the fourth on: too long for a column.</summary>
    public const int LongBody = 40_000;

    /// <summary>The records on shelf a.</summary>
    public const int OnShelfA = 40;

    /// <summary>
    /// Queries of every access path and order, by name. Those that read all partitions carry the permission that reading them
    /// to the end needs.
    /// </summary>
    public static readonly Dictionary<string, Func<IStore<Article>, IStoreQuery<Article>>> Queries = new()
    {
        ["partition scan"] = s => s.In("a").Query(),
        ["partition scan with a condition for the server"] = s => s.In("a").Query().Where(x => x.Words > 12),
        ["partition scan with a condition for the client"] = s => s.In("a").Query().Where(x => x.Body!.Contains("needle")).AllowClientEvaluation(),
        ["key range"] = s => s.In("a").Query().Where(x => x.Id.StartsWith("a1")),
        ["point read"] = s => s.In("a").Query().Where(x => x.Id == "a07"),
        ["index with one value"] = s => s.In("a").Query().Where(x => x.Author == "bob"),
        ["index with one value and a further condition"] = s => s.In("a").Query().Where(x => x.Author == "ann" && x.Words > 9),
        ["index with several values"] = s => s.In("a").Query().Where(x => new[] { "ann", "cy" }.Contains(x.Author)),
        ["index with a range, in key order"] = s => s.In("a").Query().Where(x => string.Compare(x.Author, "b") >= 0),
        ["index order"] = s => s.In("a").Query().OrderBy(x => x.Author),
        ["index order, descending, with a condition"] = s => s.In("a").Query().OrderByDescending(x => x.Rating).Where(x => x.Words > 5),
        ["index over elements"] = s => s.In("a").Query().Where(x => x.Labels.Contains("even")),
        ["unique index"] = s => s.In("a").Query().Where(x => x.Isbn == "isbn-a09"),
        ["newest first"] = s => s.In("a").Query().NewestFirst(),
        ["newest first with a condition for the client"] = s => s.In("a").Query().NewestFirst().Where(x => x.Body!.Contains("needle")).AllowClientEvaluation(),
        ["all partitions"] = s => s.QueryAllPartitions().AllowScan(),
        ["all partitions with a condition"] = s => s.QueryAllPartitions().AllowScan().Where(x => x.Rating == 2),
        ["some partitions"] = s => s.QueryAllPartitions().Where(x => new[] { "b", "c" }.Contains(x.Shelf)),
        ["global index"] = s => s.QueryAllPartitions().Where(x => x.Language == "de"),
        ["global index order"] = s => s.QueryAllPartitions().OrderBy(x => x.Language).AllowScan(),
        ["newest first in all partitions"] = s => s.QueryAllPartitions().NewestFirst().AllowScan(),
    };

    public static TheoryData<string> QueryNames => [.. Queries.Keys];

    /// <summary>40 records on shelf a, 7 on b and 5 on c, in this order.</summary>
    public static List<Article> All() =>
        [.. new[] { ("a", OnShelfA), ("b", 7), ("c", 5) }.SelectMany(shelf => Enumerable.Range(0, shelf.Item2).Select(i => Create(shelf.Item1, i)))];

    public static Article Create(string shelf, int i) => new(shelf, $"{shelf}{i:00}")
    {
        Title = $"Title {shelf}{i:00}",
        Body = i % 10 == 3 ? new string('x', LongBody) + $" needle {i}" : i % 4 == 0 ? $"a needle in {i}" : $"hay {i}",
        Scan = i == 5 ? new byte[70_000] : null,
        Words = i,
        Rating = i % 6 == 0 ? null : i % 5,

        // Two authors share the first 299 characters: the index stores only a prefix of them (I-3).
        Author = i is 10 or 11 ? new string('z', 299) + (i % 2) : new[] { "ann", "bob", "cy" }[i % 3],
        Language = i % 7 == 0 ? null : i % 2 == 0 ? "en" : "de",
        Isbn = $"isbn-{shelf}{i:00}",
        Labels = i % 2 == 0 ? ["even", $"m{i % 3}"] : [$"m{i % 3}"],
        State = (Status)(1 + i % 3),
        Price = i + 0.50m,
    };

    /// <summary>Writes the records in order, ten in a unit of work.</summary>
    public static async Task<List<Article>> FillAsync(this IStore<Article> store, IEnumerable<Article>? articles = null)
    {
        var all = (articles ?? All()).ToList();
        foreach (var shelf in all.GroupBy(a => a.Shelf))
        {
            foreach (var chunk in shelf.Chunk(10))
                await chunk.Aggregate(store.In(shelf.Key).BeginUnitOfWork(), (work, article) => work.Add(article)).CommitAsync();
        }

        return all;
    }

    public static IEnumerable<string> Ids(this IEnumerable<Stored<Article>> articles) => articles.Select(a => a.Value.Id);

    /// <summary>
    /// Follows the cursors of a query to the end and checks what holds for every page (Q-9, Q-30): never more than
    /// <paramref name="size"/> items, a cursor whenever the scan budget ended, and an end.
    /// </summary>
    public static async Task<List<Page<T>>> PagesAsync<T>(Func<int, string?, Task<Page<T>>> page, int size, string what) where T : class
    {
        var pages = new List<Page<T>>();
        string? cursor = null;
        do
        {
            var next = await page(size, cursor);
            Assert.True(next.Items.Count <= size, $"{what}: page {pages.Count + 1} of size {size} has {next.Items.Count} items.");
            Assert.True(!next.ScanBudgetEnded || next.Cursor is not null, $"{what}: page {pages.Count + 1} says that the scan budget ended but has no cursor to continue.");
            Assert.True(next.Cursor != cursor || cursor is null, $"{what}: page {pages.Count + 1} returned the cursor it was given, so following it never ends.");
            pages.Add(next);
            cursor = next.Cursor;
            Assert.True(pages.Count < 2_000, $"{what}: paging does not end.");
        }
        while (cursor is not null);
        return pages;
    }
}
