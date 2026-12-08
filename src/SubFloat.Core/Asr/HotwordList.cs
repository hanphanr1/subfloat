using System.Text;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Asr;

/// <summary>
/// Builds the bounded contextual-biasing hotword list passed to the streaming English recognizer once per session start.
/// Combines a curated 45-term technical vocabulary with normalised source terms from the user's <see cref="Glossary"/>.
/// </summary>
/// <remarks>
/// Resource bounds: at most <see cref="MaxHotwords"/> (200) entries, each 2–40 ASCII characters and at most 4 words,
/// with a UTF-8 buffer strictly capped at <see cref="MaxBufferBytes"/> (8 KiB). Built once at session start, never per chunk.
/// </remarks>
public static class HotwordList
{
    /// <summary>Hard upper bound on hotwords passed to the recognizer.</summary>
    public const int MaxHotwords = 200;

    /// <summary>Hard upper bound on the UTF-8 hotwords buffer size in bytes (8 KiB).</summary>
    public const int MaxBufferBytes = 8 * 1024;

    /// <summary>Minimum normalised hotword character length.</summary>
    public const int MinTermLength = 2;

    /// <summary>Maximum normalised hotword character length.</summary>
    public const int MaxTermLength = 40;

    /// <summary>Maximum number of space-separated words in a single hotword.</summary>
    public const int MaxWordsPerTerm = 4;

    /// <summary>
    /// 45 built-in distinctive technical hotwords in uppercase form for the BPE-500 English streaming transducer.
    /// Common everyday words are intentionally excluded so biasing does not distort general speech.
    /// </summary>
    public static IReadOnlyList<string> BuiltInTerms { get; } =
    [
        "GIT",
        "GITHUB",
        "DOCKER",
        "KUBERNETES",
        "API",
        "APIS",
        "GRAPHQL",
        "GPT",
        "NGINX",
        "OPENAI",
        "PYTHON",
        "JAVASCRIPT",
        "TYPESCRIPT",
        "REACT",
        "RUST",
        "LINUX",
        "WINDOWS",
        "REDIS",
        "POSTGRESQL",
        "POSTGRES",
        "MYSQL",
        "WHISPER",
        "MINIMAX",
        "ONNX",
        "NVIDIA",
        "CUDA",
        "GPU",
        "CPU",
        "JSON",
        "YAML",
        "HTTP",
        "LLM",
        "AI",
        "MACHINE LEARNING",
        "NEURAL NETWORK",
        "OPEN SOURCE",
        "VS CODE",
        "NODE JS",
        "NPM",
        "AWS",
        "AZURE",
        "TERRAFORM",
        "INTERNET",
        "SOFTWARE",
        "DATABASE",
    ];

    /// <summary>
    /// Builds a deduplicated, deterministic, bounded hotword list from <see cref="BuiltInTerms"/> and
    /// <paramref name="glossary"/> source entries.
    /// </summary>
    public static IReadOnlyList<string> Build(Glossary? glossary = null, bool includeBuiltIn = true)
    {
        var result = new List<string>(includeBuiltIn ? BuiltInTerms.Count : 16);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int utf8Bytes = 0;

        if (includeBuiltIn)
        {
            for (int i = 0; i < BuiltInTerms.Count; i++)
            {
                TryAdd(BuiltInTerms[i], result, seen, ref utf8Bytes);
            }
        }

        if (glossary is { IsEmpty: false })
        {
            IReadOnlyList<GlossaryTerm> entries = glossary.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (result.Count >= MaxHotwords)
                {
                    break;
                }

                TryAdd(entries[i].Source, result, seen, ref utf8Bytes);
            }
        }

        return result;
    }

    /// <summary>Normalises a single candidate term to uppercase <c>[A-Z0-9' ]</c>, or returns <see langword="null"/> if ineligible.</summary>
    public static string? NormalizeTerm(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        Span<char> buffer = stackalloc char[MaxTermLength + 1];
        int written = 0;
        int words = 0;
        bool inWord = false;
        bool hasAlphaNum = false;
        bool pendingSpace = false;

        foreach (char ch in raw)
        {
            char upper = char.ToUpperInvariant(ch);
            if ((upper >= 'A' && upper <= 'Z') || (upper >= '0' && upper <= '9'))
            {
                if (pendingSpace && written > 0)
                {
                    if (written >= MaxTermLength)
                    {
                        return null;
                    }

                    buffer[written++] = ' ';
                    pendingSpace = false;
                }

                if (!inWord)
                {
                    words++;
                    if (words > MaxWordsPerTerm)
                    {
                        return null;
                    }

                    inWord = true;
                }

                if (written >= MaxTermLength)
                {
                    return null;
                }

                buffer[written++] = upper;
                hasAlphaNum = true;
            }
            else if (upper == '\'' || ch == '\u2019')
            {
                if (inWord)
                {
                    if (written >= MaxTermLength)
                    {
                        return null;
                    }

                    buffer[written++] = '\'';
                }
            }
            else if (char.IsWhiteSpace(ch) || ch is '.' or '-' or '_' or '/')
            {
                if (inWord)
                {
                    inWord = false;
                    pendingSpace = true;
                }
            }
            else
            {
                // Non-ASCII or punctuation characters outside [A-Z0-9' ] cannot be represented in the English BPE-500 vocab.
                return null;
            }
        }

        // Strip any trailing apostrophe.
        while (written > 0 && buffer[written - 1] == '\'')
        {
            written--;
        }

        if (!hasAlphaNum || written < MinTermLength || written > MaxTermLength)
        {
            return null;
        }

        return new string(buffer[..written]);
    }

    /// <summary>Serialises <paramref name="hotwords"/> to the newline-delimited UTF-8 buffer expected by sherpa-onnx.</summary>
    public static string FormatBuffer(IReadOnlyList<string>? hotwords)
    {
        if (hotwords is null || hotwords.Count == 0)
        {
            return string.Empty;
        }

        return string.Join('\n', hotwords);
    }

    private static void TryAdd(string? raw, List<string> result, HashSet<string> seen, ref int utf8Bytes)
    {
        if (result.Count >= MaxHotwords)
        {
            return;
        }

        string? normalized = NormalizeTerm(raw);
        if (normalized is null || !seen.Add(normalized))
        {
            return;
        }

        int termBytes = Encoding.UTF8.GetByteCount(normalized);
        int extra = result.Count > 0 ? termBytes + 1 : termBytes;
        if (utf8Bytes + extra > MaxBufferBytes)
        {
            seen.Remove(normalized);
            return;
        }

        utf8Bytes += extra;
        result.Add(normalized);
    }
}
