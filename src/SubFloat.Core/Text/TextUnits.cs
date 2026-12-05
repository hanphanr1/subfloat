using System.Buffers;
using System.Globalization;
using System.Text;

namespace SubFloat.Core.Text;

/// <summary>Represents a single tokenised text unit (word or character) with comparison keys and display width.</summary>
public readonly record struct TextUnit(
    string Text,
    string NormalizedKey,
    string DiacriticFoldedKey,
    int StartIndex,
    int Length,
    int CellWidth);

/// <summary>Unicode NFC normalisation, language-aware tokenisation, East Asian cell widths, and diacritic-insensitive comparison.</summary>
public static class TextUnits
{
    private const char ReplacementChar = '\uFFFD';

    /// <summary>Normalises text to Unicode NFC after sanitising any unpaired UTF-16 surrogates.</summary>
    public static string NormalizeNfc(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        if (!ContainsSurrogate(text))
        {
            return text.IsNormalized(NormalizationForm.FormC)
                ? text
                : text.Normalize(NormalizationForm.FormC);
        }

        var sb = new StringBuilder(text.Length);
        int index = 0;
        while (index < text.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(text.AsSpan(index), out Rune rune, out int charsConsumed);
            if (status == OperationStatus.Done)
            {
                sb.Append(rune.ToString());
                index += charsConsumed;
            }
            else
            {
                sb.Append(ReplacementChar);
                index += Math.Max(1, charsConsumed);
            }
        }

        string sanitized = sb.ToString();
        return sanitized.IsNormalized(NormalizationForm.FormC)
            ? sanitized
            : sanitized.Normalize(NormalizationForm.FormC);
    }

    /// <summary>Returns <see langword="true"/> for languages tokenised per character (<c>ja</c>, <c>zh</c>).</summary>
    public static bool IsCharacterLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = language.AsSpan().Trim();
        return trimmed.Equals("ja", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("zh", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ja-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ja_", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("zh-", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("zh_", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Tokenises text into words or, for <c>ja</c>/<c>zh</c>, per-character units.</summary>
    public static IReadOnlyList<TextUnit> Tokenize(string? text, string? language = null)
    {
        string nfc = NormalizeNfc(text);
        if (nfc.Length == 0)
        {
            return Array.Empty<TextUnit>();
        }

        return IsCharacterLanguage(language)
            ? TokenizeCharacters(nfc)
            : TokenizeWords(nfc);
    }

    /// <summary>Returns the display cell width (0, 1, or 2 with East Asian Wide/Fullwidth = 2) of a Unicode scalar value.</summary>
    /// <remarks>
    /// Limitation for LC-11 line wrapping: width is calculated per Unicode scalar value (<see cref="Rune"/>) rather than per
    /// grapheme cluster, so ZWJ emoji sequences (e.g., family emoji) sum component rune widths and variation selectors such as
    /// VS16 (U+FE0F) contribute width 0 (leaving text-default emoji like U+2764 + U+FE0F at width 1 instead of 2).
    /// </remarks>
    public static int GetCellWidth(Rune rune)
    {
        if (Rune.IsControl(rune))
        {
            return 0;
        }

        UnicodeCategory category = Rune.GetUnicodeCategory(rune);
        if (category is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.EnclosingMark
            or UnicodeCategory.Format)
        {
            return 0;
        }

        int value = rune.Value;

        // Hangul Jamo medial vowels and trailing consonants have zero width when combined.
        if (value is (>= 0x1160 and <= 0x11FF) or (>= 0xD7B0 and <= 0xD7FF))
        {
            return 0;
        }

        return IsEastAsianWide(value) ? 2 : 1;
    }

    /// <summary>Returns the display cell width of a string after NFC normalisation.</summary>
    /// <remarks>
    /// Limitation for LC-11 line wrapping: sums <see cref="GetCellWidth(Rune)"/> per Unicode scalar value rather than per
    /// grapheme cluster; multi-codepoint ZWJ emoji sequences and VS16 emoji presentation selectors are not collapsed to a single
    /// 2-cell width.
    /// </remarks>
    public static int GetCellWidth(string? text)
    {
        string nfc = NormalizeNfc(text);
        if (nfc.Length == 0)
        {
            return 0;
        }

        int total = 0;
        foreach (Rune rune in nfc.EnumerateRunes())
        {
            total += GetCellWidth(rune);
        }

        return total;
    }

    /// <summary>Folds diacritics and applies culture-invariant lowercasing.</summary>
    public static string FoldDiacritics(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string nfc = NormalizeNfc(text);
        string nfd = nfc.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(nfd.Length);

        foreach (Rune rune in nfd.EnumerateRunes())
        {
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.NonSpacingMark
                or UnicodeCategory.SpacingCombiningMark
                or UnicodeCategory.EnclosingMark)
            {
                continue;
            }

            Rune mapped = rune.Value switch
            {
                0x0110 or 0x0111 => new Rune('d'), // Đ, đ
                0x00D0 or 0x00F0 => new Rune('d'), // Ð, ð
                0x0141 or 0x0142 => new Rune('l'), // Ł, ł
                0x00D8 or 0x00F8 => new Rune('o'), // Ø, ø
                _ => Rune.ToLowerInvariant(rune),
            };

            sb.Append(mapped.ToString());
        }

        string result = sb.ToString();
        return result.IsNormalized(NormalizationForm.FormC)
            ? result
            : result.Normalize(NormalizationForm.FormC);
    }

    /// <summary>Compares two strings ignoring case, diacritics, and surrounding punctuation using culture-invariant rules.</summary>
    public static bool EqualsDiacriticInsensitive(string? left, string? right)
    {
        string normalizedLeft = FoldDiacritics(StripSurroundingPunctuation(NormalizeNfc(left)));
        string normalizedRight = FoldDiacritics(StripSurroundingPunctuation(NormalizeNfc(right)));
        return string.Equals(normalizedLeft, normalizedRight, StringComparison.Ordinal);
    }

    /// <summary>Compares two <see cref="TextUnit"/> instances either case-insensitively or also diacritic-insensitively.</summary>
    public static bool AreEquivalent(TextUnit left, TextUnit right, bool ignoreDiacritics = false)
    {
        return ignoreDiacritics
            ? string.Equals(left.DiacriticFoldedKey, right.DiacriticFoldedKey, StringComparison.Ordinal)
            : string.Equals(left.NormalizedKey, right.NormalizedKey, StringComparison.Ordinal);
    }

    /// <summary>Joins tokenised units into display text according to the language spacing rule.</summary>
    public static string JoinUnits(IReadOnlyList<TextUnit> units, string? language = null)
    {
        if (units is null || units.Count == 0)
        {
            return string.Empty;
        }

        bool isCharLang = IsCharacterLanguage(language);
        var sb = new StringBuilder();
        for (int i = 0; i < units.Count; i++)
        {
            if (i > 0)
            {
                if (!isCharLang)
                {
                    sb.Append(' ');
                }
                else
                {
                    int prevEnd = units[i - 1].StartIndex + units[i - 1].Length;
                    if (units[i].StartIndex > prevEnd)
                    {
                        sb.Append(' ');
                    }
                }
            }

            sb.Append(units[i].Text);
        }

        return sb.ToString();
    }

    internal static string StripSurroundingPunctuation(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        int start = 0;
        while (start < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(start), out Rune rune, out int len);
            if (!IsOuterTrimCharacter(rune))
            {
                break;
            }

            start += len;
        }

        if (start >= text.Length)
        {
            return string.Empty;
        }

        int end = text.Length;
        while (end > start)
        {
            Rune.DecodeLastFromUtf16(text.AsSpan(start, end - start), out Rune rune, out int len);
            if (!IsOuterTrimCharacter(rune))
            {
                break;
            }

            end -= len;
        }

        return text[start..end];
    }

    internal static string ToInvariantLower(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (Rune rune in text.EnumerateRunes())
        {
            sb.Append(Rune.ToLowerInvariant(rune).ToString());
        }

        return sb.ToString();
    }

    private static IReadOnlyList<TextUnit> TokenizeCharacters(string nfc)
    {
        var units = new List<TextUnit>();
        int index = 0;
        while (index < nfc.Length)
        {
            int elemLen = StringInfo.GetNextTextElementLength(nfc, index);
            if (elemLen <= 0)
            {
                elemLen = 1;
            }

            ReadOnlySpan<char> sliceSpan = nfc.AsSpan(index, elemLen);
            if (!IsAllTokenSeparators(sliceSpan))
            {
                string slice = nfc.Substring(index, elemLen);
                units.Add(CreateUnit(slice, index, elemLen, GetCellWidth(slice)));
            }

            index += elemLen;
        }

        return units;
    }

    private static IReadOnlyList<TextUnit> TokenizeWords(string nfc)
    {
        var units = new List<TextUnit>();
        int index = 0;
        int tokenStart = -1;

        while (index < nfc.Length)
        {
            Rune.DecodeFromUtf16(nfc.AsSpan(index), out Rune rune, out int len);
            if (IsTokenSeparator(rune))
            {
                if (tokenStart >= 0)
                {
                    AddWordUnit(units, nfc, tokenStart, index - tokenStart);
                    tokenStart = -1;
                }
            }
            else if (tokenStart < 0)
            {
                tokenStart = index;
            }

            index += len;
        }

        if (tokenStart >= 0)
        {
            AddWordUnit(units, nfc, tokenStart, nfc.Length - tokenStart);
        }

        return units;
    }

    private static void AddWordUnit(List<TextUnit> units, string nfc, int start, int length)
    {
        string slice = nfc.Substring(start, length);
        units.Add(CreateUnit(slice, start, length, GetCellWidth(slice)));
    }

    private static TextUnit CreateUnit(string slice, int startIndex, int length, int cellWidth)
    {
        string stripped = StripSurroundingPunctuation(slice);
        string keySource = stripped.Length > 0 ? stripped : slice;
        string normalizedKey = ToInvariantLower(keySource);
        string foldedKey = FoldDiacritics(keySource);
        return new TextUnit(slice, normalizedKey, foldedKey, startIndex, length, cellWidth);
    }

    private static bool ContainsSurrogate(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (char.IsSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTokenSeparator(Rune rune)
    {
        return Rune.IsWhiteSpace(rune) || rune.Value is 0x200B or 0xFEFF;
    }

    private static bool IsAllTokenSeparators(ReadOnlySpan<char> span)
    {
        foreach (Rune rune in span.EnumerateRunes())
        {
            if (!IsTokenSeparator(rune))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsOuterTrimCharacter(Rune rune)
    {
        return Rune.IsPunctuation(rune) || Rune.IsWhiteSpace(rune);
    }

    private static bool IsEastAsianWide(int value)
    {
        return value is
            (>= 0x1100 and <= 0x115F) or // Hangul Jamo init. consonants
            (>= 0x231A and <= 0x231B) or
            (>= 0x2329 and <= 0x232A) or
            (>= 0x23E9 and <= 0x23EC) or
            0x23F0 or 0x23F3 or
            (>= 0x25FD and <= 0x25FE) or
            (>= 0x2614 and <= 0x2615) or
            (>= 0x2648 and <= 0x2653) or
            0x267F or 0x2693 or 0x26A1 or
            (>= 0x26AA and <= 0x26AB) or
            (>= 0x26BD and <= 0x26BE) or
            (>= 0x26C4 and <= 0x26C5) or
            0x26CE or 0x26D4 or 0x26EA or
            (>= 0x26F2 and <= 0x26F3) or
            0x26F5 or 0x26FA or 0x26FD or
            0x2705 or (>= 0x270A and <= 0x270B) or
            0x2728 or 0x274C or 0x274E or
            (>= 0x2753 and <= 0x2755) or
            0x2757 or (>= 0x2795 and <= 0x2797) or
            0x27B0 or 0x27BF or
            (>= 0x2B1B and <= 0x2B1C) or
            0x2B50 or 0x2B55 or
            (>= 0x2E80 and <= 0x303E) or // CJK Radicals..CJK Symbols & Punctuation (excl. 0x303F)
            (>= 0x3040 and <= 0x33FF) or // Hiragana, Katakana, Bopomofo, Hangul Compat, Kanbun, CJK Compat
            (>= 0x3400 and <= 0x4DBF) or // CJK Extension A
            (>= 0x4E00 and <= 0xA4CF) or // CJK Unified Ideographs + Yi
            (>= 0xA960 and <= 0xA97F) or // Hangul Jamo Extended-A
            (>= 0xAC00 and <= 0xD7A3) or // Hangul Syllables
            (>= 0xF900 and <= 0xFAFF) or // CJK Compatibility Ideographs
            (>= 0xFE10 and <= 0xFE19) or // Vertical Forms
            (>= 0xFE30 and <= 0xFE6F) or // CJK Compatibility Forms & Small Form Variants
            (>= 0xFF01 and <= 0xFF60) or // Fullwidth ASCII & Punctuation
            (>= 0xFFE0 and <= 0xFFE6) or // Fullwidth Symbol Variants
            (>= 0x16FE0 and <= 0x16FE4) or
            (>= 0x16FF0 and <= 0x16FF1) or
            (>= 0x17000 and <= 0x187FF) or
            (>= 0x18800 and <= 0x18CD5) or
            (>= 0x18D00 and <= 0x18D08) or
            (>= 0x1AFF0 and <= 0x1B2FF) or
            0x1F004 or 0x1F0CF or 0x1F18E or
            (>= 0x1F191 and <= 0x1F19A) or
            (>= 0x1F200 and <= 0x1F251) or
            (>= 0x1F300 and <= 0x1F64F) or
            (>= 0x1F680 and <= 0x1F6FF) or
            (>= 0x1F900 and <= 0x1F9FF) or
            (>= 0x1FA70 and <= 0x1FAFF) or
            (>= 0x20000 and <= 0x2FFFD) or // SIP CJK Ideographs
            (>= 0x30000 and <= 0x3FFFD);   // TIP CJK Ideographs
    }
}
