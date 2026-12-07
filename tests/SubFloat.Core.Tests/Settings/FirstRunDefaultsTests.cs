using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

/// <summary>Acceptance 9: a first run starts on the realtime path, and an auto-detect nobody chose moves to it once.</summary>
public sealed class FirstRunDefaultsTests
{
    [Fact]
    public void First_run_defaults_are_english_on_the_streaming_model()
    {
        Assert.Equal("en", FirstRunDefaults.SourceLanguage);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, FirstRunDefaults.SpeechModelId);
        Assert.Equal("en", FirstRunDefaults.SetupSource(new AppSettings().Languages));
    }

    [Theory]
    [InlineData("auto", false, "vi", "en")]
    [InlineData("auto", true, "vi", "auto")]
    [InlineData("ja", false, "vi", "ja")]
    [InlineData(" en ", false, "vi", "en")]
    [InlineData("auto", false, "en", "auto")]
    [InlineData("", false, "vi", "en")]
    public void Setup_preselects_english_unless_a_source_was_chosen(string source, bool chosen, string target, string expected)
    {
        var languages = new LanguageSettings { Source = source, SourceExplicit = chosen, Target = target };
        Assert.Equal(expected, FirstRunDefaults.SetupSource(languages));
    }

    [Fact]
    public void Streaming_installed_moves_an_unchosen_auto_detect_to_english_once()
    {
        var settings = new AppSettings();
        settings.Asr.ModelId = AsrModelAdvisor.Base;

        Assert.True(FirstRunDefaults.PreferStreaming(settings, streamingInstalled: true));
        Assert.Equal("en", settings.Languages.Source);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, settings.Asr.ModelId);

        // Once: the source is no longer auto-detect.
        Assert.False(FirstRunDefaults.PreferStreaming(settings, streamingInstalled: true));
    }

    [Fact]
    public void A_chosen_auto_detect_or_a_missing_streaming_model_is_never_migrated()
    {
        var chosen = new AppSettings();
        chosen.Languages.SourceExplicit = true;
        Assert.False(FirstRunDefaults.PreferStreaming(chosen, streamingInstalled: true));
        Assert.Equal(LanguageSettings.AutoDetect, chosen.Languages.Source);

        var missing = new AppSettings();
        Assert.False(FirstRunDefaults.PreferStreaming(missing, streamingInstalled: false));
        Assert.Equal(LanguageSettings.AutoDetect, missing.Languages.Source);

        var english = new AppSettings();
        english.Languages.Target = "en";
        Assert.False(FirstRunDefaults.PreferStreaming(english, streamingInstalled: true));
    }

    [Fact]
    public void The_explicit_flag_round_trips_through_settings_json()
    {
        var settings = new AppSettings();
        settings.Languages.SourceExplicit = true;

        AppSettings copy = SettingsJson.Deserialize(SettingsJson.Serialize(settings));

        Assert.True(copy.Languages.SourceExplicit);
        Assert.False(SettingsJson.Deserialize(SettingsJson.Serialize(new AppSettings())).Languages.SourceExplicit);
    }
}
