using SubFloat.App.Features.Overlay.Captions;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

public sealed class BoundedLruCacheTests
{
    [Fact]
    public void Never_holds_more_than_its_capacity()
    {
        var cache = new BoundedLruCache<int, string>(4);
        for (int i = 0; i < 1_000; i++)
        {
            cache.Set(i, i.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Assert.True(cache.Count <= 4);
        }

        Assert.Equal(4, cache.Count);
        Assert.True(cache.TryGet(999, out _));
        Assert.False(cache.TryGet(995, out _));
    }

    [Fact]
    public void A_hit_keeps_an_entry_alive_and_the_least_recently_used_one_goes()
    {
        var cache = new BoundedLruCache<string, int>(2);
        cache.Set("a", 1);
        cache.Set("b", 2);

        Assert.True(cache.TryGet("a", out int a));
        cache.Set("c", 3);

        Assert.Equal(1, a);
        Assert.True(cache.TryGet("a", out _));
        Assert.False(cache.TryGet("b", out _));
        Assert.True(cache.TryGet("c", out _));
    }

    [Fact]
    public void Setting_an_existing_key_replaces_its_value_without_growing()
    {
        var cache = new BoundedLruCache<string, int>(2);
        cache.Set("a", 1);
        cache.Set("a", 5);

        Assert.Equal(1, cache.Count);
        Assert.True(cache.TryGet("a", out int value));
        Assert.Equal(5, value);
    }

    [Fact]
    public void Clear_empties_the_cache()
    {
        var cache = new BoundedLruCache<int, int>(3);
        cache.Set(1, 1);
        cache.Set(2, 2);
        cache.Clear();

        Assert.Equal(0, cache.Count);
        Assert.False(cache.TryGet(1, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Capacity_must_be_positive(int capacity) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BoundedLruCache<int, int>(capacity));
}
