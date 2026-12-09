using System.IO;
using System.Text.Json.Nodes;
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

    [Theory]
    [InlineData("en", new[] { "opus-mt-tc-big-en-vi" })]
    [InlineData("auto", new[] { "opus-mt-tc-big-en-vi" })]
    [InlineData("ja", new[] { "opus-mt-ja-en", "opus-mt-tc-big-en-vi" })]
    public void The_standard_tier_replaces_the_english_to_vietnamese_leg(string source, string[] expected)
    {
        Assert.Equal(expected, TranslationPacks.Required(
            TranslationPacks.FamilyId, source, "vi", Catalog, OfflineTranslationModelAdvisor.StandardPack));
    }

    [Theory]
    [InlineData("en", new[] { "opus-mt-en-vi" })]
    [InlineData("ja", new[] { "opus-mt-ja-en", "opus-mt-en-vi" })]
    public void A_catalog_without_the_standard_pack_keeps_the_light_leg(string source, string[] expected)
    {
        ModelCatalog withoutStandard = CatalogWithout(OfflineTranslationModelAdvisor.StandardPack);
        Assert.Null(withoutStandard.FindById(OfflineTranslationModelAdvisor.StandardPack));

        Assert.Equal(expected, TranslationPacks.Required(
            TranslationPacks.FamilyId, source, "vi", withoutStandard, OfflineTranslationModelAdvisor.StandardPack));
    }

    private static ModelCatalog CatalogWithout(string id)
    {
        using Stream stream = typeof(ModelCatalog).Assembly.GetManifestResourceStream(ModelCatalog.EmbeddedResourceName)!;
        JsonNode root = JsonNode.Parse(stream)!;
        JsonArray entries = root["entries"]!.AsArray();
        entries.Remove(entries.Single(entry => (string?)entry!["id"] == id));
        return ModelCatalog.LoadFromJson(root.ToJsonString());
    }
}
