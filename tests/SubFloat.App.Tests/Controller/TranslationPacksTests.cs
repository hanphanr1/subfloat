using SubFloat.App.Features.Controller;
using SubFloat.Core.Catalog;
using Xunit;

namespace SubFloat.App.Tests.Controller;

public sealed class TranslationPacksTests
{
    private static readonly ModelCatalog Catalog = ModelCatalog.LoadDefault();

    [Theory]
    [InlineData("en", "vi", new[] { "opus-mt-en-vi" })]
    [InlineData("vi", "en", new[] { "opus-mt-vi-en" })]
    [InlineData("ja", "vi", new[] { "opus-mt-ja-en", "opus-mt-en-vi" })]
    [InlineData("ko", "vi", new[] { "opus-mt-ko-en", "opus-mt-en-vi" })]
    [InlineData("zh", "vi", new[] { "opus-mt-zh-en", "opus-mt-en-vi" })]
    [InlineData("ja", "en", new[] { "opus-mt-ja-en" })]
    [InlineData("auto", "vi", new[] { "opus-mt-en-vi" })]
    [InlineData(null, "vi", new[] { "opus-mt-en-vi" })]
    [InlineData("vi", "vi", new string[0])]
    [InlineData("auto", "en", new string[0])]
    [InlineData("en", "ja", new string[0])]
    public void Family_setting_maps_the_pair_to_catalog_packs(string? source, string target, string[] expected)
    {
        IReadOnlyList<string> packs = TranslationPacks.Required(TranslationPacks.FamilyId, source, target, Catalog);

        Assert.Equal(expected, packs);
        Assert.All(packs, id => Assert.Equal(ModelRole.Translation, Catalog.GetRequired(id).Role));
    }

    [Fact]
    public void An_explicit_non_pack_translation_model_is_required_as_is()
    {
        Assert.Equal(["qwen2.5-1.5b-instruct-q4km"], TranslationPacks.Required("qwen2.5-1.5b-instruct-q4km", "en", "vi", Catalog));
    }

    [Fact]
    public void A_pack_id_in_the_setting_still_follows_the_pair()
    {
        Assert.Equal(["opus-mt-ja-en", "opus-mt-en-vi"], TranslationPacks.Required("opus-mt-en-vi", "ja", "vi", Catalog));
    }
}
