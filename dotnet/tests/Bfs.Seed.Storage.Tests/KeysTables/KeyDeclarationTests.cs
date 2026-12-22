using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests.KeysTables;

/// <summary>SPEC M-16 (declarations of raw keys and confinement) and K-11 (stores that share a table): mistakes are reported by AddStore.</summary>
[Trait("Area", "Declaration")]
public sealed class KeyDeclarationTests
{
    public static TheoryData<string, string> Wrong => new()
    {
        { "format without RawKeys", "RawKeys" },
        { "partition format without RawKeys", "RawKeys" },
        { "raw keys with a kind", "kind" },
        { "raw keys twice", "twice" },
        { "two properties without a format", "format" },
        { "two partition properties without a format", "format" },
        { "format and Key", "twice" },
        { "format and SinglePartition", "twice" },
        { "places for fewer properties", "places" },
        { "places for more properties", "places" },
        { "places out of order", "order" },
        { "place named by text", "order" },
        { "places without text between", "between" },
        { "unclosed place", "closed" },
        { "stray brace", "}" },
        { "slash in the text", "/" },
        { "control character in the text", "control" },
        { "text starting with tilde", "~" },
        { "format for a string", "String" },
        { "N for a number", "Int32" },
        { "width of three digits", "Int32" },
        { "X for a Guid", "Guid" },
        { "standard date format", "DateTime" },
        { "date format that writes a slash", "DateTime" },
        { "format for an enum", "Status" },
        { "null format", "null" },
        { "raw single partition with a slash", "/" },
        { "raw single partition starting with tilde", "~" },
        { "encoded single partition too long", "1024" },
        { "confined without anything to confine to", "ConfineToPartitions" },
        { "confined raw without leading text", "ConfineToPartitions" },
        { "confined twice", "twice" },
        { "prefix without RawKeys", "RawKeys" },
        { "prefix with SinglePartition", "SinglePartition" },
        { "prefix with a slash", "/" },
        { "empty prefix", "empty" },
        { "prefix starting with tilde", "~" },
        { "prefix that no key of the format has", "tenant:" },
    };

    [Theory]
    [MemberData(nameof(Wrong))]
    [Trait("Rule", "M-16")]
    public void Wrong_declarations_of_raw_keys_and_confinement_are_reported_by_AddStore(string what, string named)
    {
        Action<StoreBuilder<Shape>> declare = what switch
        {
            "format without RawKeys" => b => b.Partition(x => x.A).KeyFormat("{0}|{1}", x => x.B, x => x.C),
            "partition format without RawKeys" => b => b.PartitionFormat("{0}|{1}", x => x.A, x => x.B).Key(x => x.C),
            "raw keys with a kind" => b => b.RawKeys().Kind("shape").Partition(x => x.A).Key(x => x.B),
            "raw keys twice" => b => b.RawKeys().RawKeys().Partition(x => x.A).Key(x => x.B),
            "two properties without a format" => b => b.RawKeys().Partition(x => x.A).Key(x => x.B, x => x.C),
            "two partition properties without a format" => b => b.RawKeys().Partition(x => x.A, x => x.B).Key(x => x.C),
            "format and Key" => b => b.RawKeys().Partition(x => x.A).Key(x => x.B).KeyFormat("k|{0}", x => x.B),
            "format and SinglePartition" => b => b.RawKeys().SinglePartition("p").PartitionFormat("p|{0}", x => x.A).Key(x => x.B),
            "places for fewer properties" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0}|{1}|{2}", x => x.B, x => x.C),
            "places for more properties" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0}|", x => x.B, x => x.C),
            "places out of order" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{1}|{0}", x => x.B, x => x.C),
            "place named by text" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{B}", x => x.B),
            "places without text between" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0}{1}", x => x.B, x => x.C),
            "unclosed place" => b => b.RawKeys().Partition(x => x.A).KeyFormat("k|{0", x => x.B),
            "stray brace" => b => b.RawKeys().Partition(x => x.A).KeyFormat("k}{0}", x => x.B),
            "slash in the text" => b => b.RawKeys().Partition(x => x.A).KeyFormat("k/{0}", x => x.B),
            "control character in the text" => b => b.RawKeys().Partition(x => x.A).KeyFormat("k\t{0}", x => x.B),
            "text starting with tilde" => b => b.RawKeys().Partition(x => x.A).KeyFormat("~{0}", x => x.B),
            "format for a string" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0:N}", x => x.B),
            "N for a number" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0:N2}", x => x.Number),
            "width of three digits" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0:D100}", x => x.Number),
            "X for a Guid" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0:X}", x => x.Id),
            "standard date format" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0:d}", x => x.At),
            "date format that writes a slash" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0:yyyy'/'MM}", x => x.At),
            "format for an enum" => b => b.RawKeys().Partition(x => x.A).KeyFormat("{0:D}", x => x.Status),
            "null format" => b => b.RawKeys().Partition(x => x.A).KeyFormat(null!, x => x.B),
            "raw single partition with a slash" => b => b.RawKeys().SinglePartition("a/b").Key(x => x.B),
            "raw single partition starting with tilde" => b => b.RawKeys().SinglePartition("~a").Key(x => x.B),
            "encoded single partition too long" => b => b.SinglePartition(new string('|', 400)).Key(x => x.B),
            "confined without anything to confine to" => b => b.Partition(x => x.A).Key(x => x.B).ConfineToPartitions(),
            "confined raw without leading text" => b => b.RawKeys().PartitionFormat("{0}|x", x => x.A).Key(x => x.B).ConfineToPartitions(),
            "confined twice" => b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions().ConfineToPartitions(),
            "prefix without RawKeys" => b => b.Partition(x => x.A).Key(x => x.B).ConfineToPartitions("tenant-"),
            "prefix with SinglePartition" => b => b.RawKeys().SinglePartition("tenant:1").Key(x => x.B).ConfineToPartitions("tenant:"),
            "prefix with a slash" => b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("a/"),
            "empty prefix" => b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions(""),
            "prefix starting with tilde" => b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("~u"),
            "prefix that no key of the format has" => b => b.RawKeys().PartitionFormat("user:{0}", x => x.A).Key(x => x.B).ConfineToPartitions("tenant:"),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };

        var exception = Check.Throws<StoreConfigurationException>(() => new ServiceCollection().AddStore("shapes", declare), $"AddStore with {what}.");

        Check.Contains(named, exception.Message, "The message says what is wrong.");
        Check.Contains(nameof(Shape), exception.Message, "The message names the type.");
    }

    [Fact]
    [Trait("Rule", "M-16")]
    [Trait("Rule", "K-8")]
    public void Valid_declarations_are_accepted()
    {
        var services = new ServiceCollection();
        services.AddStore<Shape>("a01", b => b.RawKeys().Partition(x => x.A).Key(x => x.B));
        services.AddStore<Other>("a02", b => b.RawKeys().SinglePartition("tenant:global |x").KeyFormat("{{{0}}}|{1:N}|{2:D19}|{3:yyyyMMdd'T'HH}", x => x.B, x => x.Id, x => x.Number, x => x.At));
        services.AddStore<Third>("a03", b => b.RawKeys().Partition(x => x.Id).Key(x => x.Number).ConfineToPartitions("0"));
        services.AddStore<Fourth>("a04", b => b.RawKeys().PartitionFormat("tenant:{0}", x => x.A).Key(x => x.Status).ConfineToPartitions("tenant:a"));
        services.AddStore<Fifth>("a05", b => b.RawKeys().PartitionFormat("tenant:{0}", x => x.A).Key(x => x.Status).ConfineToPartitions("ten"));
        services.AddStore<Sixth>("a06", b => b.SinglePartition(new string('p', 1024)).Key(x => x.B).ConfineToPartitions());
        services.AddStore<Seventh>("a07", b => b.RawKeys().SinglePartition(new string('|', 1024)).Key(x => x.B));
    }

    public static TheoryData<string, bool> Sharing => new()
    {
        { "two unconfined without a kind", false },
        { "unconfined and confined without a kind", false },
        { "the same single partition", false },
        { "different single partitions", true },
        { "single partition inside a prefix", false },
        { "single partition outside a prefix", true },
        { "a prefix inside another", false },
        { "different prefixes", true },
        { "raw and a kind, both unconfined", false },
        { "raw confined and a kind unconfined", false },
        { "raw confined and a kind confined elsewhere", true },
        { "different kinds in the same single partition", true },
        { "the same kind in different single partitions", true },
        { "the same kind in the same single partition", false },
        { "both listed across partitions", false },
        { "global unique indexes of one name", false },
        { "global unique indexes of different names", true },
        { "the same partitions in different tables", true },
        { "table names in different case", false },
    };

    [Theory]
    [MemberData(nameof(Sharing))]
    [Trait("Rule", "K-11")]
    public void Stores_share_a_table_only_if_their_rows_cannot_be_confused(string what, bool allowed)
    {
        (Action<StoreBuilder<Shape>> First, Action<StoreBuilder<Other>> Second, string Table) setup = what switch
        {
            "two unconfined without a kind" => (b => b.RawKeys().Partition(x => x.A).Key(x => x.B), b => b.Partition(x => x.A).Key(x => x.B), "t01"),
            "unconfined and confined without a kind" => (b => b.Partition(x => x.A).Key(x => x.B), b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions(), "t01"),
            "the same single partition" => (b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions(), b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions(), "t01"),
            "different single partitions" => (b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions(), b => b.SinglePartition("P").Key(x => x.B).ConfineToPartitions(), "t01"),
            "single partition inside a prefix" => (b => b.SinglePartition("tenant-1").Key(x => x.B).ConfineToPartitions(), b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("tenant"), "t01"),
            "single partition outside a prefix" => (b => b.SinglePartition("global").Key(x => x.B).ConfineToPartitions(), b => b.RawKeys().PartitionFormat("tenant:{0}", x => x.A).Key(x => x.B).ConfineToPartitions(), "t01"),
            "a prefix inside another" => (b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("tenant:"), b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("tenant:a"), "t01"),
            "different prefixes" => (b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("user:"), b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("tenant:"), "t01"),
            "raw and a kind, both unconfined" => (b => b.RawKeys().Partition(x => x.A).Key(x => x.B), b => b.Kind("other").Partition(x => x.A).Key(x => x.B), "t01"),
            "raw confined and a kind unconfined" => (b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("user:"), b => b.Kind("other").Partition(x => x.A).Key(x => x.B), "t01"),
            "raw confined and a kind confined elsewhere" => (b => b.RawKeys().Partition(x => x.A).Key(x => x.B).ConfineToPartitions("user:"), b => b.Kind("other").SinglePartition("global").Key(x => x.B).ConfineToPartitions(), "t01"),
            "different kinds in the same single partition" => (b => b.Kind("shape").SinglePartition("p").Key(x => x.B).ConfineToPartitions(), b => b.Kind("other").SinglePartition("p").Key(x => x.B).ConfineToPartitions(), "t01"),
            "the same kind in different single partitions" => (b => b.Kind("k").SinglePartition("p").Key(x => x.B).ConfineToPartitions(), b => b.Kind("k").SinglePartition("q").Key(x => x.B).ConfineToPartitions(), "t01"),
            "the same kind in the same single partition" => (b => b.Kind("k").SinglePartition("p").Key(x => x.B).ConfineToPartitions(), b => b.Kind("k").SinglePartition("p").Key(x => x.B).ConfineToPartitions(), "t01"),
            "both listed across partitions" => (b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions().TrackAdded(acrossPartitions: true), b => b.SinglePartition("q").Key(x => x.B).ConfineToPartitions().TrackAdded(acrossPartitions: true), "t01"),
            "global unique indexes of one name" => (b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions().UniqueIndex(x => x.C, IndexScope.Global), b => b.SinglePartition("q").Key(x => x.B).ConfineToPartitions().UniqueIndex(x => x.A, IndexScope.Global, name: "C"), "t01"),
            "global unique indexes of different names" => (b => b.SinglePartition("p").Key(x => x.B).ConfineToPartitions().UniqueIndex(x => x.C, IndexScope.Global).TrackAdded(acrossPartitions: true), b => b.SinglePartition("q").Key(x => x.B).ConfineToPartitions().UniqueIndex(x => x.A, IndexScope.Global).TrackAdded(), "t01"),
            "the same partitions in different tables" => (b => b.Partition(x => x.A).Key(x => x.B), b => b.Partition(x => x.A).Key(x => x.B), "t02"),
            "table names in different case" => (b => b.Partition(x => x.A).Key(x => x.B), b => b.Partition(x => x.A).Key(x => x.B), "T01"),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
        var services = new ServiceCollection().AddStore("t01", setup.First);

        var exception = Record.Exception(() => services.AddStore(setup.Table, setup.Second));

        if (allowed)
        {
            Check.Null(exception, $"AddStore of the second store, {what}.");
        }
        else
        {
            var message = Assert.IsType<StoreConfigurationException>(exception).Message;
            Check.Contains(nameof(Shape), message, "The message names the first type.");
            Check.Contains(nameof(Other), message, "The message names the second type.");
        }
    }

    public sealed record Shape(string A, string B, string C)
    {
        public int Number { get; init; }

        public Guid Id { get; init; }

        public DateTime At { get; init; }

        public Status Status { get; init; }
    }

    public sealed record Other(string A, string B, int Number, Guid Id, DateTime At);

    public sealed record Third(Guid Id, int Number);

    public sealed record Fourth(string A, Status Status);

    public sealed record Fifth(string A, Status Status);

    public sealed record Sixth(string B);

    public sealed record Seventh(string B);
}
