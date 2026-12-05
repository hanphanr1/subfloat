using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Local;

public sealed class OpusMtRouteTests
{
    [Theory]
    [InlineData("en", "vi", "opus-mt-en-vi")]
    [InlineData("vi", "en", "opus-mt-vi-en")]
    [InlineData("ja", "en", "opus-mt-ja-en")]
    [InlineData("ko", "en", "opus-mt-ko-en")]
    [InlineData("zh", "en", "opus-mt-zh-en")]
    public void Direct_pairs_use_one_pack(string source, string target, string packId)
    {
        Assert.True(OpusMtRoute.TryCreate(source, target, out OpusMtRoute? route));
        Assert.Equal([packId], route!.PackIds);
        Assert.False(route.IsPivot);
    }

    [Theory]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("zh")]
    public void Cjk_to_vietnamese_pivots_through_english(string source)
    {
        Assert.True(OpusMtRoute.TryCreate(source, "vi", out OpusMtRoute? route));
        Assert.Equal([$"opus-mt-{source}-en", "opus-mt-en-vi"], route!.PackIds);
        Assert.True(route.IsPivot);
    }

    [Theory]
    [InlineData("EN", "VI", "opus-mt-en-vi")]
    [InlineData(" zh-Hans ", "en", "opus-mt-zh-en")]
    [InlineData("ja_JP", "en-US", "opus-mt-ja-en")]
    public void Language_tags_are_normalised_to_primary_subtag(string source, string target, string packId)
    {
        Assert.True(OpusMtRoute.TryCreate(source, target, out OpusMtRoute? route));
        Assert.Equal(packId, route!.PackIds[^1]);
    }

    [Theory]
    [InlineData("en", "ja")]
    [InlineData("vi", "ja")]
    [InlineData("vi", "zh")]
    [InlineData("auto", "vi")]
    [InlineData("fr", "vi")]
    [InlineData("en", "en")]
    [InlineData("", "vi")]
    public void Unsupported_pairs_have_no_route(string source, string target)
    {
        Assert.False(OpusMtRoute.TryCreate(source, target, out OpusMtRoute? route));
        Assert.Null(route);
    }

    [Fact]
    public void Supported_pack_ids_match_the_catalog_entries()
    {
        Assert.Equal(
            ["opus-mt-en-vi", "opus-mt-vi-en", "opus-mt-ja-en", "opus-mt-ko-en", "opus-mt-zh-en"],
            OpusMtRoute.SupportedPackIds);
    }
}
