namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Keys and columns of the rows the library writes next to the records. All their RowKeys start with '~' (K-5), and those
/// of one kind in a partition lie together behind "~(Kind)".
/// </summary>
internal static class LibraryKeys
{
    /// <summary>First key behind all partitions of records.</summary>
    public const string Reserved = "~";

    public const string OwnerRowKey = "_rk";
    public const string OwnerPartitionKey = "_pk";
    public const string ClaimedAt = "_at";
    public const string ClaimToken = "_token";

    /// <summary>Set on a claim that several writes of its record rely on.</summary>
    public const string ClaimIsShared = "_shared";

    /// <summary>RowKey of a claim; it is alone in its partition.</summary>
    public const string ClaimRow = "~";

    private const int MaxNameLength = 80;
    private const int MaxUniqueValueLength = 300;

    public static string RecordPrefix(string? kind) => kind is null ? "" : $"({kind})";

    /// <summary>Index rows of a kind within the partition of its records.</summary>
    public static KeyInterval IndexRows(string? kind) => KeyInterval.Prefix($"~({kind})");

    public static string OrderedIndexPrefix(string? kind, string name) => $"~({kind})i{Name(name)},";

    public static string UniqueRow(string? kind, string name, object value) =>
        $"~({kind})u{Name(name)},{KeyText.Shorten(KeyPart.Encode(value), MaxUniqueValueLength)}";

    public static KeyInterval ClaimPartitions(string? kind) => KeyInterval.Prefix($"~u({kind})");

    public static string ClaimPartition(string? kind, string name, object value) =>
        $"~u({kind}){Name(name)},{KeyText.Shorten(KeyPart.Encode(value), MaxUniqueValueLength)}";

    public static string NewestPartition(string? kind) => $"~n({kind})";

    /// <summary>The partition with the rows of a non-unique index of scope Global (I-25).</summary>
    public static string GlobalIndexPartition(string? kind, string name) => $"~i({kind}){Name(name)}";

    /// <summary>The partitions of all non-unique indexes of scope Global of a kind, declared or not (I-28).</summary>
    public static KeyInterval GlobalIndexPartitions(string? kind) => KeyInterval.Prefix($"~i({kind})");

    private static string Name(string name) => KeyText.Shorten(KeyText.Encode(name), MaxNameLength);
}
