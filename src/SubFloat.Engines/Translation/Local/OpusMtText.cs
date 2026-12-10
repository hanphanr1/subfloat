using System.Buffers;
using System.Globalization;
using System.Text;
using SubFloat.Core.Pipeline;

namespace SubFloat.Engines.Translation.Local;

/// <summary>Result of shaping a Latin-script ASR fragment for Opus-MT sentence translation.</summary>
internal readonly record struct OpusMtSegmentShape(
    string ShapedText,
    bool AddedTerminalPeriod,
    string? StrippedLeadingEllipsis);

/// <summary>Input normalisation, sentence-aware fragment shaping, bounded segmentation and the packed UTF-8 batch format of the native shim.</summary>
internal static class OpusMtText
{
    /// <summary>Removes NUL/control/format characters, collapses whitespace to single spaces, repairs lone surrogates, and composes to NFC.</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        Span<char> units = stackalloc char[2];
        bool pendingSpace = false;
        foreach (Rune rune in text.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune) || Rune.IsControl(rune))
            {
                pendingSpace |= sb.Length > 0;
                continue;
            }

            if (rune.Value is not (0x200C or 0x200D) && Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format)
            {
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            int written = rune.EncodeToUtf16(units);
            sb.Append(units[..written]);
        }

        string result = sb.ToString();
        return result.IsNormalized(NormalizationForm.FormC) ? result : result.Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Cleans spoken-ASR artifacts on English source text before sentence splitting and local MT decoding:
    /// collapses immediate stutter duplicates (including comma-separated <c>we, we</c> → <c>we</c>) and spoken decades
    /// (<c>eighty s</c> → <c>80s</c>), and turns spurious mid-sentence periods followed by a lowercase continuation word
    /// (<c>machine learning. things at scale</c> → <c>machine learning, things at scale</c>) into commas so Marian does
    /// not split the clause in half. Zero allocation when nothing changes.
    /// </summary>
    internal static string CleanEnglishForTranslation(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        string cleaned = StreamingCaptionText.NormalizeEnglishStreamingHypothesis(text);
        return JoinSpuriousLowercasePeriods(cleaned) ?? cleaned;
    }

    private static string? JoinSpuriousLowercasePeriods(string text)
    {
        StringBuilder? sb = null;
        int copied = 0;
        for (int i = 1; i < text.Length - 2; i++)
        {
            if (text[i] != '.'
                || text[i + 1] != ' '
                || !char.IsAsciiLetterLower(text[i + 2])
                || !char.IsLetter(text[i - 1])
                || EndsAbbreviation(text, 0, i))
            {
                continue;
            }

            sb ??= new StringBuilder(text.Length);
            sb.Append(text, copied, i - copied);
            sb.Append(',');
            copied = i + 1;
        }

        return sb?.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>
    /// Shapes a Latin-script ASR fragment into a sentence-framed input for Opus-MT (collapses ASR punctuation artifacts,
    /// strips dangling leading ellipsis, capitalises the opening lowercase word when not camelCase, and appends a
    /// synthetic terminal period when missing). Returns the input unchanged for CJK sources or already-framed sentences.
    /// </summary>
    public static OpusMtSegmentShape ShapeSegment(string segment, string sourceLanguage)
    {
        if (string.IsNullOrEmpty(segment) || sourceLanguage is not ("en" or "vi"))
        {
            return new OpusMtSegmentShape(segment, AddedTerminalPeriod: false, StrippedLeadingEllipsis: null);
        }

        segment = SanitizePunctuation(segment) ?? segment;

        ReadOnlySpan<char> span = segment.AsSpan();
        string? strippedEllipsis = null;

        int ellipsisEnd = 0;
        if (span.StartsWith("...", StringComparison.Ordinal))
        {
            ellipsisEnd = 3;
            while (ellipsisEnd < span.Length && span[ellipsisEnd] == '.')
            {
                ellipsisEnd++;
            }
        }
        else if (span[0] == '…')
        {
            ellipsisEnd = 1;
            while (ellipsisEnd < span.Length && span[ellipsisEnd] == '…')
            {
                ellipsisEnd++;
            }
        }

        if (ellipsisEnd > 0)
        {
            int afterSpaces = ellipsisEnd;
            while (afterSpaces < span.Length && span[afterSpaces] == ' ')
            {
                afterSpaces++;
            }

            if (afterSpaces < span.Length && ContainsLatinLetter(span[afterSpaces..]))
            {
                strippedEllipsis = segment[..afterSpaces];
                span = span[afterSpaces..];
            }
        }

        if (!ContainsLatinLetter(span))
        {
            return new OpusMtSegmentShape(segment, AddedTerminalPeriod: false, StrippedLeadingEllipsis: null);
        }

        bool capitalizeFirst = char.IsLower(span[0]) && (span.Length == 1 || !char.IsUpper(span[1]));
        bool addPeriod = !HasTerminalPunctuation(span) && CanAppendPeriod(span[^1]);

        if (strippedEllipsis is null && !capitalizeFirst && !addPeriod)
        {
            return new OpusMtSegmentShape(segment, AddedTerminalPeriod: false, StrippedLeadingEllipsis: null);
        }

        var sb = new StringBuilder(span.Length + (addPeriod ? 1 : 0));
        if (capitalizeFirst)
        {
            sb.Append(char.ToUpper(span[0], CultureInfo.InvariantCulture));
            sb.Append(span[1..]);
        }
        else
        {
            sb.Append(span);
        }

        if (addPeriod)
        {
            sb.Append('.');
        }

        return new OpusMtSegmentShape(sb.ToString(), addPeriod, strippedEllipsis);
    }

    /// <summary>
    /// Collapses ASR punctuation artifacts that make Marian stop mid-sentence: ",." ".," ",," ";." ":." become one mark
    /// ("." at the end of the text), and an ellipsis followed by more words becomes ", ". Leading and trailing ellipses,
    /// decimals and letter abbreviations ("U.S.,") are kept. Returns <see langword="null"/> when nothing changes.
    /// </summary>
    internal static string? SanitizePunctuation(string text)
    {
        StringBuilder? sb = null;
        int copied = 0;
        for (int i = 0; i < text.Length; i++)
        {
            int ellipsisEnd = EllipsisEnd(text, i);
            if (ellipsisEnd > i)
            {
                int next = ellipsisEnd;
                while (next < text.Length && text[next] == ' ')
                {
                    next++;
                }

                bool leading = text.AsSpan(0, i).Trim().IsEmpty;
                if (!leading && next < text.Length && char.IsLetterOrDigit(text[next]))
                {
                    sb ??= new StringBuilder(text.Length);
                    sb.Append(text, copied, i - copied);
                    while (sb.Length > 0 && sb[^1] == ' ')
                    {
                        sb.Length--;
                    }

                    // "word, ... next" keeps its own separator instead of doubling it ("word,, next").
                    sb.Append(sb.Length > 0 && sb[^1] is ',' or ';' or ':' ? " " : ", ");
                    copied = next;
                }

                i = ellipsisEnd - 1;
                continue;
            }

            if (i + 1 >= text.Length || !IsArtifactPair(text[i], text[i + 1]) || IsLetterAbbreviationDot(text, i))
            {
                continue;
            }

            int after = i + 2;
            while (after < text.Length && text[after] is ',' or '.' && EllipsisEnd(text, after) == after)
            {
                after++;
            }

            bool final = text.AsSpan(after).Trim().TrimEnd("\"'”’)]").IsEmpty;
            sb ??= new StringBuilder(text.Length);
            sb.Append(text, copied, i - copied);
            sb.Append(final ? '.' : text[i] is ';' or ':' ? text[i] : ',');
            copied = after;
            i = after - 1;
        }

        return sb?.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>
    /// Repairs spacing the model inserts into a name it otherwise keeps ("C #" → "C#"). Returns <see langword="null"/>
    /// when nothing changes.
    /// </summary>
    internal static string? RepairKnownNames(string text)
    {
        int index = text.IndexOf("C #", StringComparison.Ordinal);
        if (index < 0)
        {
            return null;
        }

        StringBuilder? sb = null;
        int copied = 0;
        while (index >= 0)
        {
            int end = index + 3;
            bool startOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            bool endOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk)
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, copied, index - copied).Append("C#");
                copied = end;
            }

            index = text.IndexOf("C #", end, StringComparison.Ordinal);
        }

        return sb?.Append(text, copied, text.Length - copied).ToString();
    }

    private static readonly (string SourcePhrase, string BadVietnamese, string FixedVietnamese)[] LiteralCalqueRepairs =
    [
        ("neural network", "mạng lưới thần kinh", "mạng nơ-ron"),
        ("neural network", "mạng thần kinh", "mạng nơ-ron"),
        ("deep dive", "lặn sâu", "phân tích sâu"),
        ("educate me", "dạy con", "giải thích cho tôi"),
        ("locally", "tại địa phương", "cục bộ"),
        ("local environment", "môi trường địa phương", "môi trường cục bộ"),
        ("fall back gracefully", "quay lại một cách duyên dáng", "chuyển dự phòng mượt mà"),
        ("unload the weights", "dỡ trọng lượng", "giải phóng trọng số"),
        ("tray app", "ứng dụng khay", "ứng dụng khay hệ thống"),
        ("captions", "chú thích", "phụ đề"),
        ("profiler", "hồ sơ", "profiler"),
        ("hot loop", "vòng nóng", "vòng lặp nóng"),
        ("tight loop", "vòng lặp chặt chẽ", "vòng lặp kín"),
        ("hammering it", "búa nó", "gửi yêu cầu dồn dập"),
        ("container image", "hình ảnh container", "container image"),
        ("opacity", "độ mờ đục", "độ mờ"),
        ("saves you from", "giúp bạn tiết kiệm từ", "giúp bạn tránh khỏi"),
        ("drop a comment", "thả một bình luận", "để lại bình luận"),
        ("polling on a timer", "bỏ phiếu trên một bộ đếm thời gian", "polling trên bộ đếm thời gian"),
        ("polling on a timer", "bỏ phiếu trên bộ đếm thời gian", "polling trên bộ đếm thời gian"),
    ];

    /// <summary>
    /// Source-conditioned post-decode repair for literal Vietnamese calques that perturb surrounding syntax when masked
    /// before decoding (<c>neural network(s)</c> → <c>mạng thần kinh</c>, <c>deep dive</c> → <c>lặn sâu</c>,
    /// <c>educate me</c> → <c>dạy con</c>). Applies only when BOTH the English source contains the trigger phrase and
    /// the Vietnamese output contains the exact mistranslated calque; zero allocation when nothing matches.
    /// </summary>
    internal static string RepairLiteralCalques(string source, string output)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(output))
        {
            return output;
        }

        string result = output;
        for (int i = 0; i < LiteralCalqueRepairs.Length; i++)
        {
            (string sourcePhrase, string badVi, string fixedVi) = LiteralCalqueRepairs[i];
            if (!source.Contains(sourcePhrase, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int idx = result.IndexOf(badVi, StringComparison.OrdinalIgnoreCase);
            if (idx < 0)
            {
                continue;
            }

            var sb = new StringBuilder(result.Length + fixedVi.Length);
            int copied = 0;
            while (idx >= 0)
            {
                int end = idx + badVi.Length;
                bool startOk = idx == 0 || !char.IsLetterOrDigit(result[idx - 1]);
                bool endOk = end == result.Length || !char.IsLetterOrDigit(result[end]);
                if (startOk && endOk)
                {
                    sb.Append(result, copied, idx - copied);
                    if (char.IsUpper(result[idx]) && fixedVi.Length > 0 && char.IsLower(fixedVi[0]))
                    {
                        sb.Append(char.ToUpper(fixedVi[0], CultureInfo.InvariantCulture));
                        sb.Append(fixedVi, 1, fixedVi.Length - 1);
                    }
                    else
                    {
                        sb.Append(fixedVi);
                    }

                    copied = end;
                }

                idx = result.IndexOf(badVi, end, StringComparison.OrdinalIgnoreCase);
            }

            if (copied > 0)
            {
                result = sb.Append(result, copied, result.Length - copied).ToString();
            }
        }

        return result;
    }

    private static int EllipsisEnd(string text, int index)
    {
        if (text[index] == '…')
        {
            int end = index + 1;
            while (end < text.Length && text[end] is '…' or '.')
            {
                end++;
            }

            return end;
        }

        if (text[index] == '.' && index + 2 < text.Length && text[index + 1] == '.' && text[index + 2] == '.')
        {
            int end = index + 3;
            while (end < text.Length && text[end] == '.')
            {
                end++;
            }

            return end;
        }

        return index;
    }

    private static bool IsArtifactPair(char first, char second) =>
        (first, second) is (',', '.') or ('.', ',') or (',', ',') or (';', '.') or (':', '.');

    // "U.S.," and "e.g.," end in an abbreviation dot, not an ASR artifact.
    private static bool IsLetterAbbreviationDot(string text, int index) =>
        text[index] == '.' && index >= 2 && char.IsLetter(text[index - 1]) && text[index - 2] == '.';

    /// <summary>
    /// Reverses synthetic punctuation added by <see cref="ShapeSegment"/> without disturbing abbreviations,
    /// ellipses, or punctuation that was already present in the original source.
    /// </summary>
    public static string RestoreShapedOutput(string output, OpusMtSegmentShape shape)
    {
        if (string.IsNullOrEmpty(output) || (!shape.AddedTerminalPeriod && shape.StrippedLeadingEllipsis is null))
        {
            return output;
        }

        ReadOnlySpan<char> span = output.AsSpan().Trim();
        if (span.IsEmpty)
        {
            return output;
        }

        if (shape.AddedTerminalPeriod && span[^1] == '.' && !ShouldKeepTrailingPeriod(span))
        {
            span = span[..^1].TrimEnd();
        }

        if (shape.StrippedLeadingEllipsis is not null
            && !span.StartsWith("...", StringComparison.Ordinal)
            && (span.IsEmpty || span[0] != '…'))
        {
            return string.Concat(shape.StrippedLeadingEllipsis, span);
        }

        return span.Length == output.Length ? output : span.ToString();
    }

    /// <summary>
    /// The model capitalises every decoded clause. When <paramref name="sourceClause"/> continues a sentence (starts
    /// lowercase, or with "I"), lowercases the first word of its <paramref name="output"/> unless that word is an
    /// acronym or name ("NASA", "AI"), so pre-split clauses join as one sentence. Allocates only when it changes.
    /// </summary>
    internal static string LowercaseContinuation(string output, string sourceClause)
    {
        int s = 0;
        while (s < sourceClause.Length && !char.IsLetter(sourceClause[s]))
        {
            s++;
        }

        bool continues = s < sourceClause.Length && (char.IsLower(sourceClause[s])
            || (sourceClause[s] == 'I' && (s + 1 == sourceClause.Length || !char.IsLetterOrDigit(sourceClause[s + 1]))));
        int o = 0;
        while (o < output.Length && !char.IsLetter(output[o]))
        {
            o++;
        }

        if (!continues || o >= output.Length || !char.IsUpper(output[o]))
        {
            return output;
        }

        // "Học" or a one-letter word ("Ở") is lowered; "NASA", "AI", "T3" keep their case.
        bool nextKeepsWord = o + 1 < output.Length && char.IsLetterOrDigit(output[o + 1]);
        if (nextKeepsWord && !char.IsLower(output[o + 1]))
        {
            return output;
        }

        return string.Create(output.Length, (output, o), static (span, state) =>
        {
            state.output.AsSpan().CopyTo(span);
            span[state.o] = char.ToLowerInvariant(span[state.o]);
        });
    }

    /// <summary>
    /// When a leading clause ended with clause punctuation (<c>,</c> <c>;</c> <c>:</c>) and the standalone decode
    /// replaced it with a terminal period (<c>.</c>), restores the clause separator so joining the next clause keeps
    /// one smooth sentence. Allocates only when it changes.
    /// </summary>
    internal static string PreserveLeadingClausePunctuation(string output, string sourceClause)
    {
        if (string.IsNullOrEmpty(output) || string.IsNullOrEmpty(sourceClause))
        {
            return output;
        }

        ReadOnlySpan<char> src = sourceClause.AsSpan().TrimEnd();
        if (src.IsEmpty)
        {
            return output;
        }

        char clausePunct = src[^1];
        if (clausePunct is not (',' or ';' or ':'))
        {
            return output;
        }

        ReadOnlySpan<char> outSpan = output.AsSpan().TrimEnd();
        if (outSpan.IsEmpty || outSpan[^1] != '.')
        {
            return output;
        }

        // Preserve ellipses ("...").
        if (outSpan.Length >= 2 && outSpan[^2] == '.')
        {
            return output;
        }

        return string.Create(outSpan.Length, (output, outSpan.Length, clausePunct), static (span, state) =>
        {
            state.output.AsSpan(0, state.Length - 1).CopyTo(span);
            span[state.Length - 1] = state.clausePunct;
        });
    }

    /// <summary>Single-clause inputs longer than this are pre-split at clause/word boundaries before local MT decoding.</summary>
    internal const int LongClauseSplitThresholdChars = 140;

    /// <summary>Maximum target length for each sub-clause emitted by <see cref="TrySplitLongClauses"/>.</summary>
    internal const int LongClauseMaxChars = 120;

    private const int MinClauseTailChars = 25;
    private const int SpeculativePunctMinWords = 4;
    private const int SpeculativePunctMinChars = 20;
    private const int SpeculativeTailMinWords = 3;
    private const int SpeculativeTailMinChars = 14;
    private const int SpeculativeConjunctionMinWords = 7;
    private const int SpeculativeConjunctionMinChars = 38;
    private const int SpeculativeConjunctionTailMinWords = 4;
    private const int SpeculativeConjunctionTailMinChars = 18;

    private static readonly string[] SafeClauseConjunctions =
    [
        "and", "but", "because", "although", "while", "whereas", "however",
        "unless", "which", "instead", "otherwise", "before", "after", "whenever",
    ];

    /// <summary>
    /// True when <paramref name="text"/> is a substantial completed leading clause ending at natural clause or
    /// sentence punctuation (<c>,</c> <c>;</c> <c>:</c> <c>—</c> <c>.</c> <c>?</c> <c>!</c>), eligible for speculative
    /// caching while the speaker continues the utterance.
    /// </summary>
    internal static bool EndsWithCompletedClause(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > OpusMtClauseCache.MaxSourceChars)
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = text.AsSpan().Trim();
        if (trimmed.Length < SpeculativePunctMinChars)
        {
            return false;
        }

        char last = trimmed[^1];
        if (last is not (',' or ';' or ':' or '—' or '–' or '.' or '?' or '!'))
        {
            return false;
        }

        return CountWords(trimmed) >= SpeculativePunctMinWords;
    }

    /// <summary>
    /// Splits a single-sentence Latin-script utterance at natural clause boundaries (<c>,</c> <c>;</c> <c>:</c>
    /// <c>—</c> followed by a space, or safe English clause conjunctions once a clause is long) so leading clauses can
    /// be speculatively translated, cached, and reused as the utterance grows. Never splits short openers (e.g.
    /// <c>"First,"</c>), numeric commas (<c>"1,000"</c>), or short conjunctions (<c>"read and write"</c>).
    /// Returns <see langword="null"/> when the text is a single clause.
    /// </summary>
    internal static string[]? TrySplitSpeculativeClauses(string text)
    {
        if (string.IsNullOrEmpty(text) || text.Length < SpeculativePunctMinChars + SpeculativeTailMinChars + 1)
        {
            return null;
        }

        List<string>? clauses = null;
        int start = 0;
        while (start < text.Length)
        {
            while (start < text.Length && text[start] == ' ')
            {
                start++;
            }

            if (start >= text.Length)
            {
                break;
            }

            int split = FindNextSpeculativeClauseBreak(text, start);
            if (split <= start)
            {
                if (clauses is null)
                {
                    return null;
                }

                AppendSpeculativeClause(clauses, text[start..].TrimEnd());
                break;
            }

            clauses ??= new List<string>(4);
            AppendSpeculativeClause(clauses, text[start..split].Trim());
            start = split;
        }

        return clauses is { Count: > 1 } ? clauses.ToArray() : null;
    }

    private static void AppendSpeculativeClause(List<string> clauses, string clause)
    {
        if (clause.Length == 0)
        {
            return;
        }

        if (clause.Length > LongClauseSplitThresholdChars && TrySplitLongClauses(clause) is { } subClauses)
        {
            clauses.AddRange(subClauses);
            return;
        }

        clauses.Add(clause);
    }

    private static int FindNextSpeculativeClauseBreak(string text, int start)
    {
        // 1. Prefer the earliest natural clause punctuation followed by a space once the leading clause is substantial.
        int words = 0;
        bool inWord = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (char.IsLetterOrDigit(c))
            {
                if (!inWord)
                {
                    words++;
                    inWord = true;
                }
            }
            else if (c is not ('\'' or '’' or '-'))
            {
                inWord = false;
            }

            if (c == ' ' && i > start && text[i - 1] is ',' or ';' or ':' or '—' or '–')
            {
                int leadLen = i - start;
                if (words >= SpeculativePunctMinWords && leadLen >= SpeculativePunctMinChars)
                {
                    ReadOnlySpan<char> tail = text.AsSpan(i + 1).Trim();
                    if (tail.Length >= SpeculativeTailMinChars && CountWords(tail) >= SpeculativeTailMinWords)
                    {
                        return i;
                    }
                }
            }
        }

        // 2. For long unpunctuated clauses, split before a safe clause conjunction once the lead is >= 8 words / 45 chars.
        words = 0;
        inWord = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ' ')
            {
                inWord = false;
                int leadLen = i - start;
                if (words >= SpeculativeConjunctionMinWords && leadLen >= SpeculativeConjunctionMinChars
                    && StartsWithSafeConjunction(text, i + 1))
                {
                    ReadOnlySpan<char> tail = text.AsSpan(i + 1).Trim();
                    if (tail.Length >= SpeculativeConjunctionTailMinChars && CountWords(tail) >= SpeculativeConjunctionTailMinWords)
                    {
                        return i;
                    }
                }

                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                if (!inWord)
                {
                    words++;
                    inWord = true;
                }
            }
            else if (c is not ('\'' or '’' or '-'))
            {
                inWord = false;
            }
        }

        return -1;
    }

    private static bool StartsWithSafeConjunction(string text, int index)
    {
        if (index >= text.Length)
        {
            return false;
        }

        ReadOnlySpan<char> rest = text.AsSpan(index);
        for (int i = 0; i < SafeClauseConjunctions.Length; i++)
        {
            string conj = SafeClauseConjunctions[i];
            if (rest.Length > conj.Length
                && rest[..conj.Length].Equals(conj, StringComparison.OrdinalIgnoreCase)
                && rest[conj.Length] == ' ')
            {
                if (conj.Equals("and", StringComparison.OrdinalIgnoreCase)
                    && IsCoordinatedObjectContinuation(rest[(conj.Length + 1)..]))
                {
                    return false;
                }

                return true;
            }
        }

        return false;
    }

    // Never split before "and" when it introduces a coordinated object/noun phrase sharing the previous verb
    // (e.g. "practice your listening skills and also your pronunciation skills").
    private static bool IsCoordinatedObjectContinuation(ReadOnlySpan<char> afterAnd)
    {
        afterAnd = afterAnd.TrimStart();
        if (afterAnd.IsEmpty)
        {
            return true;
        }

        int wordEnd = afterAnd.IndexOf(' ');
        ReadOnlySpan<char> nextWord = wordEnd < 0 ? afterAnd : afterAnd[..wordEnd];
        return nextWord.Equals("also", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("your", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("my", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("our", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("their", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("his", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("her", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("its", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("the", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("a", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("an", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("this", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("that", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("these", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("those", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("some", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("any", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("other", StringComparison.OrdinalIgnoreCase)
            || nextWord.Equals("more", StringComparison.OrdinalIgnoreCase);
    }

    private static int CountWords(ReadOnlySpan<char> span)
    {
        int words = 0;
        bool inWord = false;
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsLetterOrDigit(c))
            {
                if (!inWord)
                {
                    words++;
                    inWord = true;
                }
            }
            else if (c is not ('\'' or '’' or '-'))
            {
                inWord = false;
            }
        }

        return words;
    }

    /// <summary>
    /// Splits a long single-sentence/run-on Latin-script segment (<c>&gt; thresholdChars</c>) into bounded sub-clauses
    /// (<c>&lt;= maxClauseChars</c> where whitespace allows), preferring clean clause boundaries (<c>,</c> / <c>;</c>)
    /// and falling back to balanced word boundaries without ever cutting mid-word. Returns <see langword="null"/> when
    /// the input is within <paramref name="thresholdChars"/> or cannot be cleanly split.
    /// </summary>
    internal static string[]? TrySplitLongClauses(
        string text,
        int thresholdChars = LongClauseSplitThresholdChars,
        int maxClauseChars = LongClauseMaxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= thresholdChars)
        {
            return null;
        }

        List<string>? parts = null;
        int start = 0;
        while (start < text.Length)
        {
            while (start < text.Length && text[start] == ' ')
            {
                start++;
            }

            if (start >= text.Length)
            {
                break;
            }

            int remaining = text.Length - start;
            if (remaining <= thresholdChars)
            {
                if (parts is null)
                {
                    return null;
                }

                parts.Add(text[start..].TrimEnd());
                break;
            }

            int limit = Math.Min(start + maxClauseChars, text.Length - 1);
            int split = FindBestClauseBreak(text, start, limit, remaining);
            if (split <= start)
            {
                // Single unbreakable token exceeds maxClauseChars: advance to its end rather than splitting mid-word.
                int tokenEnd = start;
                while (tokenEnd < text.Length && text[tokenEnd] != ' ')
                {
                    tokenEnd++;
                }

                if (tokenEnd >= text.Length)
                {
                    if (parts is null)
                    {
                        return null;
                    }

                    parts.Add(text[start..].TrimEnd());
                    break;
                }

                split = tokenEnd;
            }

            parts ??= new List<string>(4);
            string piece = text[start..split].Trim();
            if (piece.Length > 0)
            {
                parts.Add(piece);
            }

            start = split;
        }

        return parts is { Count: > 1 } ? parts.ToArray() : null;
    }

    private static int FindBestClauseBreak(string text, int start, int limit, int remaining)
    {
        int minBreak = start + MinClauseTailChars;
        int maxAllowed = text.Length - MinClauseTailChars;
        int searchEnd = Math.Min(limit, maxAllowed);
        if (searchEnd >= minBreak)
        {
            // 1. Prefer the latest clean clause punctuation (',' or ';') followed by a space within [minBreak .. searchEnd].
            for (int i = searchEnd; i >= minBreak; i--)
            {
                if (text[i] == ' ' && i > start && text[i - 1] is ',' or ';')
                {
                    return i;
                }
            }
        }

        // 2. Fall back to a balanced word boundary near the midpoint (when remaining <= 2 * maxClauseChars) or limit.
        int preferredEnd = remaining <= (limit - start) * 2
            ? Math.Min(limit, start + (remaining / 2) + 12)
            : limit;
        int fallbackEnd = Math.Min(preferredEnd, maxAllowed);
        for (int i = fallbackEnd; i >= minBreak; i--)
        {
            if (text[i] == ' ')
            {
                return i;
            }
        }

        // 3. Last resort: any space up to limit.
        for (int i = limit; i > start; i--)
        {
            if (text[i] == ' ')
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Splits normalised text into sentence-aligned segments of at most <paramref name="maxSegmentChars"/> characters,
    /// packing short sentences together. Throws <see cref="OpusMtException"/> when more than <paramref name="maxSegments"/> are needed.
    /// </summary>
    public static IReadOnlyList<string> Segment(string text, int maxSegmentChars, int maxSegments)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegmentChars, 2);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxSegments, 1);
        if (text.Length <= maxSegmentChars)
        {
            return [text];
        }

        var pieces = new List<(string Text, bool SpaceBefore)>();
        int start = 0;
        bool spaceBefore = false;
        while (start < text.Length)
        {
            int end = FindSentenceEnd(text, start);
            AddBounded(pieces, text[start..end], spaceBefore, maxSegmentChars);
            int next = end;
            while (next < text.Length && text[next] == ' ')
            {
                next++;
            }

            spaceBefore = next > end;
            start = next;
        }

        var segments = new List<string>();
        var current = new StringBuilder(maxSegmentChars);
        foreach ((string piece, bool space) in pieces)
        {
            int separator = current.Length > 0 && space ? 1 : 0;
            if (current.Length > 0 && current.Length + separator + piece.Length > maxSegmentChars)
            {
                segments.Add(current.ToString());
                current.Clear();
                separator = 0;
            }

            if (separator == 1)
            {
                current.Append(' ');
            }

            current.Append(piece);
        }

        if (current.Length > 0)
        {
            segments.Add(current.ToString());
        }

        if (segments.Count > maxSegments)
        {
            throw new OpusMtException(
                OpusMtErrorKind.InputTooLong,
                string.Create(CultureInfo.InvariantCulture, $"Source text needs more than {maxSegments} segments."));
        }

        return segments;
    }

    /// <summary>Joins translated segments: no separator for ja/zh targets, a single space otherwise.</summary>
    public static string Join(IEnumerable<string> segments, string targetLanguage)
    {
        if (segments is IReadOnlyList<string> list)
        {
            if (list.Count == 0)
            {
                return string.Empty;
            }

            if (list.Count == 1)
            {
                return list[0].Trim();
            }
        }

        string language = OpusMtRoute.NormalizeLanguage(targetLanguage);
        bool addSpace = language is not ("ja" or "zh");
        var sb = new StringBuilder();
        foreach (string segment in segments)
        {
            ReadOnlySpan<char> trimmed = segment.AsSpan().Trim();
            if (trimmed.IsEmpty)
            {
                continue;
            }

            if (addSpace && sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(trimmed);
        }

        return sb.ToString();
    }

    /// <summary>Packs lines as NUL-terminated UTF-8 into a buffer rented from <see cref="ArrayPool{T}.Shared"/>.</summary>
    public static byte[] PackUtf8(IReadOnlyList<string> lines, out int length)
    {
        length = 0;
        foreach (string line in lines)
        {
            length = checked(length + Encoding.UTF8.GetByteCount(line) + 1);
        }

        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
        int offset = 0;
        foreach (string line in lines)
        {
            int written = Encoding.UTF8.GetBytes(line, buffer.AsSpan(offset));
            for (int i = offset; i < offset + written; i++)
            {
                if (buffer[i] == 0)
                {
                    buffer[i] = (byte)' ';
                }
            }

            offset += written;
            buffer[offset++] = 0;
        }

        return buffer;
    }

    public static string[] UnpackUtf8(byte[] buffer, int length, int count)
    {
        if (length < 0 || length > buffer.Length)
        {
            throw Malformed();
        }

        var lines = new string[count];
        int start = 0;
        for (int i = 0; i < count; i++)
        {
            int end = start < length ? Array.IndexOf(buffer, (byte)0, start, length - start) : -1;
            if (end < 0)
            {
                throw Malformed();
            }

            lines[i] = Encoding.UTF8.GetString(buffer, start, end - start);
            start = end + 1;
        }

        if (start != length)
        {
            throw Malformed();
        }

        return lines;
    }

    private static OpusMtException Malformed() =>
        new(OpusMtErrorKind.Internal, "The local translation engine returned a malformed batch.");

    // ASCII terminal punctuation is a boundary when followed by more words. Keep hesitation ellipses,
    // decimal points and stacked commas with their sentence so input shaping can handle them.
    internal static int FindInnerSentenceEnd(string text, int start)
    {
        for (int i = start; i < text.Length - 1; i++)
        {
            char mark = text[i];
            if (mark is not ('.' or '?' or '!') || (mark == '.' && i > start && text[i - 1] is '.' or ',' or ';' or ':')
                || (mark == '.' && EndsAbbreviation(text, start, i)))
            {
                continue;
            }

            int next = i + 1;
            while (next < text.Length && text[next] is '?' or '!' or '"' or '\'' or '”' or '’' or ')')
            {
                next++;
            }

            if (next < text.Length && text[next] == ' ')
            {
                return next;
            }
        }

        return text.Length;
    }

    private static readonly string[] Abbreviations = ["Dr", "Mr", "Mrs", "Ms", "Prof", "St", "vs", "Jr", "Sr"];

    // A title ("Dr."), a dotted abbreviation ("U.S.", "e.g.") or a single-letter initial ("J.") does not end a sentence.
    private static bool EndsAbbreviation(string text, int start, int dot)
    {
        int wordStart = dot;
        while (wordStart > start && text[wordStart - 1] != ' ')
        {
            wordStart--;
        }

        ReadOnlySpan<char> word = text.AsSpan(wordStart, dot - wordStart);
        if (word.Length == 1)
        {
            return char.IsLetter(word[0]);
        }

        bool dotted = false;
        foreach (char c in word)
        {
            if (c == '.')
            {
                dotted = true;
            }
            else if (!char.IsLetter(c))
            {
                return false;
            }
        }

        if (dotted)
        {
            return true;
        }

        foreach (string abbreviation in Abbreviations)
        {
            if (word.Equals(abbreviation, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static int FindSentenceEnd(string text, int start)
    {
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            bool cjk = c is '。' or '！' or '？' or '．';
            if (!cjk && c is not ('.' or '!' or '?' or '…'))
            {
                continue;
            }

            int j = i + 1;
            while (j < text.Length && (text[j] is '.' or '!' or '?' or '…' or '。' or '！' or '？' or '"' or '\'' or '”' or '’' or ')' or '」' or '』'))
            {
                j++;
            }

            if (cjk || j == text.Length || text[j] == ' ')
            {
                return j;
            }

            i = j - 1;
        }

        return text.Length;
    }

    private static void AddBounded(List<(string Text, bool SpaceBefore)> pieces, string sentence, bool spaceBefore, int maxChars)
    {
        while (sentence.Length > maxChars)
        {
            int cut = sentence.LastIndexOf(' ', maxChars);
            bool atSpace = cut > 0;
            if (!atSpace)
            {
                cut = char.IsHighSurrogate(sentence[maxChars - 1]) ? maxChars - 1 : maxChars;
            }

            pieces.Add((sentence[..cut], spaceBefore));
            sentence = atSpace ? sentence[(cut + 1)..] : sentence[cut..];
            spaceBefore = atSpace;
        }

        if (sentence.Length > 0)
        {
            pieces.Add((sentence, spaceBefore));
        }
    }

    private static bool ContainsLatinLetter(ReadOnlySpan<char> span)
    {
        for (int i = 0; i < span.Length; i++)
        {
            char c = span[i];
            if (char.IsLetter(c) && !OpusMtDegenerationGuard.IsCjk(c))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasTerminalPunctuation(ReadOnlySpan<char> span)
    {
        int i = span.Length - 1;
        while (i >= 0 && span[i] is '"' or '\'' or '”' or '’' or ')' or ']' or '」' or '』')
        {
            i--;
        }

        return i >= 0 && span[i] is '.' or '!' or '?' or '…' or '。' or '！' or '？';
    }

    private static bool CanAppendPeriod(char last) =>
        char.IsLetterOrDigit(last) || last is ')' or ']' or '"' or '\'' or '”' or '’';

    private static bool ShouldKeepTrailingPeriod(ReadOnlySpan<char> span)
    {
        if (span.Length < 2)
        {
            return true;
        }

        // Preserve ellipses ("...").
        if (span[^2] == '.')
        {
            return true;
        }

        // Only letter-dotted abbreviations (such as "U.S.", "e.g.", "i.e.", "a.m.", "Ph.D.") keep the trailing period;
        // decimals ("3.5"), versions ("2.0"), and domains ("example.com") strip the synthetic period cleanly.
        if (!char.IsLetter(span[^2]))
        {
            return false;
        }

        int tokenStart = span.Length - 2;
        while (tokenStart > 0 && !char.IsWhiteSpace(span[tokenStart - 1]))
        {
            tokenStart--;
        }

        ReadOnlySpan<char> token = span[tokenStart..^1];
        int lastDot = token.LastIndexOf('.');
        if (lastDot <= 0 || token.Length - lastDot - 1 != 1)
        {
            return false;
        }

        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (c == '.')
            {
                if (i == 0 || i == token.Length - 1 || !char.IsLetter(token[i - 1]) || !char.IsLetter(token[i + 1]))
                {
                    return false;
                }
            }
            else if (!char.IsLetter(c))
            {
                return false;
            }
        }

        return true;
    }
}
