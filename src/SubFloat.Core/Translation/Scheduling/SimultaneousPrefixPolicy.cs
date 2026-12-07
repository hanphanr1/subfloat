using System.Text;
using SubFloat.Core.Text;

namespace SubFloat.Core.Translation.Scheduling;

/// <summary>Reason why <see cref="SimultaneousPrefixPolicy"/> committed a stable prefix for translation.</summary>
public enum PrefixCommitReason
{
    None,
    Punctuation,
    WordCadence,
    Dwell,
}

/// <summary>
/// Allocation-free commit decision returned by <see cref="SimultaneousPrefixPolicy.Evaluate"/>.
/// Offsets refer to the input span passed to <see cref="SimultaneousPrefixPolicy.Evaluate"/>.
/// </summary>
public readonly record struct PrefixCommitDecision(
    bool ShouldCommit,
    bool ShouldArmDwell,
    PrefixCommitReason Reason,
    int PrefixStart,
    int PrefixLength,
    int PrefixUnits)
{
    public static PrefixCommitDecision Ignore => default;
}

/// <summary>
/// Deterministic, zero-allocation stable-prefix commit policy for simultaneous streaming translation.
/// Extracts a translatable prefix from evolving ASR partial text when any of three boundaries is reached:
/// (1) a clause/sentence punctuation boundary with meaningful content before it,
/// (2) a word-count (or CJK character-unit) cadence since the last committed prefix, or
/// (3) a short pause/dwell boundary after partial text stops changing.
/// Never commits an unstable trailing partial word when a preceding word boundary exists, and never
/// re-commits the exact same prefix twice.
/// </summary>
public static class SimultaneousPrefixPolicy
{
    /// <summary>Pause/dwell duration after which an unchanged partial with enough new units commits.</summary>
    public static readonly TimeSpan DwellDuration = TimeSpan.FromMilliseconds(500);

    /// <summary>Minimum new words/units before a clause or sentence punctuation boundary commits.</summary>
    public const int PunctuationMinUnits = 3;

    /// <summary>Minimum new non-whitespace characters before a punctuation boundary commits (covers long compound terms).</summary>
    public const int PunctuationMinChars = 12;

    /// <summary>Minimum new words since the previous commit for space-delimited languages.</summary>
    public const int WordCadenceUnits = 6;

    /// <summary>Minimum new character units since the previous commit for CJK character-unit languages.</summary>
    public const int CjkCadenceUnits = 8;

    /// <summary>Minimum new words/units required to commit on a pause/dwell boundary.</summary>
    public const int DwellMinUnits = 3;

    /// <summary>
    /// Evaluates <paramref name="partialText"/> against the previously committed prefix without allocating.
    /// <paramref name="dwellMinUnits"/> overrides <see cref="DwellMinUnits"/> (at least 1).
    /// </summary>
    public static PrefixCommitDecision Evaluate(
        ReadOnlySpan<char> partialText,
        ReadOnlySpan<char> lastCommittedPrefix,
        int lastCommittedUnits,
        string? sourceLanguage,
        bool dwellElapsed,
        int dwellMinUnits = DwellMinUnits)
    {
        dwellMinUnits = Math.Max(1, dwellMinUnits);
        if (partialText.IsEmpty)
        {
            return PrefixCommitDecision.Ignore;
        }

        int start = 0;
        while (start < partialText.Length)
        {
            Rune.DecodeFromUtf16(partialText[start..], out Rune r, out int len);
            if (!Rune.IsWhiteSpace(r))
            {
                break;
            }

            start += len;
        }

        if (start >= partialText.Length)
        {
            return PrefixCommitDecision.Ignore;
        }

        int trimmedEnd = partialText.Length;
        while (trimmedEnd > start)
        {
            Rune.DecodeLastFromUtf16(partialText[start..trimmedEnd], out Rune r, out int len);
            if (!Rune.IsWhiteSpace(r))
            {
                break;
            }

            trimmedEnd -= len;
        }

        bool endsWithWhitespace = trimmedEnd < partialText.Length;
        ReadOnlySpan<char> trimmed = partialText[start..trimmedEnd];
        bool isCharLang = TextUnits.IsCharacterLanguage(sourceLanguage);
        int cadenceThreshold = isCharLang ? CjkCadenceUnits : WordCadenceUnits;

        int totalUnits = 0;
        int totalNonWsChars = 0;
        bool insideWord = false;

        int lastCompletedTokenEnd = 0;
        int lastStableBoundaryEnd = 0;
        int lastStableBoundaryUnits = 0;
        bool trailingTokenIsAsciiWord = false;

        int lastPunctEnd = 0;
        int lastPunctUnits = 0;
        int lastPunctNonWsChars = 0;

        int pos = 0;
        while (pos < trimmed.Length)
        {
            Rune.DecodeFromUtf16(trimmed[pos..], out Rune rune, out int len);
            int nextPos = pos + len;

            if (Rune.IsWhiteSpace(rune))
            {
                if (lastCompletedTokenEnd > lastStableBoundaryEnd)
                {
                    lastStableBoundaryEnd = lastCompletedTokenEnd;
                    lastStableBoundaryUnits = totalUnits;
                }

                insideWord = false;
                trailingTokenIsAsciiWord = false;
                pos = nextPos;
                continue;
            }

            if (Rune.IsLetterOrDigit(rune))
            {
                if (isCharLang || !insideWord)
                {
                    totalUnits++;
                    insideWord = true;
                }

                trailingTokenIsAsciiWord = rune.Value < 0x80;
            }
            else if (!IsClausePunctuation(rune) && !IsClosingWrapper(rune))
            {
                trailingTokenIsAsciiWord = false;
            }

            bool isPunct = IsClausePunctuation(rune);
            if (!isPunct)
            {
                totalNonWsChars++;
            }

            lastCompletedTokenEnd = nextPos;

            if (isPunct && IsBoundaryPunctuation(trimmed, rune, nextPos, out int punctEnd))
            {
                lastPunctEnd = punctEnd;
                lastPunctUnits = totalUnits;
                lastPunctNonWsChars = totalNonWsChars;
                trailingTokenIsAsciiWord = false;
            }

            pos = nextPos;
        }

        if (totalUnits == 0)
        {
            return PrefixCommitDecision.Ignore;
        }

        // Determine the stable word-boundary prefix that excludes any mid-edit trailing partial word.
        int stableEnd;
        int stableUnits;
        if (endsWithWhitespace || lastPunctEnd == trimmed.Length)
        {
            stableEnd = trimmed.Length;
            stableUnits = totalUnits;
        }
        else if (isCharLang)
        {
            if (lastStableBoundaryEnd > 0 && trailingTokenIsAsciiWord)
            {
                stableEnd = lastStableBoundaryEnd;
                stableUnits = lastStableBoundaryUnits;
            }
            else
            {
                stableEnd = trimmed.Length;
                stableUnits = totalUnits;
            }
        }
        else if (lastStableBoundaryEnd > 0)
        {
            stableEnd = lastStableBoundaryEnd;
            stableUnits = lastStableBoundaryUnits;
        }
        else
        {
            stableEnd = 0;
            stableUnits = 0;
        }

        // 1. Clause/sentence punctuation boundary (unless enough stable words follow it to warrant committing further).
        if (lastPunctEnd > 0 && lastPunctUnits > lastCommittedUnits)
        {
            ReadOnlySpan<char> punctCandidate = trimmed[..lastPunctEnd];
            if (!punctCandidate.Equals(lastCommittedPrefix, StringComparison.Ordinal))
            {
                int newPunctUnits = lastPunctUnits - lastCommittedUnits;
                int newPunctChars = lastPunctNonWsChars - CountNonWhitespaceNonPunctChars(lastCommittedPrefix);
                bool meaningfulPunct = newPunctUnits >= PunctuationMinUnits
                    || (newPunctUnits >= 1 && newPunctChars >= PunctuationMinChars);

                if (meaningfulPunct)
                {
                    bool cadencePastPunct = stableEnd > lastPunctEnd
                        && (stableUnits - lastPunctUnits) >= cadenceThreshold
                        && !trimmed[..stableEnd].Equals(lastCommittedPrefix, StringComparison.Ordinal);

                    if (cadencePastPunct)
                    {
                        return new PrefixCommitDecision(
                            ShouldCommit: true,
                            ShouldArmDwell: false,
                            PrefixCommitReason.WordCadence,
                            start,
                            stableEnd,
                            stableUnits);
                    }

                    return new PrefixCommitDecision(
                        ShouldCommit: true,
                        ShouldArmDwell: false,
                        PrefixCommitReason.Punctuation,
                        start,
                        lastPunctEnd,
                        lastPunctUnits);
                }
            }
        }

        // 2. Word-count (or CJK char-unit) cadence boundary on the stable prefix.
        if (stableEnd > 0 && (stableUnits - lastCommittedUnits) >= cadenceThreshold)
        {
            ReadOnlySpan<char> stableCandidate = trimmed[..stableEnd];
            if (!stableCandidate.Equals(lastCommittedPrefix, StringComparison.Ordinal))
            {
                return new PrefixCommitDecision(
                    ShouldCommit: true,
                    ShouldArmDwell: false,
                    PrefixCommitReason.WordCadence,
                    start,
                    stableEnd,
                    stableUnits);
            }
        }

        // 3. Pause/dwell boundary once partial text stays unchanged for DwellDuration.
        int newTotalUnits = totalUnits - lastCommittedUnits;
        if (newTotalUnits >= dwellMinUnits && !trimmed.Equals(lastCommittedPrefix, StringComparison.Ordinal))
        {
            if (dwellElapsed)
            {
                return new PrefixCommitDecision(
                    ShouldCommit: true,
                    ShouldArmDwell: false,
                    PrefixCommitReason.Dwell,
                    start,
                    trimmed.Length,
                    totalUnits);
            }

            return new PrefixCommitDecision(
                ShouldCommit: false,
                ShouldArmDwell: true,
                PrefixCommitReason.None,
                0,
                0,
                totalUnits);
        }

        return PrefixCommitDecision.Ignore;
    }

    /// <summary>
    /// Slices the committed prefix from <paramref name="source"/>, avoiding any allocation when the slice equals the full string.
    /// </summary>
    public static string SlicePrefix(string source, PrefixCommitDecision decision)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!decision.ShouldCommit || decision.PrefixLength <= 0)
        {
            return string.Empty;
        }

        return decision.PrefixStart == 0 && decision.PrefixLength == source.Length
            ? source
            : source.Substring(decision.PrefixStart, decision.PrefixLength);
    }

    private static bool IsClausePunctuation(Rune rune) => rune.Value switch
    {
        '.' or '?' or '!' or ',' or ';' or ':' => true,
        '\u2014' => true, // em-dash —
        '\u2026' => true, // horizontal ellipsis …
        '\u3001' => true, // ideographic comma 、
        '\u3002' => true, // ideographic full stop 。
        '\uFF01' => true, // fullwidth ！
        '\uFF0C' => true, // fullwidth ，
        '\uFF1A' => true, // fullwidth ：
        '\uFF1B' => true, // fullwidth ；
        '\uFF1F' => true, // fullwidth ？
        _ => false,
    };

    private static bool IsUnconditionalBoundaryPunctuation(Rune rune) => rune.Value switch
    {
        '\u2014' or '\u2026' or '\u3001' or '\u3002' or '\uFF01' or '\uFF0C' or '\uFF1A' or '\uFF1B' or '\uFF1F' => true,
        _ => false,
    };

    private static bool IsClosingWrapper(Rune rune) => rune.Value switch
    {
        '"' or '\'' or ')' or ']' or '\u201D' or '\u2019' or '\u300D' or '\u300F' or '\uFF09' => true,
        _ => false,
    };

    private static bool IsBoundaryPunctuation(ReadOnlySpan<char> trimmed, Rune rune, int nextPos, out int boundaryEnd)
    {
        boundaryEnd = nextPos;
        if (IsUnconditionalBoundaryPunctuation(rune))
        {
            return true;
        }

        // ASCII punctuation (., ?, !, ,, ;, :) is a clause boundary only at end of text or before whitespace
        // (optionally after a closing quote/bracket), avoiding splits inside "2.5", "Node.js", "1,000", or "10:30".
        int scan = nextPos;
        while (scan < trimmed.Length)
        {
            Rune.DecodeFromUtf16(trimmed[scan..], out Rune nextRune, out int len);
            if (IsClosingWrapper(nextRune))
            {
                scan += len;
                continue;
            }

            if (Rune.IsWhiteSpace(nextRune))
            {
                boundaryEnd = scan;
                return true;
            }

            return false;
        }

        boundaryEnd = scan;
        return true;
    }

    private static int CountNonWhitespaceNonPunctChars(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty)
        {
            return 0;
        }

        int count = 0;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (!Rune.IsWhiteSpace(rune) && !IsClausePunctuation(rune))
            {
                count++;
            }
        }

        return count;
    }
}
