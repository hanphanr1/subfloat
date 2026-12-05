using System.Buffers;
using System.Globalization;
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

        if (maxOutputChars < 16 || maxOutputChars > 65_536)
        {
            throw new ArgumentOutOfRangeException(nameof(maxOutputChars), maxOutputChars, "Must be between 16 and 65536.");
        }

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

        string reason = FailureReason switch
        {
            SanitizeFailureReason.EmptySource => "Source text was empty.",
            SanitizeFailureReason.EmptyOutput => "Translator returned empty output after sanitisation.",
            SanitizeFailureReason.SourceEcho => "Translator output echoed the source text.",
            SanitizeFailureReason.LengthRatioTooLow => "Translator output was shorter than the allowed cell-width ratio.",
            SanitizeFailureReason.LengthRatioTooHigh => "Translator output exceeded the allowed cell-width ratio.",
            _ => "Translator output failed validation.",
        };

        return TranslationResult.FailedValidation(reason);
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

    private static readonly string[] ReasoningTagNames =
    [
        "think",
        "thinking",
        "thought",
        "reasoning",
        "analysis",
    ];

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

    public SanitizeResult Sanitize(
        string? rawOutput,
        string sourceText,
        string sourceLanguage,
        string targetLanguage)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);

        string normalizedSource = CollapseWhitespaceInline(TextUnits.NormalizeNfc(sourceText));
        int sourceCells = TextUnits.GetCellWidth(normalizedSource);
        if (sourceCells <= 0)
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.EmptySource, 0);
        }

        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.EmptyOutput, 0);
        }

        // 1. Strip reasoning blocks (<think>...</think>, nested, unclosed, stray) in O(N) time and O(1) nesting state.
        int stripCap = Options.MaxOutputChars + 256;
        string withoutReasoning = StripReasoningBlocks(rawOutput, stripCap, out bool exceededOutputCap);
        if (string.IsNullOrWhiteSpace(withoutReasoning))
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.EmptyOutput, 0);
        }

        bool sourceHasColonPrefix = StartsWithColonPrefix(normalizedSource.AsSpan());
        TargetLanguageLabels.TryGetValue(targetLanguage.Trim(), out HashSet<string>? targetLabels);

        // 2. Extract first non-empty content line (skipping code fences and standalone label headers).
        ReadOnlySpan<char> line = ExtractFirstContentLine(withoutReasoning.AsSpan(), sourceHasColonPrefix, targetLabels);
        if (line.IsEmpty)
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.EmptyOutput, 0);
        }

        bool lineHitCap = exceededOutputCap && line.Length >= Options.MaxOutputChars;

        // 3. Iteratively strip label prefixes and balanced outer quotes (bounded to 4 passes).
        for (int pass = 0; pass < 4; pass++)
        {
            ReadOnlySpan<char> before = line;
            if (!sourceHasColonPrefix)
            {
                line = StripLabelPrefix(line, targetLabels).Trim();
            }

            line = StripOuterQuotes(line).Trim();
            if (line.Length == before.Length)
            {
                break;
            }
        }

        if (line.IsEmpty)
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.EmptyOutput, 0);
        }

        // 4. Decode prompt-escaped entities (&lt;, &gt;, &amp; only), normalise NFC, strip invisibles, and collapse whitespace.
        string decoded = DecodePromptEntities(line.ToString());
        string cleaned = CollapseWhitespaceInline(TextUnits.NormalizeNfc(decoded));
        if (cleaned.Length == 0)
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.EmptyOutput, 0);
        }

        // 5. Compute cell-width length ratio via LC-8 TextUnits (skip for short sources < 6 cells; allow <= 16-cell outputs on max ratio).
        int outputCells = TextUnits.GetCellWidth(cleaned);
        if (outputCells <= 0)
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.EmptyOutput, 0);
        }

        double ratio = (double)outputCells / sourceCells;
        if (lineHitCap)
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.LengthRatioTooHigh, ratio);
        }

        if (sourceCells >= ShortSourceCellThreshold)
        {
            if (outputCells > ShortOutputCellLimit && ratio > Options.MaxLengthRatio)
            {
                return new SanitizeResult(false, null, SanitizeFailureReason.LengthRatioTooHigh, ratio);
            }

            if (ratio < Options.MinLengthRatio)
            {
                return new SanitizeResult(false, null, SanitizeFailureReason.LengthRatioTooLow, ratio);
            }
        }

        // 6. Reject source echo when translating between different languages for non-trivial sources (>= 3 words or >= 12 CJK cells).
        bool sameLanguage = string.Equals(sourceLanguage.Trim(), targetLanguage.Trim(), StringComparison.OrdinalIgnoreCase);
        if (!sameLanguage && ShouldCheckSourceEcho(normalizedSource, sourceCells) && IsSourceEcho(cleaned, normalizedSource))
        {
            return new SanitizeResult(false, null, SanitizeFailureReason.SourceEcho, ratio);
        }

        return new SanitizeResult(true, cleaned, SanitizeFailureReason.None, ratio);
    }

    private static string StripReasoningBlocks(string rawOutput, int maxOutputChars, out bool exceededOutputCap)
    {
        exceededOutputCap = false;
        ReadOnlySpan<char> span = rawOutput.AsSpan();
        int firstAngle = span.IndexOf('<');
        if (firstAngle < 0)
        {
            if (span.Length > maxOutputChars)
            {
                exceededOutputCap = true;
                return rawOutput.Substring(0, maxOutputChars);
            }

            return rawOutput;
        }

        int bufferCap = Math.Min(span.Length, maxOutputChars + 64);
        var sb = new StringBuilder(Math.Min(bufferCap, 512));
        int depth = 0;
        int i = 0;

        while (i < span.Length)
        {
            if (span[i] == '<' && TryMatchReasoningTag(span, i, out bool isClosing, out int tagEnd))
            {
                if (isClosing)
                {
                    if (depth > 0)
                    {
                        depth--;
                    }
                    else
                    {
                        // Pre-opened reasoning template (e.g. prompt ends with "<think>"): drop everything before stray closing tag.
                        sb.Clear();
                        exceededOutputCap = false;
                    }
                }
                else
                {
                    depth++;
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
        out int tagEnd)
    {
        isClosing = false;
        tagEnd = start;

        int pos = start + 1;
        if (pos >= span.Length)
        {
            return false;
        }

        if (span[pos] == '/')
        {
            isClosing = true;
            pos++;
        }

        int nameStart = pos;
        while (pos < span.Length && char.IsAsciiLetter(span[pos]) && pos - nameStart <= 16)
        {
            pos++;
        }

        ReadOnlySpan<char> tagName = span.Slice(nameStart, pos - nameStart);
        if (!IsReasoningTagName(tagName))
        {
            return false;
        }

        if (pos >= span.Length)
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

        if (isClosing)
        {
            int wsLimit = Math.Min(span.Length, pos + 16);
            while (pos < wsLimit && span[pos] is ' ' or '\t')
            {
                pos++;
            }

            if (pos < span.Length && span[pos] == '>')
            {
                tagEnd = pos + 1;
                return true;
            }

            return false;
        }

        // Opening tag with bounded attributes up to '>' (bail on '<' to stay O(1) per tag).
        int attrLimit = Math.Min(span.Length, pos + MaxTagAttributeScan);
        while (pos < attrLimit)
        {
            char c = span[pos];
            if (c == '>')
            {
                tagEnd = pos + 1;
                return true;
            }

            if (c == '<')
            {
                return false;
            }

            pos++;
        }

        return false;
    }

    private static bool IsReasoningTagName(ReadOnlySpan<char> name)
    {
        for (int i = 0; i < ReasoningTagNames.Length; i++)
        {
            if (name.Equals(ReasoningTagNames[i].AsSpan(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> ExtractFirstContentLine(
        ReadOnlySpan<char> text,
        bool sourceHasColonPrefix,
        HashSet<string>? targetLabels)
    {
        int pos = 0;
        int skippedHeaders = 0;

        while (pos < text.Length)
        {
            int lineEnd = FindNextLineBreak(text, pos, out int breakLen);
            ReadOnlySpan<char> line = text.Slice(pos, lineEnd - pos).Trim();
            pos = lineEnd + breakLen;

            if (line.IsEmpty)
            {
                continue;
            }

            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                if (skippedHeaders < MaxHeaderLinesToSkip)
                {
                    skippedHeaders++;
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

    private static int FindNextLineBreak(ReadOnlySpan<char> text, int start, out int breakLength)
    {
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r')
            {
                breakLength = i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
                return i;
            }

            if (c is '\n' or '\u0085' or '\u2028' or '\u2029')
            {
                breakLength = 1;
                return i;
            }
        }

        breakLength = 0;
        return text.Length;
    }

    private static bool IsStandaloneLabelHeader(ReadOnlySpan<char> line, HashSet<string>? targetLabels)
    {
        if (line.Length > MaxLabelPrefixLength)
        {
            return false;
        }

        char last = line[^1];
        if (last is not (':' or '：'))
        {
            return false;
        }

        return IsKnownLabelPrefix(line.Slice(0, line.Length - 1), targetLabels);
    }

    private static ReadOnlySpan<char> StripLabelPrefix(ReadOnlySpan<char> line, HashSet<string>? targetLabels)
    {
        int searchLimit = Math.Min(line.Length, MaxLabelPrefixLength);
        int colonIndex = -1;
        for (int i = 0; i < searchLimit; i++)
        {
            if (line[i] is ':' or '：')
            {
                colonIndex = i;
                break;
            }
        }

        if (colonIndex <= 0)
        {
            return line;
        }

        ReadOnlySpan<char> prefix = line.Slice(0, colonIndex);
        if (!IsKnownLabelPrefix(prefix, targetLabels))
        {
            return line;
        }

        return line.Slice(colonIndex + 1).TrimStart();
    }

    private static bool IsKnownLabelPrefix(ReadOnlySpan<char> prefix, HashSet<string>? targetLabels)
    {
        ReadOnlySpan<char> trimmed = prefix.Trim();
        if (trimmed.IsEmpty || trimmed.Length > MaxLabelPrefixLength)
        {
            return false;
        }

        string normalized = Glossary.ToInvariantLowerString(CollapseWhitespaceInline(TextUnits.NormalizeNfc(trimmed.ToString())));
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

            if (char.IsLetter(c))
            {
                sawLetter = true;
            }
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
        var sb = new StringBuilder(span.Length);
        sb.Append(span.Slice(0, firstAmp));

        int i = firstAmp;
        while (i < span.Length)
        {
            if (span[i] == '&')
            {
                ReadOnlySpan<char> rest = span.Slice(i);
                if (rest.StartsWith("&lt;", StringComparison.Ordinal))
                {
                    sb.Append('<');
                    i += 4;
                    continue;
                }

                if (rest.StartsWith("&gt;", StringComparison.Ordinal))
                {
                    sb.Append('>');
                    i += 4;
                    continue;
                }

                if (rest.StartsWith("&amp;", StringComparison.Ordinal))
                {
                    sb.Append('&');
                    i += 5;
                    continue;
                }
            }

            sb.Append(span[i]);
            i++;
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

        if ((first == '"' && last == '"')
            || (first == '`' && last == '`'))
        {
            ReadOnlySpan<char> inner = line.Slice(1, line.Length - 2);
            if (inner.IndexOf(first) < 0)
            {
                return inner;
            }

            return line;
        }

        if (first == '\'' && last == '\'')
        {
            ReadOnlySpan<char> inner = line.Slice(1, line.Length - 2);
            if (!ContainsNonApostropheSingleQuote(inner))
            {
                return inner;
            }

            return line;
        }

        char expectedClose = first switch
        {
            '“' => '”',
            '‘' => '’',
            '«' => '»',
            '「' => '」',
            '『' => '』',
            _ => '\0',
        };

        if (expectedClose != '\0' && last == expectedClose)
        {
            ReadOnlySpan<char> inner = line.Slice(1, line.Length - 2);
            if (IsBalancedEnclosingPair(inner, first, expectedClose))
            {
                return inner;
            }
        }

        return line;
    }

    private static bool ContainsNonApostropheSingleQuote(ReadOnlySpan<char> inner)
    {
        for (int i = 0; i < inner.Length; i++)
        {
            if (inner[i] != '\'')
            {
                continue;
            }

            bool prevLetter = i > 0 && char.IsLetter(inner[i - 1]);
            bool nextLetter = i + 1 < inner.Length && char.IsLetter(inner[i + 1]);
            if (!(prevLetter && nextLetter))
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
            char c = inner[i];
            if (c == open)
            {
                depth++;
            }
            else if (c == close)
            {
                depth--;
                if (depth == 0)
                {
                    return false;
                }
            }
        }

        return depth == 1;
    }

    private static bool ShouldCheckSourceEcho(string normalizedSource, int sourceCells)
    {
        bool hasLetter = false;
        bool hasCjk = false;
        bool hasSentencePunctuation = false;
        int wordCount = 0;
        bool inWord = false;
        bool allTitleCase = true;
        bool wordStartedWithUpper = false;
        bool wordHasLower = false;
        bool wordHasLetter = false;

        foreach (Rune rune in normalizedSource.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (inWord)
                {
                    if (wordHasLetter && (!wordStartedWithUpper || !wordHasLower))
                    {
                        allTitleCase = false;
                    }

                    inWord = false;
                }

                continue;
            }

            if (!inWord)
            {
                inWord = true;
                wordCount++;
                wordStartedWithUpper = Rune.IsUpper(rune);
                wordHasLower = false;
                wordHasLetter = false;
            }

            if (Rune.IsLetter(rune))
            {
                hasLetter = true;
                wordHasLetter = true;
                if (Rune.IsLower(rune))
                {
                    wordHasLower = true;
                }

                if (Glossary.IsNoBoundaryScript(rune.Value))
                {
                    hasCjk = true;
                }
            }
            else if (rune.Value is '.' or '!' or '?' or ';')
            {
                hasSentencePunctuation = true;
            }
        }

        if (inWord && wordHasLetter && (!wordStartedWithUpper || !wordHasLower))
        {
            allTitleCase = false;
        }

        if (!hasLetter)
        {
            return false;
        }

        if (wordCount >= MinEchoWordCount)
        {
            bool isShortProperName = wordCount <= 4 && !hasSentencePunctuation && allTitleCase && !hasCjk;
            return !isShortProperName;
        }

        return sourceCells >= MinUnspacedCjkEchoCells && hasCjk;
    }

    private static bool IsSourceEcho(string output, string source)
    {
        string outputKey = BuildEchoComparisonKey(output);
        if (outputKey.Length == 0)
        {
            return false;
        }

        string sourceKey = BuildEchoComparisonKey(source);
        return string.Equals(outputKey, sourceKey, StringComparison.Ordinal);
    }

    private static string BuildEchoComparisonKey(string nfcText)
    {
        var sb = new StringBuilder(nfcText.Length);
        Span<char> pair = stackalloc char[2];
        foreach (Rune rune in nfcText.EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                Rune lower = Rune.ToLowerInvariant(rune);
                if (lower.IsBmp)
                {
                    sb.Append((char)lower.Value);
                }
                else
                {
                    lower.EncodeToUtf16(pair);
                    sb.Append(pair);
                }
            }
        }

        return sb.ToString();
    }

    private static string CollapseWhitespaceInline(string nfc)
    {
        if (nfc.Length == 0)
        {
            return string.Empty;
        }

        if (IsAlreadyCleanInlineWhitespace(nfc))
        {
            return nfc;
        }

        var sb = new StringBuilder(nfc.Length);
        Span<char> pair = stackalloc char[2];
        bool pendingSpace = false;
        bool hasContent = false;

        foreach (Rune rune in nfc.EnumerateRunes())
        {
            if (Rune.IsWhiteSpace(rune))
            {
                if (hasContent)
                {
                    pendingSpace = true;
                }

                continue;
            }

            int v = rune.Value;
            if (v is not (0x200C or 0x200D)
                && ((v is >= 0xE0000 and <= 0xE007F)
                    || Rune.IsControl(rune)
                    || Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format))
            {
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            if (rune.IsBmp)
            {
                sb.Append((char)rune.Value);
            }
            else
            {
                rune.EncodeToUtf16(pair);
                sb.Append(pair);
            }

            hasContent = true;
        }

        return sb.ToString();
    }

    private static bool IsAlreadyCleanInlineWhitespace(string text)
    {
        bool prevWasSpace = true; // Leading whitespace is not clean.
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == ' ')
            {
                if (prevWasSpace)
                {
                    return false;
                }

                prevWasSpace = true;
                continue;
            }

            if (c < 0x20 || c >= 0x7F)
            {
                return false;
            }

            prevWasSpace = false;
        }

        return !prevWasSpace; // Trailing space is not clean.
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
