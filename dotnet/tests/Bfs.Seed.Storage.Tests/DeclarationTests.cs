using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC M-9: wrong declarations are reported by AddStore. Needs no storage.</summary>
[Trait("Area", "Mapping")]
public sealed class DeclarationTests
{
    private static readonly Dictionary<string, Action<IServiceCollection>> Wrong = new()
    {
        ["no partition"] = s => s.AddStore<Note>("notes", b => b.Key(x => x.Id)),
        ["no key"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder)),
        ["no key with SinglePartition"] = s => s.AddStore<Note>("notes", b => b.SinglePartition("all")),
        ["key on an ignored property"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Number).Ignore(x => x.Number)),
        ["partition on an ignored property"] = s => s.AddStore<Item>("items", b => b.Ignore(x => x.Group).Partition(x => x.Group).Key(x => x.Id)),
        ["index on an ignored property"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Name).Ignore(x => x.Name)),
        ["unique index on an ignored property"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).UniqueIndex(x => x.Name).Ignore(x => x.Name)),
        ["key of type double"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Weight)),
        ["partition of type decimal"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Price).Key(x => x.Id)),
        ["index of type decimal"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Price)),
        ["index of type double"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Weight)),
        ["unique index of type double"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).UniqueIndex(x => x.Weight)),
        ["index on a list"] = s => s.AddStore<WithList>("items", b => b.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Tags)),
        ["table name too short"] = s => s.AddStore<Note>("ab", Note.Declare),
        ["table name too long"] = s => s.AddStore<Note>(new string('a', 64), Note.Declare),
        ["table name starting with a digit"] = s => s.AddStore<Note>("1notes", Note.Declare),
        ["table name with a dash"] = s => s.AddStore<Note>("my-notes", Note.Declare),
        ["table name with an umlaut"] = s => s.AddStore<Note>("büros", Note.Declare),
        ["empty table name"] = s => s.AddStore<Note>("", Note.Declare),
        ["column PartitionKey"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "PartitionKey")),
        ["column RowKey"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "RowKey")),
        ["column Timestamp"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "Timestamp")),
        ["column ETag"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "ETag")),
        ["a property named ETag"] = s => s.AddStore<WithETag>("notes", b => b.Partition(x => x.Group).Key(x => x.Id)),
        ["column starting with an underscore"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "_text")),
        ["column name with a dash"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "my-text")),
        ["column name with a space"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "my text")),
        ["column name with a dot"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "my.text")),
        ["column name with an umlaut"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "Größe")),
        ["property with an umlaut in its name and no Column: its default column name is not ASCII"] = s => s.AddStore<WithUmlaut>("notes", b => b.Partition(x => x.Group).Key(x => x.Id)),
        ["column name starting with a digit"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "1text")),
        ["empty column name"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "")),
        ["a property with an umlaut in its name and no other column name"] = s => s.AddStore<WithUmlaut>("notes", b => b.Partition(x => x.Group).Key(x => x.Id)),
        ["two properties in one column"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "Count")),
        ["two properties with the same column name"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "Data").Column(x => x.Count, "Data")),
        ["two indexes with one explicit name"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Name, name: "i").Index(x => x.Number, name: "i")),
        ["an index and a unique index on a property without names"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).Index(x => x.Name).UniqueIndex(x => x.Name)),
        ["key expression with a method call"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id.ToLower())),
        ["partition expression with a nested property"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder.Length).Key(x => x.Id)),
        ["index expression that is a constant"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Index(x => "a")),
        ["column expression that is a calculation"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Count + 1, "Data")),
        ["ignore expression with a method call"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Ignore(x => x.Text!.Trim())),
        ["a type registered twice"] = s => s.AddStore<Note>("notes", Note.Declare).AddStore<Note>("other", Note.Declare),
        ["two types without a kind in a table"] = s => s
            .AddStore<Order>("shop", b => b.Partition(x => x.Customer).Key(x => x.Number))
            .AddStore<Invoice>("shop", b => b.Partition(x => x.Customer).Key(x => x.Code)),
        ["two types with the same kind in a table"] = s => s
            .AddStore<Order>("shop", b => b.Kind("doc").Partition(x => x.Customer).Key(x => x.Number))
            .AddStore<Invoice>("shop", b => b.Kind("doc").Partition(x => x.Customer).Key(x => x.Code)),
        ["empty kind"] = s => s.AddStore<Note>("notes", b => b.Kind("").Partition(x => x.Folder).Key(x => x.Id)),
        ["kind with a dash"] = s => s.AddStore<Note>("notes", b => b.Kind("a-b").Partition(x => x.Folder).Key(x => x.Id)),
        ["kind with a space"] = s => s.AddStore<Note>("notes", b => b.Kind("a b").Partition(x => x.Folder).Key(x => x.Id)),
        ["kind with an underscore"] = s => s.AddStore<Note>("notes", b => b.Kind("a_b").Partition(x => x.Folder).Key(x => x.Id)),
        ["kind of 51 characters"] = s => s.AddStore<Note>("notes", b => b.Kind(new string('k', 51)).Partition(x => x.Folder).Key(x => x.Id)),
        ["normalize on a number"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id).UniqueIndex(x => x.Number, normalize: v => v)),
        ["an interface"] = s => s.AddStore<INote>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id)),
        ["an abstract class"] = s => s.AddStore<AbstractNote>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id)),
        ["a constructor parameter without a property"] = s => s.AddStore<Unconstructible>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id)),
    };

    private static readonly Dictionary<string, Action<IServiceCollection>> Right = new()
    {
        ["table names of 3 and 63 characters"] = s => s.AddStore<Note>("abc", Note.Declare).AddStore<Item>("A" + new string('9', 62), Item.Declare),
        ["one type with and one without a kind in a table"] = s => s
            .AddStore<Order>("shop", b => b.Partition(x => x.Customer).Key(x => x.Number))
            .AddStore<Invoice>("shop", b => b.Kind("invoice").Partition(x => x.Customer).Key(x => x.Code)),
        ["the same kind in two tables"] = s => s
            .AddStore<Order>("orders", b => b.Kind("doc").Partition(x => x.Customer).Key(x => x.Number))
            .AddStore<Invoice>("invoices", b => b.Kind("doc").Partition(x => x.Customer).Key(x => x.Code)),
        ["two indexes on one property with different names"] = s => s.AddStore<Item>("items", b => b.Partition(x => x.Group).Key(x => x.Id)
            .Index(x => x.Name).Index(x => x.Name, descending: true, name: "NameDown").UniqueIndex(x => x.Name, name: "UniqueName")),
        ["two properties with swapped columns"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "Count").Column(x => x.Count, "Text")),
        ["an ignored property whose column name is used by another"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Ignore(x => x.Count).Column(x => x.Text, "Count")),
        ["column names of ASCII letters, digits and underscores"] = s => s.AddStore<Note>("notes", b => b.Partition(x => x.Folder).Key(x => x.Id).Column(x => x.Text, "my_Text2").Column(x => x.Count, "c")),
        ["a property with an umlaut in its name and an ASCII column name"] = s => s.AddStore<WithUmlaut>("notes", b => b.Partition(x => x.Group).Key(x => x.Id).Column(x => x.Größe, "Groesse")),
        ["an ignored property with an umlaut in its name"] = s => s.AddStore<WithUmlaut>("notes", b => b.Partition(x => x.Group).Key(x => x.Id).Ignore(x => x.Größe)),
        ["a kind of one digit"] = s => s.AddStore<Note>("notes", b => b.Kind("7").Partition(x => x.Folder).Key(x => x.Id)),
        ["a kind of 50 letters and digits"] = s => s.AddStore<Note>("notes", b => b.Kind(new string('k', 49) + "9").Partition(x => x.Folder).Key(x => x.Id)),
    };

    public interface INote
    {
        string Folder { get; set; }

        string Id { get; set; }
    }

    public static TheoryData<string> WrongDeclarations => [.. Wrong.Keys];

    public static TheoryData<string> RightDeclarations => [.. Right.Keys];

    [Theory, MemberData(nameof(WrongDeclarations))]
    [Trait("Rule", "M-9")]
    public void A_wrong_declaration_is_reported_by_AddStore(string what) =>
        Check.Throws<StoreConfigurationException>(() => Wrong[what](new ServiceCollection().AddSentinelStorage()), $"AddStore must reject: {what}.");

    [Theory, MemberData(nameof(RightDeclarations))]
    [Trait("Rule", "M-9")]
    public void A_correct_declaration_is_accepted(string what)
    {
        var exception = Record.Exception(() => Right[what](new ServiceCollection().AddSentinelStorage()));

        if (exception is NotImplementedException)
        {
            throw exception;
        }

        Check.Null(exception, $"AddStore must accept: {what}.");
    }

    public abstract class AbstractNote
    {
        public string Folder { get; set; } = "";

        public string Id { get; set; } = "";
    }

    public sealed class Unconstructible(string folder, string id, string secret)
    {
        public string Folder { get; } = folder;

        public string Id { get; } = id;

        public int Length() => secret.Length;
    }

    public sealed class WithList
    {
        public string Group { get; set; } = "";

        public string Id { get; set; } = "";

        public List<string> Tags { get; set; } = [];
    }

    public sealed class WithUmlaut
    {
        public string Group { get; set; } = "";

        public string Id { get; set; } = "";

        public int Größe { get; set; }
    }

    public sealed class WithETag
    {
        public string Group { get; set; } = "";

        public string Id { get; set; } = "";

        public string ETag { get; set; } = "";
    }
}
