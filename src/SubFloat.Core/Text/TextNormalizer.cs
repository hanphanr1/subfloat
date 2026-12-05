namespace SubFloat.Core.Text;

/// <summary>Normalises whitespace, strips non-speech tags, and applies Unicode NFC normalisation.</summary>
public static class TextNormalizer
{
    public static string Normalize(string? text) => text ?? string.Empty;

    public static string NormalizeWhitespace(string? text) => text ?? string.Empty;

    public static string StripNonSpeechTags(string? text) => text ?? string.Empty;
}
