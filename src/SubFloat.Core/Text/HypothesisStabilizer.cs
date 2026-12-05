namespace SubFloat.Core.Text;

/// <summary>Result of updating or finalising a hypothesis stabiliser.</summary>
public sealed record StabilizationResult(
    string Committed,
    string Tail,
    IReadOnlyList<TextUnit> CommittedUnits,
    IReadOnlyList<TextUnit> TailUnits,
    bool IsFinal = false);

/// <summary>
/// Implements LocalAgreement-2 hypothesis stabilisation with a monotonic committed prefix.
/// </summary>
/// <remarks>
/// This class is mutable and <b>not thread-safe</b>. Callers must serialise access to each instance
/// and should not mutate <see cref="Language"/> concurrently or mid-segment.
/// </remarks>
public sealed class HypothesisStabilizer
{
    private readonly bool ignoreDiacritics;
    private readonly List<TextUnit> committedUnits = new();
    private IReadOnlyList<TextUnit>? previousUnits;

    public HypothesisStabilizer(string? language = null, bool ignoreDiacritics = false)
    {
        Language = language;
        this.ignoreDiacritics = ignoreDiacritics;
    }

    /// <summary>Default language code used when a call does not pass an explicit language. Do not mutate mid-segment.</summary>
    public string? Language { get; set; }

    public string CommittedText { get; private set; } = string.Empty;

    public IReadOnlyList<TextUnit> CommittedUnits => committedUnits;

    /// <summary>Incorporates a new partial ASR hypothesis using LocalAgreement-2.</summary>
    public StabilizationResult Update(string? hypothesis, string? language = null)
    {
        string? effectiveLanguage = language ?? Language;
        string cleaned = TextNormalizer.Normalize(hypothesis);
        IReadOnlyList<TextUnit> currentUnits = TextUnits.Tokenize(cleaned, effectiveLanguage);

        if (previousUnits is null)
        {
            previousUnits = currentUnits;
            string initialTail = TextUnits.JoinUnits(currentUnits, effectiveLanguage);
            return new StabilizationResult(
                CommittedText,
                initialTail,
                committedUnits.ToArray(),
                currentUnits,
                IsFinal: false);
        }

        int committedCount = committedUnits.Count;
        int agreedAfterCommitted = LongestCommonPrefixLengthFrom(
            previousUnits,
            currentUnits,
            committedCount,
            ignoreDiacritics);

        if (agreedAfterCommitted > 0)
        {
            var newlyCommitted = new List<TextUnit>(agreedAfterCommitted);
            for (int i = committedCount; i < committedCount + agreedAfterCommitted; i++)
            {
                TextUnit unit = currentUnits[i];
                committedUnits.Add(unit);
                newlyCommitted.Add(unit);
            }

            string addition = TextUnits.JoinUnits(newlyCommitted, effectiveLanguage);
            if (addition.Length > 0)
            {
                if (CommittedText.Length > 0 && !TextUnits.IsCharacterLanguage(effectiveLanguage))
                {
                    CommittedText = string.Concat(CommittedText, " ", addition);
                }
                else
                {
                    CommittedText = string.Concat(CommittedText, addition);
                }
            }
        }

        IReadOnlyList<TextUnit> tailUnits = committedUnits.Count < currentUnits.Count
            ? SliceUnits(currentUnits, committedUnits.Count)
            : Array.Empty<TextUnit>();

        previousUnits = currentUnits;
        string tailText = TextUnits.JoinUnits(tailUnits, effectiveLanguage);

        return new StabilizationResult(
            CommittedText,
            tailText,
            committedUnits.ToArray(),
            tailUnits,
            IsFinal: false);
    }

    /// <summary>Produces a final segment result (allowing whole-segment revision) and resets state for the next segment.</summary>
    public StabilizationResult Finalize(string? finalHypothesis = null, string? language = null)
    {
        string? effectiveLanguage = language ?? Language;
        IReadOnlyList<TextUnit> finalUnits;
        string finalText;

        if (finalHypothesis is not null)
        {
            string cleaned = TextNormalizer.Normalize(finalHypothesis);
            finalUnits = TextUnits.Tokenize(cleaned, effectiveLanguage);
            finalText = TextUnits.JoinUnits(finalUnits, effectiveLanguage);
        }
        else if (previousUnits is not null)
        {
            finalUnits = previousUnits.ToArray();
            finalText = TextUnits.JoinUnits(finalUnits, effectiveLanguage);
        }
        else
        {
            finalUnits = committedUnits.ToArray();
            finalText = CommittedText;
        }

        Reset();
        return new StabilizationResult(finalText, string.Empty, finalUnits, Array.Empty<TextUnit>(), IsFinal: true);
    }

    /// <summary>Clears all committed and previous hypothesis state.</summary>
    public void Reset()
    {
        committedUnits.Clear();
        CommittedText = string.Empty;
        previousUnits = null;
    }

    private static int LongestCommonPrefixLengthFrom(
        IReadOnlyList<TextUnit> left,
        IReadOnlyList<TextUnit> right,
        int startIndex,
        bool ignoreDiacritics)
    {
        int limit = Math.Min(left.Count, right.Count);
        int matched = 0;
        while (startIndex + matched < limit
            && TextUnits.AreEquivalent(left[startIndex + matched], right[startIndex + matched], ignoreDiacritics))
        {
            matched++;
        }

        return matched;
    }

    private static IReadOnlyList<TextUnit> SliceUnits(IReadOnlyList<TextUnit> source, int startIndex)
    {
        int count = source.Count - startIndex;
        if (count <= 0)
        {
            return Array.Empty<TextUnit>();
        }

        var result = new TextUnit[count];
        for (int i = 0; i < count; i++)
        {
            result[i] = source[startIndex + i];
        }

        return result;
    }
}
