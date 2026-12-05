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

        IReadOnlyList<TextUnit> units = TextUnits.Tokenize(cleaned, language);
        if (HasNgramLoop(units, language))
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

    private bool HasNgramLoop(IReadOnlyList<TextUnit> rawUnits, string? language)
    {
        // Filter out standalone punctuation units so punctuation variation cannot hide a loop.
        var units = new List<TextUnit>(rawUnits.Count);
        for (int i = 0; i < rawUnits.Count; i++)
        {
            if (ContainsLetterOrDigit(rawUnits[i].Text))
            {
                units.Add(rawUnits[i]);
            }
        }

        if (units.Count == 0)
        {
            return false;
        }

        // Check 1-gram consecutive repeats (e.g., 3 repeats "no no no" kept; 4+ repeats dropped).
        int singleRun = 1;
        for (int i = 1; i < units.Count; i++)
        {
            if (TextUnits.AreEquivalent(units[i - 1], units[i], ignoreDiacritics: true))
            {
                singleRun++;
                if (singleRun > options.MaxSingleUnitConsecutiveRepeats)
                {
                    return true;
                }
            }
            else
            {
                singleRun = 1;
            }
        }

        // Check multi-unit n-gram consecutive repeats.
        int maxN = TextUnits.IsCharacterLanguage(language)
            ? Math.Max(options.MaxNgramLength * 2, 16)
            : options.MaxNgramLength;
        int minRepeats = Math.Max(2, options.MinMultiUnitNgramConsecutiveRepeats);
        int limitN = Math.Min(maxN, units.Count / minRepeats);

        for (int n = 2; n <= limitN; n++)
        {
            int maxStart = units.Count - (n * minRepeats);
            for (int start = 0; start <= maxStart; start++)
            {
                if (HasUniformSpan(units, start, n))
                {
                    continue;
                }

                int repeats = 1;
                int cursor = start + n;
                while (cursor + n <= units.Count && RangesEquivalent(units, start, cursor, n))
                {
                    repeats++;
                    if (repeats >= minRepeats)
                    {
                        return true;
                    }

                    cursor += n;
                }
            }
        }

        return false;
    }

    private static bool HasUniformSpan(IReadOnlyList<TextUnit> units, int start, int length)
    {
        TextUnit first = units[start];
        for (int i = 1; i < length; i++)
        {
            if (!TextUnits.AreEquivalent(first, units[start + i], ignoreDiacritics: true))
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
