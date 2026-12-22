namespace Bfs.Seed.Storage;

/// <summary>A partition or record key of one or more parts. Part types: string, Guid, int, long, bool, enum, DateTime, DateTimeOffset, DateOnly.</summary>
public readonly struct Key
{
    private readonly object[]? parts;

    private Key(object[] parts) => this.parts = parts;

    /// <summary>The parts, in order; empty for default(Key).</summary>
    public IReadOnlyList<object> Parts => parts ?? [];

    /// <summary>A key of several parts.</summary>
    public static Key Of(params object[] parts) => new([.. parts]);

    /// <summary>Single-part key.</summary>
    public static implicit operator Key(string value) => new([value]);

    /// <summary>Single-part key.</summary>
    public static implicit operator Key(Guid value) => new([value]);

    /// <summary>Single-part key.</summary>
    public static implicit operator Key(int value) => new([value]);

    /// <summary>Single-part key.</summary>
    public static implicit operator Key(long value) => new([value]);

    /// <inheritdoc />
    public override string ToString() => string.Join(", ", Parts);
}
