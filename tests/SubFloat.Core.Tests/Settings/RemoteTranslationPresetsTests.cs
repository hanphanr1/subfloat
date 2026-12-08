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
}
