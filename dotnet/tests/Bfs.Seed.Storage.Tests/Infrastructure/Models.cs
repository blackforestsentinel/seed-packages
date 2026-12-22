using Microsoft.Extensions.DependencyInjection;

namespace Bfs.Seed.Storage.Tests;

/// <summary>Order by name (Archived, Closed, Open) and by value (Closed, Open, Archived) differ.</summary>
public enum Status
{
    Closed = 1,
    Open = 2,
    Archived = 3,
}

/// <summary>The plainest record: no index, no kind.</summary>
public sealed record Note(string Folder, string Id, string? Text = null, int Count = 0)
{
    public static void Declare(StoreBuilder<Note> store) => store.Partition(x => x.Folder).Key(x => x.Id);
}

/// <summary>A record with an index of every kind.</summary>
public sealed record Member(string Team, string Id)
{
    public string? City { get; init; }

    public int? Score { get; init; }

    public string? Email { get; init; }

    public string? Badge { get; init; }

    public string? Passport { get; init; }

    public int Visits { get; init; }

    public string? Biography { get; init; }

    public static void Declare(StoreBuilder<Member> store) => DeclareWithoutIndexes(store)
        .Index(x => x.City)
        .Index(x => x.Score, descending: true)
        .UniqueIndex(x => x.Email, normalize: s => s.Trim().ToLowerInvariant())
        .UniqueIndex(x => x.Badge)
        .UniqueIndex(x => x.Passport, IndexScope.Global);

    public static StoreBuilder<Member> DeclareWithoutIndexes(StoreBuilder<Member> store) => store.Partition(x => x.Team).Key(x => x.Id);
}

/// <summary>A record with a property of every type the server can compare, for queries.</summary>
public sealed record Item
{
    public string Group { get; init; } = "";

    public string Id { get; init; } = "";

    public string? Name { get; init; }

    public int Number { get; init; }

    public int? Score { get; init; }

    public long Size { get; init; }

    public double Weight { get; init; }

    public decimal Price { get; init; }

    public bool Active { get; init; }

    public Guid Reference { get; init; }

    public DateTime Created { get; init; } = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public DateTimeOffset Due { get; init; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public DateTimeOffset? Finished { get; init; }

    public DateOnly Day { get; init; } = new(2026, 1, 1);

    public Status Status { get; init; } = Status.Open;

    public Status? Previous { get; init; }

    public static void Declare(StoreBuilder<Item> store) => store.Partition(x => x.Group).Key(x => x.Id);

    public static void DeclareWithIndexes(StoreBuilder<Item> store) => store.Partition(x => x.Group).Key(x => x.Id)
        .Index(x => x.Name)
        .Index(x => x.Number)
        .Index(x => x.Score, descending: true)
        .Index(x => x.Finished)
        .Index(x => x.Status);
}

/// <summary>A record with a key of several parts.</summary>
public sealed record Booking(string Room, DateOnly Day, int Slot, string Guest = "");

/// <summary>Two kinds in one table and partition.</summary>
public sealed record Order(string Customer, string Number, string? Reference = null);

/// <summary>Second kind next to <see cref="Order"/>.</summary>
public sealed record Invoice(string Customer, string Code, string? Reference = null);

public static class Shop
{
    /// <summary>Both kinds in one table, each with a unique and a plain index of the same name.</summary>
    public static IServiceCollection AddShop(this IServiceCollection services, string table) => services
        .AddStore<Order>(table, s => s.Kind("order").Partition(x => x.Customer).Key(x => x.Number).UniqueIndex(x => x.Reference))
        .AddStore<Invoice>(table, s => s.Kind("invoice").Partition(x => x.Customer).Key(x => x.Code).UniqueIndex(x => x.Reference));
}
