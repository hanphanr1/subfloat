using System.Text;
using System.Text.RegularExpressions;

namespace SubFloat.Core.Text;

/// <summary>Normalises whitespace, strips non-speech tags, and applies Unicode NFC normalisation.</summary>
public static partial class TextNormalizer
{
    private static readonly string[] NonSpeechCueTerms =
    {
        "music", "applause", "laughter", "laughing", "laugh", "silence", "noise",
        "blank_audio", "blank audio", "inaudible", "unintelligible", "cough", "coughing",
        "sigh", "sighs", "gasp", "gasps", "cheering", "cheers", "screaming", "groans",
        "crying", "sobbing", "snoring", "yawning", "whistling", "humming", "singing",
        "instrumental", "beeping", "beep", "buzzing", "static", "wind", "rain",
        "thunder", "bell", "ringing", "horn", "siren", "audio", "sound", "sfx",
        "speaking", "foreign", "chuckle", "snicker", "panting", "groan", "murmur",
        "nhac", "vo tay", "cuoi", "im lang", "tieng", "am thanh",
        "音楽", "拍手", "笑", "無音", "雑音", "効果音", "せき", "ため息",
        "음악", "박수", "웃음", "무음", "소음",
        "音乐", "掌声", "笑声", "静音", "噪音",
    };

    [GeneratedRegex(@"<\|[^|<>]{1,64}\|>", RegexOptions.CultureInvariant)]
    private static partial Regex WhisperTokenRegex();

    [GeneratedRegex(@"♪[^♪\r\n]{0,80}♪|♫[^♫\r\n]{0,80}♫|[♪♫♬♩]+", RegexOptions.CultureInvariant)]
    private static partial Regex MusicalNoteRegex();

    [GeneratedRegex(@"\[[^\[\]\r\n]{1,120}\]|【[^【】\r\n]{1,120}】|［[^［］\r\n]{1,120}］", RegexOptions.CultureInvariant)]
    private static partial Regex SquareBracketTagRegex();

    [GeneratedRegex(@"\(([^()\r\n]{1,80})\)|（([^（）\r\n]{1,80})）|\*([^*\r\n]{1,80})\*", RegexOptions.CultureInvariant)]
    private static partial Regex ParenOrAsteriskTagRegex();

    /// <summary>Applies NFC normalisation, strips non-speech tags, and collapses whitespace.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string stripped = StripNonSpeechTags(text);
        return CollapseWhitespace(stripped);
    }

    /// <summary>Applies NFC normalisation and collapses whitespace without stripping non-speech tags.</summary>
    public static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return CollapseWhitespace(TextUnits.NormalizeNfc(text));
    }

    /// <summary>Strips Whisper special tokens, musical symbols, and bracketed/annotated non-speech tags.</summary>
    public static string StripNonSpeechTags(string? text)
    {
        string nfc = TextUnits.NormalizeNfc(text);
        if (nfc.Length == 0)
        {
            return string.Empty;
        }

        string withoutSpecial = WhisperTokenRegex().Replace(nfc, " ");
        string withoutMusic = MusicalNoteRegex().Replace(withoutSpecial, " ");
        string withoutBrackets = SquareBracketTagRegex().Replace(withoutMusic, " ");

        return ParenOrAsteriskTagRegex().Replace(withoutBrackets, match =>
        {
            string inner = match.Groups[1].Success
                ? match.Groups[1].Value
                : match.Groups[2].Success
                    ? match.Groups[2].Value
                    : match.Groups[3].Value;

            return IsNonSpeechAnnotation(inner) ? " " : match.Value;
        });
    }

    private static bool IsNonSpeechAnnotation(string inner)
    {
        string folded = TextUnits.FoldDiacritics(CollapseWhitespace(inner));
        if (folded.Length == 0)
        {
            return true;
        }

        for (int i = 0; i < NonSpeechCueTerms.Length; i++)
        {
            if (folded.Contains(NonSpeechCueTerms[i], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string CollapseWhitespace(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        bool pendingSpace = false;
        bool hasContent = false;

        foreach (Rune rune in text.EnumerateRunes())
        {
            if (IsWhitespaceOrZeroWidth(rune))
            {
                if (hasContent)
                {
                    pendingSpace = true;
                }

                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(rune.ToString());
            hasContent = true;
        }

        return sb.ToString();
    }

    private static bool IsWhitespaceOrZeroWidth(Rune rune)
    {
        return Rune.IsWhiteSpace(rune) || rune.Value is 0x200B or 0xFEFF;
    }
}
