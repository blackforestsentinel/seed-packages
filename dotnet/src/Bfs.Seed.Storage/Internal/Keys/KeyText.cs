using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Encodes strings for keys. <see cref="Encode"/> keeps the ordinal order of any two strings and turns prefixes into
/// prefixes. It writes letters and digits as they are and every other character as an escape that sorts where the
/// character does: the class character ('.', ':', '_' or '{') lies between the runs of verbatim characters.
/// The characters '!' '(' ')' ',' ';' '|' '}' and '~' never appear in the result, so layouts can use them as separators.
/// </summary>
internal static class KeyText
{
    public const int MaxLength = 1024;

    private static readonly SearchValues<char> VerbatimCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_.@");

    public static string Encode(string text)
    {
        var builder = new StringBuilder(text.Length + 16);
        foreach (var c in text)
        {
            if (char.IsAsciiLetterOrDigit(c))
                builder.Append(c);
            else if (c < '0')
                builder.Append('.').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else if (c < 'A')
                builder.Append(':').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else if (c < 'a')
                builder.Append('_').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else
                builder.Append('{').Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    public static string? Decode(ReadOnlySpan<char> encoded)
    {
        var builder = new StringBuilder(encoded.Length);
        for (var i = 0; i < encoded.Length; i++)
        {
            var c = encoded[i];
            if (char.IsAsciiLetterOrDigit(c))
            {
                builder.Append(c);
                continue;
            }

            var digits = c switch { '.' or ':' or '_' => 2, '{' => 4, _ => 0 };
            if (digits == 0 || i + digits >= encoded.Length
                || !ushort.TryParse(encoded.Slice(i + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                return null;
            builder.Append((char)code);
            i += digits;
        }

        return builder.ToString();
    }

    /// <summary>True for strings that K-3 stores unchanged.</summary>
    public static bool IsVerbatim(string text) => text.Length > 0 && !text.AsSpan().ContainsAnyExcept(VerbatimCharacters);

    /// <summary>
    /// The smallest bound for which "verbatim string &gt;= bound" equals "verbatim string &gt;= text", with
    /// <paramref name="strict"/> "&gt; text". The text itself may hold any characters.
    /// </summary>
    public static string VerbatimBound(string text, bool strict)
    {
        var end = text.AsSpan().IndexOfAnyExcept(VerbatimCharacters);
        if (end < 0)
            return strict ? text + KeyInterval.Successor : text;

        var next = '\0';
        for (var c = (char)(text[end] + 1); c <= 'z' && c != 0; c++)
        {
            if (VerbatimCharacters.Contains(c))
            {
                next = c;
                break;
            }
        }

        return next == 0 ? text[..end] + KeyInterval.PrefixEnd : text[..end] + next;
    }

    public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>The encoded text if it is short, otherwise a hash of it. ';' marks hashes, which keeps the two apart.</summary>
    public static string Shorten(string encoded, int maxLength) => encoded.Length <= maxLength ? encoded : ";" + Hash(encoded);
}
