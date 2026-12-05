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
    private const int MaxLabelPrefixLength = 48;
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
        "here is the translation",
        "the translation is",
    ];

    private static readonly Dictionary<string, HashSet<string>> TargetLanguageLabels = BuildTargetLanguageLabels();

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
        TargetLanguageLabels.TryGetValue(targetLanguage.Trim(), out HashSet<string>? targetLabels);

        // 2. Extract first non-empty content line (skipping code fences and standalone label headers).
        ReadOnlySpan<char> line = ExtractFirstContentLine(withoutReasoning.AsSpan(), sourceHasColonPrefix, targetLabels);
        if (line.IsEmpty)
        {
            return Fail(SanitizeFailureReason.EmptyOutput, 0);
        }

        bool lineHitCap = exceededOutputCap && line.Length >= Options.MaxOutputChars;

        // 3. Iteratively strip label prefixes and balanced outer quotes (bounded to 4 passes).
        for (int pass = 0; pass < 4; pass++)
        {
            int beforeLen = line.Length;
            if (!sourceHasColonPrefix)
            {
                line = StripLabelPrefix(line, targetLabels).Trim();
            }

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

        // 5. Cell-width length ratio check (skip for short sources < 6 cells; allow <= 16-cell outputs on upper bound).
        double ratio = (double)outputCells / sourceCells;
        if (lineHitCap || (sourceCells >= ShortSourceCellThreshold && outputCells > ShortOutputCellLimit && ratio > Options.MaxLengthRatio))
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
            if (span[i] == '<' && TryMatchReasoningTag(span, i, out bool isClosing, out int tagEnd))
            {
                if (!isClosing)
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

    private static bool TryMatchReasoningTag(ReadOnlySpan<char> span, int start, out bool isClosing, out int tagEnd)
    {
        isClosing = false;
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
        bool sourceHasColonPrefix,
        HashSet<string>? targetLabels)
    {
        int pos = 0;
        int skippedHeaders = 0;

        while (pos < text.Length)
        {
            int rel = text.Slice(pos).IndexOfAny(LineBreakChars);
            int lineEnd = rel < 0 ? text.Length : pos + rel;
            ReadOnlySpan<char> line = text.Slice(pos, lineEnd - pos).Trim();
            pos = lineEnd < text.Length
                ? lineEnd + (text[lineEnd] == '\r' && lineEnd + 1 < text.Length && text[lineEnd + 1] == '\n' ? 2 : 1)
                : text.Length;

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

            if (!sourceHasColonPrefix && skippedHeaders < MaxHeaderLinesToSkip && IsStandaloneLabelHeader(line, targetLabels))
            {
                skippedHeaders++;
                continue;
            }

            return line;
        }

        return ReadOnlySpan<char>.Empty;
    }

    private static bool IsStandaloneLabelHeader(ReadOnlySpan<char> line, HashSet<string>? targetLabels) =>
        line.Length <= MaxLabelPrefixLength
        && line[^1] is ':' or '：'
        && IsKnownLabelPrefix(line.Slice(0, line.Length - 1), targetLabels);

    private static ReadOnlySpan<char> StripLabelPrefix(ReadOnlySpan<char> line, HashSet<string>? targetLabels)
    {
        int colonIndex = line.Slice(0, Math.Min(line.Length, MaxLabelPrefixLength)).IndexOfAny(':', '：');
        return colonIndex > 0 && IsKnownLabelPrefix(line.Slice(0, colonIndex), targetLabels)
            ? line.Slice(colonIndex + 1).TrimStart()
            : line;
    }

    private static bool IsKnownLabelPrefix(ReadOnlySpan<char> prefix, HashSet<string>? targetLabels)
    {
        ReadOnlySpan<char> trimmed = prefix.Trim();
        if (trimmed.IsEmpty || trimmed.Length > MaxLabelPrefixLength)
        {
            return false;
        }

        string normalized = Glossary.ToInvariantLowerString(TranslationText.NormalizeInline(trimmed));
        return TranslationLabelPrefixes.Contains(normalized)
            || (targetLabels is not null && targetLabels.Contains(normalized));
    }

    private static bool StartsWithColonPrefix(ReadOnlySpan<char> source)
    {
        int limit = Math.Min(source.Length, MaxLabelPrefixLength);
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

    private static Dictionary<string, HashSet<string>> BuildTargetLanguageLabels()
    {
        IReadOnlyList<LanguageInfo> targets = LanguageCatalog.TargetLanguages;
        var map = new Dictionary<string, HashSet<string>>(targets.Count, StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < targets.Count; i++)
        {
            LanguageInfo lang = targets[i];
            string en = Glossary.ToInvariantLowerString(TextUnits.NormalizeNfc(lang.EnglishName));
            string vi = Glossary.ToInvariantLowerString(TextUnits.NormalizeNfc(lang.VietnameseName));
            string native = Glossary.ToInvariantLowerString(TextUnits.NormalizeNfc(lang.NativeName));
            map[lang.Code] = new HashSet<string>(StringComparer.Ordinal)
            {
                en,
                $"{en} translation",
                $"translation ({en})",
                $"translated to {en}",
                vi,
                native,
            };
        }

        return map;
    }
}
