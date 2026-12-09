using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class RemoteTranslationPresetsTests
{
    [Fact]
    public void MiniMax_constants_match_verified_official_endpoints_and_models()
    {
        Assert.Equal("https://api.minimax.io/v1", RemoteTranslationPresets.MiniMaxDefaultBaseUrl);
        Assert.Equal("https://api.minimaxi.com/v1", RemoteTranslationPresets.MiniMaxChinaBaseUrl);
        Assert.Equal("MiniMax-M3.1-Flash", RemoteTranslationPresets.MiniMaxDefaultModel);
        Assert.Equal("low", RemoteTranslationPresets.MiniMaxReasoningEffort);
        Assert.Equal(0.1, RemoteTranslationPresets.MiniMaxTemperature);
        Assert.Equal(256, RemoteTranslationPresets.MiniMaxDefaultMaxTokens);
        Assert.Equal(["MiniMax-M3.1-Flash", "MiniMax-M2.7-highspeed", "MiniMax-M3", "MiniMax-M4"], RemoteTranslationPresets.MiniMaxModels);
    }

    [Theory]
    [InlineData("https://api.minimax.io/v1", true)]
    [InlineData("https://api.minimaxi.com/v1", true)]
    [InlineData("https://api.minimax.cn/v1", true)]
    [InlineData("https://API.MINIMAX.IO/v1", true)]
    [InlineData("https://api.example.com/v1", false)]
    [InlineData("http://127.0.0.1:18080/v1", false)]
    [InlineData("", false)]
    public void Detects_official_MiniMax_hosts(string url, bool expected)
    {
        Assert.Equal(expected, RemoteTranslationPresets.IsMiniMaxHost(url));
    }

    [Fact]
    public void Settings_round_trip_and_validate_endpoint_preset()
    {
        var settings = new AppSettings();
        Assert.Equal(RemoteTranslationPreset.Custom, settings.Translation.Endpoint.Preset);

        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
        settings.Translation.ConsentGiven = true;

        string json = SettingsJson.Serialize(settings);
        AppSettings restored = SettingsJson.Deserialize(json);

        Assert.Equal(RemoteTranslationPreset.MiniMax, restored.Translation.Endpoint.Preset);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, restored.Translation.Endpoint.BaseUrl);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultModel, restored.Translation.Endpoint.Model);

        restored.Translation.Endpoint.Preset = (RemoteTranslationPreset)999;
        SettingsCorrections corrections = SettingsValidator.Validate(restored);
        Assert.Equal(RemoteTranslationPreset.Custom, restored.Translation.Endpoint.Preset);
        Assert.Contains("translation.endpoint.preset", corrections);
    }

    [Fact]
    public void MiniMax_region_round_trips_and_clamps_invalid_enum_values_to_auto()
    {
        var settings = new AppSettings();
        Assert.Equal(MiniMaxRegion.Auto, settings.Translation.Endpoint.Region);
        Assert.Equal(MiniMaxRegion.Auto, settings.Translation.Endpoint.ResolvedRegion);

        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.Region = MiniMaxRegion.China;
        settings.Translation.Endpoint.ResolvedRegion = MiniMaxRegion.China;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxChinaBaseUrl;

        string json = SettingsJson.Serialize(settings);
        Assert.Contains("\"region\": \"China\"", json, StringComparison.Ordinal);
        Assert.Contains("\"resolvedRegion\": \"China\"", json, StringComparison.Ordinal);

        AppSettings restored = SettingsJson.Deserialize(json);
        Assert.Equal(MiniMaxRegion.China, restored.Translation.Endpoint.Region);
        Assert.Equal(MiniMaxRegion.China, restored.Translation.Endpoint.ResolvedRegion);

        // Tolerant deserialization + validator clamp unknown enum values to Auto.
        AppSettings badEnum = SettingsJson.Deserialize("""
            {
              "schemaVersion": 1,
              "translation": {
                "endpoint": {
                  "preset": "MiniMax",
                  "region": "Mars",
                  "resolvedRegion": 42,
                  "baseUrl": "https://api.minimaxi.com/v1"
                }
              }
            }
            """);
        Assert.False(Enum.IsDefined(badEnum.Translation.Endpoint.Region));
        Assert.False(Enum.IsDefined(badEnum.Translation.Endpoint.ResolvedRegion));

        SettingsCorrections corrections = SettingsValidator.Validate(badEnum);
        Assert.Equal(MiniMaxRegion.Auto, badEnum.Translation.Endpoint.Region);
        Assert.Equal(MiniMaxRegion.Auto, badEnum.Translation.Endpoint.ResolvedRegion);
        Assert.Contains("translation.endpoint.region", corrections);
        Assert.Contains("translation.endpoint.resolvedRegion", corrections);
    }

    [Theory]
    [InlineData("https://api.minimax.io/v1", MiniMaxRegion.International, "https://api.minimax.io/v1")]
    [InlineData("https://api.minimaxi.com/v1", MiniMaxRegion.China, "https://api.minimaxi.com/v1")]
    [InlineData("https://api.minimax.cn/v1", MiniMaxRegion.China, "https://api.minimax.cn/v1")]
    public void Legacy_settings_without_region_fields_preserve_saved_MiniMax_host(
        string savedBaseUrl,
        MiniMaxRegion expectedInitialRegion,
        string expectedResolvedUrl)
    {
        string legacyJson = $$"""
            {
              "schemaVersion": 1,
              "translation": {
                "provider": "OpenAiCompatible",
                "consentGiven": true,
                "endpoint": {
                  "preset": "MiniMax",
                  "baseUrl": "{{savedBaseUrl}}",
                  "model": "MiniMax-M3.1-Flash"
                }
              }
            }
            """;

        AppSettings restored = SettingsJson.Deserialize(legacyJson);
        SettingsCorrections corrections = SettingsValidator.Validate(restored);

        Assert.Empty(corrections);
        Assert.Equal(MiniMaxRegion.Auto, restored.Translation.Endpoint.Region);
        Assert.Equal(MiniMaxRegion.Auto, restored.Translation.Endpoint.ResolvedRegion);
        Assert.False(restored.Translation.Endpoint.DualRegionConsentGiven);
        Assert.Equal(
            expectedInitialRegion,
            RemoteTranslationPresets.GetInitialMiniMaxRegion(
                restored.Translation.Endpoint.Region,
                restored.Translation.Endpoint.ResolvedRegion,
                restored.Translation.Endpoint.BaseUrl));
        Assert.Equal(expectedResolvedUrl, RemoteTranslationPresets.ResolveMiniMaxBaseUrl(restored.Translation.Endpoint));
    }

    [Fact]
    public void Region_url_and_alternate_helpers_cover_all_regions()
    {
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, RemoteTranslationPresets.GetMiniMaxBaseUrl(MiniMaxRegion.Auto));
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, RemoteTranslationPresets.GetMiniMaxBaseUrl(MiniMaxRegion.International));
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, RemoteTranslationPresets.GetMiniMaxBaseUrl(MiniMaxRegion.China));

        Assert.Equal(MiniMaxRegion.China, RemoteTranslationPresets.GetAlternateMiniMaxRegion(MiniMaxRegion.International));
        Assert.Equal(MiniMaxRegion.China, RemoteTranslationPresets.GetAlternateMiniMaxRegion(MiniMaxRegion.Auto));
        Assert.Equal(MiniMaxRegion.International, RemoteTranslationPresets.GetAlternateMiniMaxRegion(MiniMaxRegion.China));

        Assert.Equal(MiniMaxRegion.International, RemoteTranslationPresets.TryGetMiniMaxRegion("https://api.minimax.io/v1"));
        Assert.Equal(MiniMaxRegion.China, RemoteTranslationPresets.TryGetMiniMaxRegion("https://api.minimaxi.com/v1"));
        Assert.Equal(MiniMaxRegion.China, RemoteTranslationPresets.TryGetMiniMaxRegion("https://api.minimax.cn/v1"));
        Assert.Null(RemoteTranslationPresets.TryGetMiniMaxRegion("http://127.0.0.1:8080/v1"));

        // Explicit region overrides cached resolved region and saved URL.
        Assert.Equal(
            MiniMaxRegion.China,
            RemoteTranslationPresets.GetInitialMiniMaxRegion(MiniMaxRegion.China, MiniMaxRegion.International, RemoteTranslationPresets.MiniMaxDefaultBaseUrl));
        Assert.Equal(
            MiniMaxRegion.International,
            RemoteTranslationPresets.GetInitialMiniMaxRegion(MiniMaxRegion.International, MiniMaxRegion.China, RemoteTranslationPresets.MiniMaxChinaBaseUrl));

        // Auto uses cached resolved region before falling back to saved URL or International default.
        Assert.Equal(
            MiniMaxRegion.China,
            RemoteTranslationPresets.GetInitialMiniMaxRegion(MiniMaxRegion.Auto, MiniMaxRegion.China, RemoteTranslationPresets.MiniMaxDefaultBaseUrl));
        Assert.Equal(
            MiniMaxRegion.International,
            RemoteTranslationPresets.GetInitialMiniMaxRegion(MiniMaxRegion.Auto, MiniMaxRegion.Auto, null));

        // Non-official / loopback URLs are preserved verbatim even under MiniMax preset.
        var loopbackEndpoint = new TranslationEndpoint
        {
            Preset = RemoteTranslationPreset.MiniMax,
            Region = MiniMaxRegion.China,
            BaseUrl = "http://127.0.0.1:18080/v1",
        };
        Assert.Equal("http://127.0.0.1:18080/v1", RemoteTranslationPresets.ResolveMiniMaxBaseUrl(loopbackEndpoint));
    }

    [Fact]
    public void MiniMax_model_fallback_chain_is_bounded_ordered_and_duplicate_free()
    {
        IReadOnlyList<string> fromM25 = RemoteTranslationPresets.GetMiniMaxModelFallbacks("MiniMax-M2.5-highspeed");
        Assert.Equal(["MiniMax-M2.7-highspeed", "MiniMax-M3.1-Flash", "MiniMax-M3", "MiniMax-M4"], fromM25);

        IReadOnlyList<string> fromM27 = RemoteTranslationPresets.GetMiniMaxModelFallbacks("MiniMax-M2.7-highspeed");
        Assert.Equal("MiniMax-M3.1-Flash", fromM27[0]);
        Assert.DoesNotContain("MiniMax-M2.7-highspeed", fromM27, StringComparer.OrdinalIgnoreCase);

        IReadOnlyList<string> fromDefault = RemoteTranslationPresets.GetMiniMaxModelFallbacks("minimax-m3.1-flash");
        Assert.DoesNotContain("MiniMax-M3.1-Flash", fromDefault, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("MiniMax-M3", fromDefault, StringComparer.Ordinal);
        Assert.Contains("MiniMax-M2.7-highspeed", fromDefault, StringComparer.Ordinal);
        Assert.Equal(fromDefault.Count, fromDefault.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        IReadOnlyList<string> fromCustom = RemoteTranslationPresets.GetMiniMaxModelFallbacks("MiniMax-Retired-v1");
        Assert.Equal("MiniMax-M3.1-Flash", fromCustom[0]);
        Assert.DoesNotContain("MiniMax-Retired-v1", fromCustom, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(fromCustom.Count, fromCustom.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }
}
