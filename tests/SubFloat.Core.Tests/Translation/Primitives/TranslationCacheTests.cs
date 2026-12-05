using System.Reflection;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Primitives;

public sealed class TranslationCacheTests
{
    [Fact]
    public void DefaultCapacity_Is512_AndInvalidCapacitiesThrow()
    {
        var cache = new TranslationCache();
        Assert.Equal(512, cache.Capacity);
        Assert.Equal(0, cache.Count);

        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslationCache(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslationCache(-5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TranslationCache(TranslationCache.MaxCapacity + 1));
    }

    [Fact]
    public void TryGetAndSet_TracksHitsMissesAndNormalizesKeysViaNfcAndWhitespacePreservingCase()
    {
        var cache = new TranslationCache(capacity: 8);
        Glossary glossary = Glossary.Create([new GlossaryTerm("SubFloat", "SubFloat")]);

        TranslationCacheKey key1 = TranslationCacheKey.Create("  Tie\u0302\u0301ng   Vie\u0323\u0302t  ", "VI", "EN", glossary);
        TranslationCacheKey key2 = TranslationCacheKey.Create("Tiếng Việt", "vi", "en", glossary);
        TranslationCacheKey differentCase = TranslationCacheKey.Create("tiếng việt", "vi", "en", glossary);
        TranslationCacheKey differentPair = TranslationCacheKey.Create("Tiếng Việt", "vi", "ja", glossary);
        TranslationCacheKey differentGlossary = TranslationCacheKey.Create("Tiếng Việt", "vi", "en", Glossary.Empty);

        Assert.Equal(key1, key2);
        Assert.NotEqual(key1, differentCase);
        Assert.NotEqual(
            TranslationCacheKey.Create("Polish", "en", "vi"),
            TranslationCacheKey.Create("polish", "en", "vi"));
        Assert.NotEqual(
            TranslationCacheKey.Create("US", "en", "vi"),
            TranslationCacheKey.Create("us", "en", "vi"));
        Assert.NotEqual(key1, differentPair);
        Assert.NotEqual(key1, differentGlossary);

        // FromRequest produces the identical key
        var request = new TranslationRequest("Tiếng Việt", "VI", "EN", glossary: glossary);
        Assert.Equal(key1, TranslationCacheKey.FromRequest(request));

        Assert.False(cache.TryGet(key1, out _));
        Assert.True(cache.Set(key1, "Vietnamese"));

        Assert.True(cache.TryGet(key2, out string? hit));
        Assert.Equal("Vietnamese", hit);
        Assert.False(cache.TryGet(differentCase, out _));
        Assert.False(cache.TryGet(differentPair, out _));
        Assert.False(cache.TryGet(differentGlossary, out _));

        TranslationCacheStats stats = cache.GetStats();
        Assert.Equal(1, stats.Count);
        Assert.Equal(1, stats.Hits);
        Assert.Equal(4, stats.Misses);
        Assert.Equal(0, stats.Evictions);
    }

    [Fact]
    public void CacheKey_HasNoPublicConstructorAndGuaranteesNonNullGlossaryHash()
    {
        Assert.Empty(typeof(TranslationCacheKey).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        TranslationCacheKey withNullHash = TranslationCacheKey.Create("Hello", "en", "vi", (string?)null);
        Assert.Equal(Glossary.Empty.Hash, withNullHash.GlossaryHash);

        var cache = new TranslationCache(capacity: 4);
        Assert.False(cache.Set(default, "should not store"));
        Assert.False(cache.TryGet(default, out _));
    }

    [Fact]
    public void LruEviction_EvictsLeastRecentlyUsedAndPromotesOnHitAndUpdate()
    {
        var cache = new TranslationCache(capacity: 3);

        TranslationCacheKey k1 = TranslationCacheKey.Create("one", "en", "vi");
        TranslationCacheKey k2 = TranslationCacheKey.Create("two", "en", "vi");
        TranslationCacheKey k3 = TranslationCacheKey.Create("three", "en", "vi");
        TranslationCacheKey k4 = TranslationCacheKey.Create("four", "en", "vi");
        TranslationCacheKey k5 = TranslationCacheKey.Create("five", "en", "vi");

        Assert.True(cache.Set(k1, "một"));
        Assert.True(cache.Set(k2, "hai"));
        Assert.True(cache.Set(k3, "ba"));

        // Access k1 so eviction order becomes: k2 (LRU), k3, k1 (MRU)
        Assert.True(cache.TryGet(k1, out string? v1));
        Assert.Equal("một", v1);

        // Insert k4 -> evicts k2
        Assert.True(cache.Set(k4, "bốn"));
        Assert.False(cache.TryGet(k2, out _));
        Assert.True(cache.TryGet(k1, out _));
        Assert.True(cache.TryGet(k3, out _));
        Assert.True(cache.TryGet(k4, out _));

        // Update k3 -> promotes k3 to MRU; order is now k1 (LRU), k4, k3 (MRU)
        Assert.True(cache.Set(k3, "ba mới"));

        // Insert k5 -> evicts k1
        Assert.True(cache.Set(k5, "năm"));
        Assert.False(cache.TryGet(k1, out _));
        Assert.True(cache.TryGet(k3, out string? v3));
        Assert.Equal("ba mới", v3);
        Assert.True(cache.TryGet(k4, out _));
        Assert.True(cache.TryGet(k5, out _));

        TranslationCacheStats stats = cache.GetStats();
        Assert.Equal(3, stats.Count);
        Assert.Equal(2, stats.Evictions);
    }

    [Fact]
    public void RemoveAndClear_ReleaseEntriesAndReuseSlots()
    {
        var cache = new TranslationCache(capacity: 2);
        TranslationCacheKey k1 = TranslationCacheKey.Create("alpha", "en", "vi");
        TranslationCacheKey k2 = TranslationCacheKey.Create("beta", "en", "vi");
        TranslationCacheKey k3 = TranslationCacheKey.Create("gamma", "en", "vi");

        cache.Set(k1, "a");
        cache.Set(k2, "b");
        Assert.True(cache.Remove(k1));
        Assert.False(cache.Remove(k1));
        Assert.Equal(1, cache.Count);

        // Slot reused without eviction
        Assert.True(cache.Set(k3, "c"));
        Assert.Equal(2, cache.Count);
        Assert.Equal(0, cache.GetStats().Evictions);

        cache.Clear();
        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(k2, out _));
        Assert.False(cache.TryGet(k3, out _));
    }

    [Fact]
    public void CapacityOne_HandlesHitEvictRemoveAndReinsert()
    {
        var cache = new TranslationCache(capacity: 1);
        TranslationCacheKey k1 = TranslationCacheKey.Create("one", "en", "vi");
        TranslationCacheKey k2 = TranslationCacheKey.Create("two", "en", "vi");
        TranslationCacheKey k3 = TranslationCacheKey.Create("three", "en", "vi");

        Assert.True(cache.Set(k1, "một"));
        Assert.True(cache.TryGet(k1, out string? v1));
        Assert.Equal("một", v1);

        Assert.True(cache.Set(k2, "hai"));
        Assert.False(cache.TryGet(k1, out _));
        Assert.True(cache.TryGet(k2, out string? v2));
        Assert.Equal("hai", v2);
        Assert.Equal(1, cache.GetStats().Evictions);

        Assert.True(cache.Remove(k2));
        Assert.Equal(0, cache.Count);

        Assert.True(cache.Set(k3, "ba"));
        Assert.True(cache.TryGet(k3, out string? v3));
        Assert.Equal("ba", v3);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void Set_RefusesOversizedEntriesToBoundMemory()
    {
        var cache = new TranslationCache(capacity: 16);

        string oversizedWithSpaces = "  " + new string('a', TranslationCache.MaxKeySourceChars) + "  ";
        TranslationCacheKey hugeKey = TranslationCacheKey.Create(oversizedWithSpaces, "en", "vi");
        // Length check happens before normalisation so oversized input is not copied/trimmed
        Assert.Equal(oversizedWithSpaces.Length, hugeKey.NormalizedSource.Length);
        Assert.False(cache.Set(hugeKey, "ok"));
        Assert.False(cache.TryGet(hugeKey, out _));

        TranslationCacheKey normalKey = TranslationCacheKey.Create("hello", "en", "vi");
        Assert.False(cache.Set(normalKey, new string('b', TranslationCache.MaxValueChars + 1)));
        Assert.False(cache.Set(normalKey, "   "));

        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void ConcurrentAccess_UnderRealThreads_RemainsBoundedAndConsistent()
    {
        const int capacity = 64;
        const int threadCount = 8;
        const int iterationsPerThread = 2_000;
        const int keySpace = 200;

        var cache = new TranslationCache(capacity);
        var keys = new TranslationCacheKey[keySpace];
        var expectedValues = new string[keySpace];
        for (int i = 0; i < keySpace; i++)
        {
            keys[i] = TranslationCacheKey.Create($"sentence number {i}", "en", "vi");
            expectedValues[i] = $"câu số {i}";
        }

        using var startBarrier = new Barrier(threadCount);
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var threads = new Thread[threadCount];

        for (int t = 0; t < threadCount; t++)
        {
            int seed = 10_000 + t;
            threads[t] = new Thread(() =>
            {
                try
                {
                    var rng = new Random(seed);
                    startBarrier.SignalAndWait();

                    for (int i = 0; i < iterationsPerThread; i++)
                    {
                        int idx = rng.Next(keySpace);
                        int op = rng.Next(10);

                        if (op < 5)
                        {
                            if (cache.TryGet(keys[idx], out string? value) && value != expectedValues[idx])
                            {
                                throw new InvalidOperationException($"Corrupt value for key {idx}: '{value}'.");
                            }
                        }
                        else if (op < 9)
                        {
                            cache.Set(keys[idx], expectedValues[idx]);
                        }
                        else
                        {
                            cache.Remove(keys[idx]);
                        }

                        if (cache.Count > capacity)
                        {
                            throw new InvalidOperationException($"Cache count {cache.Count} exceeded capacity {capacity}.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            });
            threads[t].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        Assert.Empty(errors);
        Assert.InRange(cache.Count, 0, capacity);

        // Verify remaining entries are still internally consistent
        for (int i = 0; i < keySpace; i++)
        {
            if (cache.TryGet(keys[i], out string? value))
            {
                Assert.Equal(expectedValues[i], value);
            }
        }
    }

    [Fact]
    public void CacheKey_ToString_DoesNotLeakSourceText()
    {
        TranslationCacheKey key = TranslationCacheKey.Create("Private transcript secret99", "en", "vi");
        Assert.DoesNotContain("secret99", key.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Private", key.ToString(), StringComparison.Ordinal);
    }
}
