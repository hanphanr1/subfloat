using System.Text;

namespace SubFloat.Core.Pipeline;

/// <summary>Snapshot produced by <see cref="StreamingDisplayStabilizer.Update"/> for one decoded chunk.</summary>
/// <param name="Committed">Append-only display-committed words for the active segment.</param>
/// <param name="Tail">Unstable trailing words (at most <see cref="StreamingDisplayStabilizer.MaxTailWords"/> words).</param>
/// <param name="CommittedWordCount">Number of words in <paramref name="Committed"/> (monotonic within a segment).</param>
/// <param name="CommittedGrew">True when at least one new word became display-committed on this update.</param>
/// <param name="Changed">True when either <paramref name="Committed"/> or <paramref name="Tail"/> changed.</param>
internal readonly record struct DisplayStabilizerSnapshot(
    string Committed,
    string Tail,
    int CommittedWordCount,
    bool CommittedGrew,
    bool Changed);

/// <summary>
/// Word-level LocalAgreement-2 display stabilizer for streaming ASR segments.
/// <para>
/// A word becomes display-committed when it has been identical across 2 consecutive decoded chunks AND is not among
/// the last <see cref="UnstableTailMargin"/> (2) words, or when the unstable tail would otherwise exceed
/// <see cref="MaxTailWords"/> (3) words. Committed words are strictly append-only for the lifetime of the segment:
/// any beam/hotword revision of an already-committed word is ignored during partials and reconciled once at the
/// segment endpoint.
/// </para>
/// <para>
/// Resource bounds: fixed pre-allocated word arrays sized for a <= 12 s utterance (<see cref="MaxWords"/> = 128 words);
/// zero LINQ; zero allocations on unchanged chunks; allocates only when words actually change.
/// </para>
/// </summary>
internal sealed class StreamingDisplayStabilizer
{
    /// <summary>Fixed capacity sized for a <= 12 s utterance (~48 words at fast speech, 2.5x headroom).</summary>
    public const int MaxWords = 128;

    /// <summary>Minimum number of newest words held back from LocalAgreement-2 commit.</summary>
    public const int UnstableTailMargin = 2;

    /// <summary>Maximum number of unstable tail words displayed at any time.</summary>
    public const int MaxTailWords = 3;

    // Bounded word-level alignment window over the last committed words (zero per-chunk heap allocations).
    private const int AlignmentCommittedWindow = 12;
    private const int AlignmentMaxShift = 16;
    private const int CostMatch = 0;
    private const int CostMergeOrSplit = 1;
    private const int CostSub = 2;
    private const int CostInsertOrDelete = 3;

    private readonly string[] _committed = new string[MaxWords];
    private readonly string[] _previousTail = new string[MaxWords];
    private readonly string[] _current = new string[MaxWords];
    private readonly string[] _finalTokens = new string[MaxWords];
    private int[] _dpPrev2 = new int[MaxWords + 1];
    private int[] _dpPrev1 = new int[MaxWords + 1];
    private int[] _dpCurr = new int[MaxWords + 1];
    private readonly StringBuilder _builder = new(256);

    private int _committedCount;
    private int _previousTailCount;
    private int _currentCount;
    private string _lastInput = string.Empty;
    private string _cachedCommitted = string.Empty;
    private string _cachedTail = string.Empty;

    /// <summary>Current number of display-committed words in this segment (monotonic until <see cref="Reset"/>).</summary>
    public int CommittedWordCount => _committedCount;

    /// <summary>Current display-committed text (append-only during a segment; may be updated in-place for case/punctuation only).</summary>
    public string CommittedText => _cachedCommitted;

    /// <summary>Current unstable tail text (at most <see cref="MaxTailWords"/> words).</summary>
    public string TailText => _cachedTail;

    /// <summary>
    /// Updates the stabilizer with the latest formatted hypothesis for the active segment.
    /// Returns a zero-allocation unchanged snapshot when <paramref name="formattedHypothesis"/> equals the last input.
    /// </summary>
    public DisplayStabilizerSnapshot Update(string formattedHypothesis)
    {
        ArgumentNullException.ThrowIfNull(formattedHypothesis);

        if (string.Equals(formattedHypothesis, _lastInput, StringComparison.Ordinal))
        {
            return new DisplayStabilizerSnapshot(_cachedCommitted, _cachedTail, _committedCount, CommittedGrew: false, Changed: false);
        }

        _lastInput = formattedHypothesis;
        _currentCount = Tokenize(formattedHypothesis, _current, _committed, _committedCount, _previousTail, _previousTailCount);

        int previousCommitted = _committedCount;
        int tailStart = AlignCommittedEnd(_current, _currentCount);

        // 1. LocalAgreement-2: extend committed prefix for aligned tail words identical in previous and current chunks,
        //    excluding the last UnstableTailMargin (2) words of the current hypothesis.
        int remainingTail = _currentCount - tailStart;
        int agreeLimit = Math.Min(_previousTailCount, remainingTail - UnstableTailMargin);
        int agreed = 0;
        while (agreed < agreeLimit && _committedCount < MaxWords)
        {
            if (!string.Equals(_previousTail[agreed], _current[tailStart + agreed], StringComparison.Ordinal))
            {
                break;
            }

            _committed[_committedCount] = _current[tailStart + agreed];
            _committedCount++;
            agreed++;
        }

        tailStart += agreed;

        // 2. Enforce tail <= MaxTailWords (3): if a burst or revision leaves > 3 words past the aligned committed end,
        //    commit the oldest words beyond the 3-word tail so every spoken word stays visible and append-only.
        while (_currentCount - tailStart > MaxTailWords && _committedCount < MaxWords)
        {
            _committed[_committedCount] = _current[tailStart];
            _committedCount++;
            tailStart++;
        }

        bool committedGrew = _committedCount > previousCommitted;

        // Snapshot remaining aligned tail into _previousTail for the next chunk's LocalAgreement-2 comparison (no allocation).
        int newTailCount = Math.Max(0, _currentCount - tailStart);
        for (int i = 0; i < newTailCount; i++)
        {
            _previousTail[i] = _current[tailStart + i];
        }

        if (_previousTailCount > newTailCount)
        {
            Array.Clear(_previousTail, newTailCount, _previousTailCount - newTailCount);
        }

        _previousTailCount = newTailCount;

        string nextCommitted = committedGrew ? JoinWords(_committed, 0, _committedCount) : _cachedCommitted;

        // Build tail from aligned _current[tailStart .. _currentCount) (guaranteed <= MaxTailWords when _committedCount < MaxWords).
        int tailEnd = Math.Min(_currentCount, tailStart + MaxTailWords);
        string nextTail = tailStart < tailEnd
            ? BuildTailIfChanged(_current, tailStart, tailEnd, _cachedTail)
            : string.Empty;

        bool changed = committedGrew || !string.Equals(nextTail, _cachedTail, StringComparison.Ordinal);
        _cachedCommitted = nextCommitted;
        _cachedTail = nextTail;

        return new DisplayStabilizerSnapshot(_cachedCommitted, _cachedTail, _committedCount, committedGrew, changed);
    }

    /// <summary>
    /// Applies a case/punctuation-only update to the already-committed words (must preserve exact word count
    /// and case-insensitive word sequence; ignored otherwise so committed words are never rewritten).
    /// </summary>
    public bool TryApplyCommittedFormatting(string formattedCommitted)
    {
        if (_committedCount == 0 || string.IsNullOrWhiteSpace(formattedCommitted))
        {
            return false;
        }

        if (string.Equals(formattedCommitted, _cachedCommitted, StringComparison.Ordinal))
        {
            return false;
        }

        // Verify exact word count and identical lowercase core sequence before accepting.
        int tokenIndex = 0;
        ReadOnlySpan<char> span = formattedCommitted.AsSpan();
        int pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (tokenIndex >= _committedCount)
            {
                return false;
            }

            ReadOnlySpan<char> newCore = StripPunctuation(span[start..pos]);
            ReadOnlySpan<char> oldCore = StripPunctuation(_committed[tokenIndex].AsSpan());
            if (!newCore.Equals(oldCore, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            tokenIndex++;
        }

        if (tokenIndex != _committedCount)
        {
            return false;
        }

        // Update cached committed slots with the new casing/punctuation.
        tokenIndex = 0;
        pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            ReadOnlySpan<char> token = span[start..pos];
            if (!token.Equals(_committed[tokenIndex].AsSpan(), StringComparison.Ordinal))
            {
                _committed[tokenIndex] = token.ToString();
            }

            tokenIndex++;
        }

        _cachedCommitted = formattedCommitted;
        return true;
    }

    /// <summary>
    /// Builds the finalized utterance text from <paramref name="formattedFinal"/> while preserving all already-displayed
    /// committed words (indices <c>0 .. CommittedWordCount - 1</c>) and aligning <paramref name="formattedFinal"/>
    /// against the committed region before appending any remaining tail words, preventing dropped or duplicated words
    /// when beam search merges or splits words inside the committed region.
    /// </summary>
    public string BuildFinalText(string formattedFinal)
    {
        ArgumentNullException.ThrowIfNull(formattedFinal);
        if (_committedCount == 0 || string.IsNullOrWhiteSpace(formattedFinal))
        {
            return formattedFinal;
        }

        int finalTokenCount = Tokenize(formattedFinal, _finalTokens, _committed, _committedCount, _previousTail, _previousTailCount);
        int alignedStart = AlignCommittedEnd(_finalTokens, finalTokenCount);
        if (finalTokenCount > 0)
        {
            Array.Clear(_finalTokens, 0, finalTokenCount);
        }

        _builder.Clear();
        for (int i = 0; i < _committedCount; i++)
        {
            if (i > 0)
            {
                _builder.Append(' ');
            }

            _builder.Append(_committed[i]);
        }

        ReadOnlySpan<char> span = formattedFinal.AsSpan();
        int pos = 0;
        int wordIndex = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (wordIndex >= alignedStart)
            {
                _builder.Append(' ');
                _builder.Append(span[start..pos]);
            }

            wordIndex++;
        }

        return _builder.ToString();
    }

    /// <summary>Clears all word references and resets state for the next segment.</summary>
    public void Reset()
    {
        if (_committedCount > 0)
        {
            Array.Clear(_committed, 0, _committedCount);
        }

        if (_previousTailCount > 0)
        {
            Array.Clear(_previousTail, 0, _previousTailCount);
        }

        if (_currentCount > 0)
        {
            Array.Clear(_current, 0, _currentCount);
        }

        _committedCount = 0;
        _previousTailCount = 0;
        _currentCount = 0;
        _lastInput = string.Empty;
        _cachedCommitted = string.Empty;
        _cachedTail = string.Empty;
    }

    /// <summary>
    /// Finds the index in <paramref name="hypothesis"/> immediately following the words that correspond to
    /// <c>_committed[0 .. _committedCount - 1]</c>, handling beam-search word merges (e.g. "A I" -> "AI") and
    /// splits (e.g. "postgres" -> "post gres") inside the committed region with bounded O(W × H) DP and zero heap allocations.
    /// </summary>
    private int AlignCommittedEnd(string[] hypothesis, int hypothesisCount)
    {
        if (_committedCount == 0 || hypothesisCount == 0)
        {
            return 0;
        }

        // Fast path: unchanged word count at the end of the committed prefix (common case).
        if (_committedCount <= hypothesisCount)
        {
            int anchorCheck = Math.Min(_committedCount, 4);
            bool exactEnd = true;
            for (int k = 1; k <= anchorCheck; k++)
            {
                if (!WordsCoreEqual(_committed[_committedCount - k], hypothesis[_committedCount - k]))
                {
                    exactEnd = false;
                    break;
                }
            }

            if (exactEnd)
            {
                return _committedCount;
            }
        }

        int window = Math.Min(_committedCount, AlignmentCommittedWindow);
        int cStart = _committedCount - window;
        int hStart = cStart == 0 ? 0 : Math.Max(0, cStart - AlignmentMaxShift);
        int hEnd = Math.Min(hypothesisCount, _committedCount + AlignmentMaxShift);
        int hLen = hEnd - hStart;
        if (hLen <= 0)
        {
            return Math.Min(_committedCount, hypothesisCount);
        }

        if (cStart == 0)
        {
            for (int j = 0; j <= hLen; j++)
            {
                _dpPrev1[j] = j * CostInsertOrDelete;
            }
        }
        else
        {
            Array.Clear(_dpPrev1, 0, hLen + 1);
        }

        for (int i = 1; i <= window; i++)
        {
            string cWord = _committed[cStart + i - 1];
            _dpCurr[0] = _dpPrev1[0] + CostInsertOrDelete;

            for (int j = 1; j <= hLen; j++)
            {
                string hWord = hypothesis[hStart + j - 1];
                int best = _dpPrev1[j - 1] + (WordsCoreEqual(cWord, hWord) ? CostMatch : CostSub);

                int del = _dpPrev1[j] + CostInsertOrDelete;
                if (del < best)
                {
                    best = del;
                }

                int ins = _dpCurr[j - 1] + CostInsertOrDelete;
                if (ins < best)
                {
                    best = ins;
                }

                // 2-to-1 merge in hypothesis (e.g., committed "A I" -> hypothesis "AI").
                if (i >= 2 && IsConcatCoreEqual(_committed[cStart + i - 2], cWord, hWord))
                {
                    int merge = _dpPrev2[j - 1] + CostMergeOrSplit;
                    if (merge < best)
                    {
                        best = merge;
                    }
                }

                // 1-to-2 split in hypothesis (e.g., committed "postgres" -> hypothesis "post gres").
                if (j >= 2 && IsConcatCoreEqual(hypothesis[hStart + j - 2], hWord, cWord))
                {
                    int split = _dpPrev1[j - 2] + CostMergeOrSplit;
                    if (split < best)
                    {
                        best = split;
                    }
                }

                _dpCurr[j] = best;
            }

            (_dpPrev2, _dpPrev1, _dpCurr) = (_dpPrev1, _dpCurr, _dpPrev2);
        }

        int bestJ = 0;
        int bestCost = _dpPrev1[0];
        int bestDist = Math.Abs(hStart - _committedCount);
        for (int j = 1; j <= hLen; j++)
        {
            int cost = _dpPrev1[j];
            int dist = Math.Abs((hStart + j) - _committedCount);
            if (cost < bestCost || (cost == bestCost && (dist < bestDist || (dist == bestDist && j > bestJ))))
            {
                bestCost = cost;
                bestDist = dist;
                bestJ = j;
            }
        }

        return hStart + bestJ;
    }

    private static bool WordsCoreEqual(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ReadOnlySpan<char> coreA = StripPunctuation(a.AsSpan());
        ReadOnlySpan<char> coreB = StripPunctuation(b.AsSpan());
        return !coreA.IsEmpty && coreA.Equals(coreB, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsConcatCoreEqual(string first, string second, string combined)
    {
        ReadOnlySpan<char> a = StripPunctuation(first.AsSpan());
        ReadOnlySpan<char> b = StripPunctuation(second.AsSpan());
        ReadOnlySpan<char> c = StripPunctuation(combined.AsSpan());
        return !a.IsEmpty
            && !b.IsEmpty
            && a.Length + b.Length == c.Length
            && c.StartsWith(a, StringComparison.OrdinalIgnoreCase)
            && c.EndsWith(b, StringComparison.OrdinalIgnoreCase);
    }

    private static int Tokenize(
        string text,
        string[] destination,
        string[] committed,
        int committedCount,
        string[] previousTail,
        int previousTailCount)
    {
        ReadOnlySpan<char> span = text.AsSpan();
        int count = 0;
        int pos = 0;

        while (pos < span.Length && count < destination.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            ReadOnlySpan<char> token = span[start..pos];
            if (count < committedCount && token.Equals(committed[count].AsSpan(), StringComparison.Ordinal))
            {
                destination[count] = committed[count];
            }
            else if (count >= committedCount
                && count - committedCount < previousTailCount
                && token.Equals(previousTail[count - committedCount].AsSpan(), StringComparison.Ordinal))
            {
                destination[count] = previousTail[count - committedCount];
            }
            else
            {
                destination[count] = token.ToString();
            }

            count++;
        }

        return count;
    }

    private string JoinWords(string[] words, int start, int end)
    {
        int count = end - start;
        if (count <= 0)
        {
            return string.Empty;
        }

        if (count == 1)
        {
            return words[start];
        }

        _builder.Clear();
        for (int i = start; i < end; i++)
        {
            if (i > start)
            {
                _builder.Append(' ');
            }

            _builder.Append(words[i]);
        }

        return _builder.ToString();
    }

    private string BuildTailIfChanged(string[] words, int start, int end, string existingTail)
    {
        int count = end - start;
        if (count == 1 && string.Equals(words[start], existingTail, StringComparison.Ordinal))
        {
            return existingTail;
        }

        string built = JoinWords(words, start, end);
        return string.Equals(built, existingTail, StringComparison.Ordinal) ? existingTail : built;
    }

    private static ReadOnlySpan<char> StripPunctuation(ReadOnlySpan<char> span)
    {
        int start = 0;
        while (start < span.Length && IsAttachedPunctuation(span[start]))
        {
            start++;
        }

        int end = span.Length;
        while (end > start && IsAttachedPunctuation(span[end - 1]))
        {
            end--;
        }

        return span[start..end];
    }

    private static bool IsAttachedPunctuation(char c) =>
        c is '.' or ',' or '?' or '!' or ';' or ':' or '"' or '(' or ')' or '[' or ']' or '\u201C' or '\u201D' or '\u2026';
}
