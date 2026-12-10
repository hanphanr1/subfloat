using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Local;

/// <summary>
/// Bounded LRU cache of completed leading sentences and speculative clauses for <see cref="OpusMtTranslator"/>.
/// Guarded by the translator's <c>_gate</c>; scoped to a single <c>(SourceLanguage, TargetLanguage, Glossary)</c>
/// tuple and cleared whenever the scope changes, packs change, or the translator unloads/disposes.
/// </summary>
internal sealed class OpusMtClauseCache
{
    internal const int Capacity = 64;
    internal const int MaxSourceChars = OpusMtTranslatorOptions.DefaultMaxSegmentChars;
    internal const int MaxTargetChars = 800;

    private struct Entry
    {
        public string? Source;
        public string? Target;
        public bool TechnicalContext;
        public long LastUsed;
    }

    private Entry[]? _entries;
    private int _count;
    private long _clock;
    private string? _sourceLanguage;
    private string? _targetLanguage;
    private Glossary? _glossary;

    internal int Count => _count;

    /// <summary>Clears cached entries whenever the language pair or glossary reference changes.</summary>
    public void EnsureScope(string sourceLanguage, string targetLanguage, Glossary? glossary)
    {
        if (string.Equals(_sourceLanguage, sourceLanguage, StringComparison.Ordinal)
            && string.Equals(_targetLanguage, targetLanguage, StringComparison.Ordinal)
            && ReferenceEquals(_glossary, glossary))
        {
            return;
        }

        Clear();
        _sourceLanguage = sourceLanguage;
        _targetLanguage = targetLanguage;
        _glossary = glossary;
    }

    /// <summary>Looks up a cached translation and refreshes its LRU recency on hit. Zero heap allocation.</summary>
    public bool TryGet(string source, out string target, bool technicalContext = false)
    {
        if (_entries is not null && _count > 0 && !string.IsNullOrEmpty(source))
        {
            for (int i = 0; i < _count; i++)
            {
                if (_entries[i].TechnicalContext == technicalContext
                    && string.Equals(_entries[i].Source, source, StringComparison.Ordinal))
                {
                    _entries[i].LastUsed = ++_clock;
                    target = _entries[i].Target!;
                    return true;
                }
            }
        }

        target = string.Empty;
        return false;
    }

    /// <summary>Stores a validated translation, evicting the least-recently-used slot once full.</summary>
    public void Remember(string source, string target, bool technicalContext = false)
    {
        if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(target)
            || source.Length > MaxSourceChars || target.Length > MaxTargetChars)
        {
            return;
        }

        _entries ??= new Entry[Capacity];
        long stamp = ++_clock;

        for (int i = 0; i < _count; i++)
        {
            if (_entries[i].TechnicalContext == technicalContext
                && string.Equals(_entries[i].Source, source, StringComparison.Ordinal))
            {
                _entries[i].Target = target;
                _entries[i].LastUsed = stamp;
                return;
            }
        }

        if (_count < Capacity)
        {
            _entries[_count++] = new Entry { Source = source, Target = target, TechnicalContext = technicalContext, LastUsed = stamp };
            return;
        }

        int evictIndex = 0;
        long oldest = _entries[0].LastUsed;
        for (int i = 1; i < Capacity; i++)
        {
            if (_entries[i].LastUsed < oldest)
            {
                oldest = _entries[i].LastUsed;
                evictIndex = i;
            }
        }

        _entries[evictIndex] = new Entry { Source = source, Target = target, TechnicalContext = technicalContext, LastUsed = stamp };
    }

    /// <summary>Drops all cached strings and resets scope metadata.</summary>
    public void Clear()
    {
        if (_entries is not null && _count > 0)
        {
            Array.Clear(_entries, 0, _count);
        }

        _count = 0;
        _clock = 0;
        _sourceLanguage = null;
        _targetLanguage = null;
        _glossary = null;
    }
}
