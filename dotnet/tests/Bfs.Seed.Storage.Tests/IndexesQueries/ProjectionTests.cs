using System.Linq.Expressions;
using Bfs.Seed.Storage.Testing;

namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>What a list shows of an article.</summary>
public sealed record Card(string Id, string? Headline, int LabelCount);

/// <summary>
/// A type whose constructor rejects what a missing column stands for (M-5), so that the library cannot learn in advance what
/// the initializers of its properties give.
/// </summary>
public sealed class Strict
{
    public Strict(string group, string id, string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(group);
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentException.ThrowIfNullOrEmpty(name);
        (Group, Id, Name) = (group, id, name);
    }

    public string Group { get; }

    public string Id { get; }

    public string Name { get; }

    public int Count { get; init; }

    public string? Text { get; init; }

    public int Level { get; init; } = 3;

    public List<string> Tags { get; init; } = [];

    public static void Declare(StoreBuilder<Strict> store) => store.Partition(x => x.Group).Key(x => x.Id);
}

/// <summary>A type whose constructor checks its parameters against each other: it accepts all defaults, but not any mix of values and defaults.</summary>
public sealed class Span
{
    public Span(string group, string id, DateTime from, DateTime to)
    {
        if (to < from)
            throw new ArgumentException($"A span cannot end before it starts: {from:O} to {to:O}.");
        (Group, Id, From, To) = (group, id, from, to);
    }

    public string Group { get; }

    public string Id { get; }

    public DateTime From { get; }

    public DateTime To { get; }

    public string? Note { get; init; }

    public TimeSpan Length => To - From;

    public static void Declare(StoreBuilder<Span> store) => store.Partition(x => x.Group).Key(x => x.Id);
}

/// <summary>A type whose setter changes the value it is given, so that a property need not return what is stored.</summary>
public sealed class Shouting
{
    private readonly string? code;

    public string Group { get; init; } = "";

    public string Id { get; init; } = "";

    public string? Code
    {
        get => code;
        init => code = value?.ToUpperInvariant();
    }

    public static void Declare(StoreBuilder<Shouting> store) => store.Partition(x => x.Group).Key(x => x.Id);
}

/// <summary>A type that a test can forbid to construct, for its own calls only.</summary>
public sealed class Guarded
{
    /// <summary>True in the flow of a test: constructing a record throws.</summary>
    public static readonly AsyncLocal<bool> Forbidden = new();

    public Guarded()
    {
        if (Forbidden.Value)
            throw new InvalidOperationException("A Guarded was constructed.");
    }

    public string Group { get; init; } = "";

    public string Id { get; init; } = "";

    public string? Name { get; init; }

    public int Size { get; init; }

    public List<string> Tags { get; init; } = [];

    public static void Declare(StoreBuilder<Guarded> store) => store.Partition(x => x.Group).Key(x => x.Id);
}

/// <summary>SPEC Q-26 to Q-28: queries that return a part of each record.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class ProjectionTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly Expression<Func<Article, object>> Narrow = x => new { x.Id, x.Title, x.Words, x.Rating };

    protected async Task<IStore<Article>> FilledAsync()
    {
        var store = Host<Article>(s => Article.Declare(s)).Store<Article>();
        await store.FillAsync();
        return store;
    }

    // What Select returns (Q-26)

    [StorageTheory, MemberData(nameof(Articles.QueryNames), MemberType = typeof(Articles))]
    [Trait("Rule", "Q-26")]
    public async Task Select_returns_the_result_of_the_selector_for_every_match_of_the_query(string what)
    {
        var query = Articles.Queries[what](await FilledAsync());
        var select = Narrow.Compile();

        var full = await query.ToListAsync();
        var selected = await query.Select(Narrow).ToListAsync();

        Assert.True(full.Count > 0, $"{what}: the query of the test must have matches.");
        Check.Sequence(full.Select(x => select(x.Value).ToString()), selected.Select(x => x.Value.ToString()), $"{what}: the selector applied to the matches of the query, in its order.");
        Check.Sequence(full.Select(x => x.ETag), selected.Select(x => x.ETag), $"{what}: the ETags are those of the records.");
        Check.Sequence(full.Select(x => x.AddedAt), selected.Select(x => x.AddedAt), $"{what}: AddedAt is that of the records.");
    }

    [StorageFact]
    [Trait("Rule", "Q-26")]
    public async Task Select_gets_the_stored_values_as_a_full_read_restores_them()
    {
        var store = await FilledAsync();
        var full = (await store.In("a").Query().ToListAsync()).Select(x => x.Value).ToList();

        var selected = await store.In("a").Query()
            .Select(x => new { x.Shelf, x.Id, x.Title, x.Body, x.Scan, x.Words, x.Rating, x.Author, x.Language, x.Isbn, x.Labels, x.State, x.Price, x.Until })
            .ToListAsync();

        var restored = selected.Select(x => x.Value).Select(v => new Article(v.Shelf, v.Id)
        {
            Title = v.Title, Body = v.Body, Scan = v.Scan, Words = v.Words, Rating = v.Rating, Author = v.Author, Language = v.Language,
            Isbn = v.Isbn, Labels = v.Labels, State = v.State, Price = v.Price, Until = v.Until,
        });
        Check.Sequence(full.Select(x => x.Describe()), restored.Select(x => x.Describe()),
            "Every stored property selected: nulls (also where the default is not null), a renamed column, a number for an enum, a list, a decimal, and text and bytes too long for a column.");
        Assert.Contains(full, a => a.Body!.Length > Articles.LongBody && a.Scan is null);
        Assert.Contains(full, a => a.Language is null && a.Rating is null);
        Assert.Contains(full, a => a.Scan is { Length: 70_000 });
    }

    [StorageFact]
    [Trait("Rule", "Q-26")]
    public async Task Missing_columns_and_keys_are_what_a_full_read_makes_of_them()
    {
        var store = Host<Article>(s => Article.DeclarePlain(s)).Store<Article>();
        await WriteRawAsync("old", "r1", ("Headline", "From before the library"), ("Words", 7));
        await WriteRawAsync("old", "r2");

        var full = (await store.In("old").Query().ToListAsync()).Select(x => x.Value).ToList();
        var selected = await store.In("old").Query().Select(x => new { x.Shelf, x.Id, x.Title, x.Words, x.Language, x.Labels, x.State, x.Price }).ToListAsync();

        Check.Sequence(
            full.Select(a => $"{a.Shelf}/{a.Id} '{a.Title}' {a.Words} {a.Language} [{a.Labels.Count}] {a.State} {a.Price}"),
            selected.Select(x => x.Value).Select(a => $"{a.Shelf}/{a.Id} '{a.Title}' {a.Words} {a.Language} [{a.Labels.Count}] {a.State} {a.Price}"),
            "Rows without the columns of their keys and with missing columns: keys come from the key of the row, the others are the defaults of the type (M-5, M-8).");
        Check.Sequence(["old/r1 'From before the library' 7 en [0] Open 0", "old/r2 '' 0 en [0] Open 0"],
            selected.Select(x => x.Value).Select(a => $"{a.Shelf}/{a.Id} '{a.Title}' {a.Words} {a.Language} [{a.Labels.Count}] {a.State} {a.Price}"),
            "The defaults of Article: Language en, no labels, State Open.");
    }

    [StorageFact]
    [Trait("Rule", "Q-26")]
    public async Task A_default_that_can_be_changed_is_made_anew_for_every_result()
    {
        var store = Host<Article>(s => Article.DeclarePlain(s)).Store<Article>();
        await WriteRawAsync("old", "r1");
        await WriteRawAsync("old", "r2");

        var selected = await store.In("old").Query().Select(x => x.Labels).ToListAsync();
        selected[0].Value.Add("changed by the caller");
        var again = await store.In("old").Query().Select(x => x.Labels).ToListAsync();

        Check.Equal(0, selected[1].Value.Count, "The list of the second result after the caller added to the list of the first: each result has a list of its own.");
        Check.Sequence([0, 0], again.Select(x => x.Value.Count), "The lists of a later query: the default of the type is not the list a caller got.");
    }

    [StorageFact]
    [Trait("Rule", "Q-26")]
    public async Task The_selector_can_compute_with_properties_and_captured_values()
    {
        var store = await FilledAsync();
        var suffix = "!";
        var query = store.In("b").Query();

        var cards = await query.Select(x => new Card(x.Id, x.Title!.ToUpperInvariant() + suffix, x.Labels.Count)).ToListAsync();
        var titles = await query.Select(x => x.Title!).ToListAsync();
        var languages = await query.Select(x => x.Language!).ToListAsync();
        var constants = await query.Select(x => "one for each").ToListAsync();

        var b = Articles.All().Where(a => a.Shelf == "b").ToList();
        Check.Sequence(b.Select(a => new Card(a.Id, a.Title!.ToUpperInvariant() + "!", a.Labels.Count)), cards.Select(x => x.Value), "A record of the app computed from three properties and a captured value.");
        Check.Sequence(b.Select(a => a.Title), titles.Select(x => x.Value), "A single property of a reference type.");
        Check.Sequence(b.Select(a => a.Language), languages.Select(x => (string?)x.Value), "A selector that returns null gives a result with the value null: the first record has no language.");
        Check.Sequence(Enumerable.Repeat("one for each", 7), constants.Select(x => x.Value), "A selector that reads no property returns its value once for every match.");
        Check.Sequence((await query.ToListAsync()).Select(x => x.ETag), constants.Select(x => x.ETag), "ETags of a selector that reads no property.");
    }

    [StorageFact]
    [Trait("Rule", "Q-26")]
    public async Task The_record_is_not_constructed_for_the_selector()
    {
        var store = Host<Guarded>(Guarded.Declare).Store<Guarded>();
        for (var i = 0; i < 5; i++)
            await store.AddAsync(new Guarded { Group = "g", Id = $"{i}", Name = $"n{i}", Size = i, Tags = [$"t{i}"] });

        // Rows from before the property Tags: its column is missing, and the type's initializer gives a list that can be changed.
        await WriteRawAsync("g", "old1", ("Name", "o1"), ("Size", 7));
        await WriteRawAsync("g", "old2", ("Name", "o2"), ("Size", 8));
        Check.Equal(4, (await store.In("g").Query().Where(x => x.Size > 2).ToListAsync()).Count, "A full read constructs its records.");
        Guarded.Forbidden.Value = true;

        var names = await store.In("g").Query().Select(x => new { x.Id, x.Name }).ToListAsync();
        var page = await store.In("g").Query().OrderBy(x => x.Id).Select(x => x.Name!).PageAsync(3);
        var tags = await store.In("g").Query().Select(x => new { x.Id, x.Tags }).ToListAsync();
        tags.Single(x => x.Value.Id == "old1").Value.Tags.Add("changed by the caller");
        var tagsAgain = await store.In("g").Query().Select(x => x.Tags).ToListAsync();
        var full = await Check.Capture(() => store.In("g").Query().ToListAsync());
        Guarded.Forbidden.Value = false;

        Check.Sequence(["n0", "n1", "n2", "n3", "n4", "o1", "o2"], names.Select(x => x.Value.Name), "The names of all records, read while constructing a record throws.");
        Check.Sequence(["n0", "n1", "n2"], page.Items.Select(x => x.Value), "The names of the first page, read while constructing a record throws.");
        Check.Sequence(["0:t0", "1:t1", "2:t2", "3:t3", "4:t4", "old1:changed by the caller", "old2:"], tags.Select(x => $"{x.Value.Id}:{string.Join(",", x.Value.Tags)}"),
            "The tags, read while constructing a record throws: where the column is missing an empty list as the initializer gives it (M-5), and each result has a list of its own.");
        Check.Sequence([1, 1, 1, 1, 1, 0, 0], tagsAgain.Select(x => x.Value.Count), "The tags of a later query: the list a caller changed is not the default of the type.");
        Assert.True(full is InvalidOperationException, $"The test is only valid if a full read constructs records, which throws here; it returned: {full?.ToString() ?? "no exception"}");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task The_record_is_not_constructed_for_conditions_that_read_stored_properties()
    {
        var store = Host<Guarded>(Guarded.Declare).Store<Guarded>();
        for (var i = 0; i < 5; i++)
            await store.AddAsync(new Guarded { Group = "g", Id = $"{i}", Name = $"n{i}", Size = i, Tags = [$"t{i}"] });
        await WriteRawAsync("g", "old", ("Name", "o1"), ("Size", 7));
        var bySize = store.In("g").Query().Where(x => x.Size > 2 && x.Name != "n4");
        var byTags = store.In("g").Query().Where(x => x.Tags.Count == 0 || x.Name!.EndsWith('1')).AllowClientEvaluation();
        var fullBySize = (await bySize.ToListAsync()).Select(x => x.Value.Id).ToList();
        var fullByTags = (await byTags.ToListAsync()).Select(x => x.Value.Id).ToList();
        Guarded.Forbidden.Value = true;

        var selectedBySize = await bySize.Select(x => x.Id).ToListAsync();
        var selectedByTags = await byTags.Select(x => new { x.Id, x.Name }).PageAsync(10);
        var counted = await Check.Capture(() => bySize.CountAsync());
        Guarded.Forbidden.Value = false;

        Check.Sequence(["3", "old"], selectedBySize.Select(x => x.Value), "Conditions the library compares itself, decided while constructing a record throws.");
        Check.Sequence(fullBySize, selectedBySize.Select(x => x.Value), "The same as without Select.");
        Check.Sequence(["1", "old"], selectedByTags.Items.Select(x => x.Value.Id), "A condition evaluated as written, also on the default of a missing column, decided while constructing a record throws.");
        Check.Sequence(fullByTags, selectedByTags.Items.Select(x => x.Value.Id), "The same as without Select.");
        Assert.True(counted is InvalidOperationException, $"The test is only valid if the query without Select constructs records for its conditions; it returned: {counted?.ToString() ?? "no exception"}");
    }

    [StorageFact]
    [Trait("Rule", "Q-26")]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "M-5")]
    public async Task Missing_columns_of_a_type_that_does_not_reveal_its_defaults_are_what_a_full_read_makes_of_them()
    {
        var store = Host<Strict>(Strict.Declare).Store<Strict>();
        await store.AddAsync(new Strict("g", "new", "written by the library") { Count = 1, Level = 5, Tags = ["x"] });
        await WriteRawAsync("g", "old1", ("Name", "from before Level and Tags"));
        await WriteRawAsync("g", "old2", ("Name", "with a count"), ("Count", 7));
        var shelf = store.In("g").Query();

        var full = (await shelf.ToListAsync()).Select(x => x.Value).ToList();
        var selected = await shelf.Select(x => new { x.Id, x.Name, x.Count, x.Level, x.Tags, x.Text }).ToListAsync();
        var levels = await shelf.Select(x => new { x.Level }).ToListAsync();
        selected[1].Value.Tags.Add("changed by the caller");
        var byLevel = shelf.Where(x => x.Level == 3);
        var byTags = shelf.Where(x => x.Tags.Count == 0 && x.Level + x.Count >= 10).AllowClientEvaluation();

        Check.Sequence(
            full.Select(x => $"{x.Id} '{x.Name}' {x.Count} {x.Level} [{string.Join(",", x.Tags)}] '{x.Text}'"),
            ["new 'written by the library' 1 5 [x] ''", "old1 'from before Level and Tags' 0 3 [] ''", "old2 'with a count' 7 3 [] ''"],
            "The full read: the initializers give Level 3 and no tags where the columns are missing (M-5).");
        Check.Sequence(
            ["new 'written by the library' 1 5 [x] ''", "old1 'from before Level and Tags' 0 3 [changed by the caller] ''", "old2 'with a count' 7 3 [] ''"],
            selected.Select(x => x.Value).Select(x => $"{x.Id} '{x.Name}' {x.Count} {x.Level} [{string.Join(",", x.Tags)}] '{x.Text}'"),
            "Selected: the same, although the library could not learn these defaults in advance; and each result has a list of its own.");
        Check.Sequence([5, 3, 3], levels.Select(x => x.Value.Level), "A selector that reads only a property with an initializer.");
        Check.Sequence((await byLevel.ToListAsync()).Select(x => x.Value.Id), (await byLevel.Select(x => x.Id).ToListAsync()).Select(x => x.Value), "A condition on a property with an initializer decides as without Select.");
        Check.Sequence(["old1", "old2"], (await byLevel.Select(x => x.Id).ToListAsync()).Select(x => x.Value), "The rows without the column have Level 3.");
        Check.Sequence((await byTags.ToListAsync()).Select(x => x.Value.Id), (await byTags.Select(x => x.Id).ToListAsync()).Select(x => x.Value), "A condition evaluated as written decides as without Select.");
        Check.Sequence(["old2"], (await byTags.Select(x => x.Id).ToListAsync()).Select(x => x.Value), "No tags and Level 3 + Count 7.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task A_constructor_that_checks_its_parameters_against_each_other_does_not_see_a_part_of_them()
    {
        var store = Host<Span>(Span.Declare).Store<Span>();
        var start = new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 6; i++)
            await store.AddAsync(new Span("g", $"{i}", start.AddDays(i), start.AddDays(i + 1 + i % 2)) { Note = i % 3 == 0 ? "third" : null });
        var later = store.In("g").Query().Where(x => x.From > start.AddDays(2));
        var written = store.In("g").Query().Where(x => x.From.Day % 2 == 0 && x.Note == null).AllowClientEvaluation();
        var computed = store.In("g").Query().Where(x => x.Length > TimeSpan.FromDays(1)).AllowClientEvaluation();

        var selectedLater = await later.Select(x => new { x.Id }).ToListAsync();
        var selectedWritten = await written.Select(x => new { x.Id, x.To }).PageAsync(10);
        var selectedComputed = await computed.Select(x => x.Id).ToListAsync();
        var first = await later.Select(x => new { x.From }).FirstOrDefaultAsync();

        Check.Sequence(["3", "4", "5"], selectedLater.Select(x => x.Value.Id), "A condition on From, selecting the id: the constructor, which rejects From without To, is not called.");
        Check.Sequence((await later.ToListAsync()).Select(x => x.Value.Id), selectedLater.Select(x => x.Value.Id), "The same as without Select.");
        Check.Sequence(["1", "5"], selectedWritten.Items.Select(x => x.Value.Id), "A condition evaluated as written on From and Note, selecting To.");
        Check.Sequence((await written.ToListAsync()).Select(x => x.Value.Id), selectedWritten.Items.Select(x => x.Value.Id), "The same as without Select.");
        Check.Sequence(["1", "3", "5"], selectedComputed.Select(x => x.Value), "A condition on a computed property is decided on the whole record, constructed as a full read constructs it.");
        Check.Equal(start.AddDays(3), first?.Value.From, "The first match.");
    }

    public static TheoryData<string> ForbiddenSelectors => [.. Forbidden.Keys];

    private static readonly Dictionary<string, (Expression<Func<Article, object>> Selector, string Names)> Forbidden = new()
    {
        ["a computed property"] = (x => new { x.Id, x.Summary }, "x.Summary"),
        ["an ignored property"] = (x => new { x.Draft }, "x.Draft"),
        ["the record as the result"] = (x => x, "x"),
        ["the record as an argument"] = (x => DescribeArticle(x), "x"),
        ["a method of the record"] = (x => x.ToString(), "x"),
        ["a computed property inside a computation"] = (x => x.Title + x.Summary.Length, "x.Summary"),
    };

    private static string DescribeArticle(Article article) => article.Describe();

    [StorageTheory, MemberData(nameof(ForbiddenSelectors))]
    [Trait("Rule", "Q-26")]
    public async Task A_selector_that_uses_the_record_other_than_by_reading_stored_properties_is_rejected_at_the_call(string what)
    {
        var host = Host<Article>(s => Article.Declare(s));
        var query = host.Store<Article>().In("a").Query();
        var (selector, names) = Forbidden[what];

        var exception = Check.Throws<NotSupportedException>(() => query.Select(selector), $"Select with {what}: {selector}.");

        Check.Contains($"'{names}'", exception.Message, "The message names the part of the selector that is not a stored property.");
        Check.Equal(0, (await RawRowsAsync()).Count, "Nothing was written.");
    }

    [StorageFact]
    [Trait("Rule", "Q-26")]
    public void A_null_selector_is_an_ArgumentNullException()
    {
        var query = Host<Article>(s => Article.Declare(s)).Store<Article>().In("a").Query();

        Check.Throws<ArgumentNullException>(() => query.Select<string>(null!), "Select(null).");
    }

    // What decides whether a record is returned (Q-27)

    [StorageFact]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "E-2")]
    public async Task An_expired_record_is_invisible_whatever_is_selected()
    {
        var store = Host<Article>(s => Article.DeclareExpiring(s)).Store<Article>();
        var soon = Time.GetUtcNow().AddHours(1);
        await store.FillAsync(Articles.All().Where(a => a.Shelf == "b").Select((a, i) => a with { Until = i % 2 == 1 ? soon : null }));
        Time.Advance(TimeSpan.FromHours(2));
        var live = new[] { "b00", "b02", "b04", "b06" };

        var scanned = await store.In("b").Query().Select(x => x.Id).ToListAsync();
        var byIndex = await store.In("b").Query().OrderBy(x => x.Author).Select(x => new { x.Id }).ToListAsync();
        var newest = await store.In("b").Query().NewestFirst().Select(x => x.Title!).PageAsync(3);
        var everywhere = await store.QueryAllPartitions().Where(x => x.Language == "de").Select(x => x.Id).ToListAsync();
        var first = await store.In("b").Query().Where(x => x.Id == "b01").Select(x => x.Id).FirstOrDefaultAsync();

        Check.Sequence(live, scanned.Select(x => x.Value), "A scan that selects only the id: the expired records b01, b03 and b05 are not returned.");
        Check.Sequence(live, byIndex.Select(x => x.Value.Id).Order(StringComparer.Ordinal), "A query in index order that selects only the id.");
        Check.Sequence(["Title b06", "Title b04", "Title b02"], newest.Items.Select(x => x.Value), "The first page newest first: full, of records that have not expired (E-2).");
        Check.Sequence([], everywhere.Select(x => x.Value), "A global index: every record with the language de has expired.");
        Check.Null(first, "A point read of an expired record with Select.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    [Trait("Rule", "E-2")]
    public async Task A_record_from_before_the_declaration_expires_by_its_property_also_if_that_is_not_selected()
    {
        var store = Host<Article>(s => Article.DeclarePlain(s).ExpiresAt(x => x.Until)).Store<Article>();
        await WriteRawAsync("old", "gone", ("Headline", "expired"), ("Until", Time.GetUtcNow().AddHours(-1)));
        await WriteRawAsync("old", "here", ("Headline", "live"), ("Until", Time.GetUtcNow().AddHours(1)));
        await WriteRawAsync("old", "ever", ("Headline", "forever"));

        var titles = await store.In("old").Query().Select(x => x.Title!).ToListAsync();

        Check.Sequence(["forever", "live"], titles.Select(x => x.Value), "Rows without the expiry of the library expire by the property of ExpiresAt, which the selector does not read.");
    }

    public static TheoryData<string> ConditionNames => [.. Conditions.Keys];

    private static readonly Dictionary<string, Func<IStore<Article>, IStoreQuery<Article>>> Conditions = new()
    {
        ["a condition for the server"] = s => s.In("a").Query().Where(x => x.Price > 20.5m || x.Words == 3),
        ["a condition the library evaluates"] = s => s.In("a").Query().Where(x => x.Rating == null),
        ["a condition on a long value"] = s => s.In("a").Query().Where(x => x.Body!.EndsWith("needle 13")).AllowClientEvaluation(),
        ["a condition on a list"] = s => s.In("a").Query().Where(x => x.Labels.Count == 2 && x.Words > 30).AllowClientEvaluation(),
        ["a condition on a computed property"] = s => s.In("a").Query().Where(x => x.Summary.EndsWith("(7)")).AllowClientEvaluation(),
        ["a condition on the record as a whole"] = s => s.In("a").Query().Where(x => DescribeArticle(x).Contains("words=21 ")).AllowClientEvaluation(),
        ["a condition beyond the index"] = s => s.In("a").Query().Where(x => x.Author == "cy" && x.State == Status.Archived),
        ["conditions on the key and on a number stored for an enum"] = s => s.In("a").Query().Where(x => x.Id.StartsWith("a2")).Where(x => x.State != Status.Open),
        ["a condition in index order"] = s => s.In("a").Query().OrderByDescending(x => x.Rating).Where(x => x.Language == null),
        ["a condition on all partitions"] = s => s.QueryAllPartitions().AllowScan().Where(x => x.Isbn!.EndsWith("05")).AllowClientEvaluation(),
    };

    [StorageTheory, MemberData(nameof(ConditionNames))]
    [Trait("Rule", "Q-27")]
    public async Task Conditions_decide_as_without_Select_also_on_properties_the_selector_does_not_read(string what)
    {
        var query = Conditions[what](await FilledAsync());

        var full = await query.ToListAsync();
        var selected = await query.Select(x => x.Id).ToListAsync();

        Assert.True(full.Count is > 0 and < Articles.OnShelfA, $"{what}: the query of the test must match some records, not {full.Count}.");
        Check.Sequence(full.Ids(), selected.Select(x => x.Value), $"{what}: the ids of the matches, selected.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task A_type_whose_constructor_rejects_missing_values_is_selected_with_and_without_conditions()
    {
        var store = Host<Strict>(Strict.Declare).Store<Strict>();
        for (var i = 0; i < 6; i++)
            await store.AddAsync(new Strict("g", $"{i}", $"name {i}") { Count = i, Text = i % 2 == 0 ? "even" : null });

        var all = await store.In("g").Query().Select(x => new { x.Count }).PageAsync(10);
        var some = await store.In("g").Query().Where(x => x.Count > 3).Select(x => new { x.Id }).ToListAsync();
        var searched = await store.In("g").Query().Where(x => x.Text != null && x.Text.Contains("eve")).AllowClientEvaluation().Select(x => new { x.Count }).ToListAsync();

        Check.Sequence([0, 1, 2, 3, 4, 5], all.Items.Select(x => x.Value.Count), "Without a condition.");
        Check.Sequence(["4", "5"], some.Select(x => x.Value.Id), "With a condition on a property that the selector does not read.");
        Check.Sequence([0, 2, 4], searched.Select(x => x.Value.Count), "With a condition evaluated as written.");
    }

    [StorageFact]
    [Trait("Rule", "Q-27")]
    public async Task A_type_that_changes_a_value_has_the_conditions_of_a_query_with_Select_decided_on_what_was_stored()
    {
        var store = Host<Shouting>(Shouting.Declare).Store<Shouting>();
        await store.AddAsync(new Shouting { Group = "g", Id = "1", Code = "abc" });

        // Written by other code in lower case; the type makes ABD of it whenever it is constructed.
        await WriteRawAsync("g", "2", ("Code", "abd"));
        var query = store.In("g").Query().Where(x => x.Code!.EndsWith('C') || x.Code!.EndsWith('D')).AllowClientEvaluation();

        var full = await query.ToListAsync();
        var selected = await query.Select(x => x.Id).ToListAsync();
        var codes = await store.In("g").Query().Select(x => x.Code!).ToListAsync();

        Check.Sequence(["1:ABC", "2:ABD"], full.Select(x => $"{x.Value.Id}:{x.Value.Code}"), "Without Select the condition is decided on the records, whose setter has changed the stored value.");
        Check.Sequence(["1"], selected.Select(x => x.Value), "With Select it is decided on the stored values: abd does not end with D. This is the one difference Q-27 names.");
        Check.Sequence(["ABC", "abd"], codes.Select(x => x.Value), "The selector gets the stored values too (Q-26).");
    }

    // The query stays the same (Q-28)

    [StorageTheory, MemberData(nameof(Articles.QueryNames), MemberType = typeof(Articles))]
    [Trait("Rule", "Q-28")]
    public async Task A_cursor_of_the_query_works_with_Select_and_the_other_way_round(string what)
    {
        var query = Articles.Queries[what](await FilledAsync());
        var expected = (await query.ToListAsync()).Ids().ToList();
        var selected = query.Select(x => new { x.Id, x.Words });

        var ids = new List<string>();
        string? cursor = null;
        for (var page = 0; ; page++)
        {
            if (page % 2 == 0)
            {
                var next = await selected.PageAsync(3, cursor);
                ids.AddRange(next.Items.Select(x => x.Value.Id));
                cursor = next.Cursor;
            }
            else
            {
                var next = await query.PageAsync(4, cursor);
                ids.AddRange(next.Items.Ids());
                cursor = next.Cursor;
            }

            if (cursor is null)
                break;
            Assert.True(page < 100, $"{what}: paging does not end.");
        }

        Check.Sequence(expected, ids, $"{what}: pages of 3 with Select and pages of 4 without, taking turns with each other's cursors.");
    }

    [StorageFact]
    [Trait("Rule", "Q-28")]
    public async Task Select_needs_the_permissions_of_the_query_and_keeps_its_plan()
    {
        var store = await FilledAsync();

        await Check.ThrowsAsync<ScanNotAllowedException>(() => store.QueryAllPartitions().Select(x => x.Id).ToListAsync(), "All partitions without AllowScan, with Select.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => store.QueryAllPartitions().Select(x => x.Id).PageAsync(5), "A page of all partitions without AllowScan, with Select.");
        await Check.ThrowsAsync<NotSupportedException>(() => store.In("a").Query().Where(x => x.Body!.Contains("needle")).Select(x => x.Id).ToListAsync(), "A condition for the client without AllowClientEvaluation, with Select.");
        await Check.ThrowsAsync<ArgumentException>(() => store.In("a").Query().Select(x => x.Id).PageAsync(5, "no cursor"), "A malformed cursor.");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => store.In("a").Query().Select(x => x.Id).PageAsync(0), "A page of size 0.");
        var other = (await store.In("a").Query().Where(x => x.Words > 3).PageAsync(2)).Cursor!;
        await Check.ThrowsAsync<ArgumentException>(() => store.In("a").Query().Select(x => x.Id).PageAsync(5, other), "The cursor of a query with other conditions.");
    }

    [StorageFact]
    [Trait("Rule", "Q-28")]
    public async Task Every_way_to_run_the_query_returns_the_selected_parts()
    {
        var store = await FilledAsync();
        var query = store.In("a").Query().Where(x => x.Author == "bob");
        var expected = Articles.All().Where(a => a.Shelf == "a" && a.Author == "bob").Select(a => a.Title).ToList();
        var titles = query.Select(x => x.Title!);

        var streamed = new List<string?>();
        await foreach (var title in titles.AsAsyncEnumerable())
            streamed.Add(title.Value);
        var first = await titles.FirstOrDefaultAsync();
        var none = await store.In("a").Query().Where(x => x.Author == "nobody").Select(x => x.Title!).FirstOrDefaultAsync();
        var numbered = await titles.PageAtAsync(2, 5);
        var withoutTotal = await titles.PageAtAsync(1, 4, withTotal: false);
        var again = await titles.ToListAsync();

        Check.Sequence(expected, streamed, "AsAsyncEnumerable.");
        Check.Equal(expected[0], first?.Value, "FirstOrDefaultAsync.");
        Check.Null(none, "FirstOrDefaultAsync without a match.");
        Check.Sequence(expected.Skip(5).Take(5), numbered.Items.Select(x => x.Value), "Page 2 of size 5 by number.");
        Check.Equal(((int?)expected.Count, (int?)3), (numbered.TotalCount, numbered.PageCount), "Total and number of pages.");
        Check.Sequence(expected.Take(4), withoutTotal.Items.Select(x => x.Value), "Page 1 of size 4 without the total.");
        Check.Null(withoutTotal.TotalCount, "The total was not asked for.");
        Check.Sequence(expected, again.Select(x => x.Value), "The query with Select run a second time (Q-14).");
        await Check.ThrowsAsync<ArgumentOutOfRangeException>(() => titles.PageAtAsync(0, 5), "Page number 0.");
    }
}

public sealed class ProjectionTests_FakeWithShortPages() : ProjectionTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

[Trait("Backend", "Azurite")]
public sealed class ProjectionTests_Azurite() : ProjectionTests(new AzuriteEnvironment());

/// <summary>SPEC T-2, T-8: on the in-memory account, which returns only the columns a call asks for and cuts pages short.</summary>
[Trait("Backend", "InMemory")]
[Trait("Rule", "T-2")]
public sealed class ProjectionTests_InMemory() : ProjectionTests(new InMemoryEnvironment(InMemoryPaging.ShortAndEmpty));
