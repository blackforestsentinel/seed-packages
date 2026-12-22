using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>SPEC M-11: wrong encodings are reported by AddStore, like the declarations of M-9. Needs no storage.</summary>
[Trait("Area", "Mapping")]
public sealed class ColumnEncodingDeclarationTests
{
    private static readonly Dictionary<string, Action<StoreBuilder<Contract>>> Wrong = new()
    {
        ["EnumAsInt on a string"] = b => b.Column(x => x.Note, ColumnEncoding.EnumAsInt),
        ["EnumAsInt on a decimal"] = b => b.Column(x => x.Price, ColumnEncoding.EnumAsInt),
        ["DecimalAsDouble on an enum"] = b => b.Column(x => x.Role, ColumnEncoding.DecimalAsDouble),
        ["DecimalAsDouble on a codec type"] = b => b.Column(x => x.Budget, ColumnEncoding.DecimalAsDouble),
        ["an undefined encoding"] = b => b.Column(x => x.Role, (ColumnEncoding)99),
        ["two encodings for one property"] = b => b.Column(x => x.Role, ColumnEncoding.EnumAsInt).Column(x => x.Role, ColumnEncoding.Default),
        ["an encoding and a codec for one property"] = b => b.Column(x => x.Note, new ReversedCodec()).Json(x => x.Note, Contract.PascalCase),
        ["an encoding on the key"] = b => b.Column(x => x.Id, new ReversedCodec()),
        ["an encoding on the partition"] = b => b.Column(x => x.Tenant, new ReversedCodec()),
        ["an encoding on an ignored property"] = b => b.Column(x => x.Role, ColumnEncoding.EnumAsInt).Ignore(x => x.Role),
        ["an encoding on a computed property"] = b => b.Column(x => x.Computed, ColumnEncoding.EnumAsInt),
        ["an encoding on a nested property"] = b => b.Column(x => x.Home!.Zip, ColumnEncoding.EnumAsInt),
        ["JSON options on a string"] = b => b.Json(x => x.Note, Contract.PascalCase),
        ["JSON options on an enum"] = b => b.Json(x => x.Role, Contract.PascalCase),
        ["JSON options on a decimal"] = b => b.Json(x => x.Price, Contract.PascalCase),
        ["null JSON options"] = b => b.Json(x => x.Home, null!),
        ["a null codec"] = b => b.Column(x => x.Note, (IColumnCodec<string, string>)null!),
        ["a codec for another type"] = b => b.Column(x => x.Note, new MoneyCodec()),
        ["a codec to a column type Table Storage does not have"] = b => b.Column(x => x.Budget, new DecimalMoneyCodec()),
        ["a codec to an enum column"] = b => b.Column(x => x.Budget, new EnumMoneyCodec()),
        ["a codec with undefined comparisons"] = b => b.Column(x => x.Note, new ComparingCodec<string>((ColumnComparisons)7)),
        ["a codec with order on a type without IComparable"] = b => b.Column(x => x.Label, new OrderedTagCodec()),
        ["a codec with order to a bool column"] = b => b.Column(x => x.Note, new BoolCodec(ColumnComparisons.Order)),
        ["a codec with order to a Guid column"] = b => b.Column(x => x.Note, new GuidCodec()),
        ["a codec with equality to a byte[] column"] = b => b.Column(x => x.Note, new BytesCodec(ColumnComparisons.Equality)),
    };

    public static TheoryData<string> WrongNames => [.. Wrong.Keys];

    [Theory, MemberData(nameof(WrongNames))]
    [Trait("Rule", "M-11")]
    public void Wrong_encodings_are_reported_by_AddStore(string what)
    {
        var services = new ServiceCollection();

        var error = Assert.Throws<StoreConfigurationException>(() => services.AddStore<Contract>("contracts", b => Wrong[what](b.Partition(x => x.Tenant).Key(x => x.Id))));

        Check.Contains(nameof(Contract), error.Message, $"{what}: the message names the type.");
    }

    [Fact]
    [Trait("Rule", "M-11")]
    public void Wrong_encodings_on_file_properties_are_reported_by_AddStore()
    {
        var services = new ServiceCollection();

        var json = Assert.Throws<StoreConfigurationException>(() => services.AddStore<WithFile>("files", b => b.Partition(x => x.Group).Key(x => x.Id).Json(x => x.File, Contract.PascalCase)));
        var codec = Assert.Throws<StoreConfigurationException>(() => services.AddStore<WithFile>("files", b => b.Partition(x => x.Group).Key(x => x.Id).Column(x => x.File, new FileCodec())));

        Check.Contains("File", json.Message, "JSON options on a file property (F-7).");
        Check.Contains("File", codec.Message, "A codec on a file property (F-7).");
    }

    [Fact]
    [Trait("Rule", "M-11")]
    public void Every_valid_combination_is_accepted()
    {
        var services = new ServiceCollection();

        services.AddStore<Contract>("contracts", b => Contract.Declare(b
            .Column(x => x.Role, "Rolle")
            .Column(x => x.Note, new BytesCodec(ColumnComparisons.None))
            .Column(x => x.Email, new BoolCodec(ColumnComparisons.Equality))
            .Json(x => x.Others, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Index(x => x.Role)
            .UniqueIndex(x => x.Small)));
        services.AddStore<Invitation>("invitations", b => Invitation.DeclareEncoded(b.Column(x => x.Tenant, "TenantId")));

        Check.Equal(2, services.Count(s => s.ServiceType.IsGenericType && s.ServiceType.GetGenericTypeDefinition() == typeof(IStore<>)), "Both stores are registered.");
    }

    public sealed record WithFile(string Group, string Id, FileRef? File);

    private sealed class DecimalMoneyCodec : IColumnCodec<Money, decimal>
    {
        public ColumnComparisons Comparisons => ColumnComparisons.None;

        public decimal Encode(Money value) => value.Cents;

        public Money Decode(decimal column) => new((long)column);
    }

    private sealed class EnumMoneyCodec : IColumnCodec<Money, Role>
    {
        public ColumnComparisons Comparisons => ColumnComparisons.None;

        public Role Encode(Money value) => (Role)value.Cents;

        public Money Decode(Role column) => new((long)column);
    }

    private sealed class ComparingCodec<T>(ColumnComparisons comparisons) : IColumnCodec<T, T>
        where T : notnull
    {
        public ColumnComparisons Comparisons => comparisons;

        public T Encode(T value) => value;

        public T Decode(T column) => column;
    }

    private sealed class OrderedTagCodec : IColumnCodec<Tag, string>
    {
        public ColumnComparisons Comparisons => ColumnComparisons.Order;

        public string Encode(Tag value) => value.Value;

        public Tag Decode(string column) => new(column);
    }

    private sealed class BoolCodec(ColumnComparisons comparisons) : IColumnCodec<string, bool>
    {
        public ColumnComparisons Comparisons => comparisons;

        public bool Encode(string value) => value == "yes";

        public string Decode(bool column) => column ? "yes" : "no";
    }

    private sealed class GuidCodec : IColumnCodec<string, Guid>
    {
        public ColumnComparisons Comparisons => ColumnComparisons.Order;

        public Guid Encode(string value) => Guid.Parse(value);

        public string Decode(Guid column) => column.ToString();
    }

    private sealed class BytesCodec(ColumnComparisons comparisons) : IColumnCodec<string, byte[]>
    {
        public ColumnComparisons Comparisons => comparisons;

        public byte[] Encode(string value) => System.Text.Encoding.UTF8.GetBytes(value);

        public string Decode(byte[] column) => System.Text.Encoding.UTF8.GetString(column);
    }

    private sealed class FileCodec : IColumnCodec<FileRef, string>
    {
        public ColumnComparisons Comparisons => ColumnComparisons.None;

        public string Encode(FileRef value) => value.Name;

        public FileRef Decode(string column) => throw new FormatException();
    }
}
