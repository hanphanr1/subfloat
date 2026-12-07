using System.Buffers;
using System.Text;
using SubFloat.Core.Languages;
using SubFloat.Core.Text;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>Reason why <see cref="OutputSanitizer"/> rejected a raw translator output.</summary>
public enum SanitizeFailureReason
{
    None,
    EmptySource,
    EmptyOutput,
    SourceEcho,
    LengthRatioTooLow,
    LengthRatioTooHigh,
}

/// <summary>Bounds for <see cref="OutputSanitizer"/>.</summary>
public sealed record OutputSanitizerOptions
{
    public const double DefaultMinLengthRatio = 0.2;
    public const double DefaultMaxLengthRatio = 4.0;
    public const int DefaultMaxOutputChars = 4_096;

    public OutputSanitizerOptions(
        double minLengthRatio = DefaultMinLengthRatio,
        double maxLengthRatio = DefaultMaxLengthRatio,
        int maxOutputChars = DefaultMaxOutputChars)
    {
        if (double.IsNaN(minLengthRatio) || double.IsInfinity(minLengthRatio) || minLengthRatio <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(minLengthRatio), minLengthRatio, "Must be finite and greater than 0.");
        }

        if (double.IsNaN(maxLengthRatio) || double.IsInfinity(maxLengthRatio) || maxLengthRatio < minLengthRatio)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLengthRatio), maxLengthRatio, "Must be finite and >= MinLengthRatio.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxOutputChars, 16);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxOutputChars, 65_536);

        MinLengthRatio = minLengthRatio;
        MaxLengthRatio = maxLengthRatio;
        MaxOutputChars = maxOutputChars;
    }

    public double MinLengthRatio { get; }
    public double MaxLengthRatio { get; }
    public int MaxOutputChars { get; }
}

/// <summary>
/// Validation outcome produced by <see cref="OutputSanitizer"/>.
/// <see cref="ToString"/> omits translated text so logs never leak content.
/// </summary>
public readonly record struct SanitizeResult(
    bool IsValid,
    string? Text,
    SanitizeFailureReason FailureReason,
    double LengthRatio)
{
    public TranslationResult ToTranslationResult()
    {
        if (IsValid && !string.IsNullOrEmpty(Text))
        {
            return TranslationResult.Succeeded(Text);
        }

        return TranslationResult.FailedValidation(FailureReason switch
        {
            SanitizeFailureReason.EmptySource => "Source text was empty.",
            SanitizeFailureReason.EmptyOutput => "Translator returned empty output after sanitisation.",
            SanitizeFailureReason.SourceEcho => "Translator output echoed the source text.",
            SanitizeFailureReason.LengthRatioTooLow => "Translator output was shorter than the allowed cell-width ratio.",
            SanitizeFailureReason.LengthRatioTooHigh => "Translator output exceeded the allowed cell-width ratio.",
            _ => "Translator output failed validation.",
        });
    }

    public override string ToString() =>
        $"SanitizeResult(IsValid={IsValid}, FailureReason={FailureReason}, LengthRatio={LengthRatio:F2}, TextChars={Text?.Length ?? 0})";
}

/// <summary>
/// Strips reasoning blocks, labels, outer quotes, and extra lines from raw translator output using bounded O(N) manual scanning
/// (no backtracking regular expressions), and validates single-line output against source-echo and cell-width ratio bounds (0.2–4×).
/// </summary>
public sealed class OutputSanitizer
{
    private const int MaxLabelPrefixLength = 80;
    private const int MaxSourceColonPrefixLength = 48;
    private const int MaxHeaderLineLength = 120;
    private const int MaxHeaderLinesToSkip = 4;
    private const int MaxTagAttributeScan = 128;
    private const int ShortSourceCellThreshold = 6;
    private const int ShortOutputCellLimit = 16;
    private const int MinEchoWordCount = 3;
    private const int MinUnspacedCjkEchoCells = 12;

    private static readonly SearchValues<char> LineBreakChars = SearchValues.Create("\r\n\u0085\u2028\u2029");

    private static readonly HashSet<string> TranslationLabelPrefixes =
    [
        "translation",
        "translated",
        "translated text",
        "translated subtitle",
        "bản dịch",
        "dịch",
        "the translation is",
    ];

    private static readonly string[] PreambleStarters =
    [
        "here's the ",
        "here is the ",
        "here's your ",
        "here is your ",
        "here's a ",
        "here is a ",
    ];

    private static readonly string[] LeadingChatterPrefixes =
    [
        "sure thing",
        "of course",
        "no problem",
        "happy to help",
        "here you go",
        "all right",
        "certainly",
        "alright",
        "okay",
        "sure",
        "ok",
        "yes",
    ];

    private static readonly Dictionary<string, TargetLabelSet> TargetLanguageLabels = BuildTargetLanguageLabels();

    public static OutputSanitizer Default { get; } = new();

    public OutputSanitizer(OutputSanitizerOptions? options = null)
    {
        Options = options ?? new OutputSanitizerOptions();
    }

    public OutputSanitizerOptions Options { get; }

    public SanitizeResult Sanitize(string? rawOutput, string sourceText, string sourceLanguage, string targetLanguage)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);

        string normalizedSource = TranslationText.NormalizeInline(sourceText);
        int sourceCells = TextUnits.GetCellWidth(normalizedSource);
        if (sourceCells <= 0)
        {
            return Fail(SanitizeFailureReason.EmptySource, 0);
        }

        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return Fail(SanitizeFailureReason.EmptyOutput, 0);
        }

        // 1. Strip reasoning blocks (<think ...>...</think>, nested, unclosed, stray) in O(N) time and O(1) nesting state.
        string withoutReasoning = StripReasoningBlocks(rawOutput, Options.MaxOutputChars + 256, out bool exceededOutputCap);
        if (string.IsNullOrWhiteSpace(withoutReasoning))
        {
            return Fail(SanitizeFailureReason.EmptyOutput, 0);
        }

        bool sourceHasColonPrefix = StartsWithColonPrefix(normalizedSource.AsSpan());
        bool allowTargetLanguageNames = !sourceHasColonPrefix;
        TargetLabelSet? targetLabels = TargetLanguageLabels.TryGetValue(targetLanguage.Trim(), out TargetLabelSet foundLabels)
            ? foundLabels
            : null;

        // 2. Extract first non-empty content line (skipping code fences and standalone label headers).
        ReadOnlySpan<char> line = ExtractFirstContentLine(withoutReasoning.AsSpan(), allowTargetLanguageNames, targetLabels);
        if (line.IsEmpty)
        {
            return Fail(SanitizeFailureReason.EmptyOutput, 0);
        }

        bool lineHitCap = exceededOutputCap && line.Length >= Options.MaxOutputChars;

        // 3. Iteratively strip label prefixes and balanced outer quotes (bounded to 4 passes).
        for (int pass = 0; pass < 4; pass++)
        {
            int beforeLen = line.Length;
            line = StripLabelPrefix(line, allowTargetLanguageNames, targetLabels).Trim();
            line = StripOuterQuotes(line).Trim();
            if (line.Length == beforeLen)
            {
                break;
            }
        }

        if (line.IsEmpty)
        {
            return Fail(SanitizeFailureReason.EmptyOutput, 0);
        }

        // 4. Decode prompt-escaped entities (&lt;, &gt;, &amp; only), normalise NFC, strip invisibles, and collapse whitespace.
        string cleaned = TranslationText.NormalizeInline(DecodePromptEntities(line.ToString()));
        int outputCells = cleaned.Length == 0 ? 0 : TextUnits.GetCellWidth(cleaned);
        if (outputCells <= 0)
        {
            return Fail(SanitizeFailureReason.EmptyOutput, 0);
        }

        // 5. Cell-width length ratio check: always enforce upper bound max(16 cells, MaxLengthRatio * sourceCells);
        //    skip only the lower bound for short sources (< 6 cells).
        double ratio = (double)outputCells / sourceCells;
        double maxAllowedCells = Math.Max(ShortOutputCellLimit, Options.MaxLengthRatio * sourceCells);
        if (lineHitCap || outputCells > maxAllowedCells)
        {
            return Fail(SanitizeFailureReason.LengthRatioTooHigh, ratio);
        }

        if (sourceCells >= ShortSourceCellThreshold && ratio < Options.MinLengthRatio)
        {
            return Fail(SanitizeFailureReason.LengthRatioTooLow, ratio);
        }

        // 6. Reject source echo for non-trivial sources (>= 3 words or >= 12 unspaced CJK cells) across different languages.
        bool sameLanguage = string.Equals(sourceLanguage.Trim(), targetLanguage.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!sameLanguage && ShouldCheckSourceEcho(normalizedSource, sourceCells) && IsSourceEcho(cleaned, normalizedSource))
        {
            return Fail(SanitizeFailureReason.SourceEcho, ratio);
        }

        return new SanitizeResult(true, cleaned, SanitizeFailureReason.None, ratio);
    }

    /// <summary>
    /// Lightweight streaming sanitizer for non-final accumulated deltas: strips reasoning blocks, code fences,
    /// label preambles, and outer quotes, enforces the upper cell-width ceiling, and suppresses obvious
    /// source-echo prefixes so raw preambles or echoed source never flash on screen mid-stream.
    /// </summary>
    public bool TrySanitizeStreamingPreview(
        string? rawAccumulated,
        string sourceText,
        string sourceLanguage,
        string targetLanguage,
        out string cleaned)
    {
        cleaned = string.Empty;
        if (string.IsNullOrWhiteSpace(rawAccumulated) || string.IsNullOrWhiteSpace(sourceText))
        {
            return false;
        }

        string normalizedSource = TranslationText.NormalizeInline(sourceText);
        int sourceCells = TextUnits.GetCellWidth(normalizedSource);
        if (sourceCells <= 0)
        {
            return false;
        }

        string withoutReasoning = StripReasoningBlocks(rawAccumulated, Options.MaxOutputChars + 256, out bool exceededOutputCap);
        if (string.IsNullOrWhiteSpace(withoutReasoning))
        {
            return false;
        }

        bool sourceHasColonPrefix = StartsWithColonPrefix(normalizedSource.AsSpan());
        bool allowTargetLanguageNames = !sourceHasColonPrefix;
        TargetLabelSet? targetLabels = TargetLanguageLabels.TryGetValue(targetLanguage.Trim(), out TargetLabelSet foundLabels)
            ? foundLabels
            : null;

        ReadOnlySpan<char> line = ExtractFirstContentLine(withoutReasoning.AsSpan(), allowTargetLanguageNames, targetLabels);
        if (line.IsEmpty)
        {
            return false;
        }

        if (exceededOutputCap && line.Length >= Options.MaxOutputChars)
        {
            return false;
        }

        for (int pass = 0; pass < 4; pass++)
        {
            int beforeLen = line.Length;
            line = StripLabelPrefix(line, allowTargetLanguageNames, targetLabels).Trim();
            line = StripOuterQuotes(line).Trim();
            if (line.Length == beforeLen)
            {
                break;
            }
        }

        if (line.IsEmpty)
        {
            return false;
        }

        string candidate = TranslationText.NormalizeInline(DecodePromptEntities(line.ToString()));
        int outputCells = candidate.Length == 0 ? 0 : TextUnits.GetCellWidth(candidate);
        if (outputCells <= 0)
        {
            return false;
        }

        double maxAllowedCells = Math.Max(ShortOutputCellLimit, Options.MaxLengthRatio * sourceCells);
        if (outputCells > maxAllowedCells)
        {
            return false;
        }

        // Suppress incomplete preamble phrases before their colon arrives (e.g. "Here is the translation").
        string lowerCandidate = NormalizeLabelCandidate(candidate.AsSpan());
        if (lowerCandidate.Length <= MaxLabelPrefixLength
            && IsKnownNormalizedLabel(lowerCandidate, allowTargetLanguageNames, targetLabels))
        {
            return false;
        }

        bool sameLanguage = string.Equals(sourceLanguage.Trim(), targetLanguage.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!sameLanguage && ShouldCheckSourceEcho(normalizedSource, sourceCells))
        {
            string outKey = BuildEchoComparisonKey(candidate);
            string srcKey = BuildEchoComparisonKey(normalizedSource);
            if (outKey.Length > 0 && srcKey.Length > 0)
            {
                if (string.Equals(outKey, srcKey, StringComparison.Ordinal)
                    || (outKey.Length >= 10 && srcKey.StartsWith(outKey, StringComparison.Ordinal)))
                {
                    return false;
                }
            }
        }

        cleaned = candidate;
        return true;
    }

    private static SanitizeResult Fail(SanitizeFailureReason reason, double ratio) =>
        new(false, null, reason, ratio);

    private static string StripReasoningBlocks(string rawOutput, int maxOutputChars, out bool exceededOutputCap)
    {
        exceededOutputCap = false;
        ReadOnlySpan<char> span = rawOutput.AsSpan();
        if (span.IndexOf('<') < 0)
        {
            if (span.Length > maxOutputChars)
            {
                exceededOutputCap = true;
                return rawOutput.Substring(0, maxOutputChars);
            }

            return rawOutput;
        }

        var sb = new StringBuilder(Math.Min(span.Length, Math.Min(maxOutputChars + 64, 512)));
        int depth = 0;
        int i = 0;

        while (i < span.Length)
        {
            if (span[i] == '<' && TryMatchReasoningTag(span, i, out bool isClosing, out bool isSelfClosing, out int tagEnd))
            {
                if (isSelfClosing)
                {
                    // Self-closing reasoning tag (e.g. <think/> or <think />): drop without changing nesting depth.
                }
                else if (!isClosing)
                {
                    depth++;
                }
                else if (depth > 0)
                {
                    depth--;
                }
                else
                {
                    // Pre-opened reasoning template: drop all text preceding the stray closing tag.
                    sb.Clear();
                    exceededOutputCap = false;
                }

                i = tagEnd;
                continue;
            }

            if (depth == 0)
            {
                if (sb.Length < maxOutputChars)
                {
                    sb.Append(span[i]);
                }
                else
                {
                    exceededOutputCap = true;
                }
            }

            i++;
        }

        return sb.ToString();
    }

    private static bool TryMatchReasoningTag(
        ReadOnlySpan<char> span,
        int start,
        out bool isClosing,
        out bool isSelfClosing,
        out int tagEnd)
    {
        isClosing = false;
        isSelfClosing = false;
        tagEnd = start;

        int pos = start + 1;
        if (pos < span.Length && span[pos] == '/')
        {
            isClosing = true;
            pos++;
        }

        int nameStart = pos;
        while (pos < span.Length && char.IsAsciiLetter(span[pos]) && pos - nameStart <= 16)
        {
            pos++;
        }

        if (!IsReasoningTagName(span.Slice(nameStart, pos - nameStart)) || pos >= span.Length)
        {
            return false;
        }

        if (span[pos] == '>')
        {
            tagEnd = pos + 1;
            return true;
        }

        if (!isClosing && span[pos] == '/' && pos + 1 < span.Length && span[pos + 1] == '>')
        {
            isSelfClosing = true;
            tagEnd = pos + 2;
            return true;
        }

        // Next character after tag name must be whitespace (never match "<think1>" or "<think-x>").
        if (span[pos] is not (' ' or '\t' or '\r' or '\n'))
        {
            return false;
        }

        int limit = Math.Min(span.Length, pos + (isClosing ? 16 : MaxTagAttributeScan));
        while (pos < limit)
        {
            char c = span[pos++];
            if (c == '>')
            {
                if (!isClosing && span[pos - 2] == '/')
                {
                    isSelfClosing = true;
                }

                tagEnd = pos;
                return true;
            }

            if (isClosing ? c is not (' ' or '\t') : c == '<')
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsReasoningTagName(ReadOnlySpan<char> name) =>
        name.Equals("think", StringComparison.OrdinalIgnoreCase)
        || name.Equals("thinking", StringComparison.OrdinalIgnoreCase)
        || name.Equals("thought", StringComparison.OrdinalIgnoreCase)
        || name.Equals("reasoning", StringComparison.OrdinalIgnoreCase)
        || name.Equals("analysis", StringComparison.OrdinalIgnoreCase);

    private static ReadOnlySpan<char> ExtractFirstContentLine(
        ReadOnlySpan<char> text,
        bool allowTargetLanguageNames,
        TargetLabelSet? targetLabels)
    {
        int pos = 0;
        int skippedHeaders = 0;

        while (pos < text.Length)
        {
            ReadOnlySpan<char> line = NextTrimmedLine(text, ref pos);
            if (line.IsEmpty)
            {
                continue;
            }

            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                if (skippedHeaders++ < MaxHeaderLinesToSkip)
                {
                    continue;
                }

                return ReadOnlySpan<char>.Empty;
            }

            if (skippedHeaders < MaxHeaderLinesToSkip
                && IsStandaloneLabelHeader(line, text.Slice(pos), allowTargetLanguageNames, targetLabels))
            {
                skippedHeaders++;
                continue;
            }

            return line;
        }

        return ReadOnlySpan<char>.Empty;
    }

    private static ReadOnlySpan<char> NextTrimmedLine(ReadOnlySpan<char> text, scoped ref int pos)
    {
        int rel = text.Slice(pos).IndexOfAny(LineBreakChars);
        int lineEnd = rel < 0 ? text.Length : pos + rel;
        ReadOnlySpan<char> line = text.Slice(pos, lineEnd - pos).Trim();
        pos = lineEnd < text.Length
            ? lineEnd + (text[lineEnd] == '\r' && lineEnd + 1 < text.Length && text[lineEnd + 1] == '\n' ? 2 : 1)
            : text.Length;
        return line;
    }

    private static bool IsStandaloneLabelHeader(
        ReadOnlySpan<char> line,
        ReadOnlySpan<char> remaining,
        bool allowTargetLanguageNames,
        TargetLabelSet? targetLabels)
    {
        ReadOnlySpan<char> unwrapped = StripOuterMarkdown(line, out _, out _);
        if (unwrapped.IsEmpty || unwrapped.Length > MaxHeaderLineLength || unwrapped[^1] is not (':' or '：'))
        {
            return false;
        }

        ReadOnlySpan<char> candidate = StripChatterAndMarkdown(unwrapped.Slice(0, unwrapped.Length - 1), out _, out _);
        if (candidate.IsEmpty)
        {
            return false;
        }

        string normalized = NormalizeLabelCandidate(candidate);
        if (normalized.Length == 0)
        {
            return false;
        }

        if (candidate.Length <= MaxLabelPrefixLength
            && IsKnownNormalizedLabel(normalized, allowTargetLanguageNames, targetLabels))
        {
            return true;
        }

        return HasFollowingContentLine(remaining) && ContainsTranslationFamilyWord(normalized);
    }

    private static bool HasFollowingContentLine(ReadOnlySpan<char> remaining)
    {
        int pos = 0;
        while (pos < remaining.Length)
        {
            ReadOnlySpan<char> line = NextTrimmedLine(remaining, ref pos);
            if (!line.IsEmpty && !line.StartsWith("```", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> StripLabelPrefix(
        ReadOnlySpan<char> line,
        bool allowTargetLanguageNames,
        TargetLabelSet? targetLabels)
    {
        int colonIndex = line.Slice(0, Math.Min(line.Length, MaxLabelPrefixLength)).IndexOfAny(':', '：');
        if (colonIndex <= 0)
        {
            return line;
        }

        ReadOnlySpan<char> candidate = StripChatterAndMarkdown(line.Slice(0, colonIndex), out char unclosedMarker, out int unclosedCount);
        if (candidate.IsEmpty || candidate.Length > MaxLabelPrefixLength)
        {
            return line;
        }

        string normalized = NormalizeLabelCandidate(candidate);
        if (normalized.Length == 0 || !IsKnownNormalizedLabel(normalized, allowTargetLanguageNames, targetLabels))
        {
            return line;
        }

        return ConsumeClosingMarkdown(line.Slice(colonIndex + 1), unclosedMarker, unclosedCount).TrimStart();
    }

    private static bool IsKnownNormalizedLabel(
        string normalized,
        bool allowTargetLanguageNames,
        TargetLabelSet? targetLabels)
    {
        if (MatchesTranslationLabel(normalized, targetLabels))
        {
            return true;
        }

        for (int i = 0; i < PreambleStarters.Length; i++)
        {
            string starter = PreambleStarters[i];
            if (normalized.StartsWith(starter, StringComparison.Ordinal)
                && MatchesTranslationLabel(normalized.Substring(starter.Length), targetLabels))
            {
                return true;
            }
        }

        return allowTargetLanguageNames
            && targetLabels is { LanguageNames: var names }
            && names.Contains(normalized);
    }

    private static bool MatchesTranslationLabel(string candidate, TargetLabelSet? targetLabels) =>
        TranslationLabelPrefixes.Contains(candidate)
        || (targetLabels is { TranslationLabels: var labels } && labels.Contains(candidate));

    private static string NormalizeLabelCandidate(ReadOnlySpan<char> prefix)
    {
        string normalized = Glossary.ToInvariantLowerString(TranslationText.NormalizeInline(prefix));
        return normalized.IndexOf('\u2019') >= 0 ? normalized.Replace('\u2019', '\'') : normalized;
    }

    private static ReadOnlySpan<char> StripChatterAndMarkdown(
        ReadOnlySpan<char> rawPrefix,
        out char unclosedMarker,
        out int unclosedCount)
    {
        ReadOnlySpan<char> current = StripOuterMarkdown(rawPrefix, out unclosedMarker, out unclosedCount);
        ReadOnlySpan<char> afterChatter = StripLeadingChatter(current);
        if (afterChatter.Length == current.Length)
        {
            return current;
        }

        ReadOnlySpan<char> unwrapped = StripOuterMarkdown(afterChatter, out char innerMarker, out int innerCount);
        if (unclosedCount == 0 && innerCount > 0)
        {
            unclosedMarker = innerMarker;
            unclosedCount = innerCount;
        }

        return unwrapped;
    }

    private static ReadOnlySpan<char> StripOuterMarkdown(
        ReadOnlySpan<char> text,
        out char unclosedMarker,
        out int unclosedCount)
    {
        unclosedMarker = '\0';
        unclosedCount = 0;

        text = text.Trim();
        if (text.IsEmpty)
        {
            return text;
        }

        if (text[0] is '*' or '_')
        {
            char marker = text[0];
            int lead = 0;
            while (lead < text.Length && text[lead] == marker) { lead++; }

            int trail = 0;
            while (trail < text.Length - lead && text[text.Length - 1 - trail] == marker) { trail++; }

            if (lead > trail)
            {
                unclosedMarker = marker;
                unclosedCount = lead - trail;
            }

            return text.Slice(lead, text.Length - lead - trail).Trim();
        }

        if (text[^1] is '*' or '_')
        {
            char marker = text[^1];
            int trail = 0;
            while (trail < text.Length && text[text.Length - 1 - trail] == marker) { trail++; }

            return text.Slice(0, text.Length - trail).Trim();
        }

        return text;
    }

    private static ReadOnlySpan<char> ConsumeClosingMarkdown(ReadOnlySpan<char> rest, char marker, int count)
    {
        if (count <= 0 || rest.Length < count)
        {
            return rest;
        }

        for (int i = 0; i < count; i++)
        {
            if (rest[i] != marker)
            {
                return rest;
            }
        }

        return rest.Slice(count);
    }

    private static ReadOnlySpan<char> StripLeadingChatter(ReadOnlySpan<char> text)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            bool stripped = false;
            for (int i = 0; i < LeadingChatterPrefixes.Length; i++)
            {
                string chatter = LeadingChatterPrefixes[i];
                if (!text.StartsWith(chatter, StringComparison.OrdinalIgnoreCase)
                    || text.Length <= chatter.Length
                    || text[chatter.Length] is not (' ' or '!' or ',' or '.' or ';' or '-' or '–' or '—'))
                {
                    continue;
                }

                ReadOnlySpan<char> rest = text.Slice(chatter.Length);
                while (!rest.IsEmpty && rest[0] is ' ' or '!' or ',' or '.' or ';' or '-' or '–' or '—')
                {
                    rest = rest.Slice(1);
                }

                if (!rest.IsEmpty)
                {
                    text = rest;
                    stripped = true;
                    break;
                }
            }

            if (!stripped)
            {
                break;
            }
        }

        return text;
    }

    private static bool ContainsTranslationFamilyWord(string normalized) =>
        ContainsWholeWordOrPhrase(normalized, "translation")
        || ContainsWholeWordOrPhrase(normalized, "translated")
        || ContainsWholeWordOrPhrase(normalized, "translate")
        || ContainsWholeWordOrPhrase(normalized, "bản dịch")
        || ContainsWholeWordOrPhrase(normalized, "dịch sang")
        || ContainsWholeWordOrPhrase(normalized, "dịch ra")
        || normalized.Contains("翻訳", StringComparison.Ordinal)
        || normalized.Contains("번역", StringComparison.Ordinal)
        || normalized.Contains("翻译", StringComparison.Ordinal)
        || normalized.Contains("翻譯", StringComparison.Ordinal);

    private static bool ContainsWholeWordOrPhrase(string text, string phrase)
    {
        int start = 0;
        while (start <= text.Length - phrase.Length)
        {
            int idx = text.IndexOf(phrase, start, StringComparison.Ordinal);
            if (idx < 0)
            {
                return false;
            }

            int end = idx + phrase.Length;
            if ((idx == 0 || !char.IsLetterOrDigit(text[idx - 1]))
                && (end == text.Length || !char.IsLetterOrDigit(text[end])))
            {
                return true;
            }

            start = idx + 1;
        }

        return false;
    }

    private static bool StartsWithColonPrefix(ReadOnlySpan<char> source)
    {
        int limit = Math.Min(source.Length, MaxSourceColonPrefixLength);
        bool sawLetter = false;
        for (int i = 0; i < limit; i++)
        {
            char c = source[i];
            if (c is ':' or '：')
            {
                return sawLetter;
            }

            if (c is '.' or '!' or '?' or ';' or '。' or '！' or '？')
            {
                return false;
            }

            sawLetter |= char.IsLetter(c);
        }

        return false;
    }

    private static string DecodePromptEntities(string text)
    {
        int firstAmp = text.IndexOf('&');
        if (firstAmp < 0)
        {
            return text;
        }

        ReadOnlySpan<char> span = text.AsSpan();
        var sb = new StringBuilder(span.Length).Append(span.Slice(0, firstAmp));

        for (int i = firstAmp; i < span.Length;)
        {
            if (span[i] == '&')
            {
                ReadOnlySpan<char> rest = span.Slice(i);
                if (rest.StartsWith("&lt;", StringComparison.Ordinal)) { sb.Append('<'); i += 4; continue; }
                if (rest.StartsWith("&gt;", StringComparison.Ordinal)) { sb.Append('>'); i += 4; continue; }
                if (rest.StartsWith("&amp;", StringComparison.Ordinal)) { sb.Append('&'); i += 5; continue; }
            }

            sb.Append(span[i++]);
        }

        return sb.ToString();
    }

    private static ReadOnlySpan<char> StripOuterQuotes(ReadOnlySpan<char> line)
    {
        if (line.Length < 2)
        {
            return line;
        }

        char first = line[0];
        char last = line[^1];
        ReadOnlySpan<char> inner = line.Slice(1, line.Length - 2);

        if ((first == '"' && last == '"') || (first == '`' && last == '`'))
        {
            return inner.IndexOf(first) < 0 ? inner : line;
        }

        if (first == '\'' && last == '\'')
        {
            return !ContainsNonApostropheSingleQuote(inner) ? inner : line;
        }

        char expectedClose = first switch { '“' => '”', '‘' => '’', '«' => '»', '「' => '」', '『' => '』', _ => '\0' };
        return expectedClose != '\0' && last == expectedClose && IsBalancedEnclosingPair(inner, first, expectedClose)
            ? inner
            : line;
    }

    private static bool ContainsNonApostropheSingleQuote(ReadOnlySpan<char> inner)
    {
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\''
                && !(i > 0 && char.IsLetter(inner[i - 1]) && i + 1 < inner.Length && char.IsLetter(inner[i + 1])))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBalancedEnclosingPair(ReadOnlySpan<char> inner, char open, char close)
    {
        int depth = 1;
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] == open) { depth++; }
            else if (inner[i] == close && --depth == 0) { return false; }
        }

        return depth == 1;
    }

    private static bool ShouldCheckSourceEcho(string normalizedSource, int sourceCells)
    {
        bool hasLetter = false, hasCjk = false, hasSentencePunct = false, allTitleCase = true;
        bool wordStartedUpper = false, wordHasLower = false, wordHasLetter = false;
        int wordCount = 1;
        bool atWordStart = true;

        foreach (Rune rune in normalizedSource.EnumerateRunes())
        {
            if (rune.Value == ' ')
            {
                if (wordHasLetter && (!wordStartedUpper || !wordHasLower)) { allTitleCase = false; }
                wordCount++;
                atWordStart = true;
                continue;
            }

            if (atWordStart)
            {
                wordStartedUpper = Rune.IsUpper(rune);
                wordHasLower = wordHasLetter = false;
                atWordStart = false;
            }

            if (Rune.IsLetter(rune))
            {
                hasLetter = wordHasLetter = true;
                wordHasLower |= Rune.IsLower(rune);
                hasCjk |= Glossary.IsNoBoundaryScript(rune.Value);
            }
            else if (rune.Value is '.' or '!' or '?' or ';')
            {
                hasSentencePunct = true;
            }
        }

        if (wordHasLetter && (!wordStartedUpper || !wordHasLower))
        {
            allTitleCase = false;
        }

        if (!hasLetter)
        {
            return false;
        }

        return wordCount >= MinEchoWordCount
            ? !(wordCount <= 4 && !hasSentencePunct && allTitleCase && !hasCjk)
            : sourceCells >= MinUnspacedCjkEchoCells && hasCjk;
    }

    private static bool IsSourceEcho(string output, string source)
    {
        string outputKey = BuildEchoComparisonKey(output);
        return outputKey.Length > 0 && string.Equals(outputKey, BuildEchoComparisonKey(source), StringComparison.Ordinal);
    }

    private static string BuildEchoComparisonKey(string nfcText)
    {
        var sb = new StringBuilder(nfcText.Length);
        foreach (Rune rune in nfcText.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                TranslationText.AppendRune(sb, Rune.ToLowerInvariant(rune));
            }
        }

        return sb.ToString();
    }

    private static Dictionary<string, TargetLabelSet> BuildTargetLanguageLabels()
    {
        IReadOnlyList<LanguageInfo> targets = LanguageCatalog.TargetLanguages;
        var map = new Dictionary<string, TargetLabelSet>(targets.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < targets.Count; i++)
        {
            LanguageInfo lang = targets[i];
            string en = Glossary.ToInvariantLowerString(TextUnits.NormalizeNfc(lang.EnglishName));
            string vi = Glossary.ToInvariantLowerString(TextUnits.NormalizeNfc(lang.VietnameseName));
            string native = Glossary.ToInvariantLowerString(TextUnits.NormalizeNfc(lang.NativeName));

            var languageNames = new HashSet<string>(StringComparer.Ordinal)
            {
                en,
                vi,
                native,
            };

            var translationLabels = new HashSet<string>(StringComparer.Ordinal)
            {
                $"{en} translation",
                $"translation ({en})",
                $"translated to {en}",
                $"translated into {en}",
                $"translation to {en}",
                $"translation into {en}",
                $"translation in {en}",
                $"bản dịch {vi}",
                $"bản dịch ({vi})",
                $"bản dịch sang {vi}",
                $"dịch sang {vi}",
                $"dịch {vi}",
            };

            map[lang.Code] = new TargetLabelSet(languageNames, translationLabels);
        }

        return map;
    }

    private readonly record struct TargetLabelSet(
        HashSet<string> LanguageNames,
        HashSet<string> TranslationLabels);
}
