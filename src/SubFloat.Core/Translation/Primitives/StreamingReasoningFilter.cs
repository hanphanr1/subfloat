using System.Text;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>
/// Stateful, O(N), bounded-memory streaming stripper for reasoning blocks
/// (<c>&lt;think&gt;...&lt;/think&gt;</c>, <c>&lt;thinking&gt;</c>, <c>&lt;thought&gt;</c>,
/// <c>&lt;reasoning&gt;</c>, <c>&lt;analysis&gt;</c>) across arbitrary SSE chunk boundaries.
/// Handles split tags (even 1 character per chunk), nested blocks, multiple blocks, self-closing tags,
/// attributes, and unclosed trailing blocks so zero reasoning tokens ever leak into captions.
/// </summary>
public sealed class StreamingReasoningFilter
{
    private const int MaxTagCandidateChars = 140;
    private const int MaxClosingTagPaddingChars = 16;

    private static readonly string[] ReasoningTagNames =
    [
        "think",
        "thinking",
        "thought",
        "reasoning",
        "analysis",
    ];

    private readonly char[] _tagBuffer = new char[MaxTagCandidateChars];
    private int _tagLength;
    private bool _inTagCandidate;
    private int _depth;
    private bool _hasEmittedVisible;

    /// <summary>True when currently inside one or more unclosed reasoning blocks.</summary>
    public bool IsInsideReasoningBlock => _depth > 0;

    /// <summary>
    /// Feeds <paramref name="chunk"/> into the filter and appends only visible non-reasoning characters
    /// to <paramref name="visibleOutput"/>. If an orphan closing reasoning tag (such as <c>&lt;/think&gt;</c>
    /// from a pre-opened prompt template) arrives at nesting depth 0, <paramref name="visibleOutput"/> is
    /// cleared so zero pre-tag reasoning text leaks.
    /// </summary>
    public void Append(ReadOnlySpan<char> chunk, StringBuilder visibleOutput) =>
        Append(chunk, visibleOutput, out _);

    /// <summary>
    /// Feeds <paramref name="chunk"/> into the filter and reports via <paramref name="retracted"/> whether
    /// an orphan closing reasoning tag cleared previously emitted text in <paramref name="visibleOutput"/>.
    /// </summary>
    public void Append(ReadOnlySpan<char> chunk, StringBuilder visibleOutput, out bool retracted)
    {
        ArgumentNullException.ThrowIfNull(visibleOutput);
        retracted = false;

        for (int i = 0; i < chunk.Length; i++)
        {
            if (ProcessChar(chunk[i], visibleOutput))
            {
                retracted = true;
            }
        }
    }

    /// <summary>
    /// Completes the stream and flushes any buffered non-reasoning literal characters to <paramref name="visibleOutput"/>.
    /// Anything inside an unclosed reasoning block or a truncated reasoning tag prefix is discarded.
    /// </summary>
    public void Flush(StringBuilder visibleOutput)
    {
        ArgumentNullException.ThrowIfNull(visibleOutput);

        if (_inTagCandidate)
        {
            if (_depth == 0)
            {
                ReadOnlySpan<char> buffered = _tagBuffer.AsSpan(0, _tagLength);
                if (!LooksLikeTruncatedReasoningTag(buffered))
                {
                    EmitVisibleSpan(buffered, visibleOutput);
                }
            }

            _inTagCandidate = false;
            _tagLength = 0;
        }
    }

    /// <summary>Resets all state so the filter instance can be reused across requests without reallocation.</summary>
    public void Reset()
    {
        _tagLength = 0;
        _inTagCandidate = false;
        _depth = 0;
        _hasEmittedVisible = false;
    }

    /// <summary>Convenience helper that filters a complete string in one call.</summary>
    public static string Strip(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        var filter = new StreamingReasoningFilter();
        var sb = new StringBuilder(raw.Length);
        filter.Append(raw.AsSpan(), sb);
        filter.Flush(sb);
        return sb.ToString();
    }

    private bool ProcessChar(char c, StringBuilder visibleOutput)
    {
        if (!_inTagCandidate)
        {
            if (c == '<')
            {
                _inTagCandidate = true;
                _tagBuffer[0] = '<';
                _tagLength = 1;
                return false;
            }

            if (_depth == 0)
            {
                EmitVisibleChar(c, visibleOutput);
            }

            return false;
        }

        // Already buffering a '<...' tag candidate.
        if (c == '<')
        {
            // A reasoning tag cannot contain another '<'; flush the previous literal candidate and start a new one.
            if (_depth == 0)
            {
                EmitVisibleSpan(_tagBuffer.AsSpan(0, _tagLength), visibleOutput);
            }

            _tagBuffer[0] = '<';
            _tagLength = 1;
            return false;
        }

        if (_tagLength >= MaxTagCandidateChars)
        {
            if (_depth == 0)
            {
                EmitVisibleSpan(_tagBuffer.AsSpan(0, _tagLength), visibleOutput);
                EmitVisibleChar(c, visibleOutput);
            }

            _inTagCandidate = false;
            _tagLength = 0;
            return false;
        }

        _tagBuffer[_tagLength++] = c;
        TagMatchKind match = ClassifyTagCandidate(_tagBuffer.AsSpan(0, _tagLength));
        switch (match)
        {
            case TagMatchKind.Partial:
                return false;

            case TagMatchKind.CompleteOpen:
                _depth++;
                _inTagCandidate = false;
                _tagLength = 0;
                return false;

            case TagMatchKind.CompleteClose:
                _inTagCandidate = false;
                _tagLength = 0;
                if (_depth > 0)
                {
                    _depth--;
                    return false;
                }

                // Pre-opened reasoning template (e.g., "<think>" injected in prompt):
                // retract everything emitted before the orphan closing tag so zero reasoning leaks.
                bool hadVisible = visibleOutput.Length > 0 || _hasEmittedVisible;
                visibleOutput.Clear();
                _hasEmittedVisible = false;
                return hadVisible;

            case TagMatchKind.CompleteSelfClosing:
                _inTagCandidate = false;
                _tagLength = 0;
                return false;

            case TagMatchKind.NotReasoningTag:
                if (_depth == 0)
                {
                    EmitVisibleSpan(_tagBuffer.AsSpan(0, _tagLength), visibleOutput);
                }

                _inTagCandidate = false;
                _tagLength = 0;
                return false;

            default:
                return false;
        }
    }

    private void EmitVisibleChar(char c, StringBuilder visibleOutput)
    {
        if (!_hasEmittedVisible && char.IsWhiteSpace(c))
        {
            return;
        }

        _hasEmittedVisible = true;
        visibleOutput.Append(c);
    }

    private void EmitVisibleSpan(ReadOnlySpan<char> span, StringBuilder visibleOutput)
    {
        for (int i = 0; i < span.Length; i++)
        {
            EmitVisibleChar(span[i], visibleOutput);
        }
    }

    private static bool LooksLikeTruncatedReasoningTag(ReadOnlySpan<char> buffered)
    {
        // "<" alone or "<t" could be literal math/text; discard truncated tags that already carry a full
        // reasoning tag name (e.g. "<think", "</think", "<think lang=").
        if (buffered.Length < 6 || buffered[0] != '<')
        {
            return false;
        }

        int pos = buffered[1] == '/' ? 2 : 1;
        int nameStart = pos;
        while (pos < buffered.Length && char.IsAsciiLetter(buffered[pos]))
        {
            pos++;
        }

        return IsExactReasoningTagName(buffered.Slice(nameStart, pos - nameStart));
    }

    private static TagMatchKind ClassifyTagCandidate(ReadOnlySpan<char> buf)
    {
        if (buf.Length == 0 || buf[0] != '<')
        {
            return TagMatchKind.NotReasoningTag;
        }

        if (buf.Length == 1)
        {
            return TagMatchKind.Partial;
        }

        int pos = 1;
        bool isClosing = false;
        if (buf[pos] == '/')
        {
            isClosing = true;
            pos++;
            if (pos == buf.Length)
            {
                return TagMatchKind.Partial;
            }
        }

        int nameStart = pos;
        while (pos < buf.Length && char.IsAsciiLetter(buf[pos]))
        {
            pos++;
        }

        ReadOnlySpan<char> name = buf.Slice(nameStart, pos - nameStart);
        if (name.IsEmpty)
        {
            return TagMatchKind.NotReasoningTag;
        }

        if (pos == buf.Length)
        {
            return IsReasoningTagPrefix(name) ? TagMatchKind.Partial : TagMatchKind.NotReasoningTag;
        }

        if (!IsExactReasoningTagName(name))
        {
            return TagMatchKind.NotReasoningTag;
        }

        char delimiter = buf[pos];
        if (delimiter == '>')
        {
            return isClosing ? TagMatchKind.CompleteClose : TagMatchKind.CompleteOpen;
        }

        if (!isClosing && delimiter == '/')
        {
            if (pos + 1 == buf.Length)
            {
                return TagMatchKind.Partial;
            }

            return buf[pos + 1] == '>' ? TagMatchKind.CompleteSelfClosing : TagMatchKind.NotReasoningTag;
        }

        if (delimiter is not (' ' or '\t' or '\r' or '\n'))
        {
            return TagMatchKind.NotReasoningTag;
        }

        int attrStart = pos;
        int maxAfterName = isClosing ? MaxClosingTagPaddingChars : (MaxTagCandidateChars - attrStart);
        while (pos < buf.Length)
        {
            char c = buf[pos];
            if (c == '>')
            {
                if (!isClosing && buf[pos - 1] == '/')
                {
                    return TagMatchKind.CompleteSelfClosing;
                }

                return isClosing ? TagMatchKind.CompleteClose : TagMatchKind.CompleteOpen;
            }

            if (isClosing ? c is not (' ' or '\t') : c == '<')
            {
                return TagMatchKind.NotReasoningTag;
            }

            if (pos - attrStart >= maxAfterName)
            {
                return TagMatchKind.NotReasoningTag;
            }

            pos++;
        }

        return TagMatchKind.Partial;
    }

    private static bool IsReasoningTagPrefix(ReadOnlySpan<char> candidate)
    {
        for (int i = 0; i < ReasoningTagNames.Length; i++)
        {
            if (ReasoningTagNames[i].AsSpan().StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExactReasoningTagName(ReadOnlySpan<char> name)
    {
        for (int i = 0; i < ReasoningTagNames.Length; i++)
        {
            if (name.Equals(ReasoningTagNames[i], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private enum TagMatchKind
    {
        Partial,
        CompleteOpen,
        CompleteClose,
        CompleteSelfClosing,
        NotReasoningTag,
    }
}
