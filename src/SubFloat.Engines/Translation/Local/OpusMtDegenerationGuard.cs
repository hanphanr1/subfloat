using System.Globalization;

namespace SubFloat.Engines.Translation.Local;

/// <summary>Specific degeneration pathology detected in local Opus-MT output.</summary>
internal enum OpusMtDegenerationReason
{
    None = 0,
    ConsecutiveTokenRepeat,
    RepeatedTokenRatio,
    RepeatedNgramLoop,
    RepeatedSubstringRun,
    RunawayLengthExpansion,
    HyphenDigitStutter,
    MissingSourceToken,
    RestartLoop,
    UntranslatedSourcePassthrough,

    /// <summary>en->vi output keeps under half as many words as the source (a clause was dropped, e.g. "chuẩn...").</summary>
    SevereOmission,

    /// <summary>A source number is missing from the output, or the output adds one (<see cref="OpusMtFactGuard"/>).</summary>
    NumericMismatch,

    /// <summary>The output's measurement units differ from the source's (40 ms → 40 giây, MB → đô-la).</summary>
    UnitMismatch,
}

/// <summary>
/// Fast, zero-regex, zero-allocation bounded detector for seq2seq repetition and degeneration pathologies
/// in Opus-MT output. Compares output statistics against source text so legitimate Vietnamese reduplicatives,
/// dates/scores present in the source, and source-mirrored repetitions do not false-positive.
/// </summary>
internal static class OpusMtDegenerationGuard
{
    private const int MaxTrackedTokens = 256;
    private const int MaxSubstringPeriod = 16;

    // Vietnamese is monosyllabic: complete translations of the 30 eval sentences keep 1.0-2.1 syllables per English
    // word, so fewer than half as many is a dropped clause, not concise phrasing.
    private const int MinOmissionSourceWords = 6;

    public static bool IsDegenerated(ReadOnlySpan<char> source, ReadOnlySpan<char> output, out OpusMtDegenerationReason reason)
    {
        reason = Detect(source, output, ReadOnlySpan<char>.Empty, ReadOnlySpan<char>.Empty);
        return reason != OpusMtDegenerationReason.None;
    }

    public static bool IsDegenerated(
        ReadOnlySpan<char> source,
        ReadOnlySpan<char> output,
        ReadOnlySpan<char> sourceLanguage,
        ReadOnlySpan<char> targetLanguage,
        out OpusMtDegenerationReason reason,
        OpusMtPlaceholderMasker mask = default)
    {
        reason = Detect(source, output, sourceLanguage, targetLanguage, mask);
        return reason != OpusMtDegenerationReason.None;
    }

    public static OpusMtDegenerationReason Detect(ReadOnlySpan<char> source, ReadOnlySpan<char> output) =>
        Detect(source, output, ReadOnlySpan<char>.Empty, ReadOnlySpan<char>.Empty);

    public static OpusMtDegenerationReason Detect(
        ReadOnlySpan<char> source,
        ReadOnlySpan<char> output,
        ReadOnlySpan<char> sourceLanguage,
        ReadOnlySpan<char> targetLanguage,
        OpusMtPlaceholderMasker mask = default)
    {
        ReadOnlySpan<char> trimmedOutput = output.Trim();
        if (trimmedOutput.IsEmpty)
        {
            return OpusMtDegenerationReason.None;
        }

        ReadOnlySpan<char> trimmedSource = source.Trim();
        Span<Range> sourceTokens = stackalloc Range[MaxTrackedTokens];
        Span<Range> outputTokens = stackalloc Range[MaxTrackedTokens];

        int srcCount = Tokenize(trimmedSource, sourceTokens, out int srcTotalTokens, out int srcEffectiveUnits);
        int outCount = Tokenize(trimmedOutput, outputTokens, out int outTotalTokens, out _);

        int srcMaxRun = MaxConsecutiveIdenticalTokens(trimmedSource, sourceTokens, srcCount);
        int outMaxRun = MaxConsecutiveIdenticalTokens(trimmedOutput, outputTokens, outCount);

        if (outMaxRun >= 3 && outMaxRun > srcMaxRun)
        {
            return OpusMtDegenerationReason.ConsecutiveTokenRepeat;
        }

        if (HasHyphenOrDigitStutter(trimmedSource, sourceTokens, srcCount, srcMaxRun, trimmedOutput, outputTokens, outCount))
        {
            return OpusMtDegenerationReason.HyphenDigitStutter;
        }

        if (HasMissingProtectedSourceToken(trimmedSource, sourceTokens, srcCount, trimmedOutput, mask))
        {
            return OpusMtDegenerationReason.MissingSourceToken;
        }

        if (HasRepeatedSubstringRun(trimmedSource, trimmedOutput, outputTokens, outCount))
        {
            return OpusMtDegenerationReason.RepeatedSubstringRun;
        }

        if (outCount >= 6 && HasRepeatedTokenRatio(trimmedSource, sourceTokens, srcCount, trimmedOutput, outputTokens, outCount))
        {
            return OpusMtDegenerationReason.RepeatedTokenRatio;
        }

        if (outCount >= 6 && HasRepeatedNgramLoop(trimmedSource, sourceTokens, srcCount, trimmedOutput, outputTokens, outCount))
        {
            return OpusMtDegenerationReason.RepeatedNgramLoop;
        }

        if (outCount is >= 4 and <= 12 && HasRestartLoop(trimmedSource, sourceTokens, srcCount, trimmedOutput, outputTokens, outCount))
        {
            return OpusMtDegenerationReason.RestartLoop;
        }

        if (HasRunawayLengthExpansion(trimmedSource, srcEffectiveUnits, trimmedOutput, outTotalTokens))
        {
            return OpusMtDegenerationReason.RunawayLengthExpansion;
        }

        if (!mask.IsStandaloneTerm && IsEnglishToVietnamese(sourceLanguage, targetLanguage)
            && srcTotalTokens >= MinOmissionSourceWords && outTotalTokens * 2 < srcTotalTokens)
        {
            return OpusMtDegenerationReason.SevereOmission;
        }

        if (!mask.IsStandaloneTerm && HasUntranslatedSourcePassthrough(
            trimmedSource,
            sourceTokens,
            srcCount,
            trimmedOutput,
            outputTokens,
            outCount,
            sourceLanguage,
            targetLanguage))
        {
            return OpusMtDegenerationReason.UntranslatedSourcePassthrough;
        }

        return OpusMtDegenerationReason.None;
    }

    private static bool IsEnglishToVietnamese(ReadOnlySpan<char> sourceLanguage, ReadOnlySpan<char> targetLanguage) =>
        sourceLanguage.Equals("en", StringComparison.OrdinalIgnoreCase) && targetLanguage.Equals("vi", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Estimates effective semantic units in <paramref name="text"/>: each CJK ideograph/kana/hangul counts as 1 unit,
    /// and each Latin/alphanumeric word counts as 1 unit. Zero heap allocations.
    /// </summary>
    public static int CountEffectiveUnits(ReadOnlySpan<char> text)
    {
        int units = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (!IsWordChar(c))
            {
                i++;
                continue;
            }

            if (IsCjk(c))
            {
                units++;
                i++;
                continue;
            }

            units++;
            i++;
            while (i < text.Length && IsWordChar(text[i]) && !IsCjk(text[i]))
            {
                i++;
            }
        }

        return units > 0 ? units : (text.Trim().IsEmpty ? 0 : 1);
    }

    private static int Tokenize(
        ReadOnlySpan<char> text,
        Span<Range> buffer,
        out int totalTokens,
        out int effectiveUnits)
    {
        totalTokens = 0;
        effectiveUnits = 0;
        int stored = 0;
        int i = 0;

        while (i < text.Length)
        {
            if (!IsWordChar(text[i]))
            {
                i++;
                continue;
            }

            int start = i;
            bool inNonCjk = false;
            while (i < text.Length && IsWordChar(text[i]))
            {
                if (IsCjk(text[i]))
                {
                    effectiveUnits++;
                    inNonCjk = false;
                }
                else if (!inNonCjk)
                {
                    effectiveUnits++;
                    inNonCjk = true;
                }

                i++;
            }

            totalTokens++;
            if (stored < buffer.Length)
            {
                buffer[stored++] = new Range(start, i);
            }
        }

        if (effectiveUnits == 0 && !text.IsEmpty)
        {
            effectiveUnits = 1;
        }

        return stored;
    }

    private static int MaxConsecutiveIdenticalTokens(ReadOnlySpan<char> text, ReadOnlySpan<Range> tokens, int count)
    {
        if (count == 0)
        {
            return 0;
        }

        int best = 1;
        int run = 1;
        for (int i = 1; i < count; i++)
        {
            if (TokensEqual(text, tokens[i - 1], tokens[i]))
            {
                run++;
                if (run > best)
                {
                    best = run;
                }
            }
            else
            {
                run = 1;
            }
        }

        return best;
    }

    private static bool HasHyphenOrDigitStutter(
        ReadOnlySpan<char> source,
        ReadOnlySpan<Range> sourceTokens,
        int srcCount,
        int srcMaxRun,
        ReadOnlySpan<char> output,
        ReadOnlySpan<Range> outputTokens,
        int outCount)
    {
        // 1. Alphanumeric-digit suffix echo across a hyphen (e.g., "T3-3", "v2-2", "T3-3-3") not present in source.
        for (int h = 1; h < output.Length - 1; h++)
        {
            if (!IsHyphen(output[h]))
            {
                continue;
            }

            int dStart = h;
            while (dStart > 0 && char.IsAsciiDigit(output[dStart - 1]))
            {
                dStart--;
            }

            int dLen = h - dStart;
            if (dLen is < 1 or > 4 || dStart == 0 || !char.IsLetter(output[dStart - 1]))
            {
                continue;
            }

            int leftStart = dStart - 1;
            while (leftStart > 0 && char.IsLetterOrDigit(output[leftStart - 1]))
            {
                leftStart--;
            }

            int rEnd = h + 1;
            while (rEnd < output.Length && char.IsAsciiDigit(output[rEnd]))
            {
                rEnd++;
            }

            if (rEnd - (h + 1) != dLen || (rEnd < output.Length && char.IsLetterOrDigit(output[rEnd])))
            {
                continue;
            }

            ReadOnlySpan<char> leftDigits = output.Slice(dStart, dLen);
            ReadOnlySpan<char> rightDigits = output.Slice(h + 1, dLen);
            if (!leftDigits.SequenceEqual(rightDigits))
            {
                continue;
            }

            ReadOnlySpan<char> matched = output.Slice(leftStart, rEnd - leftStart);
            if (!source.Contains(matched, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // 2. Three or more identical hyphen-separated segments (e.g., "3-3-3", "a-a-a", "da-da-da") not present in source.
        int pos = 0;
        while (pos < output.Length)
        {
            if (!char.IsLetterOrDigit(output[pos]))
            {
                pos++;
                continue;
            }

            int chainStart = pos;
            int prevSegStart = pos;
            int prevSegEnd = pos;
            while (prevSegEnd < output.Length && char.IsLetterOrDigit(output[prevSegEnd]))
            {
                prevSegEnd++;
            }

            int segRun = 1;
            int runStart = prevSegStart;
            pos = prevSegEnd;

            while (pos < output.Length && IsHyphen(output[pos]) && pos + 1 < output.Length && char.IsLetterOrDigit(output[pos + 1]))
            {
                int nextStart = pos + 1;
                int nextEnd = nextStart;
                while (nextEnd < output.Length && char.IsLetterOrDigit(output[nextEnd]))
                {
                    nextEnd++;
                }

                ReadOnlySpan<char> prevSeg = output.Slice(prevSegStart, prevSegEnd - prevSegStart);
                ReadOnlySpan<char> nextSeg = output.Slice(nextStart, nextEnd - nextStart);
                if (prevSeg.Equals(nextSeg, StringComparison.OrdinalIgnoreCase))
                {
                    segRun++;
                    if (segRun >= 3)
                    {
                        ReadOnlySpan<char> triplet = output.Slice(runStart, nextEnd - runStart);
                        if (!source.Contains(triplet, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                else
                {
                    segRun = 1;
                    runStart = nextStart;
                }

                prevSegStart = nextStart;
                prevSegEnd = nextEnd;
                pos = nextEnd;
            }

            if (pos == chainStart)
            {
                pos++;
            }
        }

        // 3. Space-separated bare digit stutter (e.g., "Đây là T3 đây là 3 3") echoing an alphanumeric-digit token like "T3"
        //    when the source itself has no consecutive repeated tokens or repeated digits.
        if (srcMaxRun < 2 && outCount >= 3)
        {
            for (int i = 0; i < outCount - 1; i++)
            {
                ReadOnlySpan<char> first = output[outputTokens[i]];
                if (first.Length > 4 || !IsAllAsciiDigits(first))
                {
                    continue;
                }

                ReadOnlySpan<char> second = output[outputTokens[i + 1]];
                if (!first.SequenceEqual(second))
                {
                    continue;
                }

                if (ContainsAlphanumericWithDigitSuffix(source, sourceTokens, srcCount, first)
                    && !HasConsecutiveDigitToken(source, sourceTokens, srcCount, first))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasRepeatedSubstringRun(
        ReadOnlySpan<char> source,
        ReadOnlySpan<char> output,
        ReadOnlySpan<Range> outputTokens,
        int outCount)
    {
        for (int i = 0; i < outCount; i++)
        {
            ReadOnlySpan<char> token = output[outputTokens[i]];
            if (token.Length < 5)
            {
                continue;
            }

            // 1. Single character repeated >= 5 times consecutively (e.g., "aaaaa", "33333").
            int charRun = 1;
            for (int c = 1; c < token.Length; c++)
            {
                if (char.ToUpperInvariant(token[c]) == char.ToUpperInvariant(token[c - 1]))
                {
                    charRun++;
                    if (charRun >= 5)
                    {
                        ReadOnlySpan<char> runSlice = token.Slice(c - 4, 5);
                        if (!source.Contains(runSlice, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
                else
                {
                    charRun = 1;
                }
            }

            // 2. Unspaced multi-char unit repeated consecutively (e.g., "CommentCommentComment", "abcabcabc").
            if (token.Length < 6)
            {
                continue;
            }

            int maxPeriod = Math.Min(MaxSubstringPeriod, token.Length / 3);
            for (int period = 2; period <= maxPeriod; period++)
            {
                int minRepeats = period == 2 ? 4 : 3;
                int spanNeeded = period * minRepeats;
                if (token.Length < spanNeeded)
                {
                    continue;
                }

                int maxStart = token.Length - spanNeeded;
                for (int start = 0; start <= maxStart; start++)
                {
                    ReadOnlySpan<char> unit = token.Slice(start, period);
                    bool matched = true;
                    for (int rep = 1; rep < minRepeats; rep++)
                    {
                        if (!unit.Equals(token.Slice(start + (rep * period), period), StringComparison.OrdinalIgnoreCase))
                        {
                            matched = false;
                            break;
                        }
                    }

                    if (matched && !source.Contains(token.Slice(start, spanNeeded), StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasRepeatedTokenRatio(
        ReadOnlySpan<char> source,
        ReadOnlySpan<Range> sourceTokens,
        int srcCount,
        ReadOnlySpan<char> output,
        ReadOnlySpan<Range> outputTokens,
        int outCount)
    {
        ComputeTokenDiversity(output, outputTokens, outCount, out int outUnique, out int outMaxFreq);
        ComputeTokenDiversity(source, sourceTokens, srcCount, out int srcUnique, out int srcMaxFreq);

        // Single-token dominance: e.g., "đa" appearing 5/13 times (38.5%).
        double outMaxRatio = (double)outMaxFreq / outCount;
        bool sourceHasDominance = srcCount >= 6 && srcMaxFreq >= 4 && ((double)srcMaxFreq / srcCount) >= 0.34;
        if (outMaxFreq >= 4 && outMaxRatio >= 0.34 && !sourceHasDominance)
        {
            return true;
        }

        // Unique-token collapse on longer outputs.
        double outUniqueRatio = (double)outUnique / outCount;
        double srcUniqueRatio = srcCount > 0 ? (double)srcUnique / srcCount : 1.0;
        bool collapsed = (outCount >= 8 && outUniqueRatio < 0.45) || (outCount >= 14 && outUniqueRatio < 0.50);
        if (collapsed && (srcCount < 6 || outUniqueRatio < srcUniqueRatio - 0.15))
        {
            return true;
        }

        return false;
    }

    private static bool HasRepeatedNgramLoop(
        ReadOnlySpan<char> source,
        ReadOnlySpan<Range> sourceTokens,
        int srcCount,
        ReadOnlySpan<char> output,
        ReadOnlySpan<Range> outputTokens,
        int outCount)
    {
        // Immediate back-to-back 3-gram repeat ("A B C A B C").
        if (HasAdjacentTrigramRepeat(output, outputTokens, outCount)
            && !HasAdjacentTrigramRepeat(source, sourceTokens, srcCount))
        {
            return true;
        }

        // Any 3-gram occurring >= 3 times (non-overlapping) more than source 3-grams or 2-grams
        // (a 2-word English anaphora like "we can" expands to a 4-syllable Vietnamese phrase "chúng ta có thể").
        int outMaxTrigram = MaxNonOverlappingNgramCount(output, outputTokens, outCount, n: 3);
        if (outMaxTrigram >= 3)
        {
            int srcMaxTrigram = MaxNonOverlappingNgramCount(source, sourceTokens, srcCount, n: 3);
            int srcMaxBigramForTrigram = MaxNonOverlappingNgramCount(source, sourceTokens, srcCount, n: 2);
            if (outMaxTrigram > Math.Max(srcMaxTrigram, srcMaxBigramForTrigram))
            {
                return true;
            }
        }

        // 2-gram loops: contiguous 3x loop (A B A B A B) is always a loop beyond source; gap-1 chains (A B x A B y A B)
        // and 4+ total hits are compared against both source bigrams and source single-token frequency so legitimate
        // Vietnamese anaphora where 1 English word maps to a 2-syllable Vietnamese pronoun ("we" -> "chúng ta") is allowed.
        ComputeBigramStats(output, outputTokens, outCount, out int outMaxBigram, out int outContiguousChain, out int outNearChain);
        if (outContiguousChain >= 3 || outNearChain >= 3 || outMaxBigram >= 4)
        {
            ComputeBigramStats(source, sourceTokens, srcCount, out int srcMaxBigram, out int srcContiguousChain, out int srcNearChain);
            ComputeTokenDiversity(source, sourceTokens, srcCount, out _, out int srcMaxTokenFreq);
            int allowedNearChain = Math.Max(srcNearChain, srcMaxTokenFreq);
            int allowedBigramHits = Math.Max(srcMaxBigram, srcMaxTokenFreq);

            if ((outContiguousChain >= 3 && outContiguousChain > srcContiguousChain)
                || (outNearChain >= 3 && outNearChain > allowedNearChain)
                || (outMaxBigram >= 4 && outMaxBigram > allowedBigramHits))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasMissingProtectedSourceToken(
        ReadOnlySpan<char> source,
        ReadOnlySpan<Range> sourceTokens,
        int srcCount,
        ReadOnlySpan<char> output,
        OpusMtPlaceholderMasker mask)
    {
        for (int i = 0; i < srcCount; i++)
        {
            ReadOnlySpan<char> token = source[sourceTokens[i]];
            if (IsProtectedAlphanumericToken(token) && !ContainsWholeTokenIgnoreCase(output, token) &&
                !mask.HasReplacement(token, output))
            {
                return true;
            }
        }

        // Also check hyphenated identifier-digit tokens like "COVID-19", "GPT-4", "UTF-8".
        for (int h = 1; h < source.Length - 1; h++)
        {
            if (!IsHyphen(source[h]))
            {
                continue;
            }

            int rEnd = h + 1;
            while (rEnd < source.Length && char.IsAsciiDigit(source[rEnd]))
            {
                rEnd++;
            }

            int dLen = rEnd - (h + 1);
            if (dLen is < 1 or > 4 || (rEnd < source.Length && char.IsLetterOrDigit(source[rEnd])))
            {
                continue;
            }

            int lStart = h;
            while (lStart > 0 && char.IsAsciiLetter(source[lStart - 1]))
            {
                lStart--;
            }

            int lLen = h - lStart;
            if (lLen < 2 || (lStart > 0 && char.IsLetterOrDigit(source[lStart - 1])))
            {
                continue;
            }

            // Protect acronym/proper-style hyphenated identifiers (at least one uppercase letter, e.g., COVID-19, GPT-4, UTF-8).
            bool hasUpper = false;
            for (int k = lStart; k < h; k++)
            {
                if (char.IsAsciiLetterUpper(source[k]))
                {
                    hasUpper = true;
                    break;
                }
            }

            if (!hasUpper)
            {
                continue;
            }

            ReadOnlySpan<char> fullToken = source.Slice(lStart, rEnd - lStart);
            ReadOnlySpan<char> digits = source.Slice(h + 1, dLen);
            if (!ContainsWholeTokenIgnoreCase(output, fullToken) && !ContainsWholeTokenIgnoreCase(output, digits))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasRestartLoop(
        ReadOnlySpan<char> source,
        ReadOnlySpan<Range> sourceTokens,
        int srcCount,
        ReadOnlySpan<char> output,
        ReadOnlySpan<Range> outputTokens,
        int outCount)
    {
        if (srcCount < 2 || !SourceHasAllUniqueTokens(source, sourceTokens, srcCount))
        {
            return false;
        }

        if (IsCorrelativeBigram(output[outputTokens[0]], output[outputTokens[1]]))
        {
            return false;
        }

        for (int j = 2; j <= outCount - 2; j++)
        {
            if (NgramsEqual(output, outputTokens, 0, j, n: 2))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsCorrelativeBigram(ReadOnlySpan<char> first, ReadOnlySpan<char> second) =>
        first.Equals("hoặc", StringComparison.OrdinalIgnoreCase)
        && second.Equals("là", StringComparison.OrdinalIgnoreCase);

    private static bool SourceHasAllUniqueTokens(ReadOnlySpan<char> source, ReadOnlySpan<Range> tokens, int count)
    {
        for (int i = 0; i < count; i++)
        {
            for (int j = i + 1; j < count; j++)
            {
                if (TokensEqual(source, tokens[i], tokens[j]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    internal static bool IsProtectedAlphanumericToken(ReadOnlySpan<char> token)
    {
        if (token.Length < 2)
        {
            return false;
        }

        bool hasAsciiLetter = false;
        bool hasAsciiDigit = false;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (char.IsAsciiLetter(c))
            {
                hasAsciiLetter = true;
            }
            else if (char.IsAsciiDigit(c))
            {
                hasAsciiDigit = true;
            }
            else
            {
                return false;
            }
        }

        if (!hasAsciiLetter || !hasAsciiDigit)
        {
            return false;
        }

        // Exclude digit-prefixed English ordinals (1st, 2nd, 3rd, 4th) and common time/unit abbreviations (3pm, 5s, 10km)
        // that translators legitimately render as Vietnamese words.
        if (char.IsAsciiDigit(token[0]))
        {
            int letterStart = 0;
            while (letterStart < token.Length && char.IsAsciiDigit(token[letterStart]))
            {
                letterStart++;
            }

            ReadOnlySpan<char> suffix = token[letterStart..];
            bool allLettersSuffix = true;
            for (int i = 0; i < suffix.Length; i++)
            {
                if (!char.IsAsciiLetter(suffix[i]))
                {
                    allLettersSuffix = false;
                    break;
                }
            }

            if (allLettersSuffix && IsTranslatableNumericSuffix(suffix))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsTranslatableNumericSuffix(ReadOnlySpan<char> suffix) =>
        suffix.Equals("st", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("nd", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("rd", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("th", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("am", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("pm", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("s", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("ms", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("m", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("h", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("hr", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("hrs", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("min", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("mins", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("sec", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("secs", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("kg", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("g", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("mg", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("km", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("cm", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("mm", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("x", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("k", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("ft", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("lb", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("lbs", StringComparison.OrdinalIgnoreCase)
        || suffix.Equals("oz", StringComparison.OrdinalIgnoreCase);

    internal static bool ContainsWholeTokenIgnoreCase(ReadOnlySpan<char> haystack, ReadOnlySpan<char> needle)
    {
        int offset = 0;
        while (offset <= haystack.Length - needle.Length)
        {
            int idx = haystack[offset..].IndexOf(needle, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                return false;
            }

            int pos = offset + idx;
            int end = pos + needle.Length;
            bool leftOk = pos == 0 || !char.IsLetterOrDigit(haystack[pos - 1]);
            bool rightOk = end == haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            offset = pos + 1;
        }

        return false;
    }

    private static bool HasRunawayLengthExpansion(
        ReadOnlySpan<char> source,
        int srcEffectiveUnits,
        ReadOnlySpan<char> output,
        int outTotalTokens)
    {
        int srcUnits = Math.Max(srcEffectiveUnits, 1);
        if (outTotalTokens >= 12 && outTotalTokens > (srcUnits * 3) + 3)
        {
            return true;
        }

        int charLimit = Math.Max((int)(source.Length * 3.5), srcUnits * 18);
        return output.Length >= 80 && output.Length > charLimit;
    }

    private static void ComputeTokenDiversity(
        ReadOnlySpan<char> text,
        ReadOnlySpan<Range> tokens,
        int count,
        out int uniqueCount,
        out int maxFrequency)
    {
        uniqueCount = 0;
        maxFrequency = 0;

        for (int i = 0; i < count; i++)
        {
            bool seenBefore = false;
            for (int prev = 0; prev < i; prev++)
            {
                if (TokensEqual(text, tokens[prev], tokens[i]))
                {
                    seenBefore = true;
                    break;
                }
            }

            if (seenBefore)
            {
                continue;
            }

            uniqueCount++;
            int freq = 1;
            for (int next = i + 1; next < count; next++)
            {
                if (TokensEqual(text, tokens[i], tokens[next]))
                {
                    freq++;
                }
            }

            if (freq > maxFrequency)
            {
                maxFrequency = freq;
            }
        }
    }

    private static bool HasAdjacentTrigramRepeat(ReadOnlySpan<char> text, ReadOnlySpan<Range> tokens, int count)
    {
        for (int i = 0; i <= count - 6; i++)
        {
            if (NgramsEqual(text, tokens, i, i + 3, n: 3))
            {
                return true;
            }
        }

        return false;
    }

    private static int MaxNonOverlappingNgramCount(ReadOnlySpan<char> text, ReadOnlySpan<Range> tokens, int count, int n)
    {
        int best = 0;
        for (int i = 0; i <= count - n; i++)
        {
            int hits = 1;
            int cursor = i + n;
            while (cursor <= count - n)
            {
                if (NgramsEqual(text, tokens, i, cursor, n))
                {
                    hits++;
                    cursor += n;
                }
                else
                {
                    cursor++;
                }
            }

            if (hits > best)
            {
                best = hits;
            }
        }

        return best;
    }

    private static void ComputeBigramStats(
        ReadOnlySpan<char> text,
        ReadOnlySpan<Range> tokens,
        int count,
        out int maxCount,
        out int maxContiguousChain,
        out int maxNearAdjacentChain)
    {
        maxCount = 0;
        maxContiguousChain = 0;
        maxNearAdjacentChain = 0;

        for (int i = 0; i <= count - 2; i++)
        {
            int hits = 1;
            int contiguous = 1;
            int bestContiguous = 1;
            int chain = 1;
            int bestChain = 1;
            int lastEnd = i + 2;

            int cursor = i + 2;
            while (cursor <= count - 2)
            {
                if (NgramsEqual(text, tokens, i, cursor, n: 2))
                {
                    hits++;
                    int gap = cursor - lastEnd;
                    if (gap == 0)
                    {
                        contiguous++;
                        if (contiguous > bestContiguous)
                        {
                            bestContiguous = contiguous;
                        }
                    }
                    else
                    {
                        contiguous = 1;
                    }

                    if (gap <= 1)
                    {
                        chain++;
                        if (chain > bestChain)
                        {
                            bestChain = chain;
                        }
                    }
                    else
                    {
                        chain = 1;
                    }

                    lastEnd = cursor + 2;
                    cursor += 2;
                }
                else
                {
                    cursor++;
                }
            }

            if (hits > maxCount)
            {
                maxCount = hits;
            }

            if (bestContiguous > maxContiguousChain)
            {
                maxContiguousChain = bestContiguous;
            }

            if (bestChain > maxNearAdjacentChain)
            {
                maxNearAdjacentChain = bestChain;
            }
        }
    }

    private static bool ContainsAlphanumericWithDigitSuffix(
        ReadOnlySpan<char> text,
        ReadOnlySpan<Range> tokens,
        int count,
        ReadOnlySpan<char> digits)
    {
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<char> tok = text[tokens[i]];
            if (tok.Length <= digits.Length || !tok.EndsWith(digits, StringComparison.Ordinal))
            {
                continue;
            }

            if (char.IsLetter(tok[tok.Length - digits.Length - 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasConsecutiveDigitToken(
        ReadOnlySpan<char> text,
        ReadOnlySpan<Range> tokens,
        int count,
        ReadOnlySpan<char> digits)
    {
        for (int i = 0; i < count - 1; i++)
        {
            if (text[tokens[i]].SequenceEqual(digits) && text[tokens[i + 1]].SequenceEqual(digits))
            {
                return true;
            }
        }

        return false;
    }

    private static bool NgramsEqual(ReadOnlySpan<char> text, ReadOnlySpan<Range> tokens, int firstStart, int secondStart, int n)
    {
        for (int k = 0; k < n; k++)
        {
            if (!TokensEqual(text, tokens[firstStart + k], tokens[secondStart + k]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TokensEqual(ReadOnlySpan<char> text, Range left, Range right) =>
        text[left].Equals(text[right], StringComparison.OrdinalIgnoreCase);

    private static bool IsAllAsciiDigits(ReadOnlySpan<char> span)
    {
        if (span.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < span.Length; i++)
        {
            if (!char.IsAsciiDigit(span[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsHyphen(char c) => c is '-' or '–' or '—';

    private static bool IsWordChar(char c) =>
        char.IsLetterOrDigit(c) || CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark;

    internal static bool IsCjk(char c) =>
        c is (>= '\u3040' and <= '\u30FF')
            or (>= '\u3400' and <= '\u4DBF')
            or (>= '\u4E00' and <= '\u9FFF')
            or (>= '\uAC00' and <= '\uD7AF')
            or (>= '\uF900' and <= '\uFAFF');

    private static bool HasUntranslatedSourcePassthrough(
        ReadOnlySpan<char> source,
        ReadOnlySpan<Range> sourceTokens,
        int srcCount,
        ReadOnlySpan<char> output,
        ReadOnlySpan<Range> outputTokens,
        int outCount,
        ReadOnlySpan<char> sourceLanguage,
        ReadOnlySpan<char> targetLanguage)
    {
        ReadOnlySpan<char> srcLang = sourceLanguage.Trim();
        ReadOnlySpan<char> tgtLang = targetLanguage.Trim();
        if (srcLang.IsEmpty || tgtLang.IsEmpty || srcLang.Equals(tgtLang, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (srcCount == 0 || outCount == 0)
        {
            return false;
        }

        int srcLetterTokens = CountLetterTokens(source, sourceTokens, srcCount);
        int outLetterTokens = CountLetterTokens(output, outputTokens, outCount);
        if (srcLetterTokens == 0 || outLetterTokens == 0)
        {
            return false;
        }

        // Exempt proper-noun lists ("Docker Compose", "Kubernetes, Docker, Rust."), identifiers/acronyms
        // ("T3", "OK", "GitHub"), and CLI commands ("git push origin main", "Git push origin main.")
        // that legitimately remain verbatim across languages.
        if (IsAllProperNounOrIdentifier(source, sourceTokens, srcCount)
            || IsCliCommandOrCode(source, sourceTokens, srcCount))
        {
            return false;
        }

        if (srcCount == 1 || outCount == 1)
        {
            if (srcCount != 1 || outCount != 1)
            {
                return false;
            }

            ReadOnlySpan<char> single = source[sourceTokens[0]];
            if (single.Length < 2)
            {
                return false;
            }

            if (tgtLang.Equals("vi", StringComparison.OrdinalIgnoreCase) && HasVietnameseDiacritic(output[outputTokens[0]]))
            {
                return false;
            }

            return TokenSequencesEqual(source, sourceTokens, output, outputTokens, 1);
        }

        if (srcCount == outCount && TokenSequencesEqual(source, sourceTokens, output, outputTokens, srcCount))
        {
            return true;
        }

        if (tgtLang.Equals("vi", StringComparison.OrdinalIgnoreCase))
        {
            int nonExemptOutTokens = 0;
            int copiedNonExemptTokens = 0;
            int newVietnameseTokens = 0;

            for (int i = 0; i < outCount; i++)
            {
                ReadOnlySpan<char> tok = output[outputTokens[i]];
                bool copiedFromSource = ContainsTokenIgnoreCase(source, sourceTokens, srcCount, tok);
                bool exemptProperNoun = copiedFromSource && IsExemptProperNounOrCodeToken(tok, isSentenceStart: i == 0);

                if (!exemptProperNoun)
                {
                    nonExemptOutTokens++;
                    if (copiedFromSource)
                    {
                        copiedNonExemptTokens++;
                    }
                }

                // Only diacritic-bearing tokens NOT copied verbatim from source count as newly translated Vietnamese.
                if (!copiedFromSource && HasVietnameseDiacritic(tok))
                {
                    newVietnameseTokens++;
                }
            }

            if (nonExemptOutTokens < 2)
            {
                return false;
            }

            double nonExemptCopiedRatio = (double)copiedNonExemptTokens / nonExemptOutTokens;
            double viRatio = (double)newVietnameseTokens / outCount;
            return nonExemptCopiedRatio >= 0.70 && viRatio < 0.25;
        }

        int matchedOutput = CountMatchingTokens(output, outputTokens, outCount, source, sourceTokens, srcCount);
        double outOverlap = (double)matchedOutput / outCount;
        int matchedSource = CountMatchingTokens(source, sourceTokens, srcCount, output, outputTokens, outCount);
        double srcOverlap = (double)matchedSource / srcCount;
        return outOverlap >= 0.85 && srcOverlap >= 0.85;
    }

    private static bool IsAllProperNounOrIdentifier(ReadOnlySpan<char> source, ReadOnlySpan<Range> tokens, int count)
    {
        if (source.IndexOf('?') >= 0 || source.IndexOf('!') >= 0)
        {
            return false;
        }

        if (count == 1)
        {
            // Whisper routinely capitalizes single-word utterances ("Okay.", "Thanks.", "Hello.").
            // Only exempt unambiguous single-token identifiers/acronyms (digits, ALL-CAPS >= 2, or CamelCase).
            return IsSingleTokenIdentifierOrAcronym(source[tokens[0]]);
        }

        bool sawLetterToken = false;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<char> tok = source[tokens[i]];
            bool hasLetter = false;
            bool hasDigit = false;
            for (int c = 0; c < tok.Length; c++)
            {
                if (char.IsLetter(tok[c]))
                {
                    hasLetter = true;
                }
                else if (char.IsAsciiDigit(tok[c]))
                {
                    hasDigit = true;
                }
            }

            if (!hasLetter)
            {
                continue;
            }

            sawLetterToken = true;
            if (!char.IsUpper(tok[0]) && !hasDigit && !HasInternalUpper(tok))
            {
                return false;
            }
        }

        return sawLetterToken;
    }

    private static bool IsSingleTokenIdentifierOrAcronym(ReadOnlySpan<char> token)
    {
        if (token.IsEmpty)
        {
            return false;
        }

        bool hasLetter = false;
        bool hasDigit = false;
        bool allUpper = true;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (char.IsLetter(c))
            {
                hasLetter = true;
                if (!char.IsUpper(c))
                {
                    allUpper = false;
                }
            }
            else if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
            }
        }

        if (!hasLetter)
        {
            return true;
        }

        return hasDigit || (allUpper && token.Length >= 2) || HasInternalUpper(token);
    }

    private static bool IsCliCommandOrCode(ReadOnlySpan<char> source, ReadOnlySpan<Range> tokens, int count)
    {
        if (count is < 2 or > 6
            || source.IndexOf('?') >= 0
            || source.IndexOf('!') >= 0
            || source.IndexOf(',') >= 0
            || source.IndexOf(';') >= 0)
        {
            return false;
        }

        ReadOnlySpan<char> first = source[tokens[0]];
        if (!IsKnownCliExecutable(first))
        {
            return false;
        }

        // Tolerate Whisper's sentence-initial capitalization and optional trailing period ("Git push origin main."),
        // while rejecting English prose sentences that start with an executable name ("Make sure you save the file.").
        for (int i = 1; i < count; i++)
        {
            if (IsEnglishProseStopword(source[tokens[i]]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsKnownCliExecutable(ReadOnlySpan<char> token) =>
        token.Equals("git", StringComparison.OrdinalIgnoreCase)
        || token.Equals("docker", StringComparison.OrdinalIgnoreCase)
        || token.Equals("kubectl", StringComparison.OrdinalIgnoreCase)
        || token.Equals("npm", StringComparison.OrdinalIgnoreCase)
        || token.Equals("pnpm", StringComparison.OrdinalIgnoreCase)
        || token.Equals("yarn", StringComparison.OrdinalIgnoreCase)
        || token.Equals("cargo", StringComparison.OrdinalIgnoreCase)
        || token.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
        || token.Equals("python", StringComparison.OrdinalIgnoreCase)
        || token.Equals("python3", StringComparison.OrdinalIgnoreCase)
        || token.Equals("pip", StringComparison.OrdinalIgnoreCase)
        || token.Equals("uv", StringComparison.OrdinalIgnoreCase)
        || token.Equals("uvx", StringComparison.OrdinalIgnoreCase)
        || token.Equals("make", StringComparison.OrdinalIgnoreCase)
        || token.Equals("cmake", StringComparison.OrdinalIgnoreCase)
        || token.Equals("curl", StringComparison.OrdinalIgnoreCase)
        || token.Equals("ssh", StringComparison.OrdinalIgnoreCase)
        || token.Equals("ffmpeg", StringComparison.OrdinalIgnoreCase)
        || token.Equals("psql", StringComparison.OrdinalIgnoreCase)
        || token.Equals("sqlite3", StringComparison.OrdinalIgnoreCase);

    private static bool IsEnglishProseStopword(ReadOnlySpan<char> token) =>
        token.Equals("is", StringComparison.OrdinalIgnoreCase)
        || token.Equals("are", StringComparison.OrdinalIgnoreCase)
        || token.Equals("was", StringComparison.OrdinalIgnoreCase)
        || token.Equals("were", StringComparison.OrdinalIgnoreCase)
        || token.Equals("be", StringComparison.OrdinalIgnoreCase)
        || token.Equals("been", StringComparison.OrdinalIgnoreCase)
        || token.Equals("has", StringComparison.OrdinalIgnoreCase)
        || token.Equals("have", StringComparison.OrdinalIgnoreCase)
        || token.Equals("had", StringComparison.OrdinalIgnoreCase)
        || token.Equals("can", StringComparison.OrdinalIgnoreCase)
        || token.Equals("could", StringComparison.OrdinalIgnoreCase)
        || token.Equals("will", StringComparison.OrdinalIgnoreCase)
        || token.Equals("would", StringComparison.OrdinalIgnoreCase)
        || token.Equals("should", StringComparison.OrdinalIgnoreCase)
        || token.Equals("the", StringComparison.OrdinalIgnoreCase)
        || token.Equals("a", StringComparison.OrdinalIgnoreCase)
        || token.Equals("an", StringComparison.OrdinalIgnoreCase)
        || token.Equals("this", StringComparison.OrdinalIgnoreCase)
        || token.Equals("that", StringComparison.OrdinalIgnoreCase)
        || token.Equals("it", StringComparison.OrdinalIgnoreCase)
        || token.Equals("its", StringComparison.OrdinalIgnoreCase)
        || token.Equals("you", StringComparison.OrdinalIgnoreCase)
        || token.Equals("your", StringComparison.OrdinalIgnoreCase)
        || token.Equals("we", StringComparison.OrdinalIgnoreCase)
        || token.Equals("our", StringComparison.OrdinalIgnoreCase)
        || token.Equals("they", StringComparison.OrdinalIgnoreCase)
        || token.Equals("their", StringComparison.OrdinalIgnoreCase)
        || token.Equals("sure", StringComparison.OrdinalIgnoreCase)
        || token.Equals("very", StringComparison.OrdinalIgnoreCase)
        || token.Equals("really", StringComparison.OrdinalIgnoreCase)
        || token.Equals("just", StringComparison.OrdinalIgnoreCase)
        || token.Equals("not", StringComparison.OrdinalIgnoreCase)
        || token.Equals("and", StringComparison.OrdinalIgnoreCase)
        || token.Equals("or", StringComparison.OrdinalIgnoreCase)
        || token.Equals("but", StringComparison.OrdinalIgnoreCase)
        || token.Equals("for", StringComparison.OrdinalIgnoreCase)
        || token.Equals("of", StringComparison.OrdinalIgnoreCase)
        || token.Equals("with", StringComparison.OrdinalIgnoreCase)
        || token.Equals("because", StringComparison.OrdinalIgnoreCase)
        || token.Equals("when", StringComparison.OrdinalIgnoreCase);

    private static bool IsExemptProperNounOrCodeToken(ReadOnlySpan<char> token, bool isSentenceStart)
    {
        if (token.IsEmpty)
        {
            return false;
        }

        bool hasLetter = false;
        bool hasDigit = false;
        bool allUpper = true;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (char.IsLetter(c))
            {
                hasLetter = true;
                if (!char.IsUpper(c))
                {
                    allUpper = false;
                }
            }
            else if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
            }
        }

        if (!hasLetter)
        {
            return true;
        }

        if (hasDigit || (allUpper && token.Length >= 2) || HasInternalUpper(token))
        {
            return true;
        }

        return !isSentenceStart && char.IsUpper(token[0]);
    }

    private static bool HasInternalUpper(ReadOnlySpan<char> token)
    {
        for (int i = 1; i < token.Length; i++)
        {
            if (char.IsUpper(token[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsTokenIgnoreCase(ReadOnlySpan<char> text, ReadOnlySpan<Range> tokens, int count, ReadOnlySpan<char> needle)
    {
        for (int i = 0; i < count; i++)
        {
            if (needle.Equals(text[tokens[i]], StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int CountLetterTokens(ReadOnlySpan<char> text, ReadOnlySpan<Range> tokens, int count)
    {
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<char> tok = text[tokens[i]];
            for (int c = 0; c < tok.Length; c++)
            {
                if (char.IsLetter(tok[c]))
                {
                    total++;
                    break;
                }
            }
        }

        return total;
    }

    private static bool TokenSequencesEqual(
        ReadOnlySpan<char> leftText,
        ReadOnlySpan<Range> leftTokens,
        ReadOnlySpan<char> rightText,
        ReadOnlySpan<Range> rightTokens,
        int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (!leftText[leftTokens[i]].Equals(rightText[rightTokens[i]], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static int CountMatchingTokens(
        ReadOnlySpan<char> needleText,
        ReadOnlySpan<Range> needleTokens,
        int needleCount,
        ReadOnlySpan<char> haystackText,
        ReadOnlySpan<Range> haystackTokens,
        int haystackCount)
    {
        int matched = 0;
        for (int i = 0; i < needleCount; i++)
        {
            ReadOnlySpan<char> tok = needleText[needleTokens[i]];
            for (int j = 0; j < haystackCount; j++)
            {
                if (tok.Equals(haystackText[haystackTokens[j]], StringComparison.OrdinalIgnoreCase))
                {
                    matched++;
                    break;
                }
            }
        }

        return matched;
    }

    internal static bool HasVietnameseDiacritic(ReadOnlySpan<char> text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x00C0)
            {
                continue;
            }

            if (c is 'đ' or 'Đ'
                or (>= '\u1EA0' and <= '\u1EF9')
                or '\u0102' or '\u0103'
                or '\u0110' or '\u0111'
                or '\u0128' or '\u0129'
                or '\u0168' or '\u0169'
                or '\u01A0' or '\u01A1'
                or '\u01AF' or '\u01B0'
                or '\u0300' or '\u0301' or '\u0302' or '\u0303' or '\u0306' or '\u0309' or '\u031B' or '\u0323'
                or 'À' or 'Á' or 'Â' or 'Ã' or 'È' or 'É' or 'Ê' or 'Ì' or 'Í' or 'Ò' or 'Ó' or 'Ô' or 'Õ' or 'Ù' or 'Ú' or 'Ý'
                or 'à' or 'á' or 'â' or 'ã' or 'è' or 'é' or 'ê' or 'ì' or 'í' or 'ò' or 'ó' or 'ô' or 'õ' or 'ù' or 'ú' or 'ý')
            {
                return true;
            }
        }

        return false;
    }
}
