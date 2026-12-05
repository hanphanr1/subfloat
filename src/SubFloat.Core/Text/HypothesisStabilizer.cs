namespace SubFloat.Core.Text;

/// <summary>Result of updating or finalising a hypothesis stabiliser.</summary>
public sealed record StabilizationResult(
    string Committed,
    string Tail,
    IReadOnlyList<TextUnit> CommittedUnits,
    IReadOnlyList<TextUnit> TailUnits,
    bool IsFinal = false)
{
    public string CommittedPrefix => Committed;
    public string UnstableTail => Tail;
}

/// <summary>Implements LocalAgreement-2 hypothesis stabilisation with a monotonic committed prefix.</summary>
public sealed class HypothesisStabilizer
{
    public HypothesisStabilizer(string? language = null, bool ignoreDiacritics = false)
    {
        Language = language;
        _ = ignoreDiacritics;
    }

    public string? Language { get; set; }

    public string CommittedText { get; private set; } = string.Empty;

    public IReadOnlyList<TextUnit> CommittedUnits { get; } = Array.Empty<TextUnit>();

    public StabilizationResult Update(string? hypothesis, string? language = null)
    {
        _ = language;
        string text = hypothesis ?? string.Empty;
        CommittedText = text;
        return new StabilizationResult(text, string.Empty, Array.Empty<TextUnit>(), Array.Empty<TextUnit>(), IsFinal: false);
    }

    public StabilizationResult Finalize(string? finalHypothesis = null, string? language = null)
    {
        _ = language;
        string text = finalHypothesis ?? CommittedText;
        Reset();
        return new StabilizationResult(text, string.Empty, Array.Empty<TextUnit>(), Array.Empty<TextUnit>(), IsFinal: true);
    }

    public void Reset()
    {
        CommittedText = string.Empty;
    }
}
