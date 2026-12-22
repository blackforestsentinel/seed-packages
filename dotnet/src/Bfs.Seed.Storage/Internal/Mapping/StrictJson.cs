using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Bfs.Seed.Storage.Internal;

/// <summary>
/// Refuses half surrogate pairs in JSON columns (M-7). System.Text.Json would write U+FFFD for them without a word,
/// and the value would come back changed. The writer asks its encoder about every string, char and dictionary key it
/// is given as UTF-16, whichever converter writes it, so the encoder is the one place that sees them all.
/// </summary>
internal static class StrictJson
{
    /// <summary>A copy of the options whose writer throws <see cref="HalfSurrogateException"/>. Everything else is written and read as before.</summary>
    public static JsonSerializerOptions For(JsonSerializerOptions options) =>
        new(options) { Encoder = new Encoder(options.Encoder ?? JavaScriptEncoder.Default) };

    private static bool IsWellFormed(ReadOnlySpan<char> text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (!char.IsSurrogate(text[i]))
                continue;
            if (!char.IsHighSurrogate(text[i]) || i + 1 == text.Length || !char.IsLowSurrogate(text[i + 1]))
                return false;
            i++;
        }

        return true;
    }

    /// <summary>A text to write holds a surrogate without its other half.</summary>
    public sealed class HalfSurrogateException() : Exception("The text holds half a surrogate pair.");

    private sealed class Encoder(JavaScriptEncoder inner) : JavaScriptEncoder
    {
        public override int MaxOutputCharactersPerInputCharacter => inner.MaxOutputCharactersPerInputCharacter;

        public override unsafe int FindFirstCharacterToEncode(char* text, int textLength)
        {
            if (!IsWellFormed(new ReadOnlySpan<char>(text, textLength)))
                throw new HalfSurrogateException();
            return inner.FindFirstCharacterToEncode(text, textLength);
        }

        public override OperationStatus Encode(ReadOnlySpan<char> source, Span<char> destination, out int charsConsumed, out int charsWritten, bool isFinalBlock = true) =>
            inner.Encode(source, destination, out charsConsumed, out charsWritten, isFinalBlock);

        public override unsafe bool TryEncodeUnicodeScalar(int unicodeScalar, char* buffer, int bufferLength, out int numberOfCharactersWritten) =>
            inner.TryEncodeUnicodeScalar(unicodeScalar, buffer, bufferLength, out numberOfCharactersWritten);

        public override bool WillEncode(int unicodeScalar) => inner.WillEncode(unicodeScalar);

        public override int FindFirstCharacterToEncodeUtf8(ReadOnlySpan<byte> utf8Text) => inner.FindFirstCharacterToEncodeUtf8(utf8Text);

        public override OperationStatus EncodeUtf8(ReadOnlySpan<byte> utf8Source, Span<byte> utf8Destination, out int bytesConsumed, out int bytesWritten, bool isFinalBlock = true) =>
            inner.EncodeUtf8(utf8Source, utf8Destination, out bytesConsumed, out bytesWritten, isFinalBlock);

        public override string Encode(string value) => inner.Encode(value);

        public override void Encode(TextWriter output, string value, int startIndex, int characterCount) => inner.Encode(output, value, startIndex, characterCount);

        public override void Encode(TextWriter output, char[] value, int startIndex, int characterCount) => inner.Encode(output, value, startIndex, characterCount);
    }
}
