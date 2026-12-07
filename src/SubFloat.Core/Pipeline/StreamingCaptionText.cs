namespace SubFloat.Core.Pipeline;

/// <summary>
/// Turns raw streaming-model text into caption text: single spaces, and sentence case for models that emit only
/// capitals (the LibriSpeech-trained English transducers do).
/// </summary>
/// <remarks>
/// Text that already contains a lower-case letter keeps its casing. Upper-case text is lowered, the pronoun "I" (and
/// its contractions) is restored and, at the start of an utterance, the first letter is capitalised. A final can end
/// with a full stop so translation sees a sentence. Formatting keeps word boundaries, so the stable prefix of a
/// partial maps to the same formatted words every time it is shown. One string per call; no other allocation.
/// </remarks>
public static class StreamingCaptionText
{
    /// <summary>Formats <paramref name="raw"/> from <paramref name="start"/>; empty when that holds no visible text.</summary>
    /// <param name="raw">Model text.</param>
    /// <param name="start">Index of the first character to format (text before it was already shown as a final).</param>
    /// <param name="sentenceStart">The text starts an utterance: capitalise its first letter.</param>
    /// <param name="endSentence">The text ends an utterance: add a full stop unless it already ends in punctuation.</param>
    public static string Format(string raw, int start, bool sentenceStart, bool endSentence)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(start, raw.Length);
        return Format(raw, start, raw.Length - start, sentenceStart, endSentence);
    }

    /// <summary>
    /// Formats the <paramref name="length"/> characters of <paramref name="raw"/> from <paramref name="start"/>, without
    /// copying the rest; empty when they hold no visible text.
    /// </summary>
    public static string Format(string raw, int start, int length, bool sentenceStart, bool endSentence)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentOutOfRangeException.ThrowIfNegative(start);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, raw.Length - start);
        ReadOnlySpan<char> text = raw.AsSpan(start, length).Trim();
        if (text.IsEmpty)
        {
            return string.Empty;
        }

        bool lower = !HasLowerCase(text);
        int collapsed = CollapsedLength(text);
        bool period = endSentence && !char.IsPunctuation(text[^1]);
        return string.Create(collapsed + (period ? 1 : 0), (raw, start, length, lower, sentenceStart, period), static (span, state) =>
        {
            Write(state.raw.AsSpan(state.start, state.length).Trim(), span, state.lower, state.sentenceStart);
            if (state.period)
            {
                span[^1] = '.';
            }
        });
    }

    /// <summary>Formats the whole of <paramref name="raw"/>.</summary>
    public static string Format(string raw, bool sentenceStart, bool endSentence) => Format(raw, 0, sentenceStart, endSentence);

    /// <summary>Splits formatted partial text into its stable words and the last word, which may still grow.</summary>
    public static (string Committed, string Tail) SplitPartial(string formatted)
    {
        ArgumentNullException.ThrowIfNull(formatted);
        int space = formatted.LastIndexOf(' ');
        return space < 0 ? (string.Empty, formatted) : (formatted[..space], formatted[(space + 1)..]);
    }

    private static bool HasLowerCase(ReadOnlySpan<char> text)
    {
        foreach (char c in text)
        {
            if (char.IsLower(c))
            {
                return true;
            }
        }

        return false;
    }

    private static int CollapsedLength(ReadOnlySpan<char> text)
    {
        int length = 0;
        bool space = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            length += space ? 2 : 1;
            space = false;
        }

        return length;
    }

    private static void Write(ReadOnlySpan<char> text, Span<char> destination, bool lower, bool sentenceStart)
    {
        int written = 0;
        int wordStart = 0;
        bool space = false;
        foreach (char c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                space = true;
                continue;
            }

            if (space)
            {
                if (lower)
                {
                    FixPronoun(destination[wordStart..written]);
                }

                destination[written++] = ' ';
                wordStart = written;
                space = false;
            }

            destination[written++] = lower ? char.ToLowerInvariant(c) : c;
        }

        if (lower)
        {
            FixPronoun(destination[wordStart..written]);
        }

        if (sentenceStart && written > 0)
        {
            destination[0] = char.ToUpperInvariant(destination[0]);
        }
    }

    /// <summary>"i", "i'm", "i'll", "i've", "i'd" become "I…".</summary>
    private static void FixPronoun(Span<char> word)
    {
        if (word.Length > 0 && word[0] == 'i' && (word.Length == 1 || word[1] is '\'' or '’'))
        {
            word[0] = 'I';
        }
    }
}
