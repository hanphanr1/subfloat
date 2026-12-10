using System.Text;

namespace SubFloat.Core.Pipeline;

/// <summary>Snapshot produced by <see cref="StreamingDisplayStabilizer.Update"/> for one decoded chunk.</summary>
/// <param name="Committed">Append-only display-committed words for the active segment.</param>
/// <param name="Tail">Unstable trailing words (at most <see cref="StreamingDisplayStabilizer.MaxTailWords"/> words).</param>
/// <param name="CommittedWordCount">Number of words in <paramref name="Committed"/> (monotonic within a segment).</param>
/// <param name="CommittedGrew">True when at least one new word became display-committed on this update.</param>
/// <param name="Changed">True when either <paramref name="Committed"/>, <paramref name="Tail"/>, or <paramref name="TailAttached"/> changed.</param>
/// <param name="TailAttached">
/// True when the leading tail token is a glued word suffix continuing the last committed word with no separating space
/// (e.g. committed <c>"buzz"</c> + tail <c>"word"</c> renders as <c>"buzzword"</c>).
/// </param>
internal readonly record struct DisplayStabilizerSnapshot(
    string Committed,
    string Tail,
    int CommittedWordCount,
    bool CommittedGrew,
    bool Changed,
    bool TailAttached = false);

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
/// Resource bounds: fixed pre-allocated word arrays sized for a <= 24 s utterance (<see cref="MaxWords"/> = 128 words);
/// zero LINQ; zero allocations on unchanged chunks; allocates only when words actually change.
/// </para>
/// </summary>
internal sealed class StreamingDisplayStabilizer
{
    /// <summary>
    /// Fixed committed-word capacity sized for a &lt;= 24 s utterance (~96 words at fast speech, 33%+ headroom).
    /// If an unusually fast utterance exceeds 128 words, additional words remain in the tail without overflowing
    /// <see cref="_committed"/> and <see cref="BuildFinalText"/> preserves the first 128 committed words while
    /// appending all aligned remaining words from the final hypothesis.
    /// </summary>
    public const int MaxWords = 128;

    /// <summary>Minimum number of newest words held back from LocalAgreement-2 commit.</summary>
    public const int UnstableTailMargin = 2;

    /// <summary>Maximum number of unstable tail words displayed at any time.</summary>
    public const int MaxTailWords = 3;

    /// <summary>
    /// Number of newest committed words whose casing and attached punctuation may still be refined.
    /// Older committed words (<c>i &lt; CommittedWordCount - FormatWindow</c>) are frozen verbatim.
    /// </summary>
    public const int FormatWindow = 4;

    // Bounded full-prefix banded word-level alignment over the committed region (zero per-chunk heap allocations).
    private const int AlignmentMaxShift = 24;
    private const int MaxMergeArity = 4;
    private const int DpRowCount = MaxMergeArity + 1;
    private const int CostMatch = 0;
    private const int CostMergeOrSplit = 1;
    private const int CostSub = 5;
    private const int CostInsertOrDelete = 6;
    private const int CostInf = 1_000_000;

    private readonly string[] _committed = new string[MaxWords];
    private readonly string[] _previousTail = new string[MaxWords];
    private readonly string[] _current = new string[MaxWords];
    private readonly string[] _finalTokens = new string[MaxWords];
    private readonly int[][] _dpRows =
    [
        new int[MaxWords + 1],
        new int[MaxWords + 1],
        new int[MaxWords + 1],
        new int[MaxWords + 1],
        new int[MaxWords + 1],
    ];
    private readonly StringBuilder _builder = new(256);

    private int _committedCount;
    private int _previousTailCount;
    private int _lastTailStart;
    private int _agreedTailCount;
    private bool _lastBoundarySuffixAtTailStart;
    private int _currentCount;
    private string _lastInput = string.Empty;
    private string _cachedCommitted = string.Empty;
    private string _cachedTail = string.Empty;
    private bool _cachedTailAttached;
    private string _previousLastWord = string.Empty;
    private bool _hasHeldTailWord;

    /// <summary>Current number of display-committed words in this segment (monotonic until <see cref="Reset"/>).</summary>
    public int CommittedWordCount => _committedCount;

    /// <summary>True when the last hypothesis word is currently held back pending completion or one unchanged chunk.</summary>
    public bool HasHeldTailWord => _hasHeldTailWord;

    /// <summary>Number of leading committed words whose formatting is frozen (<c>max(0, CommittedWordCount - FormatWindow)</c>).</summary>
    public int FrozenWordCount => Math.Max(0, _committedCount - FormatWindow);

    /// <summary>Current display-committed text (append-only during a segment; may be updated in-place for case/punctuation only).</summary>
    public string CommittedText => _cachedCommitted;

    /// <summary>Returns the committed word at <paramref name="index"/> (<c>0 &lt;= index &lt; CommittedWordCount</c>).</summary>
    public string GetCommittedWord(int index) => _committed[index];

    /// <summary>Returns the space-joined committed words in <c>[startIndex .. startIndex + count)</c>.</summary>
    public string GetCommittedSlice(int startIndex, int count)
    {
        if (count <= 0 || startIndex < 0 || startIndex >= _committedCount)
        {
            return string.Empty;
        }

        int end = Math.Min(_committedCount, startIndex + count);
        return JoinWords(_committed, startIndex, end);
    }

    /// <summary>Current unstable tail text (at most <see cref="MaxTailWords"/> words).</summary>
    public string TailText => _cachedTail;

    /// <summary>
    /// Number of leading words in the current tail that already matched across two consecutive chunks
    /// (LocalAgreement-2) and are followed by at least one newer word, held in tail only by
    /// <see cref="UnstableTailMargin"/>.
    /// </summary>
    public int AgreedTailWordCount => _agreedTailCount;

    /// <summary>
    /// Returns the leading LocalAgreement-2 tail words (<see cref="AgreedTailWordCount"/>), or empty when none exist.
    /// Allocates only when called and <see cref="AgreedTailWordCount"/> &gt; 0.
    /// </summary>
    public string GetAgreedTailWords() =>
        _agreedTailCount > 0 && _lastTailStart + _agreedTailCount <= _currentCount
            ? JoinWords(_current, _lastTailStart, _lastTailStart + _agreedTailCount)
            : string.Empty;

    /// <summary>
    /// Updates the stabilizer with the latest formatted hypothesis for the active segment.
    /// Returns a zero-allocation unchanged snapshot when <paramref name="formattedHypothesis"/> equals the last input.
    /// </summary>
    public DisplayStabilizerSnapshot Update(string formattedHypothesis)
    {
        ArgumentNullException.ThrowIfNull(formattedHypothesis);

        if (string.Equals(formattedHypothesis, _lastInput, StringComparison.Ordinal))
        {
            if (!_hasHeldTailWord)
            {
                return new DisplayStabilizerSnapshot(_cachedCommitted, _cachedTail, _committedCount, CommittedGrew: false, Changed: false, _cachedTailAttached);
            }

            // Release the held last word after 1 unchanged chunk WITHOUT re-running LocalAgreement-2 commit,
            // so a provisional word that only appeared in one decoded hypothesis is never prematurely committed.
            _hasHeldTailWord = false;
            _previousLastWord = _currentCount > 0 ? _current[_currentCount - 1] : string.Empty;
            int releasedEnd = Math.Min(_currentCount, _lastTailStart + MaxTailWords);
            string releasedTail = _lastTailStart < releasedEnd
                ? BuildTailIfChanged(_current, _lastTailStart, releasedEnd, _cachedTail)
                : string.Empty;
            bool releasedTailAttached = _lastBoundarySuffixAtTailStart && releasedTail.Length > 0;
            bool releasedChanged = releasedTailAttached != _cachedTailAttached
                || !string.Equals(releasedTail, _cachedTail, StringComparison.Ordinal);
            _cachedTail = releasedTail;
            _cachedTailAttached = releasedTailAttached;
            return new DisplayStabilizerSnapshot(_cachedCommitted, _cachedTail, _committedCount, CommittedGrew: false, releasedChanged, _cachedTailAttached);
        }

        _lastInput = formattedHypothesis;
        _currentCount = Tokenize(formattedHypothesis, _current, _committed, _committedCount, _previousTail, _previousTailCount, _lastTailStart);
        string currentLastWord = _currentCount > 0 ? _current[_currentCount - 1] : string.Empty;
        // Hold back the final hypothesis word while it may still be growing unless it stayed unchanged from the previous chunk,
        // except when holding would leave an empty segment completely blank (preserves first-chunk ~320 ms TTFT).
        bool wouldLeaveBlank = _committedCount == 0 && _currentCount <= 1;
        bool holdLastWord = _currentCount > 0
            && !wouldLeaveBlank
            && !string.Equals(currentLastWord, _previousLastWord, StringComparison.Ordinal);

        int previousCommitted = _committedCount;
        (int tailStart, string? boundarySuffix) = AlignCommittedEnd(_current, _currentCount);
        bool boundarySuffixAtTailStart = false;
        if (boundarySuffix is not null)
        {
            // A boundary merge consumed the leading prefix of _current[tailStart - 1] inside _committed;
            // keep _committed append-only and surface the unshown suffix as the leading tail token.
            // Glue with no space only when the last committed word has no trailing punctuation (never "buzz,word").
            tailStart--;
            _current[tailStart] = boundarySuffix;
            boundarySuffixAtTailStart = !LastCommittedHasTrailingPunctuation();
        }

        // 1. LocalAgreement-2: extend committed prefix for aligned tail words identical in previous and current chunks,
        //    excluding the last UnstableTailMargin (2) words of the current hypothesis.
        int remainingTail = _currentCount - tailStart;
        int agreeLimit = Math.Min(_previousTailCount, remainingTail - UnstableTailMargin);
        int agreed = 0;
        bool gluedBoundarySuffix = false;
        while (agreed < agreeLimit && (_committedCount < MaxWords || (boundarySuffixAtTailStart && agreed == 0)))
        {
            if (!string.Equals(_previousTail[agreed], _current[tailStart + agreed], StringComparison.Ordinal))
            {
                break;
            }

            if (boundarySuffixAtTailStart && agreed == 0 && _committedCount > 0)
            {
                // Glue the agreed suffix onto the last committed word with no space, preserving strict character-prefix stability.
                _committed[_committedCount - 1] = string.Concat(_committed[_committedCount - 1], _current[tailStart]);
                gluedBoundarySuffix = true;
                boundarySuffixAtTailStart = false;
            }
            else
            {
                _committed[_committedCount] = _current[tailStart + agreed];
                _committedCount++;
            }

            agreed++;
        }

        tailStart += agreed;

        // 2. Enforce tail <= MaxTailWords (3): if a burst or revision leaves > 3 words past the aligned committed end,
        //    commit the oldest words beyond the 3-word tail so every spoken word stays visible and append-only.
        int forcedCommitted = 0;
        while (_currentCount - tailStart > MaxTailWords && (_committedCount < MaxWords || boundarySuffixAtTailStart))
        {
            if (boundarySuffixAtTailStart && _committedCount > 0)
            {
                _committed[_committedCount - 1] = string.Concat(_committed[_committedCount - 1], _current[tailStart]);
                gluedBoundarySuffix = true;
                boundarySuffixAtTailStart = false;
            }
            else
            {
                _committed[_committedCount] = _current[tailStart];
                _committedCount++;
            }

            tailStart++;
            forcedCommitted++;
        }

        int extraAgreed = 0;
        if (!boundarySuffixAtTailStart)
        {
            int prevOffset = agreed + forcedCommitted;
            int safeLimit = Math.Min(_previousTailCount - prevOffset, (_currentCount - 1) - tailStart);
            while (extraAgreed < safeLimit
                && string.Equals(_previousTail[prevOffset + extraAgreed], _current[tailStart + extraAgreed], StringComparison.Ordinal))
            {
                extraAgreed++;
            }
        }

        _agreedTailCount = extraAgreed;
        bool committedGrew = _committedCount > previousCommitted || gluedBoundarySuffix;
        _lastTailStart = tailStart;
        _lastBoundarySuffixAtTailStart = boundarySuffixAtTailStart;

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
        // When holdLastWord is active, withhold the trailing word until another word follows or it stays unchanged next chunk.
        int tailEnd = Math.Min(_currentCount, tailStart + MaxTailWords);
        if (holdLastWord && tailEnd == _currentCount && tailEnd > tailStart)
        {
            tailEnd--;
        }

        _hasHeldTailWord = holdLastWord && tailEnd < _currentCount;
        _previousLastWord = currentLastWord;

        string nextTail = tailStart < tailEnd
            ? BuildTailIfChanged(_current, tailStart, tailEnd, _cachedTail)
            : string.Empty;
        bool nextTailAttached = boundarySuffixAtTailStart && nextTail.Length > 0;

        bool changed = committedGrew
            || nextTailAttached != _cachedTailAttached
            || !string.Equals(nextTail, _cachedTail, StringComparison.Ordinal);
        _cachedCommitted = nextCommitted;
        _cachedTail = nextTail;
        _cachedTailAttached = nextTailAttached;

        return new DisplayStabilizerSnapshot(_cachedCommitted, _cachedTail, _committedCount, committedGrew, changed, _cachedTailAttached);
    }

    /// <summary>
    /// Applies a case/punctuation-only update to the already-committed words (must preserve exact word count
    /// and case-insensitive word sequence; ignored otherwise so committed words are never rewritten).
    /// Words older than <see cref="FormatWindow"/> (<c>i &lt; CommittedWordCount - FormatWindow</c>) are frozen and
    /// keep their existing text verbatim.
    /// </summary>
    public bool TryApplyCommittedFormatting(string formattedCommitted) =>
        TryApplyCommittedSuffixFormatting(startIndex: 0, formattedCommitted);

    /// <summary>
    /// Applies a case/punctuation-only update to the committed suffix starting at <paramref name="startIndex"/>
    /// (<c>O(FormatWindow)</c> work). Only unfrozen slots (<c>slot &gt;= CommittedWordCount - FormatWindow</c>) may change.
    /// </summary>
    public bool TryApplyCommittedSuffixFormatting(int startIndex, string formattedSuffix)
    {
        if (_committedCount == 0
            || startIndex < 0
            || startIndex >= _committedCount
            || string.IsNullOrWhiteSpace(formattedSuffix))
        {
            return false;
        }

        if (startIndex == 0 && string.Equals(formattedSuffix, _cachedCommitted, StringComparison.Ordinal))
        {
            return false;
        }

        int expectedCount = _committedCount - startIndex;
        int tokenIndex = 0;
        ReadOnlySpan<char> span = formattedSuffix.AsSpan();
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

            if (tokenIndex >= expectedCount)
            {
                return false;
            }

            ReadOnlySpan<char> newCore = StripPunctuation(span[start..pos]);
            ReadOnlySpan<char> oldCore = StripPunctuation(_committed[startIndex + tokenIndex].AsSpan());
            if (!newCore.Equals(oldCore, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            tokenIndex++;
        }

        if (tokenIndex != expectedCount)
        {
            return false;
        }

        // Update only unfrozen committed slots (slot >= FrozenWordCount); frozen words keep their text verbatim.
        int freezeEnd = FrozenWordCount;
        bool changed = false;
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

            int slot = startIndex + tokenIndex;
            if (slot >= freezeEnd)
            {
                ReadOnlySpan<char> token = span[start..pos];
                if (!token.Equals(_committed[slot].AsSpan(), StringComparison.Ordinal))
                {
                    _committed[slot] = token.ToString();
                    changed = true;
                }
            }

            tokenIndex++;
        }

        if (!changed)
        {
            return false;
        }

        _cachedCommitted = JoinWords(_committed, 0, _committedCount);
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

        int finalTokenCount = Tokenize(formattedFinal, _finalTokens, _committed, _committedCount, _previousTail, _previousTailCount, _lastTailStart);
        (int alignedStart, string? boundarySuffix) = AlignCommittedEnd(_finalTokens, finalTokenCount);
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

        if (boundarySuffix is not null)
        {
            if (LastCommittedHasTrailingPunctuation())
            {
                _builder.Append(' ');
            }

            _builder.Append(boundarySuffix);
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
        _lastTailStart = 0;
        _agreedTailCount = 0;
        _lastBoundarySuffixAtTailStart = false;
        _currentCount = 0;
        _lastInput = string.Empty;
        _cachedCommitted = string.Empty;
        _cachedTail = string.Empty;
        _cachedTailAttached = false;
        _previousLastWord = string.Empty;
        _hasHeldTailWord = false;
    }

    /// <summary>
    /// Finds the index in <paramref name="hypothesis"/> immediately following the words that correspond to
    /// <c>_committed[0 .. _committedCount - 1]</c>, handling interior merges/splits up to k ≤ 4 (e.g. "A I" -> "AI",
    /// "a b c" -> "abc", "postgres" -> "post gres"), 2-to-2 respaces, and boundary merges where the last 1–3 committed
    /// words form a strict prefix of a merged hypothesis word (e.g. "post | gres" -> "postgres"), with bounded banded DP
    /// and zero heap allocations.
    /// </summary>
    private (int TailStart, string? BoundarySuffix) AlignCommittedEnd(string[] hypothesis, int hypothesisCount)
    {
        if (_committedCount == 0 || hypothesisCount == 0)
        {
            return (0, null);
        }

        // Fast path 1: full committed prefix matches word-for-word (common case; O(committedCount) with interned refs).
        if (_committedCount <= hypothesisCount)
        {
            bool exactPrefix = true;
            for (int k = 0; k < _committedCount; k++)
            {
                if (!WordsCoreEqual(_committed[k], hypothesis[k]))
                {
                    exactPrefix = false;
                    break;
                }
            }

            if (exactPrefix)
            {
                return (_committedCount, null);
            }
        }

        // Fast path 2: exact character-prefix match ignoring spaces, case, and attached punctuation.
        // Handles arbitrary interior/boundary merges, splits, and respaces of any arity (including repeated vocab)
        // in O(total committed chars) time with zero allocations.
        if (TryAlignByCoreCharacters(hypothesis, hypothesisCount, out int charTailStart, out string? charBoundarySuffix))
        {
            return (charTailStart, charBoundarySuffix);
        }

        int cLen = _committedCount;
        int hLimit = Math.Min(hypothesisCount, cLen + AlignmentMaxShift);
        if (hLimit <= 0)
        {
            return (Math.Min(cLen, hypothesisCount), null);
        }

        int[] row0 = _dpRows[0];
        Array.Fill(row0, CostInf, 0, hLimit + 1);
        int initMaxJ = Math.Min(hLimit, AlignmentMaxShift);
        for (int j = 0; j <= initMaxJ; j++)
        {
            row0[j] = j * CostInsertOrDelete;
        }

        for (int i = 1; i <= cLen; i++)
        {
            int[] curr = _dpRows[i % DpRowCount];
            int[] prev1 = _dpRows[(i - 1) % DpRowCount];
            Array.Fill(curr, CostInf, 0, hLimit + 1);

            if (i <= AlignmentMaxShift)
            {
                curr[0] = i * CostInsertOrDelete;
            }

            string cWord = _committed[i - 1];
            ReadOnlySpan<char> cCore = StripPunctuation(cWord.AsSpan());
            int jMin = Math.Max(1, i - AlignmentMaxShift);
            int jMax = Math.Min(hLimit, i + AlignmentMaxShift);

            for (int j = jMin; j <= jMax; j++)
            {
                string hWord = hypothesis[j - 1];
                ReadOnlySpan<char> hCore = StripPunctuation(hWord.AsSpan());
                bool coreEq = (!cCore.IsEmpty && cCore.Equals(hCore, StringComparison.OrdinalIgnoreCase))
                    || string.Equals(cWord, hWord, StringComparison.OrdinalIgnoreCase);

                int best = prev1[j - 1] + (coreEq ? CostMatch : CostSub);

                int del = prev1[j] + CostInsertOrDelete;
                if (del < best)
                {
                    best = del;
                }

                int ins = curr[j - 1] + CostInsertOrDelete;
                if (ins < best)
                {
                    best = ins;
                }

                // k-to-1 interior merge in hypothesis (2 <= k <= MaxMergeArity, e.g., "A I" -> "AI", "a b c" -> "abc").
                if (i >= 2 && !cCore.IsEmpty && cCore.Length < hCore.Length
                    && hCore.EndsWith(cCore, StringComparison.OrdinalIgnoreCase))
                {
                    int sumLen = cCore.Length;
                    int maxK = Math.Min(MaxMergeArity, i);
                    for (int k = 2; k <= maxK; k++)
                    {
                        ReadOnlySpan<char> cPrev = StripPunctuation(_committed[i - k].AsSpan());
                        if (cPrev.IsEmpty)
                        {
                            break;
                        }

                        sumLen += cPrev.Length;
                        if (sumLen > hCore.Length)
                        {
                            break;
                        }

                        if (!hCore.Slice(hCore.Length - sumLen, cPrev.Length).Equals(cPrev, StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }

                        if (sumLen == hCore.Length)
                        {
                            int merge = _dpRows[(i - k) % DpRowCount][j - 1] + ((k - 1) * CostMergeOrSplit);
                            if (merge < best)
                            {
                                best = merge;
                            }

                            break;
                        }
                    }
                }

                // 1-to-k interior split in hypothesis (2 <= k <= MaxMergeArity, e.g., "postgres" -> "post gres").
                if (j >= 2 && !hCore.IsEmpty && hCore.Length < cCore.Length
                    && cCore.EndsWith(hCore, StringComparison.OrdinalIgnoreCase))
                {
                    int sumLen = hCore.Length;
                    int maxK = Math.Min(MaxMergeArity, j);
                    for (int k = 2; k <= maxK; k++)
                    {
                        ReadOnlySpan<char> hPrev = StripPunctuation(hypothesis[j - k].AsSpan());
                        if (hPrev.IsEmpty)
                        {
                            break;
                        }

                        sumLen += hPrev.Length;
                        if (sumLen > cCore.Length)
                        {
                            break;
                        }

                        if (!cCore.Slice(cCore.Length - sumLen, hPrev.Length).Equals(hPrev, StringComparison.OrdinalIgnoreCase))
                        {
                            break;
                        }

                        if (sumLen == cCore.Length)
                        {
                            int split = prev1[j - k] + ((k - 1) * CostMergeOrSplit);
                            if (split < best)
                            {
                                best = split;
                            }

                            break;
                        }
                    }
                }

                // 2-to-2 respace across adjacent words (e.g., "post gres" -> "pos tgres").
                if (i >= 2 && j >= 2 && !coreEq && IsPairConcatCoreEqual(_committed[i - 2], cWord, hypothesis[j - 2], hWord))
                {
                    int respace = _dpRows[(i - 2) % DpRowCount][j - 2] + CostMergeOrSplit;
                    if (respace < best)
                    {
                        best = respace;
                    }
                }

                curr[j] = best;
            }
        }

        // Whole-token end states: committed[0..cLen) aligns to hypothesis[0..j).
        int[] finalRow = _dpRows[cLen % DpRowCount];
        int bestTailStart = 0;
        int bestCost = finalRow[0];
        int bestDist = cLen;
        int bestBoundaryWordIndex = -1;
        int bestSuffixStart = -1;

        for (int j = 1; j <= hLimit; j++)
        {
            int cost = finalRow[j];
            int dist = Math.Abs(j - cLen);
            if (cost < bestCost || (cost == bestCost && (dist < bestDist || (dist == bestDist && j > bestTailStart))))
            {
                bestCost = cost;
                bestDist = dist;
                bestTailStart = j;
            }
        }

        // Boundary-merge end states: the last k committed words (1 <= k < MaxMergeArity) form a strict core-prefix
        // of hypothesis[j] (e.g., committed "post" + tail "gres" merged into hypothesis "postgres").
        int boundaryMaxJ = Math.Min(hypothesisCount - 1, hLimit);
        int maxBoundaryK = Math.Min(MaxMergeArity - 1, cLen);
        for (int k = 1; k <= maxBoundaryK; k++)
        {
            int[] prevKRow = _dpRows[(cLen - k) % DpRowCount];
            int mergePenalty = k * CostMergeOrSplit;
            for (int j = 0; j <= boundaryMaxJ; j++)
            {
                int baseCost = prevKRow[j];
                if (baseCost >= CostInf || baseCost + mergePenalty > bestCost)
                {
                    continue;
                }

                if (!TryGetBoundarySuffixStart(_committed, cLen - k, k, hypothesis[j], out int suffixStart))
                {
                    continue;
                }

                int cost = baseCost + mergePenalty;
                int dist = Math.Abs((j + 1) - cLen);
                if (cost < bestCost || (cost == bestCost && bestSuffixStart >= 0 && dist < bestDist))
                {
                    bestCost = cost;
                    bestDist = dist;
                    bestTailStart = j + 1;
                    bestBoundaryWordIndex = j;
                    bestSuffixStart = suffixStart;
                }
            }
        }

        if (bestCost >= CostInf)
        {
            return (Math.Min(cLen, hypothesisCount), null);
        }

        if (bestSuffixStart >= 0)
        {
            ReadOnlySpan<char> suffixSpan = hypothesis[bestBoundaryWordIndex].AsSpan(bestSuffixStart);
            string suffix = _previousTailCount > 0 && suffixSpan.Equals(_previousTail[0].AsSpan(), StringComparison.Ordinal)
                ? _previousTail[0]
                : suffixSpan.ToString();
            return (bestTailStart, suffix);
        }

        return (bestTailStart, null);
    }

    private bool TryAlignByCoreCharacters(
        string[] hypothesis,
        int hypothesisCount,
        out int tailStart,
        out string? boundarySuffix) =>
        TryAlignPrefixByCoreCharacters(
            _committed,
            _committedCount,
            hypothesis,
            hypothesisCount,
            _previousTailCount > 0 ? _previousTail[0] : null,
            out tailStart,
            out boundarySuffix);

    /// <summary>
    /// Exact character-prefix alignment ignoring whitespace, letter case, and attached punctuation.
    /// Shared by display stabilization and soft-endpoint raw-offset slicing so beam re-segmentation
    /// across an offset never drops or duplicates words.
    /// </summary>
    internal static bool TryAlignPrefixByCoreCharacters(
        string[] prefix,
        int prefixCount,
        string[] hypothesis,
        int hypothesisCount,
        string? reusableFirstTail,
        out int tailStart,
        out string? boundarySuffix)
    {
        tailStart = 0;
        boundarySuffix = null;

        int hIdx = 0;
        int hCoreStart = 0;
        int hCoreEnd = 0;
        int hPos = 0;

        for (int cIdx = 0; cIdx < prefixCount; cIdx++)
        {
            ReadOnlySpan<char> cCore = StripPunctuation(prefix[cIdx].AsSpan());
            if (cCore.IsEmpty)
            {
                return false;
            }

            for (int cPos = 0; cPos < cCore.Length; cPos++)
            {
                while (hPos >= hCoreEnd)
                {
                    if (hIdx >= hypothesisCount)
                    {
                        return false;
                    }

                    ReadOnlySpan<char> nextSpan = hypothesis[hIdx].AsSpan();
                    GetCoreBounds(nextSpan, out hCoreStart, out hCoreEnd);
                    hIdx++;
                    if (hCoreStart >= hCoreEnd)
                    {
                        return false;
                    }

                    hPos = hCoreStart;
                }

                char cChar = cCore[cPos];
                char hChar = hypothesis[hIdx - 1][hPos];
                if (cChar != hChar && char.ToUpperInvariant(cChar) != char.ToUpperInvariant(hChar))
                {
                    return false;
                }

                hPos++;
            }
        }

        tailStart = hIdx;
        if (hIdx > 0 && hPos < hCoreEnd)
        {
            ReadOnlySpan<char> suffixSpan = hypothesis[hIdx - 1].AsSpan(hPos);
            boundarySuffix = reusableFirstTail is not null && suffixSpan.Equals(reusableFirstTail.AsSpan(), StringComparison.Ordinal)
                ? reusableFirstTail
                : suffixSpan.ToString();
        }

        return true;
    }

    internal static void GetCoreBounds(ReadOnlySpan<char> span, out int coreStart, out int coreEnd)
    {
        coreStart = 0;
        while (coreStart < span.Length && IsAttachedPunctuation(span[coreStart]))
        {
            coreStart++;
        }

        coreEnd = span.Length;
        while (coreEnd > coreStart && IsAttachedPunctuation(span[coreEnd - 1]))
        {
            coreEnd--;
        }
    }

    private static bool WordsCoreEqual(string a, string b)
    {
        if (ReferenceEquals(a, b) || string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        ReadOnlySpan<char> coreA = StripPunctuation(a.AsSpan());
        ReadOnlySpan<char> coreB = StripPunctuation(b.AsSpan());
        return !coreA.IsEmpty && coreA.Equals(coreB, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPairConcatCoreEqual(string c1, string c2, string h1, string h2)
    {
        ReadOnlySpan<char> ca = StripPunctuation(c1.AsSpan());
        ReadOnlySpan<char> cb = StripPunctuation(c2.AsSpan());
        ReadOnlySpan<char> ha = StripPunctuation(h1.AsSpan());
        ReadOnlySpan<char> hb = StripPunctuation(h2.AsSpan());

        int total = ca.Length + cb.Length;
        if (ca.IsEmpty || cb.IsEmpty || ha.IsEmpty || hb.IsEmpty || total != ha.Length + hb.Length)
        {
            return false;
        }

        for (int idx = 0; idx < total; idx++)
        {
            char cChar = idx < ca.Length ? ca[idx] : cb[idx - ca.Length];
            char hChar = idx < ha.Length ? ha[idx] : hb[idx - ha.Length];
            if (char.ToUpperInvariant(cChar) != char.ToUpperInvariant(hChar))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryGetBoundarySuffixStart(
        string[] committed,
        int startIndex,
        int count,
        string hWord,
        out int suffixStart)
    {
        suffixStart = -1;
        ReadOnlySpan<char> hSpan = hWord.AsSpan();
        GetCoreBounds(hSpan, out int hCoreStart, out int hCoreEnd);
        ReadOnlySpan<char> hCore = hSpan[hCoreStart..hCoreEnd];
        if (hCore.IsEmpty)
        {
            return false;
        }

        int offset = 0;
        for (int idx = 0; idx < count; idx++)
        {
            ReadOnlySpan<char> cCore = StripPunctuation(committed[startIndex + idx].AsSpan());
            if (cCore.IsEmpty || offset + cCore.Length >= hCore.Length)
            {
                return false;
            }

            if (!hCore.Slice(offset, cCore.Length).Equals(cCore, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            offset += cCore.Length;
        }

        suffixStart = hCoreStart + offset;
        return true;
    }

    private static int Tokenize(
        string text,
        string[] destination,
        string[] committed,
        int committedCount,
        string[] previousTail,
        int previousTailCount,
        int lastTailStart)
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
            else if (count >= lastTailStart
                && count - lastTailStart < previousTailCount
                && token.Equals(previousTail[count - lastTailStart].AsSpan(), StringComparison.Ordinal))
            {
                destination[count] = previousTail[count - lastTailStart];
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
        GetCoreBounds(span, out int start, out int end);
        return span[start..end];
    }

    private bool LastCommittedHasTrailingPunctuation() =>
        _committedCount > 0
        && _committed[_committedCount - 1].Length > 0
        && IsAttachedPunctuation(_committed[_committedCount - 1][^1]);

    private static bool IsAttachedPunctuation(char c) =>
        c is '.' or ',' or '?' or '!' or ';' or ':' or '"' or '(' or ')' or '[' or ']' or '\u201C' or '\u201D' or '\u2026';
}
