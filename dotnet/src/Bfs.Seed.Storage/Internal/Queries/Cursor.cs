using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// The place in a query after which a page starts. A cursor holds the fingerprint of its query and the sort position of the
/// last record, nothing else, and is always applied within the range of the query (Q-16).
/// </summary>
internal static class Cursor
{
    private const int ChecksumLength = 4;
    private const char Separator = '\n';

    public static string Encode(QueryPlanner plan, Position position)
    {
        byte[] content = [.. plan.Fingerprint(), .. Encoding.UTF8.GetBytes(string.Join(Separator, position.Parts))];
        return Base64Url.EncodeToString([.. SHA256.HashData(content).AsSpan(0, ChecksumLength), .. content]);
    }

    /// <exception cref="ArgumentException">the cursor is damaged or of another query</exception>
    public static Position Decode(QueryPlanner plan, string cursor, int partCount)
    {
        var bytes = new byte[Base64Url.GetMaxDecodedLength(cursor.Length)];
        var fingerprint = plan.Fingerprint();
        if (!Base64Url.IsValid(cursor) || !Base64Url.TryDecodeFromChars(cursor, bytes, out var length) || length <= ChecksumLength + fingerprint.Length)
            throw new ArgumentException("The cursor is malformed.", nameof(cursor));

        var content = bytes.AsSpan(ChecksumLength, length - ChecksumLength);
        if (!SHA256.HashData(content).AsSpan(0, ChecksumLength).SequenceEqual(bytes.AsSpan(0, ChecksumLength)))
            throw new ArgumentException("The cursor is malformed.", nameof(cursor));
        if (!content[..fingerprint.Length].SequenceEqual(fingerprint))
            throw new ArgumentException("The cursor belongs to a query with other conditions, order or partition.", nameof(cursor));

        var parts = Encoding.UTF8.GetString(content[fingerprint.Length..]).Split(Separator);
        // All parts but the value of an index are keys.
        if (parts.Length != partCount || parts.Any(p => p.Length == 0 || p.Any(char.IsControl))
            || parts.Skip(plan.OrderIndex is null ? 0 : 1).Any(p => p.Length > KeyText.MaxLength + 1))
            throw new ArgumentException("The cursor is malformed.", nameof(cursor));
        return new Position(parts);
    }
}

/// <summary>Where a record stands in the order of a query: texts that are compared ordinally one after another.</summary>
internal sealed record Position(params string[] Parts) : IComparable<Position>
{
    public int CompareTo(Position? other)
    {
        for (var i = 0; i < Parts.Length; i++)
        {
            var order = string.CompareOrdinal(Parts[i], other!.Parts[i]);
            if (order != 0)
                return order;
        }

        return 0;
    }
}
