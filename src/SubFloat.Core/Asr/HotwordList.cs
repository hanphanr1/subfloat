using System.Buffers.Binary;
using System.Reflection;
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

    /// <summary>Maximum hotword count that keeps the higher 2.5 biasing score before scaling down to 2.0.</summary>
    public const int HighScoreMaxHotwords = 60;

    /// <summary>Biasing score for compact hotword lists (&lt;= 60 terms).</summary>
    public const float DefaultHotwordsScore = 2.5f;

    /// <summary>Conservative biasing score for larger hotword lists (&gt; 60 terms) to limit prefix false positives.</summary>
    public const float LargeListHotwordsScore = 2.0f;

    /// <summary>Exact size in bytes of the embedded Public Domain common-English prefix-collision hash resource.</summary>
    public static int PrefixGuardResourceBytes => CommonEnglishPrefixGuard.ResourceBytes;

    /// <summary>
    /// Resolves the BPE biasing score for a session hotword list: <c>2.5</c> for &lt;= 60 terms and <c>2.0</c> above.
    /// </summary>
    public static float ResolveScore(int hotwordCount) =>
        hotwordCount <= HighScoreMaxHotwords ? DefaultHotwordsScore : LargeListHotwordsScore;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="term"/> does not collide with common English prefixes
    /// (5-letter prefix match, 3–4-letter exact common word, or 2-word common-English compound such as <c>DATASET</c>)
    /// against the embedded 12,076-word Public Domain core American English table.
    /// </summary>
    public static bool PassesPrefixCollisionGuard(string? term)
    {
        string? normalized = NormalizeTerm(term);
        return normalized is not null && !CommonEnglishPrefixGuard.Collides(normalized);
    }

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
                TryAdd(BuiltInTerms[i], result, seen, ref utf8Bytes, applyPrefixGuard: false);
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

                TryAdd(entries[i].Source, result, seen, ref utf8Bytes, applyPrefixGuard: true);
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

    private static readonly HashSet<string> VettedBuiltInFirstWords = BuildVettedBuiltInFirstWords();

    private static HashSet<string> BuildVettedBuiltInFirstWords()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < BuiltInTerms.Count; i++)
        {
            string term = BuiltInTerms[i];
            int space = term.IndexOf(' ');
            if (space < 0)
            {
                set.Add(term);
            }
        }

        return set;
    }

    private static bool HasVettedBuiltInFirstWord(string normalized)
    {
        int space = normalized.IndexOf(' ');
        string firstWord = space < 0 ? normalized : normalized[..space];
        return VettedBuiltInFirstWords.Contains(firstWord);
    }

    private static void TryAdd(
        string? raw,
        List<string> result,
        HashSet<string> seen,
        ref int utf8Bytes,
        bool applyPrefixGuard)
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

        if (applyPrefixGuard && CommonEnglishPrefixGuard.Collides(normalized) && !HasVettedBuiltInFirstWord(normalized))
        {
            seen.Remove(normalized);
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

    /// <summary>
    /// Compact binary lookup table of FNV-1a 32-bit hashes derived from Alan Beale's Public Domain 12Dicts
    /// core American English dictionary intersection (12,076 words -> 6,359 5-letter prefixes + 1,714 3–4-letter words,
    /// 32,300 bytes embedded resource). Loaded lazily once and queried in O(log N) with zero allocations.
    /// </summary>
    private static class CommonEnglishPrefixGuard
    {
        private const string ResourceName = "SubFloat.Core.Asr.Data.common-english-prefixes.dat";
        private static readonly Lazy<(uint[] Prefix5, uint[] Short34, int ByteLength)> Table = new(Load);

        public static int ResourceBytes => Table.Value.ByteLength;

        public static bool Collides(string normalizedUpperTerm)
        {
            ReadOnlySpan<char> span = normalizedUpperTerm.AsSpan();
            int space = span.IndexOf(' ');
            ReadOnlySpan<char> first = space < 0 ? span : span[..space];
            int len = first.Length;
            if (len < 3)
            {
                return false;
            }

            (uint[] prefix5, uint[] short34, _) = Table.Value;

            if (len >= 5 && ContainsHash(prefix5, Fnv1aLowerAscii(first[..5])))
            {
                return true;
            }

            if (len is 3 or 4 && IsShortCommon(short34, first))
            {
                return true;
            }

            // Detect 2-word common-English compounds (e.g. DATA+SET, DATA+SETS) without blocking distinctive terms like POSTGRESQL.
            if (len >= 7)
            {
                int maxSplit = Math.Min(len - 3, 5);
                for (int split = 4; split <= maxSplit; split++)
                {
                    ReadOnlySpan<char> left = first[..split];
                    ReadOnlySpan<char> right = first[split..];
                    bool leftCommon = (left.Length == 4 && IsShortCommon(short34, left))
                        || (left.Length >= 5 && ContainsHash(prefix5, Fnv1aLowerAscii(left[..5])));
                    if (leftCommon && right.Length is 3 or 4 && IsShortCommon(short34, right))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool IsShortCommon(uint[] short34, ReadOnlySpan<char> word)
        {
            if (ContainsHash(short34, Fnv1aLowerAscii(word)))
            {
                return true;
            }

            // Match regular plurals of 3-letter common words (e.g. "SETS" -> "SET").
            return word.Length == 4
                && (word[3] == 'S' || word[3] == 's')
                && ContainsHash(short34, Fnv1aLowerAscii(word[..3]));
        }

        private static bool ContainsHash(uint[] sorted, uint hash) =>
            Array.BinarySearch(sorted, hash) >= 0;

        private static uint Fnv1aLowerAscii(ReadOnlySpan<char> chars)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                byte b = (byte)(c is >= 'A' and <= 'Z' ? c + 32 : c);
                hash ^= b;
                hash *= 16777619u;
            }

            return hash;
        }

        private static (uint[] Prefix5, uint[] Short34, int ByteLength) Load()
        {
            Assembly assembly = typeof(HotwordList).Assembly;
            using Stream stream = assembly.GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException($"Missing embedded hotword prefix resource '{ResourceName}'.");

            int totalBytes = checked((int)stream.Length);
            byte[] raw = new byte[totalBytes];
            stream.ReadExactly(raw);

            int p5Count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0, 4)));
            int s34Count = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4)));
            var p5 = new uint[p5Count];
            var s34 = new uint[s34Count];

            int offset = 8;
            for (int i = 0; i < p5Count; i++)
            {
                p5[i] = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(offset, 4));
                offset += 4;
            }

            for (int i = 0; i < s34Count; i++)
            {
                s34[i] = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(offset, 4));
                offset += 4;
            }

            return (p5, s34, totalBytes);
        }
    }
}
