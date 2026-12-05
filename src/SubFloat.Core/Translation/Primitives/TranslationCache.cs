using System.Diagnostics.CodeAnalysis;

namespace SubFloat.Core.Translation.Primitives;

/// <summary>
/// Normalised lookup key for <see cref="TranslationCache"/> (NFC + collapsed whitespace source preserving case,
/// language pair, and glossary hash). Construct via <see cref="Create(string, string, string, string?)"/> or
/// <see cref="FromRequest"/>. <see cref="ToString"/> omits source text.
/// </summary>
public readonly record struct TranslationCacheKey
{
    private TranslationCacheKey(string normalizedSource, string sourceLanguage, string targetLanguage, string glossaryHash)
    {
        NormalizedSource = normalizedSource;
        SourceLanguage = sourceLanguage;
        TargetLanguage = targetLanguage;
        GlossaryHash = glossaryHash;
    }

    public string NormalizedSource { get; }
    public string SourceLanguage { get; }
    public string TargetLanguage { get; }
    public string GlossaryHash { get; }

    public static TranslationCacheKey Create(
        string sourceText,
        string sourceLanguage,
        string targetLanguage,
        string? glossaryHash = null)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceLanguage);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);

        // Check length before normalising so oversized inputs that Set will reject skip normalisation work.
        string normalizedSource = sourceText.Length > TranslationCache.MaxKeySourceChars
            ? sourceText
            : TranslationText.NormalizeInline(sourceText);

        return new TranslationCacheKey(
            normalizedSource,
            sourceLanguage.Trim().ToLowerInvariant(),
            targetLanguage.Trim().ToLowerInvariant(),
            string.IsNullOrEmpty(glossaryHash) ? Glossary.Empty.Hash : glossaryHash);
    }

    public static TranslationCacheKey Create(string sourceText, string sourceLanguage, string targetLanguage, Glossary? glossary) =>
        Create(sourceText, sourceLanguage, targetLanguage, glossary?.Hash);

    public static TranslationCacheKey FromRequest(TranslationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Create(request.SourceText, request.SourceLanguage, request.TargetLanguage, request.Glossary);
    }

    public override string ToString() =>
        $"TranslationCacheKey({SourceLanguage}->{TargetLanguage}, SourceChars={NormalizedSource?.Length ?? 0}, GlossaryHash={GlossaryHash ?? string.Empty})";
}

/// <summary>Point-in-time counters for <see cref="TranslationCache"/>.</summary>
public readonly record struct TranslationCacheStats(int Count, int Capacity, long Hits, long Misses, long Evictions);

/// <summary>
/// Thread-safe, O(1), bounded LRU cache storing only normalised translation keys and translation strings.
/// Uses an intrusive slot-array doubly-linked list grown lazily up to <see cref="Capacity"/> so hits and evictions
/// allocate zero list nodes and require no timers or background threads.
/// </summary>
public sealed class TranslationCache
{
    public const int DefaultCapacity = 512;
    public const int MaxCapacity = 4_096;
    public const int MaxKeySourceChars = 2_048;
    public const int MaxValueChars = 4_096;

    private const int None = -1;

    private readonly Lock _gate = new();
    private Dictionary<TranslationCacheKey, int>? _index;
    private Slot[]? _slots;
    private int _allocatedSlots;
    private int _head = None;
    private int _tail = None;
    private int _freeHead = None;
    private int _count;
    private long _hits;
    private long _misses;
    private long _evictions;

    public TranslationCache(int capacity = DefaultCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(capacity, MaxCapacity);
        Capacity = capacity;
    }

    public int Capacity { get; }
    public int Count { get { lock (_gate) { return _count; } } }

    public bool TryGet(TranslationCacheKey key, [NotNullWhen(true)] out string? translation)
    {
        if (!IsValidKey(key))
        {
            lock (_gate) { _misses++; }
            translation = null;
            return false;
        }

        lock (_gate)
        {
            if (_index is not null && _index.TryGetValue(key, out int slotIndex))
            {
                MoveToHead(slotIndex);
                _hits++;
                translation = _slots![slotIndex].Value;
                return true;
            }

            _misses++;
            translation = null;
            return false;
        }
    }

    public bool Set(TranslationCacheKey key, string translation)
    {
        if (!IsValidKey(key) || string.IsNullOrWhiteSpace(translation) || translation.Length > MaxValueChars)
        {
            return false;
        }

        lock (_gate)
        {
            if (_index is null)
            {
                int initial = Math.Min(16, Capacity);
                _index = new Dictionary<TranslationCacheKey, int>(initial);
                _slots = new Slot[initial];
            }

            if (_index.TryGetValue(key, out int existingSlot))
            {
                _slots![existingSlot].Value = translation;
                MoveToHead(existingSlot);
                return true;
            }

            int slotIndex;
            if (_count < Capacity)
            {
                slotIndex = AcquireSlot();
                _count++;
            }
            else
            {
                slotIndex = _tail;
                _index.Remove(_slots![slotIndex].Key);
                Detach(slotIndex);
                _evictions++;
            }

            _slots![slotIndex] = new Slot(key, translation, prev: None, next: None);
            AttachAtHead(slotIndex);
            _index[key] = slotIndex;
            return true;
        }
    }

    public bool Remove(TranslationCacheKey key)
    {
        lock (_gate)
        {
            if (_index is null || !_index.Remove(key, out int slotIndex))
            {
                return false;
            }

            Detach(slotIndex);
            _slots![slotIndex] = new Slot(default, string.Empty, prev: None, next: _freeHead);
            _freeHead = slotIndex;
            _count--;
            return true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _index?.Clear();
            if (_slots is not null)
            {
                Array.Clear(_slots, 0, _allocatedSlots);
            }

            _allocatedSlots = 0;
            _head = _tail = _freeHead = None;
            _count = 0;
        }
    }

    public TranslationCacheStats GetStats() { lock (_gate) { return new(_count, Capacity, _hits, _misses, _evictions); } }

    private static bool IsValidKey(TranslationCacheKey key) =>
        !string.IsNullOrEmpty(key.NormalizedSource)
        && key.NormalizedSource.Length <= MaxKeySourceChars
        && !string.IsNullOrEmpty(key.SourceLanguage)
        && !string.IsNullOrEmpty(key.TargetLanguage)
        && !string.IsNullOrEmpty(key.GlossaryHash);

    private int AcquireSlot()
    {
        if (_freeHead != None)
        {
            int reused = _freeHead;
            _freeHead = _slots![reused].Next;
            return reused;
        }

        if (_allocatedSlots == _slots!.Length)
        {
            Array.Resize(ref _slots, Math.Min(Capacity, _slots.Length * 2));
        }

        return _allocatedSlots++;
    }

    private void MoveToHead(int slotIndex)
    {
        if (slotIndex != _head)
        {
            Detach(slotIndex);
            AttachAtHead(slotIndex);
        }
    }

    private void AttachAtHead(int slotIndex)
    {
        ref Slot slot = ref _slots![slotIndex];
        slot.Prev = None;
        slot.Next = _head;

        if (_head != None)
        {
            _slots[_head].Prev = slotIndex;
        }
        else
        {
            _tail = slotIndex;
        }

        _head = slotIndex;
    }

    private void Detach(int slotIndex)
    {
        ref Slot slot = ref _slots![slotIndex];
        int prev = slot.Prev;
        int next = slot.Next;

        if (prev != None) { _slots[prev].Next = next; } else { _head = next; }
        if (next != None) { _slots[next].Prev = prev; } else { _tail = prev; }

        slot.Prev = slot.Next = None;
    }

    private struct Slot(TranslationCacheKey key, string value, int prev, int next)
    {
        public TranslationCacheKey Key = key;
        public string Value = value;
        public int Prev = prev;
        public int Next = next;
    }
}
