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

    private readonly string[] _committed = new string[MaxWords];
    private readonly string[] _previous = new string[MaxWords];
    private readonly string[] _current = new string[MaxWords];
    private readonly StringBuilder _builder = new(256);

    private int _committedCount;
    private int _previousCount;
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
        _currentCount = Tokenize(formattedHypothesis, _current, _previous, _previousCount, _committed, _committedCount);

        int previousCommitted = _committedCount;

        // 1. LocalAgreement-2: extend committed prefix for words identical in previous and current chunks,
        //    excluding the last UnstableTailMargin (2) words of the current hypothesis.
        int agreeLimit = Math.Min(_previousCount, _currentCount - UnstableTailMargin);
        int candidate = _committedCount;
        while (candidate < agreeLimit && candidate < MaxWords)
        {
            if (!string.Equals(_previous[candidate], _current[candidate], StringComparison.Ordinal))
            {
                break;
            }

            _committed[candidate] = _current[candidate];
            candidate++;
        }

        _committedCount = candidate;

        // 2. Enforce tail <= MaxTailWords (3): if a burst or revision leaves > 3 words past _committedCount,
        //    commit the oldest words beyond the 3-word tail so every spoken word stays visible and append-only.
        int minCommittedForTailBound = Math.Min(_currentCount - MaxTailWords, MaxWords);
        while (_committedCount < minCommittedForTailBound)
        {
            _committed[_committedCount] = _current[_committedCount];
            _committedCount++;
        }

        bool committedGrew = _committedCount > previousCommitted;

        // Snapshot _current -> _previous for the next chunk's LocalAgreement-2 comparison (no array allocation).
        for (int i = 0; i < _currentCount; i++)
        {
            _previous[i] = _current[i];
        }

        if (_previousCount > _currentCount)
        {
            Array.Clear(_previous, _currentCount, _previousCount - _currentCount);
        }

        _previousCount = _currentCount;

        string nextCommitted = committedGrew ? JoinWords(_committed, 0, _committedCount) : _cachedCommitted;

        // Build tail from _current[_committedCount .. _currentCount) (guaranteed <= MaxTailWords when _currentCount <= MaxWords).
        int tailStart = _committedCount;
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
    /// committed words (indices <c>0 .. CommittedWordCount - 1</c>) and appending any flushed tail words beyond
    /// <see cref="CommittedWordCount"/>, ensuring zero committed-word rewrites at utterance endpoints.
    /// </summary>
    public string BuildFinalText(string formattedFinal)
    {
        ArgumentNullException.ThrowIfNull(formattedFinal);
        if (_committedCount == 0 || string.IsNullOrWhiteSpace(formattedFinal))
        {
            return formattedFinal;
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

            if (wordIndex >= _committedCount)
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

        if (_previousCount > 0)
        {
            Array.Clear(_previous, 0, _previousCount);
        }

        if (_currentCount > 0)
        {
            Array.Clear(_current, 0, _currentCount);
        }

        _committedCount = 0;
        _previousCount = 0;
        _currentCount = 0;
        _lastInput = string.Empty;
        _cachedCommitted = string.Empty;
        _cachedTail = string.Empty;
    }

    private static int Tokenize(
        string text,
        string[] destination,
        string[] previous,
        int previousCount,
        string[] committed,
        int committedCount)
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
            if (count < previousCount && token.Equals(previous[count].AsSpan(), StringComparison.Ordinal))
            {
                destination[count] = previous[count];
            }
            else if (count < committedCount && token.Equals(committed[count].AsSpan(), StringComparison.Ordinal))
            {
                destination[count] = committed[count];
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
