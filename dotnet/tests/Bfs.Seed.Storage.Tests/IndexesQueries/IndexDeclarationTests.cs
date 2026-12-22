using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.IndexesQueries;

/// <summary>SPEC M-17: what AddStore rejects of the indexes over several properties, over elements and across partitions.</summary>
[Trait("Area", "IndexesQueries")]
public sealed class IndexDeclarationTests() : FakeStorageTest
{
    private static readonly IndexOptions Global = new() { Scope = IndexScope.Global };

    private static readonly Dictionary<string, Action<StoreBuilder<Ticket>>> Wrong = new()
    {
        ["an index that names a property twice"] = s => s.Index(x => new { x.Status, Again = x.Status }),
        ["a unique index that names a property twice"] = s => s.UniqueIndex(x => new { x.Status, x.Priority, Again = x.Status }),
        ["an index over an expression among its properties"] = s => s.Index(x => new { x.Status, Length = x.Assignee!.Length }),
        ["an index over a constant among its properties"] = s => s.Index(x => new { x.Status, One = 1 }),
        ["an index over a collection among its properties"] = s => s.Index(x => new { x.Status, x.Tags }),
        ["an index over a tuple instead of an anonymous type"] = s => s.Index(x => Tuple.Create(x.Status, x.Priority)),
        ["two indexes whose default names are the same"] = s => s.Index(x => new { x.Status, x.Priority }).UniqueIndex(x => new { x.Status, x.Priority }),
        ["an index named like the default name of another over several properties"] = s => s.Index(x => new { x.Status, x.Priority }).Index(x => x.Assignee, name: "Status_Priority"),
        ["a global index named like one within the partition"] = s => s.Index(x => x.Status).Index(x => x.Status, Global),
        ["normalize on an index without a string property"] = s => s.UniqueIndex(x => new { x.Priority, x.Due }, normalize: v => v),
        ["Normalize on an index without a string property"] = s => s.Index(x => new { x.Priority, x.Due }, new IndexOptions { Normalize = v => v }),
        ["Normalize on IndexEach"] = s => s.IndexEach(x => x.Tags, new IndexOptions { Normalize = v => v.ToLowerInvariant() }),
        ["options that are null"] = s => s.Index(x => x.Status, (IndexOptions)null!),
        ["an index name starting with $"] = s => s.Index(x => x.Status, new IndexOptions { Name = "$mine" }),
        ["IndexEach on a string"] = s => s.IndexEach(x => x.Status),
        ["IndexEach on a property that is no collection"] = s => s.IndexEach<int>(x => (IEnumerable<int>?)(object?)x.Priority),
        ["IndexEach on an expression"] = s => s.IndexEach(x => x.Tags!.Where(t => t.Length > 1)),
        ["IndexEach that is descending"] = s => s.IndexEach(x => x.Tags, new IndexOptions { Descending = true }),
        ["IndexEach with descending keys"] = s => s.IndexEach(x => x.Tags, new IndexOptions { KeysDescending = true }),
        ["IndexEach twice on one property without names"] = s => s.IndexEach(x => x.Tags).IndexEach(x => x.Tags, Global),
        ["IndexEach on an ignored property"] = s => s.Ignore(x => x.Tags).IndexEach(x => x.Tags),
    };

    private static readonly Dictionary<string, Action<StoreBuilder<Ticket>>> Right = new()
    {
        ["an index over three properties of different types"] = s => s.Index(x => new { x.Due, x.Status, x.Priority }),
        ["the same properties in two orders"] = s => s.Index(x => new { x.Status, x.Priority }).Index(x => new { x.Priority, x.Status }),
        ["an index over one property written as an anonymous type"] = s => s.Index(x => new { x.Status }),
        ["one property in several indexes"] = s => s.Index(x => x.Status).Index(x => new { x.Status, x.Priority }).UniqueIndex(x => new { x.Status, x.Assignee }, name: "U").Index(x => x.Status, Global with { Name = "G" }),
        ["all choices of an index together"] = s => s.Index(x => new { x.Status, x.Due }, new IndexOptions { Name = "Board", Descending = true, KeysDescending = true, Scope = IndexScope.Global }),
        ["IndexEach on a list and on an array, within the partition and global"] = s => s.IndexEach(x => x.Tags).IndexEach(x => x.Sprints, Global with { Name = "SprintsEverywhere" }).IndexEach(x => x.Tags, Global with { Name = "TagsEverywhere" }),
        ["a unique global index over two properties with normalize"] = s => s.UniqueIndex(x => new { x.Assignee, x.Priority }, IndexScope.Global, normalize: v => v.ToUpperInvariant()),
        ["a normalizing index over a text and a number, descending and global"] = s => s.Index(x => new { x.Status, x.Priority }, new IndexOptions { Normalize = v => v.ToLowerInvariant(), Descending = true, KeysDescending = true, Scope = IndexScope.Global }),
        ["a normalizing index next to one without a function and a unique one on the same property"] = s => s.Index(x => x.Status).Index(x => x.Status, new IndexOptions { Name = "Folded", Normalize = v => v.Trim() }).UniqueIndex(x => x.Status, normalize: v => v.Trim(), name: "U"),
        ["global indexes next to TrackAdded across partitions"] = s => s.Index(x => x.Status, Global).TrackAdded(acrossPartitions: true),
    };

    public static TheoryData<string> WrongDeclarations => [.. Wrong.Keys];

    public static TheoryData<string> RightDeclarations => [.. Right.Keys];

    [Theory, MemberData(nameof(WrongDeclarations))]
    [Trait("Rule", "M-17")]
    public void A_wrong_index_declaration_is_reported_by_AddStore(string what) =>
        Check.Throws<StoreConfigurationException>(() => new ServiceCollection().AddSentinelStorage().AddStore<Ticket>("tickets", s => Wrong[what](Ticket.Plain(s))), $"AddStore must reject: {what}.");

    [StorageTheory, MemberData(nameof(RightDeclarations))]
    [Trait("Rule", "M-17")]
    public async Task A_right_index_declaration_stores_and_finds_records(string what)
    {
        var store = Host<Ticket>(s => Right[what](Ticket.Plain(s))).Store<Ticket>();
        var ticket = new Ticket("p", "a") { Status = "open", Priority = 1, Assignee = "kim", Due = new DateOnly(2026, 1, 2), Tags = ["x"], Sprints = [3] };

        var added = await store.AddAsync(ticket);
        var changed = await store.ReplaceAsync(ticket with { Status = "done", Priority = 2, Assignee = "lee", Due = null, Tags = ["y"], Sprints = [] }, added.ETag);

        Check.Equal("done", (await store.In("p").GetAsync("a"))?.Value.Status, $"The record after an add and a replace with: {what}.");
        Check.Equal(true, await store.In("p").DeleteAsync("a", changed.ETag), "DeleteAsync.");
        Check.Equal(0, Storage.Rows(Table).Count, $"All rows are gone with the record, with: {what}.");
    }

    [StorageFact]
    [Trait("Rule", "M-17")]
    public async Task The_message_names_the_store_and_the_problem()
    {
        var twice = Check.Throws<StoreConfigurationException>(() => new ServiceCollection().AddSentinelStorage().AddStore<Ticket>("tickets", s => Ticket.Plain(s).Index(x => new { x.Status, Again = x.Status })), "A property twice.");
        var each = Check.Throws<StoreConfigurationException>(() => new ServiceCollection().AddSentinelStorage().AddStore<Ticket>("tickets", s => Ticket.Plain(s).IndexEach(x => x.Status)), "IndexEach on a string.");

        Check.Contains(nameof(Ticket), twice.Message, "The message names the type.");
        Check.Contains("twice", twice.Message, "The message says what is wrong.");
        Check.Contains("Status", each.Message, "The message names the property.");
        Check.Contains("IndexEach", each.Message, "The message names the declaration.");
        await Task.CompletedTask;
    }

    [StorageFact]
    [Trait("Rule", "Q-18")]
    [Trait("Rule", "Q-5")]
    public async Task Orderings_no_index_serves_are_rejected_at_the_call()
    {
        var store = Host<Ticket>(s => Ticket.Plain(s).Index(x => new { x.Status, x.Priority }).Index(x => x.Due, Global)).Store<Ticket>();
        var query = store.In("p").Query();

        Check.Throws<NotSupportedException>(() => query.OrderBy(x => new { x.Status, x.Due }), "No index has these properties.");
        Check.Throws<NotSupportedException>(() => query.OrderBy(x => new { x.Status, x.Priority, x.Due }), "More properties than the index has.");
        Check.Throws<NotSupportedException>(() => query.OrderBy(x => new { x.Status, Length = x.Assignee!.Length }), "An expression among the properties.");
        Check.Throws<NotSupportedException>(() => query.OrderBy(x => x.Status).OrderBy(x => x.Status), "A second ordering (Q-5).");
        Check.Throws<NotSupportedException>(() => query.OrderBy(x => x.Due), "The index on Due is global and does not order within a partition.");
        Check.Throws<NotSupportedException>(() => store.QueryAllPartitions().OrderBy(x => x.Status), "The index on Status orders within a partition, not across.");
        Check.Equal(0, (await store.QueryAllPartitions().OrderBy(x => x.Due).PageAsync(5)).Items.Count, "The ordering a global index serves is accepted.");
    }
}
