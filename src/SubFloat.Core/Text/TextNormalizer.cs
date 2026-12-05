using System.Text;
using System.Text.RegularExpressions;

namespace SubFloat.Core.Text;

/// <summary>Normalises whitespace, strips non-speech tags, and applies Unicode NFC normalisation.</summary>
public static partial class TextNormalizer
{
    private static readonly HashSet<string> ExactNonSpeechTerms = new(StringComparer.Ordinal)
    {
        "blank_audio", "blank audio", "no audio", "no speech", "inaudible", "unintelligible",
        "foreign language", "speaking foreign language", "speaking in foreign language",
        "non-english", "non english", "sound effect", "sound effects", "background noise",
        "background music", "upbeat music", "soft music", "loud music", "music playing",
        "nhạc", "nhac", "vỗ tay", "vo tay", "cười", "im lặng", "im lang",
        "âm thanh", "am thanh", "tiếng cười", "tieng cuoi", "tiếng vỗ tay", "tieng vo tay",
        "tiếng ồn", "tieng on", "tiếng động", "tieng dong", "hiệu ứng âm thanh",
        "音楽", "拍手", "笑", "笑い", "笑い声", "無音", "雑音", "効果音", "せき", "ため息",
        "음악", "박수", "웃음", "무음", "소음",
        "音乐", "掌声", "笑声", "静音", "噪音",
    };

    private static readonly HashSet<string> StrongSingleWordCueTerms = new(StringComparer.Ordinal)
    {
        "music", "applause", "applauding", "laughter", "laughing", "laughs", "laugh",
        "silence", "noise", "blank_audio", "inaudible", "unintelligible",
        "cough", "coughing", "coughs", "sigh", "sighing", "sighs",
        "gasp", "gasping", "gasps", "cheering", "cheers", "screaming", "screams",
        "groaning", "groans", "groan", "crying", "sobbing", "snoring", "yawning",
        "whistling", "humming", "singing", "instrumental", "beeping", "beep",
        "buzzing", "static", "wind", "rain", "thunder", "bell", "ringing",
        "horn", "siren", "sfx", "chuckle", "chuckles", "chuckling", "snicker",
        "snickering", "panting", "murmur", "murmuring",
        "nhạc", "nhac", "cười",
        "音楽", "拍手", "笑", "笑い", "笑い声", "無音", "雑音", "効果音", "せき", "ため息",
        "음악", "박수", "웃음", "무음", "소음",
        "音乐", "掌声", "笑声", "静音", "噪音",
    };

    private static readonly HashSet<string> NonSpeechModifierTerms = new(StringComparer.Ordinal)
    {
        "upbeat", "soft", "loud", "light", "gentle", "background", "faint", "distant",
        "dramatic", "quiet", "slow", "fast", "cheerful", "sad", "happy", "somber",
        "tense", "calm", "heavy", "deep", "brief", "short", "long", "intense",
        "piano", "guitar", "violin", "jazz", "rock", "pop", "classical", "electronic", "ambient",
        "playing", "plays", "continues", "continuing", "fading", "fades", "stops", "ends", "starts", "begins",
        "audio", "sound", "sounds", "effect", "effects",
        "in", "the", "out", "off", "on", "and",
        "audience", "crowd", "group", "all", "people", "man", "woman", "phone", "door", "car", "dog", "baby",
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
        string normalized = TextUnits.ToInvariantLower(TextUnits.StripSurroundingPunctuation(CollapseWhitespace(inner)));
        if (normalized.Length == 0)
        {
            return true;
        }

        if (ExactNonSpeechTerms.Contains(normalized))
        {
            return true;
        }

        string[] rawWords = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (rawWords.Length == 0 || rawWords.Length > 4)
        {
            return false;
        }

        bool hasStrongCue = false;
        for (int i = 0; i < rawWords.Length; i++)
        {
            string word = TextUnits.StripSurroundingPunctuation(rawWords[i]);
            if (word.Length == 0)
            {
                continue;
            }

            if (StrongSingleWordCueTerms.Contains(word))
            {
                hasStrongCue = true;
                continue;
            }

            if (!NonSpeechModifierTerms.Contains(word))
            {
                return false;
            }
        }

        return hasStrongCue;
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
