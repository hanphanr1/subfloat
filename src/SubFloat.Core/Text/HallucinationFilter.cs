using System.Globalization;
using System.Reflection;
using System.Text;

namespace SubFloat.Core.Text;

/// <summary>Reason a transcription output was rejected by <see cref="HallucinationFilter"/>.</summary>
public enum HallucinationDropReason
{
    None = 0,
    EmptyOrPunctuation = 1,
    NonSpeechTag = 2,
    NgramLoop = 3,
    LowEnergyStockPhrase = 4,
}

/// <summary>Configuration options for <see cref="HallucinationFilter"/>.</summary>
public sealed record HallucinationFilterOptions
{
    public int MaxSingleUnitConsecutiveRepeats { get; init; } = 3;
    public int MinMultiUnitNgramConsecutiveRepeats { get; init; } = 3;
    public int MaxNgramLength { get; init; } = 8;
    public double MinLoopCoverageToDrop { get; init; } = 0.80;
    public int MinNormalEnergyWholeSingleUnitRepeats { get; init; } = 8;
    public int MinNormalEnergyWholeCharacterSingleUnitRepeats { get; init; } = 10;
    public int MinNormalEnergyWholeShortNgramRepeats { get; init; } = 8;
    public int MinNormalEnergyWholeMultiUnitNgramRepeats { get; init; } = 5;
    public int MinPartialSingleUnitRepeats { get; init; } = 8;
    public int MinPartialShortNgramRepeats { get; init; } = 5;
    public int MinPartialMultiUnitNgramRepeats { get; init; } = 4;
    public int MinCharacterPartialSingleUnitRepeats { get; init; } = 8;
    public int MinCharacterShortNgramRepeats { get; init; } = 4;
    public int MinCharacterPartialShortNgramRepeats { get; init; } = 6;
    public float LowEnergyNoiseFloorMultiplier { get; init; } = 2.5f;
    public float MinLowEnergyRms { get; init; } = 0.005f;
}

/// <summary>Evaluation result from <see cref="HallucinationFilter"/>.</summary>
public readonly record struct HallucinationFilterResult(
    bool IsHallucination,
    string CleanedText,
    HallucinationDropReason Reason)
{
    public bool IsKept => !IsHallucination;
}

/// <summary>Filters non-speech output, n-gram loops, and low-energy stock phrases.</summary>
public sealed class HallucinationFilter
{
    private const string StockPhrasesResourceName = "SubFloat.Core.Text.Data.stock-phrases.txt";

    private static readonly StockPhraseCatalog Catalog = LoadCatalog();

    private readonly HallucinationFilterOptions options;

    public HallucinationFilter(HallucinationFilterOptions? options = null)
    {
        this.options = options ?? new HallucinationFilterOptions();
    }

    /// <summary>Per-language stock phrases loaded from the embedded data file.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<string>> StockPhrasesByLanguage => Catalog.DisplayByLanguage;

    /// <summary>Returns <see langword="true"/> when segment RMS energy is near the adaptive noise floor.</summary>
    public bool IsNearNoiseFloor(float segmentRms, float noiseFloorRms)
    {
        if (!float.IsFinite(segmentRms) || segmentRms <= 0f)
        {
            return true;
        }

        float safeNoiseFloor = float.IsFinite(noiseFloorRms) && noiseFloorRms > 0f ? noiseFloorRms : 0f;
        float threshold = Math.Max(options.MinLowEnergyRms, safeNoiseFloor * options.LowEnergyNoiseFloorMultiplier);
        return segmentRms <= threshold;
    }

    /// <summary>Evaluates transcription output for empty/punctuation, non-speech tags, n-gram loops, and low-energy stock phrases.</summary>
    public HallucinationFilterResult Evaluate(string? text, string? language = null, bool isLowEnergy = false)
    {
        string nfc = TextUnits.NormalizeNfc(text);
        if (string.IsNullOrWhiteSpace(nfc))
        {
            return new HallucinationFilterResult(true, string.Empty, HallucinationDropReason.EmptyOrPunctuation);
        }

        string whitespaceNormalized = TextNormalizer.NormalizeWhitespace(nfc);
        string cleaned = TextNormalizer.Normalize(nfc);

        if (cleaned.Length == 0 || !ContainsLetterOrDigit(cleaned))
        {
            bool tagWasRemoved = !string.Equals(whitespaceNormalized, cleaned, StringComparison.Ordinal);
            HallucinationDropReason reason = tagWasRemoved
                ? HallucinationDropReason.NonSpeechTag
                : HallucinationDropReason.EmptyOrPunctuation;

            return new HallucinationFilterResult(true, string.Empty, reason);
        }

        if (!TryCleanOrDropNgramLoops(cleaned, language, isLowEnergy, out cleaned))
        {
            return new HallucinationFilterResult(true, string.Empty, HallucinationDropReason.NgramLoop);
        }

        if (isLowEnergy && IsStockPhrase(cleaned, language))
        {
            return new HallucinationFilterResult(true, string.Empty, HallucinationDropReason.LowEnergyStockPhrase);
        }

        return new HallucinationFilterResult(false, cleaned, HallucinationDropReason.None);
    }

    /// <summary>Evaluates transcription output using segment RMS and noise floor RMS to gate stock-phrase filtering.</summary>
    public HallucinationFilterResult Evaluate(string? text, string? language, float segmentRms, float noiseFloorRms)
        => Evaluate(text, language, IsNearNoiseFloor(segmentRms, noiseFloorRms));

    public bool ShouldDrop(string? text, string? language = null, bool isLowEnergy = false)
        => Evaluate(text, language, isLowEnergy).IsHallucination;

    public string? Filter(string? text, string? language = null, bool isLowEnergy = false)
    {
        HallucinationFilterResult result = Evaluate(text, language, isLowEnergy);
        return result.IsHallucination ? null : result.CleanedText;
    }

    private readonly record struct IndexedUnit(TextUnit Unit, int RawIndex);

    private readonly record struct LoopSpan(int KeepEndRawIndex, int RawEndIndex, bool DropWholeSegment);

    private bool TryCleanOrDropNgramLoops(string input, string? language, bool isLowEnergy, out string cleanedText)
    {
        const int maxCutPasses = 8;
        string current = input;
        bool isCharLang = TextUnits.IsCharacterLanguage(language);

        for (int pass = 0; pass < maxCutPasses; pass++)
        {
            IReadOnlyList<TextUnit> rawUnits = TextUnits.Tokenize(current, language);
            var units = new List<IndexedUnit>(rawUnits.Count);
            for (int i = 0; i < rawUnits.Count; i++)
            {
                if (ContainsLetterOrDigit(rawUnits[i].Text))
                {
                    units.Add(new IndexedUnit(rawUnits[i], i));
                }
            }

            if (units.Count == 0)
            {
                cleanedText = string.Empty;
                return false;
            }

            if (!TryFindLoopSpan(units, isCharLang, isLowEnergy, out LoopSpan loop))
            {
                cleanedText = current;
                return true;
            }

            if (loop.DropWholeSegment)
            {
                cleanedText = string.Empty;
                return false;
            }

            // Keep the first occurrence of the looping span and remove only the trailing repetitions.
            TextUnit keepEndRawUnit = rawUnits[loop.KeepEndRawIndex];
            int cutStartChar = keepEndRawUnit.StartIndex + keepEndRawUnit.Length;
            TextUnit endRawUnit = rawUnits[loop.RawEndIndex];
            int cutEndChar = endRawUnit.StartIndex + endRawUnit.Length;

            string next;
            if (isCharLang)
            {
                next = string.Concat(current.AsSpan(0, cutStartChar), current.AsSpan(cutEndChar)).Trim();
            }
            else
            {
                string withoutLoop = string.Concat(current.AsSpan(0, cutStartChar), " ", current.AsSpan(cutEndChar));
                next = TextNormalizer.NormalizeWhitespace(withoutLoop);
            }

            next = TrimLeadingOrphanPunctuation(next, current);

            if (next.Length == 0 || !ContainsLetterOrDigit(next))
            {
                cleanedText = string.Empty;
                return false;
            }

            if (next.Length >= current.Length)
            {
                cleanedText = current;
                return true;
            }

            current = next;
        }

        cleanedText = current;
        return true;
    }

    private bool TryFindLoopSpan(List<IndexedUnit> units, bool isCharLang, bool isLowEnergy, out LoopSpan loop)
    {
        double coverageThreshold = Math.Clamp(options.MinLoopCoverageToDrop, 0.0, 1.0);
        int lowEnergySingleThreshold = Math.Max(2, options.MaxSingleUnitConsecutiveRepeats + 1);
        int wholeSingleThreshold = isLowEnergy
            ? lowEnergySingleThreshold
            : isCharLang
                ? Math.Max(lowEnergySingleThreshold, options.MinNormalEnergyWholeCharacterSingleUnitRepeats)
                : Math.Max(lowEnergySingleThreshold, options.MinNormalEnergyWholeSingleUnitRepeats);
        int partialSingleThreshold = isCharLang
            ? Math.Max(lowEnergySingleThreshold, options.MinCharacterPartialSingleUnitRepeats)
            : Math.Max(lowEnergySingleThreshold, options.MinPartialSingleUnitRepeats);

        LoopSpan? partialCandidate = null;

        // 1-gram consecutive runs (ignoring digit units and Unicode ModifierLetter / Lm units like U+30FC).
        // Compare with ignoreDiacritics: false because ASR loops repeat exact text, whereas Vietnamese
        // tone-distinct sequences (e.g., "Ba bà bá bạ ba") are distinct words.
        int index = 0;
        while (index < units.Count)
        {
            if (IsIgnoredSingleRepeatUnit(units[index].Unit))
            {
                index++;
                continue;
            }

            int runEnd = index + 1;
            while (runEnd < units.Count
                && TextUnits.AreEquivalent(units[index].Unit, units[runEnd].Unit, ignoreDiacritics: false))
            {
                runEnd++;
            }

            int runLength = runEnd - index;
            double coverage = (double)runLength / units.Count;
            if (runLength >= wholeSingleThreshold && coverage >= coverageThreshold)
            {
                loop = new LoopSpan(units[index].RawIndex, units[runEnd - 1].RawIndex, DropWholeSegment: true);
                return true;
            }

            if (runLength >= partialSingleThreshold && partialCandidate is null)
            {
                int keepEnd = units[index].RawIndex;
                // A repeated grapheme attached to the end of speech may be only part of a word.
                // Preserve a standalone occurrence set off by a space or punctuation.
                if (isCharLang && runEnd == units.Count && index > 0
                    && units[index].Unit.StartIndex == units[index - 1].Unit.StartIndex + units[index - 1].Unit.Length)
                {
                    keepEnd = units[index - 1].RawIndex;
                }

                partialCandidate = new LoopSpan(
                    keepEnd,
                    units[runEnd - 1].RawIndex,
                    DropWholeSegment: false);
            }

            index = runEnd;
        }

        // Multi-unit n-gram consecutive repeats.
        int maxN = isCharLang
            ? Math.Max(options.MaxNgramLength * 2, 16)
            : options.MaxNgramLength;
        int baseLowWholeMinRepeats = Math.Max(2, options.MinMultiUnitNgramConsecutiveRepeats);
        int limitN = Math.Min(maxN, units.Count / baseLowWholeMinRepeats);

        for (int n = 2; n <= limitN; n++)
        {
            int wholeMinRepeats;
            if (isLowEnergy)
            {
                wholeMinRepeats = isCharLang && n == 2
                    ? Math.Max(baseLowWholeMinRepeats, options.MinCharacterShortNgramRepeats)
                    : baseLowWholeMinRepeats;
            }
            else if (n >= 4)
            {
                wholeMinRepeats = baseLowWholeMinRepeats;
            }
            else
            {
                wholeMinRepeats = n == 2
                    ? Math.Max(baseLowWholeMinRepeats, options.MinNormalEnergyWholeShortNgramRepeats)
                    : isCharLang && n == 3
                        ? Math.Max(baseLowWholeMinRepeats, options.MinNormalEnergyWholeMultiUnitNgramRepeats + 1)
                        : Math.Max(baseLowWholeMinRepeats, options.MinNormalEnergyWholeMultiUnitNgramRepeats);
            }

            int partialMinRepeats = n == 2
                ? isCharLang
                    ? Math.Max(baseLowWholeMinRepeats, options.MinCharacterPartialShortNgramRepeats)
                    : Math.Max(baseLowWholeMinRepeats, options.MinPartialShortNgramRepeats)
                : isCharLang && n == 3
                    ? Math.Max(baseLowWholeMinRepeats, options.MinPartialMultiUnitNgramRepeats + 1)
                    : Math.Max(baseLowWholeMinRepeats, options.MinPartialMultiUnitNgramRepeats);

            int minNeeded = Math.Min(wholeMinRepeats, partialMinRepeats);
            int maxStart = units.Count - (n * minNeeded);
            for (int start = 0; start <= maxStart; start++)
            {
                if (HasUniformSpan(units, start, n) || IsAllIgnoredUnitsSpan(units, start, n))
                {
                    continue;
                }

                int repeats = 1;
                int cursor = start + n;
                while (cursor + n <= units.Count && RangesEquivalent(units, start, cursor, n))
                {
                    repeats++;
                    cursor += n;
                }

                if (repeats >= minNeeded && !HasShorterPeriod(units, start, n))
                {
                    int spanLength = repeats * n;
                    double coverage = (double)spanLength / units.Count;
                    if (repeats >= wholeMinRepeats && coverage >= coverageThreshold)
                    {
                        loop = new LoopSpan(units[start + n - 1].RawIndex, units[cursor - 1].RawIndex, DropWholeSegment: true);
                        return true;
                    }

                    if (repeats >= partialMinRepeats && partialCandidate is null)
                    {
                        partialCandidate = new LoopSpan(
                            units[start + n - 1].RawIndex,
                            units[cursor - 1].RawIndex,
                            DropWholeSegment: false);
                    }
                }

                if (repeats >= 2)
                {
                    start = cursor - n;
                }
            }
        }

        if (partialCandidate.HasValue)
        {
            loop = partialCandidate.Value;
            return true;
        }

        loop = default;
        return false;
    }

    private static string TrimLeadingOrphanPunctuation(string text, string original)
    {
        if (text.Length == 0 || original.Length == 0)
        {
            return text;
        }

        int start = 0;
        while (start < text.Length)
        {
            Rune.DecodeFromUtf16(text.AsSpan(start), out Rune rune, out int len);
            if (!Rune.IsWhiteSpace(rune) && !Rune.IsPunctuation(rune))
            {
                break;
            }

            if (start == 0 && Rune.DecodeFromUtf16(original.AsSpan(), out Rune origRune, out _) == System.Buffers.OperationStatus.Done && origRune == rune)
            {
                return text;
            }

            start += len;
        }

        return start > 0 ? text[start..].TrimStart() : text;
    }

    private static bool IsIgnoredSingleRepeatUnit(TextUnit unit)
    {
        bool hasAlnum = false;
        foreach (Rune rune in unit.Text.EnumerateRunes())
        {
            if (!Rune.IsLetterOrDigit(rune))
            {
                continue;
            }

            hasAlnum = true;
            if (!Rune.IsDigit(rune) && Rune.GetUnicodeCategory(rune) != UnicodeCategory.ModifierLetter)
            {
                return false;
            }
        }

        return hasAlnum;
    }

    private static bool IsAllIgnoredUnitsSpan(List<IndexedUnit> units, int start, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (!IsIgnoredSingleRepeatUnit(units[start + i].Unit))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasUniformSpan(List<IndexedUnit> units, int start, int length)
    {
        TextUnit first = units[start].Unit;
        for (int i = 1; i < length; i++)
        {
            if (!TextUnits.AreEquivalent(first, units[start + i].Unit, ignoreDiacritics: false))
            {
                return false;
            }
        }

        return true;
    }

    // Apply thresholds to the shortest repeating phrase. For example, six copies of
    // "thank you" should use the two-word threshold even though they contain three four-word blocks.
    private static bool HasShorterPeriod(List<IndexedUnit> units, int start, int length)
    {
        for (int period = 2; period <= length / 2; period++)
        {
            if (length % period == 0 && RangesEquivalent(units, start, start + period, length - period))
            {
                return true;
            }
        }

        return false;
    }

    private static bool RangesEquivalent(List<IndexedUnit> units, int leftStart, int rightStart, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (!TextUnits.AreEquivalent(units[leftStart + i].Unit, units[rightStart + i].Unit, ignoreDiacritics: false))
            {
                return false;
            }
        }

        return true;
    }

    private static bool RangesEquivalent(IReadOnlyList<TextUnit> units, int leftStart, int rightStart, int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (!TextUnits.AreEquivalent(units[leftStart + i], units[rightStart + i], ignoreDiacritics: true))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsStockPhrase(string cleaned, string? language)
    {
        string canonical = CanonicalizePhrase(cleaned);
        string folded = TextUnits.FoldDiacritics(canonical);

        HashSet<string> lookup = Catalog.GetLookupForLanguage(language);
        if (lookup.Contains(canonical) || lookup.Contains(folded))
        {
            return true;
        }

        // Also catch two back-to-back copies of the same stock phrase at low energy.
        IReadOnlyList<TextUnit> units = TextUnits.Tokenize(cleaned, language);
        if (units.Count >= 2 && units.Count % 2 == 0)
        {
            int half = units.Count / 2;
            if (RangesEquivalent(units, 0, half, half))
            {
                string halfText = TextUnits.JoinUnits(units.Take(half).ToArray(), language);
                string halfCanonical = CanonicalizePhrase(halfText);
                string halfFolded = TextUnits.FoldDiacritics(halfCanonical);
                if (lookup.Contains(halfCanonical) || lookup.Contains(halfFolded))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string CanonicalizePhrase(string text)
    {
        string stripped = TextUnits.StripSurroundingPunctuation(TextNormalizer.NormalizeWhitespace(text));
        return TextUnits.ToInvariantLower(stripped);
    }

    private static bool ContainsLetterOrDigit(string text)
    {
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static StockPhraseCatalog LoadCatalog()
    {
        Assembly assembly = typeof(HallucinationFilter).Assembly;
        using Stream stream = assembly.GetManifestResourceStream(StockPhrasesResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{StockPhrasesResourceName}'.");

        using var reader = new StreamReader(stream, Encoding.UTF8);
        var displayByLang = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var lookupByLang = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var allLookup = new HashSet<string>(StringComparer.Ordinal);

        while (reader.ReadLine() is { } line)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#'))
            {
                continue;
            }

            int separator = trimmed.IndexOf('|');
            if (separator <= 0 || separator >= trimmed.Length - 1)
            {
                continue;
            }

            string lang = trimmed[..separator].Trim();
            string phrase = TextUnits.NormalizeNfc(trimmed[(separator + 1)..].Trim());
            if (lang.Length == 0 || phrase.Length == 0)
            {
                continue;
            }

            if (!displayByLang.TryGetValue(lang, out List<string>? list))
            {
                list = new List<string>();
                displayByLang[lang] = list;
            }

            list.Add(phrase);

            if (!lookupByLang.TryGetValue(lang, out HashSet<string>? set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                lookupByLang[lang] = set;
            }

            string canonical = CanonicalizePhrase(phrase);
            string folded = TextUnits.FoldDiacritics(canonical);
            set.Add(canonical);
            set.Add(folded);
            allLookup.Add(canonical);
            allLookup.Add(folded);
        }

        var readOnlyDisplay = displayByLang.ToDictionary(
            static kvp => kvp.Key,
            static kvp => (IReadOnlyList<string>)kvp.Value.AsReadOnly(),
            StringComparer.OrdinalIgnoreCase);

        return new StockPhraseCatalog(readOnlyDisplay, lookupByLang, allLookup);
    }

    private sealed record StockPhraseCatalog(
        IReadOnlyDictionary<string, IReadOnlyList<string>> DisplayByLanguage,
        Dictionary<string, HashSet<string>> LookupByLanguage,
        HashSet<string> AllLookup)
    {
        public HashSet<string> GetLookupForLanguage(string? language)
        {
            if (string.IsNullOrWhiteSpace(language)
                || string.Equals(language.Trim(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                return AllLookup;
            }

            string normalized = language.Trim();
            if (LookupByLanguage.TryGetValue(normalized, out HashSet<string>? exact))
            {
                return exact;
            }

            int dash = normalized.IndexOfAny(new[] { '-', '_' });
            if (dash > 0 && LookupByLanguage.TryGetValue(normalized[..dash], out HashSet<string>? primary))
            {
                return primary;
            }

            return AllLookup;
        }
    }
}
