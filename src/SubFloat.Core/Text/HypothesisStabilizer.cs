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
    private int previousAnchorEnd = -1;
    private int expectedAnchorEnd;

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
        bool isCharLang = TextUnits.IsCharacterLanguage(effectiveLanguage);
        string cleaned = TextNormalizer.Normalize(hypothesis);
        IReadOnlyList<TextUnit> currentUnits = TextUnits.Tokenize(cleaned, effectiveLanguage);

        if (previousUnits is null)
        {
            previousUnits = currentUnits;
            previousAnchorEnd = 0;
            expectedAnchorEnd = 0;
            string initialTail = TextUnits.JoinUnits(currentUnits, effectiveLanguage);
            return new StabilizationResult(
                CommittedText,
                initialTail,
                committedUnits.ToArray(),
                currentUnits,
                IsFinal: false);
        }

        int curAnchorEnd;
        bool currentAnchored;
        if (committedUnits.Count == 0)
        {
            curAnchorEnd = 0;
            currentAnchored = true;
        }
        else
        {
            currentAnchored = TryFindCommittedAnchorEnd(
                committedUnits,
                currentUnits,
                expectedAnchorEnd,
                isCharLang,
                out curAnchorEnd);
        }

        IReadOnlyList<TextUnit> tailUnits;
        if (currentAnchored)
        {
            int agreedAfterCommitted = previousAnchorEnd >= 0
                ? LongestCommonPrefixLength(
                    previousUnits,
                    previousAnchorEnd,
                    currentUnits,
                    curAnchorEnd,
                    ignoreDiacritics)
                : 0;

            if (agreedAfterCommitted > 0)
            {
                bool needsLeadingSpace = CommittedText.Length > 0 && (
                    !isCharLang
                    || (curAnchorEnd > 0
                        && currentUnits[curAnchorEnd].StartIndex
                            > currentUnits[curAnchorEnd - 1].StartIndex + currentUnits[curAnchorEnd - 1].Length));

                var newlyCommitted = new List<TextUnit>(agreedAfterCommitted);
                for (int i = curAnchorEnd; i < curAnchorEnd + agreedAfterCommitted; i++)
                {
                    TextUnit unit = currentUnits[i];
                    committedUnits.Add(unit);
                    newlyCommitted.Add(unit);
                }

                string addition = TextUnits.JoinUnits(newlyCommitted, effectiveLanguage);
                if (addition.Length > 0)
                {
                    CommittedText = needsLeadingSpace
                        ? string.Concat(CommittedText, " ", addition)
                        : string.Concat(CommittedText, addition);
                }
            }

            int newAnchorEnd = curAnchorEnd + agreedAfterCommitted;
            tailUnits = newAnchorEnd < currentUnits.Count
                ? SliceUnits(currentUnits, newAnchorEnd)
                : Array.Empty<TextUnit>();

            previousAnchorEnd = newAnchorEnd;
            expectedAnchorEnd = newAnchorEnd;
        }
        else
        {
            // No anchor for the end of the committed prefix: hold off committing until an anchor
            // reappears or Finalize is called, and compute a best-effort non-duplicating tail.
            int tailStart = ComputeUnanchoredTailStart(committedUnits, currentUnits, expectedAnchorEnd, isCharLang);
            tailUnits = tailStart < currentUnits.Count
                ? SliceUnits(currentUnits, tailStart)
                : Array.Empty<TextUnit>();

            previousAnchorEnd = -1;
        }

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
        previousAnchorEnd = -1;
        expectedAnchorEnd = 0;
    }

    private static bool TryFindCommittedAnchorEnd(
        IReadOnlyList<TextUnit> committed,
        IReadOnlyList<TextUnit> units,
        int expectedEnd,
        bool isCharLang,
        out int anchorEnd)
    {
        int committedCount = committed.Count;
        if (committedCount == 0)
        {
            anchorEnd = 0;
            return true;
        }

        if (units.Count == 0)
        {
            anchorEnd = -1;
            return false;
        }

        int center = expectedEnd > 0 ? expectedEnd : committedCount;
        int maxAnchorLen = Math.Min(3, committedCount);
        int multiUnitWindow = isCharLang ? 6 : 4;
        int singleUnitWindow = isCharLang ? 4 : 3;

        for (int anchorLen = maxAnchorLen; anchorLen >= 1; anchorLen--)
        {
            int window = anchorLen == 1 ? singleUnitWindow : multiUnitWindow;
            int minEnd = Math.Max(anchorLen, Math.Min(center, committedCount) - window);
            int maxEnd = Math.Min(units.Count, Math.Max(center, committedCount) + window);

            int bestEnd = -1;
            int bestCenterDist = int.MaxValue;
            int bestCommittedDist = int.MaxValue;

            for (int end = minEnd; end <= maxEnd; end++)
            {
                if (anchorLen == 1 && end * 2 < center)
                {
                    continue;
                }

                if (!AnchorMatchesAt(committed, committedCount - anchorLen, units, end - anchorLen, anchorLen))
                {
                    continue;
                }

                int centerDist = Math.Abs(end - center);
                int committedDist = Math.Abs(end - committedCount);
                if (centerDist < bestCenterDist
                    || (centerDist == bestCenterDist && committedDist < bestCommittedDist))
                {
                    bestEnd = end;
                    bestCenterDist = centerDist;
                    bestCommittedDist = committedDist;
                }
            }

            if (bestEnd >= 0)
            {
                anchorEnd = bestEnd;
                return true;
            }
        }

        anchorEnd = -1;
        return false;
    }

    private static int ComputeUnanchoredTailStart(
        IReadOnlyList<TextUnit> committed,
        IReadOnlyList<TextUnit> units,
        int expectedEnd,
        bool isCharLang)
    {
        if (units.Count == 0 || committed.Count == 0)
        {
            return 0;
        }

        int window = isCharLang ? 6 : 4;
        int drift = expectedEnd > 0 ? expectedEnd - committed.Count : 0;
        int tailStart = 0;

        // Locate the latest committed unit that still appears near its expected position in units
        // so the best-effort tail skips already-committed material without duplicating words.
        for (int j = committed.Count - 1; j >= 0; j--)
        {
            int expectedPos = Math.Clamp(j + drift, 0, units.Count - 1);
            int minPos = Math.Max(0, Math.Min(j, expectedPos) - window);
            int maxPos = Math.Min(units.Count - 1, Math.Max(j, expectedPos) + window);

            int bestPos = -1;
            int bestDist = int.MaxValue;
            for (int pos = minPos; pos <= maxPos; pos++)
            {
                if (!TextUnits.AreEquivalent(committed[j], units[pos], ignoreDiacritics: true))
                {
                    continue;
                }

                int dist = Math.Abs(pos - expectedPos);
                if (dist < bestDist)
                {
                    bestPos = pos;
                    bestDist = dist;
                }
            }

            if (bestPos >= 0)
            {
                tailStart = bestPos + 1;
                break;
            }
        }

        // Guard against any residual suffix/prefix overlap between committed and units[tailStart..].
        int remaining = units.Count - tailStart;
        int maxOverlap = Math.Min(committed.Count, remaining);
        for (int len = maxOverlap; len >= 1; len--)
        {
            if (AnchorMatchesAt(committed, committed.Count - len, units, tailStart, len))
            {
                tailStart += len;
                break;
            }
        }

        return tailStart;
    }

    private static bool AnchorMatchesAt(
        IReadOnlyList<TextUnit> committed,
        int committedStart,
        IReadOnlyList<TextUnit> units,
        int unitsStart,
        int length)
    {
        for (int i = 0; i < length; i++)
        {
            if (!TextUnits.AreEquivalent(committed[committedStart + i], units[unitsStart + i], ignoreDiacritics: true))
            {
                return false;
            }
        }

        return true;
    }

    private static int LongestCommonPrefixLength(
        IReadOnlyList<TextUnit> left,
        int leftStart,
        IReadOnlyList<TextUnit> right,
        int rightStart,
        bool ignoreDiacritics)
    {
        int limit = Math.Min(left.Count - leftStart, right.Count - rightStart);
        int matched = 0;
        while (matched < limit
            && TextUnits.AreEquivalent(left[leftStart + matched], right[rightStart + matched], ignoreDiacritics))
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
