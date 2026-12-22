using System.Globalization;
using System.Text.Json;

namespace Bfs.Seed.Storage.Tests;

public enum Tiny : byte
{
    A = 1,
    B = 2,
    Max = 255,
}

public enum Wide : long
{
    Low = long.MinValue,
    Zero = 0,
    High = long.MaxValue,
}

public enum Unsigned : uint
{
    One = 1,
    Top = uint.MaxValue,
}

public enum Huge : ulong
{
    X = 1,
}

/// <summary>Member names in another order than the values, so that name order and value order differ (K-4).</summary>
public enum Role
{
    Viewer = 1,
    Editor = 2,
    Admin = 3,
    Owner = 4,
}

/// <summary>An amount in cents; ordered by value.</summary>
public readonly record struct Money(long Cents) : IComparable<Money>, IComparable
{
    public int CompareTo(Money other) => Cents.CompareTo(other.Cents);

    public int CompareTo(object? obj) => obj is Money other ? CompareTo(other) : 1;

    public static bool operator <(Money left, Money right) => left.CompareTo(right) < 0;

    public static bool operator >(Money left, Money right) => left.CompareTo(right) > 0;

    public static bool operator <=(Money left, Money right) => left.CompareTo(right) <= 0;

    public static bool operator >=(Money left, Money right) => left.CompareTo(right) >= 0;
}

/// <summary>Money as a long of cents: equality and order are those of the long.</summary>
public sealed class MoneyCodec : IColumnCodec<Money, long>
{
    public ColumnComparisons Comparisons => ColumnComparisons.Order;

    public long Encode(Money value) => value.Cents;

    public Money Decode(long column) => new(column);
}

/// <summary>A label; text with a prefix in the column, so equality is kept but StartsWith on the property is not.</summary>
public sealed record Tag(string Value);

public sealed class TagCodec : IColumnCodec<Tag, string>
{
    public const string Prefix = "T|";

    public ColumnComparisons Comparisons => ColumnComparisons.Equality;

    public string Encode(Tag value) => Prefix + value.Value;

    public Tag Decode(string column) => column.StartsWith(Prefix, StringComparison.Ordinal)
        ? new Tag(column[Prefix.Length..])
        : throw new FormatException($"'{column}' is no tag.");
}

/// <summary>A point stored as "x;y": the text of the column orders and compares in no useful way for the values.</summary>
public sealed record Point(int X, int Y);

public sealed class PointCodec : IColumnCodec<Point, string>
{
    public ColumnComparisons Comparisons => ColumnComparisons.None;

    public string Encode(Point value) => string.Create(CultureInfo.InvariantCulture, $"{value.X};{value.Y}");

    public Point Decode(string column)
    {
        var parts = column.Split(';');
        return new Point(int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture));
    }
}

/// <summary>A year as the first instant of it: a DateTime column, checked as M-7 says.</summary>
public readonly record struct Era(int Year) : IComparable
{
    public int CompareTo(object? obj) => obj is Era other ? Year.CompareTo(other.Year) : 1;

    public static bool operator <(Era left, Era right) => left.Year < right.Year;

    public static bool operator >(Era left, Era right) => left.Year > right.Year;

    public static bool operator <=(Era left, Era right) => left.Year <= right.Year;

    public static bool operator >=(Era left, Era right) => left.Year >= right.Year;
}

public sealed class EraCodec : IColumnCodec<Era, DateTime>
{
    public ColumnComparisons Comparisons => ColumnComparisons.Order;

    public DateTime Encode(Era value) => new(value.Year, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public Era Decode(DateTime column) => new(column.Year);
}

/// <summary>A string reversed: invertible and equality preserving, but not order preserving.</summary>
public sealed class ReversedCodec : IColumnCodec<string, string>
{
    public ColumnComparisons Comparisons => ColumnComparisons.Equality;

    public string Encode(string value) => new([.. value.Reverse()]);

    public string Decode(string column) => new([.. column.Reverse()]);
}

/// <summary>Breaks on purpose: rejects one value, or returns null for it.</summary>
public sealed class FragileCodec(string rejected, bool returnNull = false) : IColumnCodec<string, string>
{
    public ColumnComparisons Comparisons => ColumnComparisons.Equality;

    public string Encode(string value) => value == rejected
        ? returnNull ? null! : throw new ArgumentException($"'{value}' is rejected.", nameof(value))
        : value;

    public string Decode(string column) => column;
}

public sealed record Place(string Street, int Zip);

/// <summary>A record with a property for every encoding of SPEC M-11 to M-14.</summary>
public sealed record Contract(string Tenant, string Id)
{
    public static readonly JsonSerializerOptions PascalCase = new();

    public Role Role { get; init; } = Role.Viewer;

    public Status? State { get; init; }

    public Role? Preferred { get; init; } = Role.Editor;

    public Tiny Small { get; init; } = Tiny.A;

    public Wide Large { get; init; }

    public Unsigned Positive { get; init; } = Unsigned.One;

    public decimal Price { get; init; }

    public decimal? Discount { get; init; }

    public Money Budget { get; init; }

    public Money? Limit { get; init; }

    public Tag? Label { get; init; }

    public Point? Spot { get; init; }

    public Era? Since { get; init; }

    public Place? Home { get; init; }

    public List<Place>? Others { get; init; }

    public string? Email { get; init; }

    public string? Note { get; init; }

    /// <summary>Computed, so not stored (M-1).</summary>
    public Role Computed => Role;

    public static void Declare(StoreBuilder<Contract> store) => store
        .Partition(x => x.Tenant).Key(x => x.Id)
        .Column(x => x.Role, ColumnEncoding.EnumAsInt)
        .Column(x => x.State, ColumnEncoding.EnumAsInt)
        .Column(x => x.Preferred, ColumnEncoding.EnumAsInt)
        .Column(x => x.Small, ColumnEncoding.EnumAsInt)
        .Column(x => x.Large, ColumnEncoding.EnumAsInt)
        .Column(x => x.Positive, ColumnEncoding.EnumAsInt)
        .Column(x => x.Price, ColumnEncoding.DecimalAsDouble)
        .Column(x => x.Discount, ColumnEncoding.DecimalAsDouble)
        .Column(x => x.Budget, new MoneyCodec())
        .Column(x => x.Limit, new MoneyCodec())
        .Column(x => x.Label, new TagCodec())
        .Column(x => x.Spot, new PointCodec())
        .Column(x => x.Since, new EraCodec())
        .Json(x => x.Home, PascalCase);

    /// <summary>The same table as an app version before the encodings: every property as M-2 says.</summary>
    public static void DeclarePlain(StoreBuilder<Contract> store) => store.Partition(x => x.Tenant).Key(x => x.Id);
}

/// <summary>An invitation as two versions of one app store it: by name and text (M-2), and as numbers (M-12).</summary>
public sealed record Invitation(string Tenant, string Token, Role Role, decimal Fee)
{
    public Status? State { get; init; }

    public static void DeclarePlain(StoreBuilder<Invitation> store) => store.Partition(x => x.Tenant).Key(x => x.Token);

    public static void DeclareEncoded(StoreBuilder<Invitation> store) => store
        .Partition(x => x.Tenant).Key(x => x.Token)
        .Column(x => x.Role, ColumnEncoding.EnumAsInt)
        .Column(x => x.State, ColumnEncoding.EnumAsInt)
        .Column(x => x.Fee, ColumnEncoding.DecimalAsDouble);
}
