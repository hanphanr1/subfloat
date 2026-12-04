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
        Assert.Equal("Be Vietnam Pro", settings.Captions.FontFamily);
        Assert.Equal(28, settings.Captions.FontSize);
        Assert.Equal(0.72, settings.Captions.PlateOpacity);
        Assert.True(settings.Captions.Outline);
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

        Assert.Equal("whisper-base", settings.Asr.ModelId);
        Assert.Equal(500, settings.Asr.VadEndMs);

        Assert.Equal(TranslationProvider.Local, settings.Translation.Provider);
        Assert.Equal("qwen2.5-1.5b-instruct-q4km", settings.Translation.ModelId);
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
        var captions = new CaptionSettings { PlateOpacity = opacity, Outline = outline };

        Assert.Equal(expected, captions.EffectiveOutline);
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
