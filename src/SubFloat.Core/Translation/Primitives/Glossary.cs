using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using SubFloat.Core.Settings;
using SubFloat.Core.Text;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>A single normalised source-to-target glossary pair.</summary>
public sealed record GlossaryTerm(string Source, string Target);

/// <summary>Reports a glossary term that matched input text along with its match count.</summary>
public sealed record GlossaryMatch(GlossaryTerm Term, int Count);

/// <summary>Result of applying a <see cref="Glossary"/> to text.</summary>
public sealed record GlossaryApplyResult(string Text, IReadOnlyList<GlossaryMatch> Matches)
{
    public bool HasMatches => Matches.Count > 0;
}

/// <summary>
/// Immutable, case-insensitive glossary with deterministic SHA-256 hashing and fast bounded matching.
/// Bounded to at most <see cref="MaxEntries"/> distinct entries and <see cref="MaxTermLength"/> UTF-16 code units per term.
/// </summary>
public sealed class Glossary
{
    /// <summary>Hard upper bound on retained distinct glossary entries to bound memory and matching work.</summary>
    public const int MaxEntries = 1_024;

    /// <summary>Hard upper bound on the character length of any single glossary source or target term.</summary>
    public const int MaxTermLength = 256;

    private const int StackAllocLimit = 256;
    private const int MaxTrackedDroppedKeys = MaxEntries * 16;

    public static Glossary Empty { get; } = new(Array.Empty<GlossaryTerm>(), ComputeHash(Array.Empty<IndexedTerm>()), null, null, 0);

    private readonly GlossaryTerm[] _entries;
    private readonly IndexedTerm[]?[]? _asciiBuckets;
    private readonly Dictionary<char, IndexedTerm[]>? _nonAsciiBuckets;

    private Glossary(
        GlossaryTerm[] entries,
        string hash,
        IndexedTerm[]?[]? asciiBuckets,
        Dictionary<char, IndexedTerm[]>? nonAsciiBuckets,
        int droppedEntries)
    {
        _entries = entries;
        Hash = hash;
        _asciiBuckets = asciiBuckets;
        _nonAsciiBuckets = nonAsciiBuckets;
        DroppedEntries = droppedEntries;
    }

    public IReadOnlyList<GlossaryTerm> Entries => _entries;
    public int Count => _entries.Length;
    public bool IsEmpty => _entries.Length == 0;

    /// <summary>Number of distinct valid entries dropped because the glossary exceeded <see cref="MaxEntries"/>.</summary>
    public int DroppedEntries { get; }

    /// <summary>True when one or more distinct valid entries were dropped due to <see cref="MaxEntries"/>.</summary>
    public bool Truncated => DroppedEntries > 0;

    /// <summary>Deterministic 64-character lowercase SHA-256 hex digest over canonical entries.</summary>
    public string Hash { get; }

    public static Glossary Create(IEnumerable<GlossaryTerm>? terms) =>
        terms is null ? Empty : CreateCore(terms, static term => (term?.Source, term?.Target));

    public static Glossary Create(IEnumerable<GlossaryEntry>? entries) =>
        entries is null ? Empty : CreateCore(entries, static entry => (entry?.Source, entry?.Target));

    public GlossaryApplyResult Apply(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new GlossaryApplyResult(string.Empty, Array.Empty<GlossaryMatch>());
        }

        string nfc = TextUnits.NormalizeNfc(text);
        return IsEmpty || nfc.Length == 0
            ? new GlossaryApplyResult(nfc, Array.Empty<GlossaryMatch>())
            : Scan(nfc, applyReplacement: true);
    }

    internal IReadOnlyList<GlossaryMatch> FindMatches(string? text)
    {
        if (IsEmpty || string.IsNullOrEmpty(text))
        {
            return Array.Empty<GlossaryMatch>();
        }

        string nfc = TextUnits.NormalizeNfc(text);
        return nfc.Length == 0 ? Array.Empty<GlossaryMatch>() : Scan(nfc, applyReplacement: false).Matches;
    }

    /// <summary>Matches the longest whole glossary term starting at a character offset.</summary>
    public bool TryMatchAt(ReadOnlySpan<char> text, int offset, out GlossaryTerm? term)
    {
        if ((uint)offset < (uint)text.Length &&
            GetBucket(char.ToLowerInvariant(text[offset])) is { } bucket &&
            TryMatchBucket(text, offset, bucket, out IndexedTerm match, ignoreCase: true))
        {
            term = match.Term;
            return true;
        }

        term = null;
        return false;
    }

    private static Glossary CreateCore<T>(IEnumerable<T> items, Func<T, (string? Source, string? Target)> selector)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<GlossaryTerm>();
        var indexed = new List<IndexedTerm>();
        int droppedEntries = 0;

        foreach (T item in items)
        {
            (string? rawSource, string? rawTarget) = selector(item);
            if (string.IsNullOrWhiteSpace(rawSource) || string.IsNullOrWhiteSpace(rawTarget))
            {
                continue;
            }

            if (rawSource.AsSpan().Trim().Length > MaxTermLength * 4
                || rawTarget.AsSpan().Trim().Length > MaxTermLength * 4)
            {
                continue;
            }

            string source = TextUnits.NormalizeNfc(rawSource).Trim();
            string target = TextUnits.NormalizeNfc(rawTarget).Trim();
            if (source.Length == 0 || target.Length == 0 || source.Length > MaxTermLength || target.Length > MaxTermLength)
            {
                continue;
            }

            string normalizedSource = ToInvariantLowerString(source);
            if (entries.Count >= MaxEntries)
            {
                if (!seen.Contains(normalizedSource))
                {
                    if (seen.Count < MaxTrackedDroppedKeys)
                    {
                        seen.Add(normalizedSource);
                    }

                    droppedEntries++;
                }

                continue;
            }

            if (!seen.Add(normalizedSource))
            {
                continue;
            }

            var term = new GlossaryTerm(source, target);
            int entryIndex = entries.Count;
            entries.Add(term);

            Rune.DecodeFromUtf16(normalizedSource.AsSpan(), out Rune firstRune, out _);
            Rune.DecodeLastFromUtf16(normalizedSource.AsSpan(), out Rune lastRune, out _);
            indexed.Add(new IndexedTerm(entryIndex, term, normalizedSource, IsWordBoundaryRune(firstRune), IsWordBoundaryRune(lastRune)));
        }

        if (entries.Count == 0)
        {
            return Empty;
        }

        IndexedTerm[] indexedArray = indexed.ToArray();
        BuildBuckets(indexedArray, out IndexedTerm[]?[]? asciiBuckets, out Dictionary<char, IndexedTerm[]>? nonAsciiBuckets);
        return new Glossary(entries.ToArray(), ComputeHash(indexedArray), asciiBuckets, nonAsciiBuckets, droppedEntries);
    }

    private static void BuildBuckets(
        IndexedTerm[] indexedArray,
        out IndexedTerm[]?[]? asciiBuckets,
        out Dictionary<char, IndexedTerm[]>? nonAsciiBuckets)
    {
        var asciiLists = new List<IndexedTerm>?[128];
        bool hasAscii = false;
        Dictionary<char, List<IndexedTerm>>? nonAsciiLists = null;

        for (int i = 0; i < indexedArray.Length; i++)
        {
            IndexedTerm entry = indexedArray[i];
            char firstChar = entry.NormalizedSource[0];
            if (firstChar < 128)
            {
                hasAscii = true;
                (asciiLists[firstChar] ??= []).Add(entry);
            }
            else
            {
                nonAsciiLists ??= [];
                if (!nonAsciiLists.TryGetValue(firstChar, out List<IndexedTerm>? bucket))
                {
                    nonAsciiLists[firstChar] = bucket = [];
                }

                bucket.Add(entry);
            }
        }

        asciiBuckets = hasAscii ? new IndexedTerm[128][] : null;
        if (asciiBuckets is not null)
        {
            for (int c = 0; c < 128; c++)
            {
                if (asciiLists[c] is List<IndexedTerm> list)
                {
                    asciiBuckets[c] = FreezeBucket(list);
                }
            }
        }

        nonAsciiBuckets = nonAsciiLists is null ? null : new Dictionary<char, IndexedTerm[]>(nonAsciiLists.Count);
        if (nonAsciiBuckets is not null)
        {
            foreach (KeyValuePair<char, List<IndexedTerm>> pair in nonAsciiLists!)
            {
                nonAsciiBuckets[pair.Key] = FreezeBucket(pair.Value);
            }
        }
    }

    private static IndexedTerm[] FreezeBucket(List<IndexedTerm> list)
    {
        list.Sort(static (left, right) =>
        {
            int byLength = right.NormalizedSource.Length.CompareTo(left.NormalizedSource.Length);
            return byLength != 0 ? byLength : left.EntryIndex.CompareTo(right.EntryIndex);
        });
        return list.ToArray();
    }

    private GlossaryApplyResult Scan(string nfc, bool applyReplacement)
    {
        char[]? rented = null;
        Span<char> lowerBuffer = nfc.Length <= StackAllocLimit
            ? stackalloc char[nfc.Length]
            : (rented = ArrayPool<char>.Shared.Rent(nfc.Length)).AsSpan(0, nfc.Length);

        try
        {
            ToInvariantLowerInto(nfc.AsSpan(), lowerBuffer);
            ReadOnlySpan<char> lower = lowerBuffer;
            StringBuilder? sb = null;
            int[]? counts = null;
            List<int>? matchOrder = null;
            int lastCopied = 0;
            int pos = 0;

            while (pos < lower.Length)
            {
                IndexedTerm[]? bucket = GetBucket(lower[pos]);
                if (bucket is not null && TryMatchBucket(lower, pos, bucket, out IndexedTerm matched))
                {
                    counts ??= new int[_entries.Length];
                    if (counts[matched.EntryIndex]++ == 0)
                    {
                        (matchOrder ??= []).Add(matched.EntryIndex);
                    }

                    if (applyReplacement)
                    {
                        sb ??= new StringBuilder(nfc.Length);
                        if (pos > lastCopied)
                        {
                            sb.Append(nfc.AsSpan(lastCopied, pos - lastCopied));
                        }

                        sb.Append(matched.Term.Target);
                        lastCopied = pos + matched.NormalizedSource.Length;
                    }

                    pos += matched.NormalizedSource.Length;
                    continue;
                }

                pos += char.IsHighSurrogate(lower[pos]) && pos + 1 < lower.Length && char.IsLowSurrogate(lower[pos + 1]) ? 2 : 1;
            }

            if (matchOrder is null)
            {
                return new GlossaryApplyResult(nfc, Array.Empty<GlossaryMatch>());
            }

            var matches = new GlossaryMatch[matchOrder.Count];
            for (int i = 0; i < matchOrder.Count; i++)
            {
                int idx = matchOrder[i];
                matches[i] = new GlossaryMatch(_entries[idx], counts![idx]);
            }

            if (!applyReplacement)
            {
                return new GlossaryApplyResult(nfc, matches);
            }

            if (lastCopied < nfc.Length)
            {
                sb!.Append(nfc.AsSpan(lastCopied));
            }

            return new GlossaryApplyResult(sb!.ToString(), matches);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    private IndexedTerm[]? GetBucket(char firstLowerChar) =>
        firstLowerChar < 128
            ? _asciiBuckets?[firstLowerChar]
            : _nonAsciiBuckets is not null && _nonAsciiBuckets.TryGetValue(firstLowerChar, out IndexedTerm[]? bucket)
                ? bucket
                : null;

    private static bool TryMatchBucket(ReadOnlySpan<char> lower, int pos, IndexedTerm[] bucket, out IndexedTerm matched, bool ignoreCase = false)
    {
        for (int i = 0; i < bucket.Length; i++)
        {
            IndexedTerm candidate = bucket[i];
            int len = candidate.NormalizedSource.Length;
            if (pos + len > lower.Length || !lower.Slice(pos, len).Equals(candidate.NormalizedSource.AsSpan(),
                ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                continue;
            }

            if (candidate.RequireStartBoundary
                && pos > 0
                && Rune.DecodeLastFromUtf16(lower.Slice(0, pos), out Rune prevRune, out _) == OperationStatus.Done
                && IsWordBoundaryRune(prevRune))
            {
                continue;
            }

            int end = pos + len;
            if (candidate.RequireEndBoundary
                && end < lower.Length
                && Rune.DecodeFromUtf16(lower.Slice(end), out Rune nextRune, out _) == OperationStatus.Done
                && IsWordBoundaryRune(nextRune))
            {
                continue;
            }

            matched = candidate;
            return true;
        }

        matched = default;
        return false;
    }

    private static string ComputeHash(IndexedTerm[] indexed)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (indexed.Length > 0)
        {
            IndexedTerm[] sorted = [.. indexed];
            Array.Sort(sorted, static (a, b) =>
            {
                int cmp = string.CompareOrdinal(a.NormalizedSource, b.NormalizedSource);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Term.Target, b.Term.Target);
            });

            Span<byte> lenBuf = stackalloc byte[4];
            byte[]? rentedBytes = null;
            try
            {
                for (int i = 0; i < sorted.Length; i++)
                {
                    AppendLengthPrefixedUtf8(hasher, sorted[i].NormalizedSource, lenBuf, ref rentedBytes);
                    AppendLengthPrefixedUtf8(hasher, sorted[i].Term.Target, lenBuf, ref rentedBytes);
                }
            }
            finally
            {
                if (rentedBytes is not null)
                {
                    ArrayPool<byte>.Shared.Return(rentedBytes);
                }
            }
        }

        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        hasher.GetHashAndReset(digest);
        return Convert.ToHexStringLower(digest);
    }

    private static void AppendLengthPrefixedUtf8(IncrementalHash hasher, string value, Span<byte> lenBuf, ref byte[]? rentedBytes)
    {
        int maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        if (rentedBytes is null || rentedBytes.Length < maxBytes)
        {
            if (rentedBytes is not null)
            {
                ArrayPool<byte>.Shared.Return(rentedBytes);
            }

            rentedBytes = ArrayPool<byte>.Shared.Rent(maxBytes);
        }

        int written = Encoding.UTF8.GetBytes(value.AsSpan(), rentedBytes.AsSpan());
        BinaryPrimitives.WriteInt32BigEndian(lenBuf, written);
        hasher.AppendData(lenBuf);
        hasher.AppendData(rentedBytes.AsSpan(0, written));
    }

    internal static string ToInvariantLowerString(string text)
    {
        if (text.Length == 0)
        {
            return string.Empty;
        }

        char[]? rented = null;
        Span<char> buffer = text.Length <= StackAllocLimit
            ? stackalloc char[text.Length]
            : (rented = ArrayPool<char>.Shared.Rent(text.Length)).AsSpan(0, text.Length);

        try
        {
            ToInvariantLowerInto(text.AsSpan(), buffer);
            return new string(buffer);
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<char>.Shared.Return(rented);
            }
        }
    }

    internal static void ToInvariantLowerInto(ReadOnlySpan<char> source, Span<char> destination)
    {
        int i = 0;
        while (i < source.Length)
        {
            char c = source[i];
            if (!char.IsSurrogate(c))
            {
                destination[i++] = char.ToLowerInvariant(c);
                continue;
            }

            if (Rune.DecodeFromUtf16(source.Slice(i), out Rune rune, out int consumed) == OperationStatus.Done)
            {
                Rune.ToLowerInvariant(rune).EncodeToUtf16(destination.Slice(i));
                i += consumed;
            }
            else
            {
                destination[i++] = c;
            }
        }
    }

    private static bool IsWordBoundaryRune(Rune rune) =>
        rune.Value == '_' || (Rune.IsLetterOrDigit(rune) && !IsNoBoundaryScript(rune.Value));

    internal static bool IsNoBoundaryScript(int value) =>
        value is
            (>= 0x1100 and <= 0x11FF) or   // Hangul Jamo
            (>= 0x2E80 and <= 0x2FDF) or   // CJK Radicals
            (>= 0x3040 and <= 0x31FF) or   // Hiragana, Katakana, Bopomofo, Hangul Compat
            (>= 0x3400 and <= 0x4DBF) or   // CJK Extension A
            (>= 0x4E00 and <= 0x9FFF) or   // CJK Unified Ideographs
            (>= 0xA960 and <= 0xA97F) or   // Hangul Jamo Extended-A
            (>= 0xAC00 and <= 0xD7FF) or   // Hangul Syllables & Extended-B
            (>= 0xF900 and <= 0xFAFF) or   // CJK Compatibility Ideographs
            (>= 0xFF65 and <= 0xFF9F) or   // Halfwidth Katakana
            (>= 0x20000 and <= 0x3FFFD);   // SIP/TIP CJK Ideographs

    private readonly record struct IndexedTerm(
        int EntryIndex,
        GlossaryTerm Term,
        string NormalizedSource,
        bool RequireStartBoundary,
        bool RequireEndBoundary);
}
