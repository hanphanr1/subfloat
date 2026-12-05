using System.Diagnostics.CodeAnalysis;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>
/// Normalised lookup key for <see cref="TranslationCache"/> (NFC + collapsed whitespace + invariant lowercase source,
/// language pair, and glossary hash). <see cref="ToString"/> omits source text.
/// </summary>
public readonly record struct TranslationCacheKey(
    string NormalizedSource,
    string SourceLanguage,
    string TargetLanguage,
    string GlossaryHash)
{
    public static TranslationCacheKey Create(
        string sourceText,
        string sourceLanguage,
        string targetLanguage,
        string? glossaryHash = null) => throw new NotImplementedException();

    public static TranslationCacheKey Create(
        string sourceText,
        string sourceLanguage,
        string targetLanguage,
        Glossary? glossary) => throw new NotImplementedException();

    public static TranslationCacheKey FromRequest(TranslationRequest request) => throw new NotImplementedException();

    public override string ToString() =>
        $"TranslationCacheKey({SourceLanguage}->{TargetLanguage}, SourceChars={NormalizedSource?.Length ?? 0}, GlossaryHash={GlossaryHash ?? string.Empty})";
}

/// <summary>Point-in-time counters for <see cref="TranslationCache"/>.</summary>
public readonly record struct TranslationCacheStats(
    int Count,
    int Capacity,
    long Hits,
    long Misses,
    long Evictions);

/// <summary>
/// Thread-safe, O(1), bounded LRU cache storing only normalised translation keys and translation strings.
/// Default hard capacity is <see cref="DefaultCapacity"/> (512 entries); maximum allowed capacity is <see cref="MaxCapacity"/>.
/// Entries with source length &gt; <see cref="MaxKeySourceChars"/> or value length &gt; <see cref="MaxValueChars"/> are not stored.
/// </summary>
public sealed class TranslationCache
{
    public const int DefaultCapacity = 512;
    public const int MaxCapacity = 4_096;
    public const int MaxKeySourceChars = 2_048;
    public const int MaxValueChars = 4_096;

    public TranslationCache(int capacity = DefaultCapacity)
    {
        if (capacity < 1 || capacity > MaxCapacity)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, $"Capacity must be between 1 and {MaxCapacity}.");
        }

        Capacity = capacity;
    }

    public int Capacity { get; }

    public int Count => throw new NotImplementedException();

    public bool TryGet(TranslationCacheKey key, [NotNullWhen(true)] out string? translation) => throw new NotImplementedException();

    public bool Set(TranslationCacheKey key, string translation) => throw new NotImplementedException();

    public bool Remove(TranslationCacheKey key) => throw new NotImplementedException();

    public void Clear() => throw new NotImplementedException();

    public TranslationCacheStats GetStats() => throw new NotImplementedException();
}
