using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>A record with texts that people write in any case.</summary>
public sealed record Contact(string Tenant, string Id)
{
    public string? Name { get; init; }

    public string? Email { get; init; }

    public string? City { get; init; }

    public int? Rank { get; init; }

    public static StoreBuilder<Contact> Plain(StoreBuilder<Contact> store) => store.Partition(x => x.Tenant).Key(x => x.Id);
}

/// <summary>The functions the indexes of these tests normalize with.</summary>
public static class Text
{
    /// <summary>Kept in a field, as an app does that declares its normalizer as a lambda.</summary>
    public static readonly Func<string, string?> Upper = text => text.ToUpperInvariant();

    /// <summary>Case and outer blanks do not count.</summary>
    public static string? Fold(string text) => text.Trim().ToLowerInvariant();

    /// <summary>Like <see cref="Fold"/>, but another function.</summary>
    public static string? Lower(string text) => text.Trim().ToLowerInvariant();

    /// <summary>No value for texts in brackets.</summary>
    public static string? FoldOrNull(string text) => text.StartsWith('(') ? null : Fold(text);

    public static string? FoldOrThrow(string text) => text == "boom" ? throw new FormatException("boom cannot be normalized") : Fold(text);
}

/// <summary>A normalizer that is a method of an object.</summary>
public sealed class Folding(string ignored)
{
    public string? Fold(string text) => text.Replace(ignored, "", StringComparison.Ordinal).ToLowerInvariant();
}

public static class ContactQueries
{
    public static async Task<List<string>> IdsAsync(this IStoreQuery<Contact> query) => [.. (await query.ToListAsync()).Select(c => c.Value.Id)];

    public static async Task<List<string>> PathsAsync(this IStoreQuery<Contact> query) => [.. (await query.ToListAsync()).Select(c => $"{c.Value.Tenant}/{c.Value.Id}")];
}

/// <summary>SPEC I-29 to I-32, Q-32 to Q-35: non-unique indexes that normalize their texts, and conditions and orderings on the normalized values.</summary>
[Trait("Area", "IndexesQueries")]
public abstract class NormalizedIndexTests(StorageEnvironment environment) : StorageTest(environment)
{
    private static readonly IndexOptions Folded = new() { Normalize = Text.Fold };

    private static readonly Contact[] Sample =
    [
        new("t", "a") { Name = "anna", Email = "Anna@Example.com", City = "Ulm", Rank = 2 },
        new("t", "b") { Name = "Bob", Email = "bob@example.com", City = "ulm", Rank = 1 },
        new("t", "c") { Name = "ANNA", Email = " anna@example.COM ", City = "ULM", Rank = 2 },
        new("t", "d") { Name = "Zoe", Email = null, City = "Bonn", Rank = null },
        new("t", "e") { Name = "anton", Email = "", City = null, Rank = 1 },
        new("t", "f") { Name = null, Email = "  ", City = "bonn", Rank = 2 },
        new("t", "g") { Name = " Anna ", Email = "ANNA@EXAMPLE.COM", City = "Aalen", Rank = 3 },
        new("t", "h") { Name = "Ärmel", Email = "aermel@example.com", City = "ulm", Rank = 2 },
        new("u", "z") { Name = "Anna", Email = "anna@example.com", City = "Ulm", Rank = 2 },
    ];

    private async Task<IStore<Contact>> FillAsync(Action<StoreBuilder<Contact>> indexes, IEnumerable<Contact>? contacts = null)
    {
        var store = Host<Contact>(s => indexes(Contact.Plain(s))).Store<Contact>();
        foreach (var contact in contacts ?? Sample)
            await store.AddAsync(contact);
        return store;
    }

    private static IEnumerable<Contact> InT => Sample.Where(c => c.Tenant == "t");

    private static string? Fold(string? text) => text is null ? null : Text.Fold(text);

    // I-29

    [StorageFact]
    [Trait("Rule", "I-29")]
    [Trait("Rule", "Q-32")]
    public async Task A_normalizing_index_finds_records_whatever_the_case_of_their_text_and_the_record_keeps_the_original()
    {
        var contacts = (await FillAsync(s => s.Index(x => x.Email, Folded))).In("t");
        var input = "  ANNA@example.com";

        var query = contacts.Query().Where(x => Text.Fold(x.Email!) == Text.Fold(input));
        var found = await query.ToListAsync();

        Check.Equal(new QueryPlan(AccessPath.Index, "Email", false), query.Explain(), "The condition on the normalized value uses the index and needs no AllowClientEvaluation.");
        Check.Sequence(["a", "c", "g"], found.Select(c => c.Value.Id), "All spellings of the address, in key order.");
        Check.Sequence(["Anna@Example.com", " anna@example.COM ", "ANNA@EXAMPLE.COM"], found.Select(c => c.Value.Email), "The records keep what was written.");
        Check.Sequence(["b"], await contacts.Query().Where(x => Text.Fold(x.Email!) == "bob@example.com").IdsAsync(), "A value that is normalized already.");
        Check.Sequence([], await contacts.Query().Where(x => Text.Fold(x.Email!) == "nobody@example.com").IdsAsync(), "No match.");
    }

    [StorageFact]
    [Trait("Rule", "I-29")]
    public async Task Null_stays_null_and_an_empty_result_is_a_value_like_any_other()
    {
        var contacts = (await FillAsync(s => s.Index(x => x.Email, Folded))).In("t");

        Check.Sequence(["d"], await contacts.Query().Where(x => Text.Fold(x.Email!) == null).IdsAsync(), "The function is not called for null; null is found as null (I-2).");
        Check.Sequence(["e", "f"], await contacts.Query().Where(x => Text.Fold(x.Email!) == "").IdsAsync(), "\"\" and blanks both normalize to \"\", which is a value here, not null as in I-5.");
        Check.Sequence(InT.Where(c => Fold(c.Email) != "").Select(c => c.Id), await contacts.Query().Where(x => Text.Fold(x.Email!) != "").IdsAsync(), "!= includes null, as in C# for a null result.");
        Check.Sequence(InT.Where(c => c.Email is not null).Select(c => c.Id), await contacts.Query().Where(x => Text.Fold(x.Email!) != null).IdsAsync(), "Not null.");
    }

    [StorageFact]
    [Trait("Rule", "I-29")]
    public async Task A_function_that_returns_null_puts_the_record_under_null()
    {
        var contacts = (await FillAsync(
            s => s.Index(x => x.Name, new IndexOptions { Normalize = Text.FoldOrNull }),
            [new("t", "1") { Name = "(unknown)" }, new("t", "2") { Name = "Kim" }, new("t", "3") { Name = null }])).In("t");

        Check.Sequence(["1", "3"], await contacts.Query().Where(x => Text.FoldOrNull(x.Name!) == null).IdsAsync(), "A null result and a null value are both null in the index.");
        Check.Sequence(["2", "1", "3"], await contacts.Query().OrderBy(x => Text.FoldOrNull(x.Name!)).IdsAsync(), "Null comes last, in key order.");
    }

    [StorageFact]
    [Trait("Rule", "I-29")]
    [Trait("Rule", "I-1")]
    public async Task Every_kind_of_write_keeps_the_index_in_step_with_the_normalized_value()
    {
        var store = await FillAsync(s => s.Index(x => x.Email, Folded));
        var contacts = store.In("t");
        Task<List<string>> AnnasAsync() => contacts.Query().Where(x => Text.Fold(x.Email!) == "anna@example.com").IdsAsync();

        await contacts.ModifyAsync("a", c => c with { Email = "ANNA@example.com" });
        Check.Sequence(["a", "c", "g"], await AnnasAsync(), "Another spelling of the same value: found once, as before.");
        Check.Equal("ANNA@example.com", (await contacts.GetAsync("a"))!.Value.Email, "The record has the new spelling.");

        await store.UpsertAsync(new Contact("t", "c") { Email = "carl@example.com" });
        await contacts.DeleteAsync("g");
        await store.AddAsync(new Contact("t", "i") { Email = "Anna@EXAMPLE.com" });
        var work = contacts.BeginUnitOfWork();
        work.Add(new Contact("t", "j") { Email = "\tanna@example.com" });
        work.Upsert(new Contact("t", "b") { Email = "ANNA@EXAMPLE.COM" });
        await work.CommitAsync();

        Check.Sequence(["a", "b", "i", "j"], await AnnasAsync(), "After a replace to another value, a delete, an add and a unit of work.");
        Check.Sequence(["c"], await contacts.Query().Where(x => Text.Fold(x.Email!) == "carl@example.com").IdsAsync(), "The replaced record under its new value.");
        Check.Equal(2 * 10, (await RawRowsAsync()).Count, "One index row per record, none left over.");
    }

    // I-30, Q-34

    [StorageFact]
    [Trait("Rule", "I-30")]
    [Trait("Rule", "Q-34")]
    public async Task OrderBy_through_the_function_orders_by_the_normalized_texts_ordinally_with_ties_in_key_order_and_null_last()
    {
        var contacts = (await FillAsync(s => s.Index(x => x.Name, Folded))).In("t");

        var ordered = contacts.Query().OrderBy(x => Text.Fold(x.Name!));

        // "anna" (a, c, g in key order) < "anton" < "bob" < "zoe" < "ärmel" (ordinal: 'ä' is behind 'z'), null last.
        Check.Sequence(["a", "c", "g", "e", "b", "d", "h", "f"], await ordered.IdsAsync(), "Order of the normalized names.");
        Check.Equal(new QueryPlan(AccessPath.Index, "Name", false), ordered.Explain(), "Plan.");
        Check.Sequence(
            InT.OrderBy(c => c.Name is null).ThenBy(c => Fold(c.Name), StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => c.Id),
            await ordered.IdsAsync(), "The same order computed in memory.");
        Check.Throws<NotSupportedException>(() => contacts.Query().OrderBy(x => x.Name), "The index does not order by the texts as written.");
        Check.Throws<NotSupportedException>(() => contacts.Query().OrderBy(x => Text.Lower(x.Name!)), "Another function is another order.");
        Check.Throws<NotSupportedException>(() => contacts.Query().OrderByDescending(x => Text.Fold(x.Name!)), "The index is ascending.");
    }

    [StorageFact]
    [Trait("Rule", "I-30")]
    [Trait("Rule", "Q-34")]
    public async Task A_descending_normalizing_index_with_descending_keys_reverses_values_and_ties()
    {
        var contacts = (await FillAsync(s => s
            .Index(x => x.Name, new IndexOptions { Normalize = Text.Fold, Descending = true, KeysDescending = true })
            .Index(x => x.Name, new IndexOptions { Name = "AsWritten" }))).In("t");

        Check.Sequence(["h", "d", "b", "e", "g", "c", "a", "f"], await contacts.Query().OrderByDescending(x => Text.Fold(x.Name!)).IdsAsync(), "Values descending, ties in descending key order, null last.");
        Check.Sequence(
            InT.OrderBy(c => c.Name is null).ThenBy(c => c.Name, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => c.Id),
            await contacts.Query().OrderBy(x => x.Name).IdsAsync(), "The index without a function orders by the texts as written.");
        Check.Equal(new QueryPlan(AccessPath.Index, "AsWritten", false), contacts.Query().OrderBy(x => x.Name).Explain(), "OrderBy the property takes the index without a function.");
    }

    // Q-32

    [StorageFact]
    [Trait("Rule", "Q-32")]
    public async Task Every_form_of_condition_on_the_normalized_value_returns_what_Csharp_returns()
    {
        var contacts = (await FillAsync(s => s.Index(x => x.Name, Folded))).In("t");
        string[] wanted = ["anna", "zoe", "nobody"];
        var none = Array.Empty<string>();
        var cases = new (string What, System.Linq.Expressions.Expression<Func<Contact, bool>> Condition, Func<Contact, bool> Expected, bool UsesIndex)[]
        {
            ("==", x => Text.Fold(x.Name!) == "anna", c => Fold(c.Name) == "anna", true),
            ("value first", x => "anna" == Text.Fold(x.Name!), c => Fold(c.Name) == "anna", true),
            ("!=", x => Text.Fold(x.Name!) != "anna", c => Fold(c.Name) != "anna", false),
            ("not ==", x => !(Text.Fold(x.Name!) == "anna"), c => Fold(c.Name) != "anna", false),
            ("StartsWith", x => Text.Fold(x.Name!)!.StartsWith("an"), c => Fold(c.Name)?.StartsWith("an", StringComparison.Ordinal) == true, true),
            ("StartsWith ordinal", x => Text.Fold(x.Name!)!.StartsWith("AN", StringComparison.Ordinal), _ => false, true),
            ("not StartsWith", x => !Text.Fold(x.Name!)!.StartsWith("an"), c => Fold(c.Name)?.StartsWith("an", StringComparison.Ordinal) != true, false),
            ("Contains", x => wanted.Contains(Text.Fold(x.Name!)), c => wanted.Contains(Fold(c.Name)), true),
            ("Contains of nothing", x => none.Contains(Text.Fold(x.Name!)), _ => false, false),
            ("CompareOrdinal >=", x => string.CompareOrdinal(Text.Fold(x.Name!), "b") >= 0, c => string.CompareOrdinal(Fold(c.Name), "b") >= 0, true),
            ("Compare <", x => string.Compare(Text.Fold(x.Name!), "b", StringComparison.Ordinal) < 0, c => string.CompareOrdinal(Fold(c.Name), "b") < 0, true),
            ("CompareTo within", x => Text.Fold(x.Name!)!.CompareTo("anna") > 0 && string.CompareOrdinal(Text.Fold(x.Name!), "c") < 0,
                c => c.Name is not null && string.CompareOrdinal(Fold(c.Name), "anna") > 0 && string.CompareOrdinal(Fold(c.Name), "c") < 0, true),
            ("or", x => Text.Fold(x.Name!) == "bob" || Text.Fold(x.Name!) == "zoe", c => Fold(c.Name) is "bob" or "zoe", false),
            ("and another property", x => Text.Fold(x.Name!) == "anna" && x.Rank == 2, c => Fold(c.Name) == "anna" && c.Rank == 2, true),
            ("and the text as written", x => Text.Fold(x.Name!) == "anna" && x.Name == "ANNA", c => c.Name == "ANNA", true),
        };

        foreach (var (what, condition, expected, usesIndex) in cases)
        {
            var query = contacts.Query().Where(condition);
            Check.Sequence(InT.Where(expected).Select(c => c.Id), (await query.IdsAsync()).Order(StringComparer.Ordinal), $"Matches of '{what}'.");
            Check.Equal(InT.Count(expected), await query.CountAsync(), $"Count of '{what}'.");
            if (what != "Contains of nothing")
                Check.Equal(new QueryPlan(usesIndex ? AccessPath.Index : AccessPath.PartitionScan, usesIndex ? "Name" : null, false), query.Explain(), $"Plan of '{what}'.");
        }
    }

    [StorageFact]
    [Trait("Rule", "Q-32")]
    public async Task The_library_normalizes_only_the_stored_side_so_the_caller_normalizes_the_value()
    {
        var contacts = (await FillAsync(s => s.Index(x => x.Name, Folded))).In("t");

        Check.Sequence([], await contacts.Query().Where(x => Text.Fold(x.Name!) == "ANNA").IdsAsync(), "No normalized name is \"ANNA\": the value is compared as written.");
        Check.Sequence(["a", "c", "g"], await contacts.Query().Where(x => Text.Fold(x.Name!) == Text.Fold("ANNA")).IdsAsync(), "The caller applies the function to its value.");
        var captured = " Zoe";
        var query = contacts.Query().Where(x => Text.Fold(x.Name!) == Text.Fold(captured));
        Check.Sequence(["d"], await query.IdsAsync(), "A captured value.");
        captured = "BOB";
        Check.Sequence(["b"], await query.IdsAsync(), "Captured values are evaluated when the query runs (Q-14).");
    }

    [StorageFact]
    [Trait("Rule", "Q-32")]
    public async Task The_function_can_be_a_delegate_in_a_field_or_a_method_of_an_object()
    {
        var folding = new Folding("-");
        var store = await FillAsync(
            s => s.Index(x => x.Name, new IndexOptions { Normalize = Text.Upper }).Index(x => x.City, new IndexOptions { Normalize = folding.Fold }),
            [new("t", "1") { Name = "kim", City = "Bad-Ems" }, new("t", "2") { Name = "KIM", City = "bad ems" }, new("t", "3") { Name = "Kai", City = "BADEMS" }]);
        var contacts = store.In("t");

        var byName = contacts.Query().Where(x => Text.Upper(x.Name!) == "KIM");
        var byCity = contacts.Query().Where(x => folding.Fold(x.City!) == "badems");

        Check.Sequence(["1", "2"], await byName.IdsAsync(), "A delegate kept in a static field.");
        Check.Equal(new QueryPlan(AccessPath.Index, "Name", false), byName.Explain(), "Plan with the delegate.");
        Check.Sequence(["1", "3"], await byCity.IdsAsync(), "A method of an object.");
        Check.Equal(new QueryPlan(AccessPath.Index, "City", false), byCity.Explain(), "Plan with the method of the object.");
        Check.Sequence(["3", "1", "2"], await contacts.Query().OrderBy(x => Text.Upper(x.Name!)).IdsAsync(), "Order through the delegate: \"KAI\" before \"KIM\", ties in key order.");

        var other = new Folding("-");
        var foreign = contacts.Query().Where(x => other.Fold(x.City!) == "badems");
        Check.Equal(true, foreign.Explain().RequiresClientEvaluation, "The same method of another object is not the function of the index (Q-3).");
        await Check.ThrowsAsync<NotSupportedException>(() => foreign.ToListAsync(), "Without AllowClientEvaluation.");
        Check.Sequence(["1", "3"], await foreign.AllowClientEvaluation().IdsAsync(), "With it, as for any other method.");
    }

    [StorageFact]
    [Trait("Rule", "Q-32")]
    [Trait("Rule", "Q-3")]
    public async Task A_function_that_no_index_of_the_property_has_is_a_method_like_any_other()
    {
        var contacts = (await FillAsync(s => s.Index(x => x.Name, Folded).UniqueIndex(x => x.Email, normalize: Text.Lower), [new("t", "1") { Name = "Anna", Email = "a@b.c", City = "Ulm" }])).In("t");

        await Check.ThrowsAsync<NotSupportedException>(() => contacts.Query().Where(x => Text.Lower(x.Name!) == "anna").ToListAsync(), "Lower is not the function of the index on Name.");
        await Check.ThrowsAsync<NotSupportedException>(() => contacts.Query().Where(x => Text.Fold(x.City!) == "ulm").ToListAsync(), "City has no index with Fold.");
        await Check.ThrowsAsync<NotSupportedException>(() => contacts.Query().Where(x => Text.Lower(x.Email!) == "a@b.c").ToListAsync(), "The function of a unique index is for FindByUniqueAsync (Q-7).");
        await Check.ThrowsAsync<NotSupportedException>(() => contacts.Query().Where(x => Text.Fold(x.Name!)!.Contains("nn")).ToListAsync(), "string.Contains stays unsupported (Q-3).");
    }

    // Q-33

    [StorageFact]
    [Trait("Rule", "Q-33")]
    public async Task A_condition_on_the_text_as_written_does_not_use_the_normalizing_index_and_keeps_its_exact_meaning()
    {
        var contacts = (await FillAsync(s => s.Index(x => x.Name, Folded))).In("t");

        var exact = contacts.Query().Where(x => x.Name == "anna");
        var prefix = contacts.Query().Where(x => x.Name!.StartsWith("A"));

        Check.Sequence(["a"], await exact.IdsAsync(), "Equality is ordinal on the text as written (Q-2).");
        Check.Equal(new QueryPlan(AccessPath.PartitionScan, null, false), exact.Explain(), "The index holds other texts, so it is not used.");
        Check.Sequence(["c"], await prefix.IdsAsync(), "StartsWith is ordinal on the text as written.");
        Check.Equal(AccessPath.PartitionScan, prefix.Explain().Path, "Plan of the prefix.");
    }

    [StorageFact]
    [Trait("Rule", "Q-33")]
    public async Task With_an_index_of_each_kind_every_condition_takes_its_own()
    {
        var contacts = (await FillAsync(s => s
            .Index(x => x.Name, new IndexOptions { Name = "AsWritten" })
            .Index(x => x.Name, new IndexOptions { Name = "Folded", Normalize = Text.Fold })
            .Index(x => x.Name, new IndexOptions { Name = "Shouted", Normalize = Text.Upper }))).In("t");

        Check.Equal("AsWritten", contacts.Query().Where(x => x.Name == "anna").Explain().IndexName, "The text as written.");
        Check.Equal("Folded", contacts.Query().Where(x => Text.Fold(x.Name!) == "anna").Explain().IndexName, "Through Fold.");
        Check.Equal("Shouted", contacts.Query().Where(x => Text.Upper(x.Name!) == "ANNA").Explain().IndexName, "Through Upper.");
        Check.Sequence(["a", "c"], await contacts.Query().Where(x => Text.Upper(x.Name!) == "ANNA").IdsAsync(), "Upper does not trim, so \" Anna \" is another value.");
        Check.Sequence(["c"], await contacts.Query().Where(x => Text.Upper(x.Name!) == "ANNA" && Text.Fold(x.Name!) == "anna" && x.Name == "ANNA").IdsAsync(), "All three together.");
    }

    // Composite

    [StorageFact]
    [Trait("Rule", "I-29")]
    [Trait("Rule", "Q-33")]
    [Trait("Rule", "I-19")]
    public async Task An_index_over_several_properties_normalizes_its_texts_and_leaves_the_other_types()
    {
        var contacts = (await FillAsync(s => s
            .Index(x => new { x.City, x.Name }, Folded)
            .Index(x => new { x.Rank, x.Name }, new IndexOptions { Normalize = Text.Fold, Name = "ByRank" }))).In("t");

        var inCity = contacts.Query().Where(x => Text.Fold(x.City!) == "ulm" && Text.Fold(x.Name!)!.StartsWith("an"));
        var ofRank = contacts.Query().Where(x => x.Rank == 2 && Text.Fold(x.Name!) == "anna");

        Check.Sequence(["a", "c"], await inCity.IdsAsync(), "Equality on the first and a prefix on the second normalized text.");
        Check.Equal(new QueryPlan(AccessPath.Index, "City_Name", false), inCity.Explain(), "Plan of two normalized texts.");
        Check.Sequence(["a", "c"], await ofRank.IdsAsync(), "A number as it is, then a normalized text.");
        Check.Equal(new QueryPlan(AccessPath.Index, "ByRank", false), ofRank.Explain(), "Plan of a number and a normalized text.");
        Check.Sequence(
            InT.OrderBy(c => c.City is null).ThenBy(c => Fold(c.City), StringComparer.Ordinal).ThenBy(c => c.Name is null).ThenBy(c => Fold(c.Name), StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => c.Id),
            await contacts.Query().OrderBy(x => new { City = Text.Fold(x.City!), Name = Text.Fold(x.Name!) }).IdsAsync(), "Ordered by both normalized texts.");
        Check.Sequence(
            InT.OrderBy(c => c.Rank is null).ThenBy(c => c.Rank).ThenBy(c => c.Name is null).ThenBy(c => Fold(c.Name), StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => c.Id),
            await contacts.Query().OrderBy(x => new { x.Rank, Name = Text.Fold(x.Name!) }).IdsAsync(), "Ordered by the number, then the normalized text.");
        Check.Equal(AccessPath.PartitionScan, contacts.Query().Where(x => x.City == "ulm").Explain().Path, "The text as written does not use the index over normalized texts.");
        Check.Throws<NotSupportedException>(() => contacts.Query().OrderBy(x => new { x.City, x.Name }), "Nor does an ordering by the texts as written.");
    }

    // Global

    [StorageFact]
    [Trait("Rule", "I-29")]
    [Trait("Rule", "Q-33")]
    [Trait("Rule", "Q-20")]
    public async Task A_normalizing_index_across_partitions_serves_QueryAllPartitions_without_a_scan()
    {
        var store = await FillAsync(s => s.Index(x => x.Email, new IndexOptions { Scope = IndexScope.Global, Normalize = Text.Fold }));

        var query = store.QueryAllPartitions().Where(x => Text.Fold(x.Email!) == Text.Fold("Anna@example.com"));

        Check.Sequence(["t/a", "t/c", "t/g", "u/z"], await query.PathsAsync(), "All spellings in all partitions, by partition, then key; no AllowScan needed.");
        Check.Equal(new QueryPlan(AccessPath.Index, "Email", false), query.Explain(), "Plan.");
        Check.Sequence(
            Sample.OrderBy(c => c.Email is null).ThenBy(c => Fold(c.Email), StringComparer.Ordinal).ThenBy(c => c.Tenant, StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => $"{c.Tenant}/{c.Id}"),
            await store.QueryAllPartitions().AllowScan().OrderBy(x => Text.Fold(x.Email!)).PathsAsync(), "Ordered by the normalized value, then partition, then key.");
        await Check.ThrowsAsync<ScanNotAllowedException>(() => store.QueryAllPartitions().Where(x => x.Email == "anna@example.com").ToListAsync(), "The text as written does not use the index: a scan (Q-6).");
        Check.Sequence(["a", "c", "g"], await store.In("t").Query().Where(x => Text.Fold(x.Email!) == "anna@example.com").IdsAsync(), "Within a partition the condition holds too, evaluated on the records (Q-20).");

        await store.In("t").DeleteAsync("c");
        await store.In("u").ModifyAsync("z", c => c with { Email = "zed@example.com" });
        Check.Sequence(["t/a", "t/g"], await query.PathsAsync(), "After a delete and a change.");
    }

    // Q-35

    [StorageFact]
    [Trait("Rule", "Q-35")]
    [Trait("Rule", "Q-9")]
    public async Task Cursors_are_positions_in_the_order_of_the_normalized_values()
    {
        var store = await FillAsync(s => s.Index(x => x.Name, Folded));
        var contacts = store.In("t");
        var query = contacts.Query().OrderBy(x => Text.Fold(x.Name!));

        var first = await query.PageAsync(2);
        Check.Sequence(["a", "c"], first.Items.Select(c => c.Value.Id), "First page.");

        // Another spelling of the same normalized value keeps its place; a new record behind the cursor is found.
        await contacts.ModifyAsync("a", c => c with { Name = "ANNA" });
        await contacts.ModifyAsync("g", c => c with { Name = "aNNa" });
        await store.AddAsync(new Contact("t", "k") { Name = "Anne" });
        var rest = new List<string>();
        for (var cursor = first.Cursor; cursor is not null;)
        {
            var page = await query.PageAsync(2, cursor);
            rest.AddRange(page.Items.Select(c => c.Value.Id));
            cursor = page.Cursor;
        }

        Check.Sequence(["g", "k", "e", "b", "d", "h", "f"], rest, "The following pages: every record once, in the order of the normalized names.");
        await Check.ThrowsAsync<ArgumentException>(() => contacts.Query().Where(x => x.Name == "anna").PageAsync(2, first.Cursor), "A cursor belongs to its query (Q-10).");
        var filtered = contacts.Query().Where(x => Text.Fold(x.Name!)!.StartsWith("an"));
        var page1 = await filtered.PageAsync(3);
        await Check.ThrowsAsync<ArgumentException>(() => contacts.Query().Where(x => x.Name!.StartsWith("an")).PageAsync(3, page1.Cursor), "A condition on the normalized value is another condition than one on the text.");
        Check.Sequence(["a", "c", "e", "g", "k"], page1.Items.Concat((await filtered.PageAsync(3, page1.Cursor)).Items).Select(c => c.Value.Id).Order(StringComparer.Ordinal), "Both pages of the prefix.");
    }

    [StorageFact]
    [Trait("Rule", "Q-35")]
    public async Task Pages_by_number_projections_budgets_and_deleting_work_through_the_normalizing_index()
    {
        var store = await FillAsync(s => s.Index(x => x.City, Folded));
        var contacts = store.In("t");
        var inUlm = contacts.Query().Where(x => Text.Fold(x.City!) == "ulm");

        var numbered = await inUlm.PageAtAsync(2, 2);
        Check.Equal(4, numbered.TotalCount, "Total of the matches (Q-17).");
        Check.Sequence(["c", "h"], numbered.Items.Select(c => c.Value.Id), "Second page of two.");
        Check.Sequence(["Ulm", "ulm", "ULM", "ulm"], (await inUlm.Select(x => new { x.City }).ToListAsync()).Select(c => c.Value.City), "Select returns the texts as written (Q-26).");
        var budgeted = await inUlm.MaxScanned(3).PageAsync(10);
        Check.Sequence(["a", "b", "c"], budgeted.Items.Select(c => c.Value.Id), "Three candidates within the budget (Q-30).");
        Assert.True(budgeted.ScanBudgetEnded && budgeted.Cursor is not null, "The budget ended with a cursor.");

        Check.Equal(4, (await inUlm.DeleteAllAsync()).Deleted, "DeleteAllAsync deletes the matches (Q-23).");
        Check.Sequence(["d", "e", "f", "g"], await contacts.Query().IdsAsync(), "The others stay.");
        Check.Equal(4 * 2 + 2, (await RawRowsAsync()).Count, "Their index rows went with them.");
    }

    // I-31

    [StorageFact]
    [Trait("Rule", "I-31")]
    public async Task An_exception_of_the_function_passes_through_and_nothing_is_written()
    {
        var store = await FillAsync(s => s.Index(x => x.Name, new IndexOptions { Normalize = Text.FoldOrThrow }), [new("t", "1") { Name = "Kim" }]);
        var contacts = store.In("t");
        var rows = (await RawRowsAsync()).Count;

        await Check.ThrowsAsync<FormatException>(() => store.AddAsync(new Contact("t", "2") { Name = "boom" }), "AddAsync.");
        await Check.ThrowsAsync<FormatException>(() => store.UpsertAsync(new Contact("t", "1") { Name = "boom" }), "UpsertAsync.");
        await Check.ThrowsAsync<FormatException>(() => contacts.ModifyAsync("1", c => c with { Name = "boom" }), "ModifyAsync.");
        await Check.ThrowsAsync<FormatException>(() => contacts.BeginUnitOfWork().Add(new Contact("t", "3") { Name = "boom" }).CommitAsync(), "In a unit of work.");

        Check.Equal(rows, (await RawRowsAsync()).Count, "No row was written.");
        Check.Equal("Kim", (await contacts.GetAsync("1"))!.Value.Name, "The record is unchanged.");
        Check.Sequence(["1"], await contacts.Query().Where(x => Text.FoldOrThrow(x.Name!) == "kim").IdsAsync(), "And still found.");
    }

    [StorageFact]
    [Trait("Rule", "I-31")]
    [Trait("Rule", "I-3")]
    public async Task Long_texts_are_indexed_by_their_normalized_value_too()
    {
        var longName = new string('X', 300);
        var contacts = (await FillAsync(
            s => s.Index(x => x.Name, Folded),
            [new("t", "1") { Name = longName + "A" }, new("t", "2") { Name = longName.ToLowerInvariant() + "a" }, new("t", "3") { Name = longName + "B" }])).In("t");

        Check.Sequence(["1", "2"], await contacts.Query().Where(x => Text.Fold(x.Name!) == Text.Fold(longName + "a")).IdsAsync(), "Texts longer than the index row holds: results are those of the full normalized values (I-20).");
        Check.Sequence(["1", "2", "3"], await contacts.Query().OrderBy(x => Text.Fold(x.Name!)).IdsAsync(), "And so is the order.");
    }

    // I-32

    [StorageFact]
    [Trait("Rule", "I-32")]
    [Trait("Rule", "G-10")]
    public async Task ReindexAsync_brings_an_index_to_a_function_that_was_added_or_changed()
    {
        static void AsWritten(StoreBuilder<Contact> s) => Contact.Plain(s).Index(x => x.Name).Index(x => x.Email, new IndexOptions { Scope = IndexScope.Global });
        static void WithFold(StoreBuilder<Contact> s) => Contact.Plain(s).Index(x => x.Name, Folded).Index(x => x.Email, new IndexOptions { Scope = IndexScope.Global, Normalize = Text.Fold });
        static void WithUpper(StoreBuilder<Contact> s) => Contact.Plain(s).Index(x => x.Name, new IndexOptions { Normalize = Text.Upper }).Index(x => x.Email, new IndexOptions { Scope = IndexScope.Global, Normalize = Text.Upper });

        var before = Host<Contact>(AsWritten).Store<Contact>();
        foreach (var contact in Sample)
            await before.AddAsync(contact);
        var rows = (await RawRowsAsync()).Count;

        // Added: the rows of before hold the texts as written.
        var folded = Host<Contact>(WithFold).Store<Contact>();
        Check.Sequence(["a"], await folded.In("t").Query().Where(x => Text.Fold(x.Name!) == "anna").IdsAsync(), "Before ReindexAsync the index finds only what happens to be written in normalized form (G-10).");
        Time.Advance(TimeSpan.FromHours(1));
        Check.Equal(Sample.Length, await ReindexAsync(WithFold), "ReindexAsync reads every record.");
        Check.Sequence(["a", "c", "g"], await folded.In("t").Query().Where(x => Text.Fold(x.Name!) == "anna").IdsAsync(), "Afterwards it finds all.");
        Check.Sequence(["t/a", "t/c", "t/g", "u/z"], await folded.QueryAllPartitions().Where(x => Text.Fold(x.Email!) == "anna@example.com").PathsAsync(), "Across partitions too.");
        Check.Equal(rows, (await RawRowsAsync()).Count, "The rows of the texts as written are gone: one row per record and index.");

        // Changed: another function.
        var shouted = Host<Contact>(WithUpper).Store<Contact>();
        Time.Advance(TimeSpan.FromHours(1));
        await ReindexAsync(WithUpper);
        Check.Sequence(["a", "c"], await shouted.In("t").Query().Where(x => Text.Upper(x.Name!) == "ANNA").IdsAsync(), "After ReindexAsync with the new function.");
        Check.Sequence(
            InT.OrderBy(c => c.Name is null).ThenBy(c => c.Name?.ToUpperInvariant(), StringComparer.Ordinal).ThenBy(c => c.Id, StringComparer.Ordinal).Select(c => c.Id),
            await shouted.In("t").Query().OrderBy(x => Text.Upper(x.Name!)).IdsAsync(), "The order is that of the new function.");
        Check.Sequence(["t/a", "t/g", "u/z"], await shouted.QueryAllPartitions().Where(x => Text.Upper(x.Email!) == "ANNA@EXAMPLE.COM").PathsAsync(), "Across partitions with the new function, which does not trim.");
        Check.Equal(rows, (await RawRowsAsync()).Count, "No row of the old function is left.");
        var snapshot = (await RawRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}").ToList();
        await ReindexAsync(WithUpper);
        Check.Sequence(snapshot, (await RawRowsAsync()).Select(r => $"{r.PartitionKey}|{r.RowKey}"), "A second run changes nothing (G-5).");
    }

    private async Task<int> ReindexAsync(Action<StoreBuilder<Contact>> declare)
    {
        var count = -1;
        Exception? error = null;
        var host = Host(
            s => s.AddStore(Table, declare).AddSingleton(new MigrationScript().On(FirstMigration.Name, async c => error = await Check.Capture(async () => count = await c.ReindexAsync<Contact>()))).AddMigration<FirstMigration>(),
            o => o.MigrationsTable = Env.NewTable());
        await host.MigrateAsync();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        return count;
    }
}

public sealed class NormalizedIndexTests_Fake() : NormalizedIndexTests(new FakeEnvironment());

public sealed class NormalizedIndexTests_FakeWithShortPages() : NormalizedIndexTests(new FakeEnvironment(FakePaging.ShortAndEmpty));

/// <summary>On Azurite (SENTINEL_STORAGE_AZURITE=true).</summary>
public sealed class NormalizedIndexTests_Azurite() : NormalizedIndexTests(new AzuriteEnvironment());

/// <summary>SPEC Q-33: what a query through a normalizing index reads. Needs the call log of the fake.</summary>
[Trait("Area", "IndexesQueries")]
public sealed class NormalizedIndexEfficiencyTests() : FakeStorageTest
{
    [StorageFact]
    [Trait("Rule", "Q-33")]
    [Trait("Rule", "Q-8")]
    public async Task A_lookup_through_the_normalizing_index_reads_only_the_rows_of_its_value()
    {
        const int Count = 200;
        var host = Host<Contact>(s => Contact.Plain(s).Index(x => x.Email, new IndexOptions { Normalize = Text.Fold }));
        var store = host.Store<Contact>();
        foreach (var chunk in Enumerable.Range(0, Count).Chunk(40))
            await chunk.Aggregate(store.In("t").BeginUnitOfWork(), (work, i) => work.Add(new Contact("t", $"c{i:000}") { Email = i % 100 == 7 ? "Kim@Example.com" : $"p{i}@example.com" })).CommitAsync();
        host.Fake.ClearLog();

        var found = await store.In("t").Query().Where(x => Text.Fold(x.Email!) == Text.Fold("KIM@example.com ")).IdsAsync();

        Check.Sequence(["c007", "c107"], found, "Both spellings.");
        Assert.True(host.Fake.RowsReturned <= 6, $"Two matches need two index rows and two records, but the backend returned {host.Fake.RowsReturned} rows of {Count} records. Calls:\n{host.Fake.Log}");

        host.Fake.ClearLog();
        var page = await store.In("t").Query().Where(x => Text.Fold(x.Email!) == "kim@example.com").PageAtAsync(1, 1);
        Check.Equal(2, page.TotalCount, "Total of the matches.");
        Assert.True(host.Fake.RowsReturned <= 3, $"A match outside the page costs only its index row (Q-17), but the backend returned {host.Fake.RowsReturned} rows. Calls:\n{host.Fake.Log}");
    }
}
