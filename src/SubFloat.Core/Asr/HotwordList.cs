using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Core.Asr;

/// <summary>
/// Builds the bounded contextual-biasing hotword list passed to the streaming English recognizer once per session start.
/// Combines a curated 55-term technical vocabulary with normalised source terms from the user's <see cref="Glossary"/>.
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

    /// <summary>Maximum hotword count that keeps the default 1.5 biasing score before scaling down to 1.25.</summary>
    public const int HighScoreMaxHotwords = 60;

    /// <summary>
    /// Calibrated biasing score for compact hotword lists (&lt;= 60 terms), matching sherpa-onnx's recommended
    /// per-BPE-token boost so technical terms bias cleanly without crowding out true paths in a 4-path beam.
    /// </summary>
    public const float DefaultHotwordsScore = 1.5f;

    /// <summary>Conservative biasing score for larger hotword lists (&gt; 60 terms) to limit prefix false positives.</summary>
    public const float LargeListHotwordsScore = 1.25f;

    /// <summary>Exact size in bytes of the embedded Public Domain common-English prefix-collision hash resource.</summary>
    public static int PrefixGuardResourceBytes => CommonEnglishPrefixGuard.ResourceBytes;

    /// <summary>
    /// Resolves the BPE biasing score for a session hotword list: <c>1.5</c> for &lt;= 60 terms and <c>1.25</c> above.
    /// </summary>
    public static float ResolveScore(int hotwordCount) =>
        hotwordCount <= HighScoreMaxHotwords ? DefaultHotwordsScore : LargeListHotwordsScore;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="term"/> does not collide with common English prefixes
    /// (5-letter prefix match, 3–4-letter exact common word, or 2-word common-English compound such as <c>DATASET</c>)
    /// against the embedded 11,927-word Public Domain core American English table.
    /// </summary>
    public static bool PassesPrefixCollisionGuard(string? term)
    {
        string? normalized = NormalizeTerm(term);
        return normalized is not null && !CommonEnglishPrefixGuard.Collides(normalized);
    }

    internal static (uint[] Prefix5, uint[] Short34, int ByteLength) LoadPrefixGuardTable(Stream stream) =>
        CommonEnglishPrefixGuard.LoadFromStream(stream);

    /// <summary>
    /// 55 built-in distinctive technical hotwords in uppercase form for the BPE-500 English streaming transducer.
    /// Common everyday words are intentionally excluded so biasing does not distort general speech; every post-baseline
    /// addition strictly passes <see cref="PassesPrefixCollisionGuard"/>.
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
        "PYTORCH",
        "TENSORFLOW",
        "OLLAMA",
        "VLLM",
        "LLMS",
        "FASTAPI",
        "SQLITE",
        "GRPC",
        "GOLANG",
        "KAFKA",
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
                TryAdd(BuiltInTerms[i], result, seen, ref utf8Bytes, applyPrefixGuard: false, out _);
            }
        }

        int rejectedByPrefixGuard = 0;
        if (glossary is { IsEmpty: false })
        {
            IReadOnlyList<GlossaryTerm> entries = glossary.Entries;
            for (int i = 0; i < entries.Count; i++)
            {
                if (result.Count >= MaxHotwords)
                {
                    break;
                }

                TryAdd(entries[i].Source, result, seen, ref utf8Bytes, applyPrefixGuard: true, out bool rejectedCollision);
                if (rejectedCollision)
                {
                    rejectedByPrefixGuard++;
                }
            }
        }

        if (rejectedByPrefixGuard > 0)
        {
            Trace.TraceInformation(
                "HotwordList: skipped {0} glossary term(s) colliding with common English prefixes.",
                rejectedByPrefixGuard);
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
        bool applyPrefixGuard,
        out bool rejectedByPrefixGuard)
    {
        rejectedByPrefixGuard = false;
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
            rejectedByPrefixGuard = true;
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
    /// Compact binary lookup table of folded 24-bit FNV-1a hashes derived from Alan Beale's Public Domain 12Dicts
    /// core American English dictionary intersection (<c>2of12full.txt</c>, 11,927 words -> 6,301 5-letter prefixes
    /// + 1,702 3–4-letter words, 24,017 bytes embedded resource regenerated by <c>tools/scripts/gen-prefix-guard.py</c>).
    /// Loaded lazily once and queried in O(log N) with zero allocations.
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

            if (len >= 5 && ContainsHash(prefix5, Fnv1a24LowerAscii(first[..5])))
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
                        || (left.Length >= 5 && ContainsHash(prefix5, Fnv1a24LowerAscii(left[..5])));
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
            if (ContainsHash(short34, Fnv1a24LowerAscii(word)))
            {
                return true;
            }

            // Match regular plurals of 3-letter common words (e.g. "SETS" -> "SET").
            return word.Length == 4
                && (word[3] == 'S' || word[3] == 's')
                && ContainsHash(short34, Fnv1a24LowerAscii(word[..3]));
        }

        private static bool ContainsHash(uint[] sorted, uint hash) =>
            Array.BinarySearch(sorted, hash) >= 0;

        private static uint Fnv1a24LowerAscii(ReadOnlySpan<char> chars)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                byte b = (byte)(c is >= 'A' and <= 'Z' ? c + 32 : c);
                hash ^= b;
                hash *= 16777619u;
            }

            return (hash ^ (hash >> 24)) & 0xFFFFFFu;
        }

        private static (uint[] Prefix5, uint[] Short34, int ByteLength) Load()
        {
            Assembly assembly = typeof(HotwordList).Assembly;
            using Stream stream = assembly.GetManifestResourceStream(ResourceName)
                ?? throw new InvalidOperationException($"Missing embedded hotword prefix resource '{ResourceName}'.");

            return LoadFromStream(stream);
        }

        internal static (uint[] Prefix5, uint[] Short34, int ByteLength) LoadFromStream(Stream stream)
        {
            ArgumentNullException.ThrowIfNull(stream);

            byte[] raw;
            if (stream.CanSeek)
            {
                long length = stream.Length - stream.Position;
                if (length < 8 || length > 1024 * 1024)
                {
                    throw new InvalidDataException($"Corrupt hotword prefix table: invalid length {length} bytes.");
                }

                raw = new byte[length];
                stream.ReadExactly(raw);
            }
            else
            {
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                if (buffer.Length < 8 || buffer.Length > 1024 * 1024)
                {
                    throw new InvalidDataException($"Corrupt hotword prefix table: invalid length {buffer.Length} bytes.");
                }

                raw = buffer.ToArray();
            }

            int totalBytes = raw.Length;
            uint p5CountU = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(0, 4));
            uint s34CountU = BinaryPrimitives.ReadUInt32LittleEndian(raw.AsSpan(4, 4));
            long expectedBytes = 8L + (3L * p5CountU) + (3L * s34CountU);
            if (expectedBytes != totalBytes)
            {
                throw new InvalidDataException(
                    $"Corrupt hotword prefix table: header declares {p5CountU} prefix5 and {s34CountU} short34 entries ({expectedBytes} bytes), actual {totalBytes} bytes.");
            }

            int p5Count = (int)p5CountU;
            int s34Count = (int)s34CountU;
            var p5 = new uint[p5Count];
            var s34 = new uint[s34Count];

            int offset = 8;
            for (int i = 0; i < p5Count; i++)
            {
                uint value = (uint)(raw[offset] | (raw[offset + 1] << 8) | (raw[offset + 2] << 16));
                if (i > 0 && value <= p5[i - 1])
                {
                    throw new InvalidDataException(
                        $"Corrupt hotword prefix table: prefix5 entries are not strictly ascending at index {i}.");
                }

                p5[i] = value;
                offset += 3;
            }

            for (int i = 0; i < s34Count; i++)
            {
                uint value = (uint)(raw[offset] | (raw[offset + 1] << 8) | (raw[offset + 2] << 16));
                if (i > 0 && value <= s34[i - 1])
                {
                    throw new InvalidDataException(
                        $"Corrupt hotword prefix table: short34 entries are not strictly ascending at index {i}.");
                }

                s34[i] = value;
                offset += 3;
            }

            return (p5, s34, totalBytes);
        }
    }
}
