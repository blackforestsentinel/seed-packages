using System.Collections.Immutable;

namespace Bfs.Seed.Storage.ImplementationTests;

public sealed record User(string Tenant, string Id, string? Email = null, string? Name = null, int? Age = null, long Score = 0)
{
    public string? Bio { get; init; }
    public FileRef? Photo { get; init; }
    public List<FileRef> Documents { get; init; } = [];
}

public sealed record Plain(string Pk, string Id, int Number = 0);

public sealed record Note(string Tenant, string Id, string Text);

public enum Color { Red, Green, Blue }

public sealed record Address(string Street, int Number);

public sealed class Everything
{
    public string Pk { get; set; } = "p";
    public long Id { get; set; }
    public string? Text { get; set; }
    public string Preset { get; set; } = "preset";
    public bool Flag { get; set; }
    public bool? MaybeFlag { get; set; } = true;
    public int Int { get; set; }
    public double Double { get; set; }
    public Guid Guid { get; set; }
    public DateTime DateTime { get; set; } = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public DateTimeOffset Offset { get; set; } = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    public byte[]? Bytes { get; set; }
    public decimal Decimal { get; set; }
    public decimal? MaybeDecimal { get; set; }
    public Color Color { get; set; }
    public DateOnly Date { get; set; }
    public TimeSpan Span { get; set; }
    public Address? Address { get; set; }
    public List<int> Numbers { get; set; } = [];
    public ImmutableArray<string> Tags { get; set; } = [];
    public int Computed => Int * 2;
}

public static class Setup
{
    public static void Users(IServiceCollection services) => services
        .AddStore<User>("users", s => s.Kind("User").Partition(u => u.Tenant).Key(u => u.Id)
            .UniqueIndex(u => u.Email, IndexScope.Global, e => e.Trim().ToLowerInvariant())
            .UniqueIndex(u => u.Name)
            .Index(u => u.Age)
            .Index(u => u.Score, descending: true)
            .TrackAdded(acrossPartitions: true))
        .AddStore<Note>("users", s => s.Kind("Note").Partition(n => n.Tenant).Key(n => n.Id));

    public static void Plain(IServiceCollection services) => services.AddStore<Plain>("plain", s => s.Partition(p => p.Pk).Key(p => p.Id));

    public static void Everything(IServiceCollection services) => services.AddStore<Everything>("every", s => s.Partition(p => p.Pk).Key(p => p.Id));
}
