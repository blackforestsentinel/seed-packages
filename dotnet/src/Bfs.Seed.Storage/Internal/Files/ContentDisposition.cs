using System.Buffers;
using System.Globalization;
using System.Text;

namespace Bfs.Seed.Storage.Internal;

/// <summary>The Content-Disposition header for downloads (RFC 6266 and 8187).</summary>
internal static class ContentDisposition
{
    private static readonly SearchValues<byte> AttributeCharacters =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!#$&+-.^_`|~"u8);

    public static string Attachment(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return "attachment";

        // Old browsers read filename, all others filename*.
        var simple = new string([.. fileName.Select(c => c is < ' ' or > '~' or '"' or '\\' or '%' or '/' ? '_' : c)]);
        var encoded = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(fileName))
        {
            if (AttributeCharacters.Contains(b))
                encoded.Append((char)b);
            else
                encoded.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }

        return $"attachment; filename=\"{simple}\"; filename*=UTF-8''{encoded}";
    }
}
