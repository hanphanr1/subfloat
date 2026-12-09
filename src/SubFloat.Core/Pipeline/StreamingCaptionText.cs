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

    private static readonly HashSet<string> PreservedEnglishDuplicates = new(StringComparer.OrdinalIgnoreCase)
    {
        // Grammatical consecutive duplicates in English
        "had", "that", "is", "was", "do", "can", "will",
        // Intensifiers, reduplicatives, and interjections
        "very", "really", "many", "much", "far", "long", "more", "so",
        "bye", "no", "yes", "yeah", "okay", "ok", "ha", "ho", "blah", "boo", "go", "yo",
        // Spoken digits / numbers (never collapse spoken phone numbers or codes)
        "zero", "oh", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
    };

    /// <summary>
    /// Normalises general English streaming-ASR artifacts on raw hypotheses before display stabilisation:
    /// <list type="bullet">
    /// <item>Spoken decades from all-alpha BPE models (<c>eighty s</c> → <c>80s</c>, <c>ninety s</c> → <c>90s</c>,
    /// preserving all-uppercase casing so <see cref="Format(string, int, bool, bool)"/> lowers the rest of the line).</item>
    /// <item>Immediate ASR stutter duplicates (<c>at at</c> → <c>at</c>, <c>we, we</c> → <c>we</c>), excluding valid
    /// English duplicates (<c>that that</c>, <c>had had</c>, <c>very very</c>) and spoken digits.</item>
    /// </list>
    /// Zero allocation when nothing changes; single-pass, regex-free, and strictly idempotent.
    /// </summary>
    public static string NormalizeEnglishStreamingHypothesis(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return raw ?? string.Empty;
        }

        ReadOnlySpan<char> span = raw.AsSpan();
        if (!NeedsEnglishHypothesisNormalization(span))
        {
            return raw;
        }

        bool allUpper = !HasLowerCase(span);
        var builder = new System.Text.StringBuilder(raw.Length);
        int pos = 0;
        int prevTokenStart = -1;
        int prevTokenEnd = -1;
        int prevBuilderStart = -1;
        bool prevHasSentenceTerminal = false;
        bool prevHasAnyTrailingPunct = false;

        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int tokStart = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            int tokEnd = pos;
            ReadOnlySpan<char> token = span[tokStart..tokEnd];
            ReadOnlySpan<char> core = ExtractPunctuation(token, out ReadOnlySpan<char> lead, out ReadOnlySpan<char> trail);

            if (prevTokenStart >= 0 && lead.IsEmpty)
            {
                ReadOnlySpan<char> prevToken = span[prevTokenStart..prevTokenEnd];
                ReadOnlySpan<char> prevCore = ExtractPunctuation(prevToken, out ReadOnlySpan<char> prevLead, out _);

                // 1. Spoken English decade ("eighty s" -> "80s" / "80S").
                if (!prevHasAnyTrailingPunct
                    && core.Length == 1 && (core[0] == 's' || core[0] == 'S')
                    && TryMapEnglishDecadePrefix(prevCore, out string? decadeDigits))
                {
                    builder.Length = prevBuilderStart;
                    if (!prevLead.IsEmpty)
                    {
                        builder.Append(prevLead);
                    }

                    builder.Append(decadeDigits);
                    builder.Append(allUpper ? 'S' : 's');
                    if (!trail.IsEmpty)
                    {
                        builder.Append(trail);
                    }

                    prevTokenStart = -1;
                    prevTokenEnd = -1;
                    prevBuilderStart = -1;
                    prevHasSentenceTerminal = false;
                    prevHasAnyTrailingPunct = false;
                    continue;
                }

                // 2. Immediate ASR stutter duplicate ("at at" -> "at", "we, we" -> "we").
                if (!prevHasSentenceTerminal
                    && IsCollapsibleStutterWord(prevCore)
                    && prevCore.Equals(core, StringComparison.OrdinalIgnoreCase))
                {
                    // Replace the trailing punctuation on the first copy with the second copy's trailing punctuation
                    // so "we, we" -> "we" and "we, we." -> "we.".
                    builder.Length = prevBuilderStart;
                    if (!prevLead.IsEmpty)
                    {
                        builder.Append(prevLead);
                    }

                    builder.Append(prevCore);
                    if (!trail.IsEmpty)
                    {
                        builder.Append(trail);
                    }

                    prevHasSentenceTerminal = FindSentenceTerminal(trail) != '\0';
                    prevHasAnyTrailingPunct = !trail.IsEmpty;
                    continue;
                }
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            prevBuilderStart = builder.Length;
            builder.Append(token);
            prevTokenStart = tokStart;
            prevTokenEnd = tokEnd;
            prevHasSentenceTerminal = FindSentenceTerminal(trail) != '\0';
            prevHasAnyTrailingPunct = !trail.IsEmpty;
        }

        return builder.ToString();
    }

    private static bool NeedsEnglishHypothesisNormalization(ReadOnlySpan<char> span)
    {
        int pos = 0;
        int prevStart = -1;
        int prevEnd = -1;
        bool prevHasSentenceTerminal = false;
        bool prevHasAnyTrailingPunct = false;

        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            int end = pos;
            ReadOnlySpan<char> token = span[start..end];
            ReadOnlySpan<char> core = ExtractPunctuation(token, out ReadOnlySpan<char> lead, out ReadOnlySpan<char> trail);

            if (prevStart >= 0 && lead.IsEmpty)
            {
                ReadOnlySpan<char> prevCore = ExtractPunctuation(span[prevStart..prevEnd], out _, out _);
                if (!prevHasAnyTrailingPunct
                    && core.Length == 1 && (core[0] == 's' || core[0] == 'S')
                    && TryMapEnglishDecadePrefix(prevCore, out _))
                {
                    return true;
                }

                if (!prevHasSentenceTerminal
                    && IsCollapsibleStutterWord(prevCore)
                    && prevCore.Equals(core, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            prevStart = start;
            prevEnd = end;
            prevHasSentenceTerminal = FindSentenceTerminal(trail) != '\0';
            prevHasAnyTrailingPunct = !trail.IsEmpty;
        }

        return false;
    }

    private static bool TryMapEnglishDecadePrefix(ReadOnlySpan<char> core, out string? digits)
    {
        if (core.Equals("twenty", StringComparison.OrdinalIgnoreCase))
        {
            digits = "20";
            return true;
        }

        if (core.Equals("thirty", StringComparison.OrdinalIgnoreCase))
        {
            digits = "30";
            return true;
        }

        if (core.Equals("forty", StringComparison.OrdinalIgnoreCase))
        {
            digits = "40";
            return true;
        }

        if (core.Equals("fifty", StringComparison.OrdinalIgnoreCase))
        {
            digits = "50";
            return true;
        }

        if (core.Equals("sixty", StringComparison.OrdinalIgnoreCase))
        {
            digits = "60";
            return true;
        }

        if (core.Equals("seventy", StringComparison.OrdinalIgnoreCase))
        {
            digits = "70";
            return true;
        }

        if (core.Equals("eighty", StringComparison.OrdinalIgnoreCase))
        {
            digits = "80";
            return true;
        }

        if (core.Equals("ninety", StringComparison.OrdinalIgnoreCase))
        {
            digits = "90";
            return true;
        }

        digits = null;
        return false;
    }

    internal static bool IsCollapsibleStutterWord(ReadOnlySpan<char> core)
    {
        if (core.IsEmpty)
        {
            return false;
        }

        bool hasLetter = false;
        for (int i = 0; i < core.Length; i++)
        {
            char c = core[i];
            if (char.IsAsciiLetter(c))
            {
                hasLetter = true;
            }
            else if (c is not ('\'' or '\u2019'))
            {
                return false;
            }
        }

        return hasLetter && !PreservedEnglishDuplicates.GetAlternateLookup<ReadOnlySpan<char>>().Contains(core);
    }

    /// <summary>Splits formatted partial text into its stable words and the last word, which may still grow.</summary>
    public static (string Committed, string Tail) SplitPartial(string formatted)
    {
        ArgumentNullException.ThrowIfNull(formatted);
        int space = formatted.LastIndexOf(' ');
        return space < 0 ? (string.Empty, formatted) : (formatted[..space], formatted[(space + 1)..]);
    }

    /// <summary>
    /// Drops standalone English hesitation fillers (<c>um</c>, <c>uh</c>, <c>er</c>, <c>ah</c>, <c>hmm</c>, <c>mm</c>,
    /// case-insensitive, with attached punctuation) from committed or finalized caption text. Words that merely start
    /// with a filler substring (such as <c>umbrella</c>, <c>error</c>, <c>hammer</c>) are untouched. Preserves sentence
    /// capitalisation when a sentence-initial or capitalised filler is removed. Zero allocation when no filler is present.
    /// </summary>
    public static string RemoveFillers(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        ReadOnlySpan<char> span = text.AsSpan();
        bool anyFiller = false;
        int pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (IsStandaloneFiller(span[start..pos]))
            {
                anyFiller = true;
                break;
            }
        }

        if (!anyFiller)
        {
            return text;
        }

        var builder = new System.Text.StringBuilder(text.Length);
        bool capitalizeNext = false;
        pos = 0;
        while (pos < span.Length)
        {
            while (pos < span.Length && char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            if (pos >= span.Length)
            {
                break;
            }

            int start = pos;
            while (pos < span.Length && !char.IsWhiteSpace(span[pos]))
            {
                pos++;
            }

            ReadOnlySpan<char> token = span[start..pos];
            if (IsStandaloneFiller(token))
            {
                ReadOnlySpan<char> core = ExtractPunctuation(token, out _, out ReadOnlySpan<char> trail);
                char terminal = FindSentenceTerminal(trail);
                if (terminal != '\0')
                {
                    if (builder.Length > 0)
                    {
                        ApplyTrailingTerminal(builder, terminal);
                    }

                    capitalizeNext = true;
                }
                else if (!core.IsEmpty && char.IsUpper(core[0]))
                {
                    capitalizeNext = true;
                }

                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            if (capitalizeNext)
            {
                AppendWithFirstLetterCapitalized(builder, token);
                capitalizeNext = false;
            }
            else
            {
                builder.Append(token);
            }
        }

        return builder.ToString();
    }

    private static bool IsStandaloneFiller(ReadOnlySpan<char> token)
    {
        ReadOnlySpan<char> core = ExtractPunctuation(token, out _, out _);
        return core.Length is 2 or 3
            && (core.Equals("um", StringComparison.OrdinalIgnoreCase)
                || core.Equals("uh", StringComparison.OrdinalIgnoreCase)
                || core.Equals("er", StringComparison.OrdinalIgnoreCase)
                || core.Equals("ah", StringComparison.OrdinalIgnoreCase)
                || core.Equals("hmm", StringComparison.OrdinalIgnoreCase)
                || core.Equals("mm", StringComparison.OrdinalIgnoreCase));
    }

    private static char FindSentenceTerminal(ReadOnlySpan<char> trailing)
    {
        for (int i = 0; i < trailing.Length; i++)
        {
            if (trailing[i] is '.' or '?' or '!')
            {
                return trailing[i];
            }
        }

        return '\0';
    }

    private static void ApplyTrailingTerminal(System.Text.StringBuilder builder, char terminal)
    {
        char last = builder[^1];
        if (last is '.' or '?' or '!')
        {
            return;
        }

        if (last is ',' or ';' or ':')
        {
            builder[^1] = terminal;
            return;
        }

        builder.Append(terminal);
    }

    private static void AppendWithFirstLetterCapitalized(System.Text.StringBuilder builder, ReadOnlySpan<char> token)
    {
        bool capitalized = false;
        for (int i = 0; i < token.Length; i++)
        {
            char c = token[i];
            if (!capitalized && char.IsLetter(c))
            {
                builder.Append(char.ToUpperInvariant(c));
                capitalized = true;
            }
            else
            {
                builder.Append(c);
            }
        }
    }

    private static ReadOnlySpan<char> ExtractPunctuation(
        ReadOnlySpan<char> span,
        out ReadOnlySpan<char> leading,
        out ReadOnlySpan<char> trailing)
    {
        int start = 0;
        while (start < span.Length && IsBoundaryPunctuation(span[start]))
        {
            start++;
        }

        int end = span.Length;
        while (end > start && IsBoundaryPunctuation(span[end - 1]))
        {
            end--;
        }

        leading = span[..start];
        trailing = span[end..];
        return span[start..end];
    }

    /// <summary>
    /// Single-pass committed-prefix-only rewrite for spelled acronyms (e.g. <c>O N N X</c> → <c>ONNX</c>,
    /// <c>postgres q l</c> → <c>PostgreSQL</c>, <c>node j s</c> → <c>Node.js</c>) and canonical casing for known
    /// tech terms and optional <paramref name="glossary"/> source terms. Never run on the unstable partial tail.
    /// Idempotent and regex-free.
    /// </summary>
    public static string ApplyCommittedRewrites(
        string committed,
        SubFloat.Core.Translation.Primitives.Glossary? glossary = null)
    {
        if (string.IsNullOrWhiteSpace(committed))
        {
            return committed ?? string.Empty;
        }

        string[] words = committed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0)
        {
            return string.Empty;
        }

        Dictionary<string, string>? glossaryCasing = BuildGlossaryCasing(glossary);
        var output = new List<string>(words.Length);
        bool changed = false;

        int i = 0;
        while (i < words.Length)
        {
            if (TryMatchMultiWordRewrite(words, i, out int consumed, out string replacement))
            {
                // Preserve any trailing punctuation from the last word of the matched span.
                ExtractPunctuation(words[i], out ReadOnlySpan<char> leadPunct, out _);
                ExtractPunctuation(words[i + consumed - 1], out _, out ReadOnlySpan<char> trailPunct);
                string formatted = leadPunct.IsEmpty && trailPunct.IsEmpty
                    ? replacement
                    : string.Concat(leadPunct, replacement, trailPunct);
                output.Add(formatted);
                changed = true;
                i += consumed;
                continue;
            }

            string word = words[i];
            string rewritten = RewriteSingleWord(word, glossaryCasing);
            if (!string.Equals(rewritten, word, StringComparison.Ordinal))
            {
                changed = true;
            }

            output.Add(rewritten);
            i++;
        }

        return changed ? string.Join(' ', output) : committed;
    }

    private static readonly Dictionary<string, string> CanonicalTechWords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["git"] = "Git",
        ["github"] = "GitHub",
        ["docker"] = "Docker",
        ["kubernetes"] = "Kubernetes",
        ["api"] = "API",
        ["apis"] = "APIs",
        ["graphql"] = "GraphQL",
        ["gpt"] = "GPT",
        ["nginx"] = "NGINX",
        ["openai"] = "OpenAI",
        ["python"] = "Python",
        ["javascript"] = "JavaScript",
        ["typescript"] = "TypeScript",
        ["react"] = "React",
        ["rust"] = "Rust",
        ["linux"] = "Linux",
        ["windows"] = "Windows",
        ["redis"] = "Redis",
        ["postgresql"] = "PostgreSQL",
        ["postgres"] = "Postgres",
        ["mysql"] = "MySQL",
        ["whisper"] = "Whisper",
        ["minimax"] = "MiniMax",
        ["onnx"] = "ONNX",
        ["nvidia"] = "NVIDIA",
        ["cuda"] = "CUDA",
        ["gpu"] = "GPU",
        ["gpus"] = "GPUs",
        ["cpu"] = "CPU",
        ["cpus"] = "CPUs",
        ["json"] = "JSON",
        ["yaml"] = "YAML",
        ["http"] = "HTTP",
        ["https"] = "HTTPS",
        ["llm"] = "LLM",
        ["llms"] = "LLMs",
        ["ai"] = "AI",
        ["npm"] = "NPM",
        ["aws"] = "AWS",
        ["azure"] = "Azure",
        ["terraform"] = "Terraform",
        ["subfloat"] = "SubFloat",
        ["ctranslate2"] = "CTranslate2",
        ["nodejs"] = "Node.js",
        ["vscode"] = "VS Code",
    };

    private static readonly (string[] Sequence, string Replacement)[] MultiWordRewrites =
    [
        (["h", "t", "t", "p", "s"], "HTTPS"),
        (["o", "n", "n", "x"], "ONNX"),
        (["a", "p", "i", "s"], "APIs"),
        (["h", "t", "t", "p"], "HTTP"),
        (["j", "s", "o", "n"], "JSON"),
        (["y", "a", "m", "l"], "YAML"),
        (["c", "u", "d", "a"], "CUDA"),
        (["postgre", "s", "q", "l"], "PostgreSQL"),
        (["my", "s", "q", "l"], "MySQL"),
        (["postgres", "q", "l"], "PostgreSQL"),
        (["node", "j", "s"], "Node.js"),
        (["graph", "q", "l"], "GraphQL"),
        (["v", "s", "code"], "VS Code"),
        (["open", "a", "i"], "OpenAI"),
        (["a", "p", "i"], "API"),
        (["g", "p", "u"], "GPU"),
        (["c", "p", "u"], "CPU"),
        (["l", "l", "m"], "LLM"),
        (["n", "p", "m"], "NPM"),
        (["a", "w", "s"], "AWS"),
        (["s", "q", "l"], "SQL"),
        (["g", "p", "t"], "GPT"),
        (["a", "i"], "AI"),
        (["vs", "code"], "VS Code"),
        (["node", "js"], "Node.js"),
        (["git", "hub"], "GitHub"),
        (["type", "script"], "TypeScript"),
        (["java", "script"], "JavaScript"),
    ];

    private static bool TryMatchMultiWordRewrite(string[] words, int index, out int consumed, out string replacement)
    {
        int remaining = words.Length - index;
        for (int r = 0; r < MultiWordRewrites.Length; r++)
        {
            string[] seq = MultiWordRewrites[r].Sequence;
            if (seq.Length > remaining)
            {
                continue;
            }

            bool matched = true;
            for (int k = 0; k < seq.Length; k++)
            {
                ReadOnlySpan<char> core = ExtractPunctuation(words[index + k], out ReadOnlySpan<char> lead, out ReadOnlySpan<char> trail);
                // Intermediate tokens must not have internal sentence punctuation breaking the acronym.
                if ((k > 0 && !lead.IsEmpty) || (k < seq.Length - 1 && !trail.IsEmpty))
                {
                    matched = false;
                    break;
                }

                if (!core.Equals(seq[k].AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    matched = false;
                    break;
                }
            }

            if (matched)
            {
                consumed = seq.Length;
                replacement = MultiWordRewrites[r].Replacement;
                return true;
            }
        }

        consumed = 0;
        replacement = string.Empty;
        return false;
    }

    private static string RewriteSingleWord(string word, Dictionary<string, string>? glossaryCasing)
    {
        ReadOnlySpan<char> core = ExtractPunctuation(word, out ReadOnlySpan<char> lead, out ReadOnlySpan<char> trail);
        if (core.IsEmpty)
        {
            return word;
        }

        string coreString = lead.IsEmpty && trail.IsEmpty ? word : core.ToString();
        string? canonical = null;

        if (glossaryCasing is not null && glossaryCasing.TryGetValue(coreString, out string? glossaryForm))
        {
            canonical = glossaryForm;
        }
        else if (CanonicalTechWords.TryGetValue(coreString, out string? builtInForm))
        {
            canonical = builtInForm;
        }

        if (canonical is null || string.Equals(coreString, canonical, StringComparison.Ordinal))
        {
            return word;
        }

        return lead.IsEmpty && trail.IsEmpty
            ? canonical
            : string.Concat(lead, canonical, trail);
    }

    private static Dictionary<string, string>? BuildGlossaryCasing(SubFloat.Core.Translation.Primitives.Glossary? glossary)
    {
        if (glossary is null || glossary.IsEmpty)
        {
            return null;
        }

        Dictionary<string, string>? map = null;
        IReadOnlyList<SubFloat.Core.Translation.Primitives.GlossaryTerm> entries = glossary.Entries;
        for (int i = 0; i < entries.Count; i++)
        {
            string source = entries[i].Source;
            if (source.Length == 0 || source.Contains(' ', StringComparison.Ordinal))
            {
                continue;
            }

            map ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            map.TryAdd(source, source);
        }

        return map;
    }

    private static ReadOnlySpan<char> ExtractPunctuation(
        string word,
        out ReadOnlySpan<char> leading,
        out ReadOnlySpan<char> trailing)
    {
        ReadOnlySpan<char> span = word.AsSpan();
        int start = 0;
        while (start < span.Length && IsBoundaryPunctuation(span[start]))
        {
            start++;
        }

        int end = span.Length;
        while (end > start && IsBoundaryPunctuation(span[end - 1]))
        {
            end--;
        }

        leading = span[..start];
        trailing = span[end..];
        return span[start..end];
    }

    private static bool IsBoundaryPunctuation(char c) =>
        char.IsPunctuation(c) && c != '\'' && c != '\u2019';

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
