using System.Text;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Text;

/// <summary>
/// Online English punctuation and true-casing restoration applied strictly to committed streaming prefixes.
/// Must never alter word count or word sequence and must never throw on runtime errors (degrades cleanly to
/// rule-based casing).
/// </summary>
public interface IOnlinePunctuator : IDisposable
{
    /// <summary>True when the backing punctuation model is loaded and healthy.</summary>
    bool IsAvailable { get; }

    /// <summary>True when a load or inference failure forced fallback to rule-based formatting.</summary>
    bool HasFailed { get; }

    /// <summary>
    /// Restores case and attached punctuation on <paramref name="committedText"/> using optional
    /// <paramref name="leftContext"/> (bounded to at most 2 previous sentences / 400 chars).
    /// </summary>
    string Restore(string committedText, string? leftContext = null, bool sentenceStart = true, Glossary? glossary = null);
}

/// <summary>
/// Enforces the punctuation and true-casing safety invariants:
/// <list type="bullet">
/// <item>Left context is bounded to at most <see cref="MaxContextSentences"/> (2) sentences and <see cref="MaxContextChars"/> (400) characters.</item>
/// <item>Output may modify ONLY letter case and attached punctuation; lowercase word count and sequence must match the input identically, otherwise the output is discarded.</item>
/// <item>Continuation words following a non-terminal word are never spuriously capitalised.</item>
/// </list>
/// </summary>
public static class PunctuationGuard
{
    /// <summary>Maximum number of preceding sentences supplied as left context.</summary>
    public const int MaxContextSentences = 2;

    /// <summary>Maximum number of characters supplied as left context.</summary>
    public const int MaxContextChars = 400;

    // Common short abbreviations whose trailing period is part of the token rather than a provisional sentence stop.
    private static readonly HashSet<string> PreservedAbbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "Mr", "Mrs", "Ms", "Dr", "Jr", "Sr", "vs", "etc", "Inc", "Ltd", "Prof", "St",
    };

    /// <summary>Trims <paramref name="leftContext"/> to at most 2 trailing sentences and 400 characters aligned to a word boundary.</summary>
    public static string BoundLeftContext(string? leftContext)
    {
        if (string.IsNullOrWhiteSpace(leftContext))
        {
            return string.Empty;
        }

        string trimmed = leftContext.Trim();

        // Keep at most the last 2 sentences (delimited by '.', '?', or '!').
        int terminalsSeen = 0;
        int sentenceCut = 0;
        for (int i = trimmed.Length - 1; i >= 0; i--)
        {
            if (IsSentenceTerminal(trimmed[i]))
            {
                // Skip trailing terminal punctuation at the very end of the context.
                if (i == trimmed.Length - 1)
                {
                    continue;
                }

                terminalsSeen++;
                if (terminalsSeen >= MaxContextSentences)
                {
                    sentenceCut = i + 1;
                    break;
                }
            }
        }

        ReadOnlySpan<char> slice = trimmed.AsSpan(sentenceCut).Trim();
        if (slice.Length > MaxContextChars)
        {
            slice = slice[^MaxContextChars..];
            int firstSpace = slice.IndexOf(' ');
            if (firstSpace >= 0 && firstSpace + 1 < slice.Length)
            {
                slice = slice[(firstSpace + 1)..].TrimStart();
            }
        }

        return slice.ToString();
    }

    /// <summary>
    /// Extracts the newly punctuated words corresponding to <paramref name="input"/> from <paramref name="rawModelOutput"/>
    /// (which may include <paramref name="contextWordCount"/> leading context words), validates exact lowercase word
    /// sequence identity, removes spurious continuation capitals, and returns <see langword="null"/> if any invariant fails.
    /// </summary>
    public static string? ValidateAndExtract(
        string input,
        string? rawModelOutput,
        int contextWordCount,
        string? boundedContext,
        bool sentenceStart)
    {
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(rawModelOutput))
        {
            return null;
        }

        string[] inputTokens = SplitWords(input);
        string[] outputTokens = SplitWords(rawModelOutput);

        if (contextWordCount < 0 || outputTokens.Length != contextWordCount + inputTokens.Length)
        {
            return null;
        }

        // Verify strict word-by-word lowercase sequence identity (case + attached punctuation ONLY).
        for (int i = 0; i < inputTokens.Length; i++)
        {
            ReadOnlySpan<char> expectedCore = StripAttachedPunctuation(inputTokens[i]);
            ReadOnlySpan<char> actualCore = StripAttachedPunctuation(outputTokens[contextWordCount + i]);
            if (!expectedCore.Equals(actualCore, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        bool followsNonTerminal = !sentenceStart
            || (!string.IsNullOrEmpty(boundedContext) && !EndsWithTerminal(boundedContext));

        var sb = new StringBuilder(rawModelOutput.Length);
        for (int i = 0; i < inputTokens.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            string token = outputTokens[contextWordCount + i];
            if (i == 0 && followsNonTerminal)
            {
                token = LowercaseContinuationWord(token);
            }

            sb.Append(token);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Strips provisional sentence-terminal punctuation (<c>.</c>, <c>?</c>, <c>!</c>) attached to the final word of a
    /// non-endpoint committed prefix so mid-sentence prefixes never display a period that later flips when more words arrive.
    /// Interior sentence-terminal punctuation and abbreviation periods (e.g. <c>U.S.</c>, <c>a.m.</c>, <c>Mr.</c>, <c>Dr.</c>)
    /// are preserved.
    /// </summary>
    public static string StripTrailingTerminalPunctuation(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        int end = text.Length;
        while (end > 0 && char.IsWhiteSpace(text[end - 1]))
        {
            end--;
        }

        int trimmedEnd = end;
        while (trimmedEnd > 0 && IsSentenceTerminal(text[trimmedEnd - 1]))
        {
            trimmedEnd--;
        }

        if (trimmedEnd == end)
        {
            return text;
        }

        // Only strip when at least one non-whitespace, non-terminal character remains in the final token
        // so word count and sequence identity are never altered.
        int tokenStart = trimmedEnd;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]))
        {
            tokenStart--;
        }

        if (tokenStart == trimmedEnd)
        {
            return text;
        }

        // Preserve a single trailing period on tokens containing an interior period (U.S., a.m., e.g.)
        // or matching common short honorific/title abbreviations (Mr., Dr., etc.).
        if (text[trimmedEnd] == '.' && (trimmedEnd + 1 == end || text[trimmedEnd + 1] != '.'))
        {
            ReadOnlySpan<char> body = text.AsSpan(tokenStart, trimmedEnd - tokenStart);
            while (!body.IsEmpty && IsAttachedPunctuation(body[0]))
            {
                body = body[1..];
            }

            if (!body.IsEmpty
                && (body.Contains('.') || PreservedAbbreviations.GetAlternateLookup<ReadOnlySpan<char>>().Contains(body)))
            {
                trimmedEnd++;
            }
        }

        if (trimmedEnd == end)
        {
            return text;
        }

        return text[..trimmedEnd];
    }

    /// <summary>Counts whitespace-delimited words in <paramref name="text"/>.</summary>
    public static int CountWords(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return 0;
        }

        int count = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                inWord = true;
                count++;
            }
        }

        return count;
    }

    /// <summary>Clean rule-based sentence/acronym/glossary casing fallback when the punctuation pack is unavailable.</summary>
    public static string FallbackFormat(string committedText, bool sentenceStart, Glossary? glossary = null)
    {
        if (string.IsNullOrWhiteSpace(committedText))
        {
            return string.Empty;
        }

        string formatted = StreamingCaptionText.Format(committedText, sentenceStart, endSentence: false);
        return StreamingCaptionText.ApplyCommittedRewrites(formatted, glossary);
    }

    private static string[] SplitWords(string text) =>
        text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    private static ReadOnlySpan<char> StripAttachedPunctuation(string token)
    {
        ReadOnlySpan<char> span = token.AsSpan();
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

    private static bool IsSentenceTerminal(char c) => c is '.' or '?' or '!';

    private static bool EndsWithTerminal(string text)
    {
        for (int i = text.Length - 1; i >= 0; i--)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c) || c is '"' or ')' or ']' or '\u201D')
            {
                continue;
            }

            return IsSentenceTerminal(c);
        }

        return false;
    }

    /// <summary>
    /// Lowers a spuriously capitalised continuation word (e.g. "And" after a non-terminal comma/word),
    /// while preserving "I"/"I'm"/etc. and all-caps acronyms ("AI", "GPU", "ONNX").
    /// </summary>
    private static string LowercaseContinuationWord(string token)
    {
        ReadOnlySpan<char> core = StripAttachedPunctuation(token);
        if (core.IsEmpty || !char.IsUpper(core[0]))
        {
            return token;
        }

        // Preserve pronoun "I" and its contractions ("I'm", "I've", "I'll", "I'd").
        if (core[0] == 'I' && (core.Length == 1 || core[1] is '\'' or '\u2019'))
        {
            return token;
        }

        // Preserve acronyms with >= 2 uppercase letters (e.g. "AI", "GPU", "ONNX", "API").
        int upperCount = 0;
        for (int i = 0; i < core.Length; i++)
        {
            if (char.IsUpper(core[i]))
            {
                upperCount++;
            }
        }

        if (upperCount >= 2)
        {
            return token;
        }

        int firstLetterIndex = token.IndexOf(core[0]);
        if (firstLetterIndex < 0)
        {
            return token;
        }

        return string.Create(token.Length, (token, firstLetterIndex), static (span, state) =>
        {
            state.token.AsSpan().CopyTo(span);
            span[state.firstLetterIndex] = char.ToLowerInvariant(span[state.firstLetterIndex]);
        });
    }
}
