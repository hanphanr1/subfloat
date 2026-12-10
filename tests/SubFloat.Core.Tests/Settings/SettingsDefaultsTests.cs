using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class SettingsDefaultsTests
{
    [Fact]
    public void Defaults_match_the_spec()
    {
        var settings = new AppSettings();

        Assert.Equal(1, AppSettings.CurrentSchemaVersion);
        Assert.Equal(AppSettings.CurrentSchemaVersion, settings.SchemaVersion);

        Assert.Equal("vi", settings.Ui.Language);
        Assert.Equal(ThemePreference.Dark, settings.Ui.Theme);
        Assert.Equal(ReducedMotionPreference.System, settings.Ui.ReducedMotion);

        Assert.Equal(CaptionMode.Dual, settings.Captions.Mode);
        Assert.Equal(CaptionVisualStyle.Minimal, settings.Captions.VisualStyle);
        Assert.Equal(CaptionSettings.DefaultFontFamily, settings.Captions.FontFamily);
        Assert.Equal(CaptionSettings.BundledFontFamily, settings.Captions.FontFamily);
        Assert.Equal("Be Vietnam Pro", settings.Captions.FontFamily);
        Assert.Equal("Be Vietnam Pro", CaptionSettings.BundledFontFamily);
        Assert.Equal("Inter", CaptionSettings.BundledInterFontFamily);
        Assert.Equal("Nunito Sans", CaptionSettings.BundledNunitoSansFontFamily);
        Assert.Equal(28, settings.Captions.FontSize);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, settings.Captions.BackgroundMode);
        Assert.Equal(0.72, settings.Captions.PlateOpacity);
        Assert.True(settings.Captions.Outline);
        Assert.True(settings.Captions.SubtleDropShadow);
        Assert.False(settings.Captions.ReducedMotion);
        Assert.Equal(6, settings.Captions.AutoHideSilenceSeconds);
        Assert.Equal(2, settings.Captions.MaxLines);

        Assert.True(settings.Overlay.Locked);
        Assert.Equal(OverlayPreset.BottomCenter, settings.Overlay.Preset);
        Assert.Null(settings.Overlay.MonitorId);
        Assert.Empty(settings.Overlay.Placements);

        Assert.Equal(AudioSourceKind.System, settings.Audio.Source);
        Assert.Null(settings.Audio.DeviceId);
        Assert.Null(settings.Audio.ProcessId);
        Assert.Null(settings.Audio.ProcessName);
        Assert.True(settings.Audio.IncludeChildren);

        Assert.Equal("auto", settings.Languages.Source);
        Assert.Equal("vi", settings.Languages.Target);

        Assert.Equal("whisper-small-q5_1", settings.Asr.ModelId);
        Assert.Equal(500, settings.Asr.VadEndMs);

        Assert.Equal(TranslationProvider.Local, settings.Translation.Provider);
        Assert.Equal("opus-mt-ct2-int8", settings.Translation.ModelId);
        Assert.Equal("", settings.Translation.Endpoint.BaseUrl);
        Assert.Equal("", settings.Translation.Endpoint.Model);
        Assert.False(settings.Translation.ConsentGiven);
        Assert.Empty(settings.Translation.Glossary);

        Assert.Equal(ComputeMode.Auto, settings.Compute.Mode);
        Assert.Equal(GpuProbeResult.Unknown, settings.Compute.GpuProbe.Result);
        Assert.Null(settings.Compute.GpuProbe.RuntimeFingerprint);
        Assert.Null(settings.Compute.GpuProbe.ProbedAt);

        Assert.Equal("Ctrl+Alt+C", settings.Hotkeys.ShowHideCaptions);
        Assert.Equal("Ctrl+Alt+L", settings.Hotkeys.ToggleLock);
        Assert.Equal("Ctrl+Alt+M", settings.Hotkeys.CycleMode);
        Assert.Equal("Ctrl+Alt+P", settings.Hotkeys.PauseResume);

        Assert.True(settings.History.Enabled);
        Assert.Equal(30, settings.History.RetentionDays);

        Assert.False(settings.Privacy.LogTranscripts);

        Assert.Empty(settings.LicenceAcceptances);
    }

    [Fact]
    public void Caption_mode_cycle_order_is_source_translation_dual()
    {
        Assert.Equal([CaptionMode.Source, CaptionMode.Translation, CaptionMode.Dual], Enum.GetValues<CaptionMode>());
    }

    [Theory]
    [InlineData(0.72, false, false)]
    [InlineData(0.72, true, true)]
    [InlineData(0.70, false, false)]
    [InlineData(0.69, false, true)]
    [InlineData(0.0, false, true)]
    public void Outline_is_forced_on_below_70_percent_plate_opacity(double opacity, bool outline, bool expected)
    {
        var captions = new CaptionSettings
        {
            VisualStyle = CaptionVisualStyle.Custom,
            PlateOpacity = opacity,
            Outline = outline,
        };

        Assert.Equal(expected, captions.EffectiveOutline);
    }

    [Fact]
    public void Background_mode_none_forces_outline_and_subtle_drop_shadow_on()
    {
        var captions = new CaptionSettings
        {
            VisualStyle = CaptionVisualStyle.Custom,
            BackgroundMode = OverlayBackgroundMode.None,
            PlateOpacity = 0.80,
            Outline = false,
            SubtleDropShadow = false,
        };

        Assert.True(captions.EffectiveOutline);
        Assert.True(captions.EffectiveDropShadow);
    }

    [Fact]
    public void Background_mode_cycle_order_is_none_frosted_translucent_dark()
    {
        Assert.Equal(
            [OverlayBackgroundMode.None, OverlayBackgroundMode.FrostedGlass, OverlayBackgroundMode.TranslucentDark],
            Enum.GetValues<OverlayBackgroundMode>());
    }

    [Fact]
    public void Visual_style_minimal_forces_outline_and_subtle_drop_shadow_on()
    {
        var captions = new CaptionSettings
        {
            VisualStyle = CaptionVisualStyle.Minimal,
            BackgroundMode = OverlayBackgroundMode.TranslucentDark,
            PlateOpacity = 0.80,
            Outline = false,
            SubtleDropShadow = false,
        };

        Assert.True(captions.EffectiveOutline);
        Assert.True(captions.EffectiveDropShadow);
    }

    [Fact]
    public void Fresh_caption_defaults_are_variant_a_with_be_vietnam_pro_and_no_plate_requirements()
    {
        var captions = new CaptionSettings();

        Assert.Equal(CaptionVisualStyle.Minimal, captions.VisualStyle);
        Assert.Equal("Be Vietnam Pro", captions.FontFamily);
        Assert.Equal(CaptionSettings.BundledFontFamily, CaptionSettings.DefaultFontFamily);
        Assert.True(captions.EffectiveOutline);
        Assert.True(captions.EffectiveDropShadow);
        Assert.NotEqual(CaptionSettings.BundledInterFontFamily, captions.FontFamily);
        Assert.NotEqual(CaptionSettings.BundledNunitoSansFontFamily, captions.FontFamily);
    }

    [Fact]
    public void Visual_style_enum_contains_custom_minimal_frosted_pro_and_cinematic()
    {
        Assert.Equal(
            [CaptionVisualStyle.Custom, CaptionVisualStyle.Minimal, CaptionVisualStyle.FrostedGlassPro, CaptionVisualStyle.Cinematic],
            Enum.GetValues<CaptionVisualStyle>());
    }

    [Fact]
    public void New_instances_do_not_share_mutable_state()
    {
        var first = new AppSettings();
        var second = new AppSettings();

        first.Translation.Glossary.Add(new GlossaryEntry { Source = "a", Target = "b" });
        first.Overlay.Placements["DISPLAY1"] = new OverlayPlacement { X = 0.5, Y = 0.5 };
        first.Captions.FontSize = 40;

        Assert.Empty(second.Translation.Glossary);
        Assert.Empty(second.Overlay.Placements);
        Assert.Equal(28, second.Captions.FontSize);
    }
}
