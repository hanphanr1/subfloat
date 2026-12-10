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

    /// <summary>
    /// Hard minimum total stable words required before any unpunctuated partial prefix may commit for translation
    /// (blocks isolated 1-2 word fragments).
    /// </summary>
    public const int MinStandalonePartialUnits = 3;

    /// <summary>Hard minimum total character units required before an unpunctuated CJK partial may commit.</summary>
    public const int MinStandalonePartialCjkUnits = 6;

    /// <summary>Minimum new words since the previous commit for space-delimited languages (remote streaming default).</summary>
    public const int WordCadenceUnits = 6;

    /// <summary>Minimum new words since the previous commit for single-slot local MT to cut partial CPU contention.</summary>
    public const int LocalWordCadenceUnits = 8;

    /// <summary>Minimum new character units since the previous commit for CJK character-unit languages.</summary>
    public const int CjkCadenceUnits = 8;

    /// <summary>Minimum new words/units required to commit on a pause/dwell boundary.</summary>
    public const int DwellMinUnits = 3;

    /// <summary>Minimum new words/units required on subsequent unpunctuated dwell commits for single-slot local MT.</summary>
    public const int LocalSubsequentDwellMinUnits = 4;

    /// <summary>Hard floor on new words/units required to commit on a dwell boundary even when overridden by a caller.</summary>
    public const int MinDwellGrowthUnits = 3;

    /// <summary>
    /// Evaluates <paramref name="partialText"/> against the previously committed prefix without allocating.
    /// <paramref name="dwellMinUnits"/> overrides <see cref="DwellMinUnits"/> (clamped to at least
    /// <see cref="MinDwellGrowthUnits"/>; the first unpunctuated commit of an utterance still requires at least
    /// <see cref="MinStandalonePartialUnits"/> words or <see cref="MinStandalonePartialCjkUnits"/> CJK units).
    /// <paramref name="wordCadenceUnits"/> overrides <see cref="WordCadenceUnits"/> for space-delimited languages
    /// (clamped to at least <see cref="WordCadenceUnits"/>).
    /// </summary>
    public static PrefixCommitDecision Evaluate(
        ReadOnlySpan<char> partialText,
        ReadOnlySpan<char> lastCommittedPrefix,
        int lastCommittedUnits,
        string? sourceLanguage,
        bool dwellElapsed,
        int dwellMinUnits = DwellMinUnits,
        int wordCadenceUnits = WordCadenceUnits,
        bool trailingWordComplete = false)
    {
        dwellMinUnits = Math.Max(MinDwellGrowthUnits, dwellMinUnits);
        wordCadenceUnits = Math.Max(WordCadenceUnits, wordCadenceUnits);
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
        int cadenceThreshold = isCharLang ? CjkCadenceUnits : wordCadenceUnits;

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
        if (endsWithWhitespace || trailingWordComplete || lastPunctEnd == trimmed.Length)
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

        int minStandalone = isCharLang ? MinStandalonePartialCjkUnits : MinStandalonePartialUnits;

        // Trim dangling incomplete-clause tail words (articles, possessives, conjunctions, prepositions, auxiliaries)
        // from non-punctuation stable prefixes so MT never receives cut fragments like "...and also your".
        int cleanStableEnd = stableEnd;
        int cleanStableUnits = stableUnits;
        if (!isCharLang && cleanStableEnd > 0)
        {
            TrimDanglingClauseTail(trimmed[..cleanStableEnd], cleanStableUnits, out cleanStableEnd, out cleanStableUnits);
        }

        // 1. Clause/sentence punctuation boundary (unless enough clean stable words follow it to warrant committing further).
        if (lastPunctEnd > 0 && lastPunctUnits > lastCommittedUnits)
        {
            ReadOnlySpan<char> punctCandidate = trimmed[..lastPunctEnd];
            if (!punctCandidate.Equals(lastCommittedPrefix, StringComparison.Ordinal))
            {
                int newPunctUnits = lastPunctUnits - lastCommittedUnits;
                int newPunctChars = lastPunctNonWsChars - CountNonWhitespaceNonPunctChars(lastCommittedPrefix);
                // Keep the first punctuated commit of an utterance consistent with MeetsMinimumPartialLength
                // (never emit a 1-word punctuated fragment or a pure dangling-word fragment like "and also your,").
                bool meaningfulPunct = lastCommittedUnits == 0
                    ? (isCharLang
                        ? lastPunctUnits >= PunctuationMinUnits
                        : ((lastPunctUnits >= PunctuationMinUnits
                                || (lastPunctUnits >= 2 && lastPunctNonWsChars >= PunctuationMinChars))
                            && HasNonDanglingContent(punctCandidate, lastPunctUnits)))
                    : (newPunctUnits >= PunctuationMinUnits
                        || (newPunctUnits >= 1 && newPunctChars >= PunctuationMinChars));

                if (meaningfulPunct)
                {
                    bool cadencePastPunct = cleanStableEnd > lastPunctEnd
                        && (cleanStableUnits - lastPunctUnits) >= cadenceThreshold
                        && !trimmed[..cleanStableEnd].Equals(lastCommittedPrefix, StringComparison.Ordinal);

                    if (cadencePastPunct)
                    {
                        return new PrefixCommitDecision(
                            ShouldCommit: true,
                            ShouldArmDwell: false,
                            PrefixCommitReason.WordCadence,
                            start,
                            cleanStableEnd,
                            cleanStableUnits);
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

        // 2. Word-count (or CJK char-unit) cadence boundary on the clean stable prefix.
        if (cleanStableEnd > 0
            && (lastCommittedUnits > 0 || cleanStableUnits >= minStandalone)
            && (cleanStableUnits - lastCommittedUnits) >= cadenceThreshold)
        {
            ReadOnlySpan<char> stableCandidate = trimmed[..cleanStableEnd];
            if (!stableCandidate.Equals(lastCommittedPrefix, StringComparison.Ordinal))
            {
                return new PrefixCommitDecision(
                    ShouldCommit: true,
                    ShouldArmDwell: false,
                    PrefixCommitReason.WordCadence,
                    start,
                    cleanStableEnd,
                    cleanStableUnits);
            }
        }

        // 3. Pause/dwell boundary once partial text has a clean stable prefix meeting both standalone and growth floors.
        //    Never commits an unspaced trailing half-word or dangling function-word tail.
        bool cleanMeetsDwell = cleanStableEnd > 0
            && (lastCommittedUnits > 0 || cleanStableUnits >= minStandalone)
            && (cleanStableUnits - lastCommittedUnits) >= dwellMinUnits
            && !trimmed[..cleanStableEnd].Equals(lastCommittedPrefix, StringComparison.Ordinal);
        if (cleanMeetsDwell)
        {
            if (dwellElapsed)
            {
                return new PrefixCommitDecision(
                    ShouldCommit: true,
                    ShouldArmDwell: false,
                    PrefixCommitReason.Dwell,
                    start,
                    cleanStableEnd,
                    cleanStableUnits);
            }

            return new PrefixCommitDecision(
                ShouldCommit: false,
                ShouldArmDwell: true,
                PrefixCommitReason.None,
                0,
                0,
                cleanStableUnits);
        }

        // Arm dwell only when enough total units exist that an upcoming stability boundary could commit.
        int newTotalUnits = totalUnits - lastCommittedUnits;
        if (!dwellElapsed
            && (lastCommittedUnits > 0 || totalUnits >= minStandalone)
            && newTotalUnits >= dwellMinUnits
            && !trimmed.Equals(lastCommittedPrefix, StringComparison.Ordinal))
        {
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
    /// Checks whether <paramref name="text"/> meets the hard minimum standalone partial threshold for translation
    /// (zero heap allocations; used as defense-in-depth by <see cref="TranslationScheduler"/>).
    /// Blocks isolated 1-2 word unpunctuated fragments while allowing punctuated substantial clauses.
    /// </summary>
    internal static bool MeetsMinimumPartialLength(ReadOnlySpan<char> text, string? sourceLanguage)
    {
        ReadOnlySpan<char> trimmed = text.Trim();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        bool isCharLang = TextUnits.IsCharacterLanguage(sourceLanguage);
        int units = 0;
        int nonWsNonPunctChars = 0;
        bool insideWord = false;
        Rune lastNonWsRune = default;

        int pos = 0;
        while (pos < trimmed.Length)
        {
            Rune.DecodeFromUtf16(trimmed[pos..], out Rune rune, out int len);
            pos += len;

            if (Rune.IsWhiteSpace(rune))
            {
                insideWord = false;
                continue;
            }

            lastNonWsRune = rune;
            if (Rune.IsLetterOrDigit(rune))
            {
                if (isCharLang || !insideWord)
                {
                    units++;
                    insideWord = true;
                }
            }

            if (!IsClausePunctuation(rune))
            {
                nonWsNonPunctChars++;
            }
        }

        if (units == 0)
        {
            return false;
        }

        bool endsWithPunct = IsClausePunctuation(lastNonWsRune);
        if (isCharLang)
        {
            return units >= 4 || (endsWithPunct && units >= 3);
        }

        if (endsWithPunct)
        {
            return (units >= PunctuationMinUnits
                    || (units >= 2 && nonWsNonPunctChars >= PunctuationMinChars))
                && HasNonDanglingContent(trimmed, units);
        }

        if (units < MinStandalonePartialUnits)
        {
            return false;
        }

        // Reject pure function-word / dangling-tail partials (e.g. "and also your") even if >= 3 words.
        TrimDanglingClauseTail(trimmed, units, out int cleanLength, out int cleanUnits);
        return cleanLength > 0 && cleanUnits >= MinStandalonePartialUnits;
    }

    /// <summary>
    /// Verifies that a punctuated space-delimited clause contains at least one non-dangling content word after
    /// stripping trailing clause punctuation and wrappers, rejecting pure function-word fragments such as
    /// <c>"and also your,"</c> or <c>"although your,"</c> while preserving meaningful punctuated terms like
    /// <c>"Kubernetes deployment,"</c>. Zero heap allocations.
    /// </summary>
    private static bool HasNonDanglingContent(ReadOnlySpan<char> punctuatedClause, int units)
    {
        int end = punctuatedClause.Length;
        while (end > 0)
        {
            Rune.DecodeLastFromUtf16(punctuatedClause[..end], out Rune rune, out int len);
            if (Rune.IsWhiteSpace(rune) || IsClausePunctuation(rune) || IsClosingWrapper(rune))
            {
                end -= len;
                continue;
            }

            break;
        }

        if (end == 0)
        {
            return false;
        }

        TrimDanglingClauseTail(punctuatedClause[..end], units, out int cleanLength, out int cleanUnits);
        return cleanLength > 0 && cleanUnits > 0;
    }

    /// <summary>
    /// Trims trailing dangling function words (articles, possessives, conjunctions, prepositions, auxiliaries,
    /// subject-only pronouns) from a non-punctuation space-delimited prefix so partial MT never translates cut
    /// clauses like <c>"...and also your"</c>. Never trims a word ending in clause/sentence punctuation.
    /// Zero heap allocations.
    /// </summary>
    private static void TrimDanglingClauseTail(
        ReadOnlySpan<char> candidate,
        int candidateUnits,
        out int trimmedLength,
        out int trimmedUnits)
    {
        int end = candidate.Length;
        int units = candidateUnits;

        while (end > 0 && units > 0)
        {
            while (end > 0 && char.IsWhiteSpace(candidate[end - 1]))
            {
                end--;
            }

            if (end == 0)
            {
                break;
            }

            int tokenEnd = end;
            int tokenStart = end;
            while (tokenStart > 0 && !char.IsWhiteSpace(candidate[tokenStart - 1]))
            {
                tokenStart--;
            }

            ReadOnlySpan<char> token = candidate[tokenStart..tokenEnd];
            if (EndsWithClauseOrSentencePunctuation(token)
                || !IsDanglingTailWord(token)
                || (IsNegationToken(token) && IsContentAnchoredNegatedAuxiliary(candidate[..tokenStart])))
            {
                break;
            }

            if (ContainsLetterOrDigit(token))
            {
                units--;
            }

            end = tokenStart;
        }

        while (end > 0 && char.IsWhiteSpace(candidate[end - 1]))
        {
            end--;
        }

        trimmedLength = end;
        trimmedUnits = units;
    }

    private static bool EndsWithClauseOrSentencePunctuation(ReadOnlySpan<char> token)
    {
        int end = token.Length;
        while (end > 0)
        {
            Rune.DecodeLastFromUtf16(token[..end], out Rune rune, out int len);
            if (IsClosingWrapper(rune))
            {
                end -= len;
                continue;
            }

            return IsClausePunctuation(rune);
        }

        return false;
    }

    private static bool ContainsLetterOrDigit(ReadOnlySpan<char> token)
    {
        foreach (Rune rune in token.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsNegationToken(ReadOnlySpan<char> token)
    {
        int start = 0;
        while (start < token.Length && token[start] is '"' or '\'' or '(' or '[' or '\u201C' or '\u2018')
        {
            start++;
        }

        return token[start..].Equals("not", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsContentAnchoredNegatedAuxiliary(ReadOnlySpan<char> prefix)
    {
        int end = prefix.Length;
        while (end > 0 && char.IsWhiteSpace(prefix[end - 1]))
        {
            end--;
        }

        if (end == 0)
        {
            return false;
        }

        int auxStart = end;
        while (auxStart > 0 && !char.IsWhiteSpace(prefix[auxStart - 1]))
        {
            auxStart--;
        }

        if (!IsNegatableAuxiliaryWord(prefix[auxStart..end]))
        {
            return false;
        }

        end = auxStart;
        while (end > 0)
        {
            while (end > 0 && char.IsWhiteSpace(prefix[end - 1]))
            {
                end--;
            }

            if (end == 0)
            {
                break;
            }

            int tokenStart = end;
            while (tokenStart > 0 && !char.IsWhiteSpace(prefix[tokenStart - 1]))
            {
                tokenStart--;
            }

            ReadOnlySpan<char> token = prefix[tokenStart..end];
            if (ContainsLetterOrDigit(token) && !IsDanglingTailWord(token))
            {
                return true;
            }

            end = tokenStart;
        }

        return false;
    }

    private static bool IsNegatableAuxiliaryWord(ReadOnlySpan<char> token)
    {
        int start = 0;
        while (start < token.Length && token[start] is '"' or '\'' or '(' or '[' or '\u201C' or '\u2018')
        {
            start++;
        }

        ReadOnlySpan<char> word = token[start..];
        if (word.IsEmpty || word.Length > 6)
        {
            return false;
        }

        Span<char> lower = stackalloc char[6];
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (c is >= 'A' and <= 'Z')
            {
                c = (char)(c + ('a' - 'A'));
            }
            else if (c is not (>= 'a' and <= 'z'))
            {
                return false;
            }

            lower[i] = c;
        }

        ReadOnlySpan<char> normalized = lower[..word.Length];
        return normalized is
            "is" or "am" or "are" or "was" or "were" or "be" or
            "do" or "does" or "did" or
            "can" or "could" or "will" or "would" or "shall" or "should" or
            "may" or "might" or "must" or
            "have" or "has" or "had";
    }

    private static bool IsDanglingTailWord(ReadOnlySpan<char> token)
    {
        // Strip leading wrapper quotes/brackets only; trailing clause punctuation was already checked above.
        int start = 0;
        while (start < token.Length && token[start] is '"' or '\'' or '(' or '[' or '\u201C' or '\u2018')
        {
            start++;
        }

        ReadOnlySpan<char> word = token[start..];
        if (word.IsEmpty || word.Length > 10)
        {
            return false;
        }

        // Fast ASCII lowercase fold into a tiny stack buffer (zero heap allocations).
        Span<char> lower = stackalloc char[10];
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (c == '\u2019' || c == '\u2018')
            {
                lower[i] = '\'';
            }
            else if (c < 0x80)
            {
                lower[i] = char.ToLowerInvariant(c);
            }
            else
            {
                return false;
            }
        }

        ReadOnlySpan<char> folded = lower[..word.Length];
        return folded switch
        {
            // Articles, determiners & possessives
            "a" or "an" or "the" or "my" or "your" or "our" or "his" or "her" or "its" or "their"
                or "this" or "that" or "these" or "those" or "some" or "any" or "every" or "each" or "no" => true,
            // Conjunctions, subordinators & trailing clause-connector adverbs
            "and" or "or" or "but" or "nor" or "yet" or "so" or "also" or "plus" or "because" or "although"
                or "though" or "while" or "whereas" or "unless" or "until" or "if" or "whether" or "when"
                or "whenever" or "where" or "wherever" or "which" or "who" or "whom" or "whose" or "than"
                or "as" or "just" or "only" or "very" or "really" or "quite" or "still" or "even" or "almost" => true,
            // Prepositions
            "to" or "of" or "in" or "on" or "at" or "for" or "with" or "from" or "by" or "into" or "onto"
                or "upon" or "over" or "under" or "between" or "through" or "during" or "before" or "after"
                or "without" or "within" or "inside" or "outside" or "across" or "against" or "toward"
                or "towards" or "about" or "like" => true,
            // Subject-only pronouns (never validly close an English clause)
            "i" or "we" or "they" or "he" or "she" => true,
            // Auxiliaries, modals & contractions expecting a predicate
            "is" or "are" or "was" or "were" or "be" or "been" or "being" or "am"
                or "have" or "has" or "had" or "can" or "could" or "will" or "would"
                or "shall" or "should" or "may" or "might" or "must" or "do" or "does" or "did" or "not"
                or "don't" or "doesn't" or "didn't" or "can't" or "won't" or "wouldn't" or "shouldn't"
                or "couldn't" or "isn't" or "aren't" or "wasn't" or "weren't" or "haven't" or "hasn't"
                or "hadn't" or "it's" or "that's" or "there's" or "here's" or "we're" or "you're"
                or "they're" or "i'm" or "we've" or "you've" or "they've" or "i've" or "we'll" or "you'll"
                or "they'll" or "i'll" => true,
            _ => false,
        };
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
