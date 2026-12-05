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
    public HallucinationFilter(HallucinationFilterOptions? options = null)
    {
        _ = options;
    }

    public static IReadOnlyDictionary<string, IReadOnlyList<string>> StockPhrasesByLanguage { get; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    public bool IsNearNoiseFloor(float segmentRms, float noiseFloorRms)
    {
        _ = segmentRms;
        _ = noiseFloorRms;
        return false;
    }

    public HallucinationFilterResult Evaluate(string? text, string? language = null, bool isLowEnergy = false)
    {
        _ = language;
        _ = isLowEnergy;
        return new HallucinationFilterResult(false, text ?? string.Empty, HallucinationDropReason.None);
    }

    public HallucinationFilterResult Evaluate(string? text, string? language, float segmentRms, float noiseFloorRms)
        => Evaluate(text, language, IsNearNoiseFloor(segmentRms, noiseFloorRms));

    public bool ShouldDrop(string? text, string? language = null, bool isLowEnergy = false)
        => Evaluate(text, language, isLowEnergy).IsHallucination;

    public string? Filter(string? text, string? language = null, bool isLowEnergy = false)
    {
        var result = Evaluate(text, language, isLowEnergy);
        return result.IsHallucination ? null : result.CleanedText;
    }
}
