using System.Text;

namespace SubFloat.Core.Text;

/// <summary>Removes suffix/prefix overlap across soft-commit boundaries while preserving genuine repeats.</summary>
public static class BoundaryDedup
{
    /// <summary>Removes case- and diacritic-insensitive suffix/prefix overlap while preserving the remaining original text.</summary>
    public static string RemoveOverlap(
        string? previousFinal,
        string? nextHypothesis,
        string? language = null,
        int maxOverlapUnits = 24)
    {
        string nextNfc = TextUnits.NormalizeNfc(nextHypothesis);
        if (string.IsNullOrWhiteSpace(nextNfc))
        {
            return string.Empty;
        }

        if (string.IsNullOrWhiteSpace(previousFinal) || maxOverlapUnits <= 0)
        {
            return nextNfc;
        }

        IReadOnlyList<TextUnit> rawPrevUnits = TextUnits.Tokenize(previousFinal, language);
        IReadOnlyList<TextUnit> rawNextUnits = TextUnits.Tokenize(nextNfc, language);
        if (rawPrevUnits.Count == 0 || rawNextUnits.Count == 0)
        {
            return nextNfc;
        }

        List<TextUnit> prevUnits = FilterNonPunctuationUnits(rawPrevUnits);
        List<TextUnit> nextUnits = FilterNonPunctuationUnits(rawNextUnits);
        if (prevUnits.Count == 0 || nextUnits.Count == 0)
        {
            return nextNfc;
        }

        bool isCharLang = TextUnits.IsCharacterLanguage(language);
        int minOverlap = isCharLang ? 3 : 2;
        int maxPossible = Math.Min(maxOverlapUnits, Math.Min(prevUnits.Count, nextUnits.Count));

        int bestOverlap = 0;
        for (int k = maxPossible; k >= minOverlap; k--)
        {
            // In Japanese, 3 pure-kana characters (e.g., "ですね") often correspond to a single
            // short grammatical ending/filler; require >= 4 characters for pure-kana overlaps.
            if (isCharLang && k == 3 && IsAllKanaUnits(nextUnits, k))
            {
                continue;
            }

            if (!SuffixMatchesPrefix(prevUnits, nextUnits, k))
            {
                continue;
            }

            if (IsGenuineRepeatOverlap(nextUnits, k))
            {
                continue;
            }

            bestOverlap = k;
            break;
        }

        if (bestOverlap == 0)
        {
            return nextNfc;
        }

        if (bestOverlap >= nextUnits.Count)
        {
            return string.Empty;
        }

        int sliceStart = nextUnits[bestOverlap].StartIndex;
        return nextNfc[sliceStart..].TrimStart();
    }

    private static List<TextUnit> FilterNonPunctuationUnits(IReadOnlyList<TextUnit> rawUnits)
    {
        var filtered = new List<TextUnit>(rawUnits.Count);
        for (int i = 0; i < rawUnits.Count; i++)
        {
            if (TextUnits.StripSurroundingPunctuation(rawUnits[i].Text).Length > 0)
            {
                filtered.Add(rawUnits[i]);
            }
        }

        return filtered;
    }

    private static bool SuffixMatchesPrefix(
        IReadOnlyList<TextUnit> prevUnits,
        IReadOnlyList<TextUnit> nextUnits,
        int overlapCount)
    {
        int prevOffset = prevUnits.Count - overlapCount;
        for (int i = 0; i < overlapCount; i++)
        {
            if (!TextUnits.AreEquivalent(prevUnits[prevOffset + i], nextUnits[i], ignoreDiacritics: true))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsGenuineRepeatOverlap(IReadOnlyList<TextUnit> nextUnits, int overlapCount)
    {
        // Check if every token in the candidate overlap is the same repeated unit (e.g., "no" / "no no").
        TextUnit first = nextUnits[0];
        for (int i = 1; i < overlapCount; i++)
        {
            if (!TextUnits.AreEquivalent(first, nextUnits[i], ignoreDiacritics: true))
            {
                return false;
            }
        }

        // Protect single-unit repeats if nextHypothesis starts with a genuine repeat (e.g., "no no no"),
        // or multi-unit uniform repeats (e.g., overlap of "no no").
        return overlapCount >= 2
            || (nextUnits.Count >= 2 && TextUnits.AreEquivalent(first, nextUnits[1], ignoreDiacritics: true));
    }

    private static bool IsAllKanaUnits(IReadOnlyList<TextUnit> units, int count)
    {
        bool hasKana = false;
        for (int i = 0; i < count; i++)
        {
            foreach (Rune rune in units[i].Text.EnumerateRunes())
            {
                if (Rune.IsPunctuation(rune) || Rune.IsWhiteSpace(rune))
                {
                    continue;
                }

                int v = rune.Value;
                bool isKana = v is (>= 0x3040 and <= 0x309F) // Hiragana
                    or (>= 0x30A0 and <= 0x30FF)             // Katakana
                    or (>= 0x31F0 and <= 0x31FF)             // Katakana Phonetic Extensions
                    or (>= 0xFF66 and <= 0xFF9F);            // Halfwidth Katakana
                if (!isKana)
                {
                    return false;
                }

                hasKana = true;
            }
        }

        return hasKana;
    }
}
