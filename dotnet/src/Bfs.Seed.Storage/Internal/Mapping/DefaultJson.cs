using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Bfs.Seed.Storage.Internal;

internal static class DefaultJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The same for JSON columns: half surrogate pairs are refused (M-7).</summary>
    public static readonly JsonSerializerOptions Columns = StrictJson.For(Options);
}
