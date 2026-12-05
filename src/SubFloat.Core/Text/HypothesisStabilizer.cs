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
/// A revision inside the committed prefix pauses agreement until two consecutive hypotheses
/// start with that prefix again or the segment is finalised. The streaming engine's 12-second
/// soft commit bounds this pause within a segment.
/// </remarks>
public sealed class HypothesisStabilizer
{
    private const int MaxAlignmentCells = 1_000_000;

    private readonly bool ignoreDiacritics;
    private readonly List<TextUnit> committedUnits = new();
    private IReadOnlyList<TextUnit> previousUnits = Array.Empty<TextUnit>();

    public HypothesisStabilizer(string? language = null, bool ignoreDiacritics = false)
    {
        Language = language;
        this.ignoreDiacritics = ignoreDiacritics;
    }

    /// <summary>Default language code used when a call does not pass an explicit language. Do not mutate mid-segment.</summary>
    public string? Language { get; set; }

    public string CommittedText { get; private set; } = string.Empty;

    /// <summary>
    /// Committed tokens. Use <see cref="CommittedText"/> for display because these tokens can
    /// come from hypotheses with different source offsets.
    /// </summary>
    public IReadOnlyList<TextUnit> CommittedUnits => committedUnits;

    /// <summary>Incorporates a new partial ASR hypothesis using LocalAgreement-2.</summary>
    public StabilizationResult Update(string? hypothesis, string? language = null)
    {
        string? effectiveLanguage = language ?? Language;
        IReadOnlyList<TextUnit> current = TextUnits.Tokenize(TextNormalizer.Normalize(hypothesis), effectiveLanguage);
        int matchedPrefix = CommonPrefixLength(committedUnits, current);
        int tailStart;
        if (matchedPrefix == committedUnits.Count)
        {
            int agreement = CommonPrefixLength(previousUnits, current);
            if (agreement > committedUnits.Count)
            {
                AppendCommitted(current, committedUnits.Count, agreement, effectiveLanguage);
            }

            tailStart = committedUnits.Count;
        }
        else
        {
            tailStart = FindRevisedTailStart(current, matchedPrefix);
        }

        previousUnits = current;
        var tail = SliceUnits(current, tailStart, current.Count);
        return new StabilizationResult(CommittedText, TextUnits.JoinUnits(tail, effectiveLanguage), committedUnits.ToArray(), tail);
    }

    /// <summary>Produces a final segment result and resets state for the next segment.</summary>
    /// <remarks>
    /// A final that starts with the committed prefix under normalised comparison uses the final
    /// hypothesis's spelling and spacing. For a contradictory final, preserve the committed text
    /// and append only a sound suffix identified by the same alignment as for a partial.
    /// </remarks>
    public StabilizationResult Finalize(string? finalHypothesis = null, string? language = null)
    {
        string? effectiveLanguage = language ?? Language;
        IReadOnlyList<TextUnit> finalUnits = finalHypothesis is null
            ? previousUnits
            : TextUnits.Tokenize(TextNormalizer.Normalize(finalHypothesis), effectiveLanguage);

        int matchedPrefix = CommonPrefixLength(committedUnits, finalUnits);
        string finalText;
        if (matchedPrefix == committedUnits.Count)
        {
            finalText = TextUnits.JoinUnits(finalUnits, effectiveLanguage);
        }
        else
        {
            int tailStart = FindRevisedTailStart(finalUnits, matchedPrefix);
            AppendCommitted(finalUnits, tailStart, finalUnits.Count, effectiveLanguage);
            finalText = CommittedText;
            finalUnits = committedUnits.ToArray();
        }

        Reset();
        return new StabilizationResult(finalText, string.Empty, finalUnits, Array.Empty<TextUnit>(), IsFinal: true);
    }

    /// <summary>Clears all committed and previous hypothesis state.</summary>
    public void Reset()
    {
        committedUnits.Clear();
        CommittedText = string.Empty;
        previousUnits = Array.Empty<TextUnit>();
    }

    private int CommonPrefixLength(IReadOnlyList<TextUnit> left, IReadOnlyList<TextUnit> right)
    {
        int limit = Math.Min(left.Count, right.Count);
        int length = 0;
        while (length < limit && Same(left[length], right[length]))
        {
            length++;
        }

        return length;
    }

    private int FindRevisedTailStart(IReadOnlyList<TextUnit> current, int matchedPrefix)
    {
        if (matchedPrefix == current.Count)
        {
            return current.Count;
        }

        var (length, end) = FindLongestCommonSubsequenceEnd(current, matchedPrefix);
        // A partial match can locate the boundary when one token was substituted or reordered
        // within a region of the same length. The last committed token must still be present.
        // A looser alignment can join two versions of a phrase, such as "half past five thirty".
        bool sameSizeRevision = length == committedUnits.Count - 1
            && end == committedUnits.Count
            && current.Take(end).Any(unit => Same(unit, committedUnits[^1]));
        if (end == current.Count || (length != committedUnits.Count && !sameSizeRevision))
        {
            return current.Count;
        }

        var committedKeys = new HashSet<string>(committedUnits.Select(ComparisonKey), StringComparer.Ordinal);
        for (int i = end; i < current.Count; i++)
        {
            if (committedKeys.Contains(ComparisonKey(current[i])))
            {
                return current.Count;
            }
        }

        return end;
    }

    // Get the rightmost endpoint among maximum-length alignments that extend the common prefix.
    // Only the endpoint is needed, so the exact LCS calculation uses one row.
    private (int Length, int End) FindLongestCommonSubsequenceEnd(IReadOnlyList<TextUnit> current, int matchedPrefix)
    {
        // A full subsequence already has the maximum possible length. This path also covers
        // long hypotheses with insertions anywhere in the committed region.
        int committedIndex = matchedPrefix;
        int currentIndex = matchedPrefix;
        while (committedIndex < committedUnits.Count && currentIndex < current.Count)
        {
            if (Same(committedUnits[committedIndex], current[currentIndex]))
            {
                committedIndex++;
            }

            currentIndex++;
        }

        if (committedIndex == committedUnits.Count)
        {
            int end = currentIndex;
            for (int i = end; i < current.Count; i++)
            {
                if (Same(committedUnits[^1], current[i]))
                {
                    end = i + 1;
                }
            }

            return (committedIndex, end);
        }

        // A common prefix can be included in an optimal alignment. Bound work on the remaining
        // rectangle and omit the tail if exact alignment would exceed the budget.
        int columns = current.Count - matchedPrefix;
        if ((long)(committedUnits.Count - matchedPrefix) * columns > MaxAlignmentCells)
        {
            return (0, 0);
        }

        var row = new int[columns + 1];
        int bestLength = 0;
        int bestEnd = matchedPrefix;
        for (int i = matchedPrefix; i < committedUnits.Count; i++)
        {
            int diagonal = 0;
            for (int j = 1; j <= columns; j++)
            {
                int above = row[j];
                int end = matchedPrefix + j;
                if (Same(committedUnits[i], current[end - 1]))
                {
                    int length = diagonal + 1;
                    row[j] = length;
                    if (length > bestLength || (length == bestLength && end > bestEnd))
                    {
                        bestLength = length;
                        bestEnd = end;
                    }
                }
                else
                {
                    row[j] = Math.Max(above, row[j - 1]);
                }

                diagonal = above;
            }
        }

        return bestLength == 0 ? (0, 0) : (matchedPrefix + bestLength, bestEnd);
    }

    private bool Same(TextUnit left, TextUnit right) => TextUnits.AreEquivalent(left, right, ignoreDiacritics);

    private string ComparisonKey(TextUnit unit) => ignoreDiacritics ? unit.DiacriticFoldedKey : unit.NormalizedKey;

    private void AppendCommitted(IReadOnlyList<TextUnit> source, int start, int end, string? language)
    {
        if (start == end)
        {
            return;
        }

        TextUnit[] addition = SliceUnits(source, start, end);
        bool separatedInSource = start > 0
            && source[start].StartIndex > source[start - 1].StartIndex + source[start - 1].Length;
        bool needsSpace = committedUnits.Count > 0 && (!TextUnits.IsCharacterLanguage(language) || separatedInSource);

        CommittedText = string.Concat(CommittedText, needsSpace ? " " : "", TextUnits.JoinUnits(addition, language));
        committedUnits.AddRange(addition);
    }

    private static TextUnit[] SliceUnits(IReadOnlyList<TextUnit> source, int start, int end)
    {
        if (start == end)
        {
            return Array.Empty<TextUnit>();
        }

        var result = new TextUnit[end - start];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = source[start + i];
        }

        return result;
    }
}
