using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class SettingsValidatorTests
{
    [Fact]
    public void Valid_settings_need_no_corrections()
    {
        Assert.Empty(SettingsValidator.Validate(new AppSettings()));
        Assert.Empty(SettingsValidator.Validate(SettingsSamples.FullyPopulated()));
    }

    [Theory]
    [InlineData(4, 16)]
    [InlineData(15.9, 16)]
    [InlineData(16, 16)]
    [InlineData(64, 64)]
    [InlineData(200, 64)]
    [InlineData(double.NaN, 28)]
    [InlineData(double.PositiveInfinity, 28)]
    public void Font_size_is_clamped(double value, double expected)
    {
        var settings = new AppSettings();
        settings.Captions.FontSize = value;

        IReadOnlyList<string> corrections = SettingsValidator.Validate(settings);

        string[] expectedCorrections = value == expected ? [] : ["captions.fontSize"];
        Assert.Equal(expected, settings.Captions.FontSize);
        Assert.Equal(expectedCorrections, corrections);
    }

    [Theory]
    [InlineData(2, 0.80)]
    [InlineData(1.0, 0.80)]
    [InlineData(0.85, 0.80)]
    [InlineData(-0.5, 0)]
    [InlineData(double.NaN, 0.72)]
    public void Plate_opacity_is_clamped(double value, double expected)
    {
        var settings = new AppSettings();
        settings.Captions.PlateOpacity = value;

        Assert.Equal(["captions.plateOpacity"], SettingsValidator.Validate(settings));
        Assert.Equal(expected, settings.Captions.PlateOpacity);
    }

    [Theory]
    [InlineData(-5, 0, true)]
    [InlineData(0, 0, false)]
    [InlineData(1, 2, true)]
    [InlineData(2, 2, false)]
    [InlineData(6, 6, false)]
    [InlineData(30, 30, false)]
    [InlineData(45, 30, true)]
    public void Auto_hide_silence_seconds_is_clamped_with_zero_as_off(int value, int expected, bool corrected)
    {
        var settings = new AppSettings();
        settings.Captions.AutoHideSilenceSeconds = value;

        IReadOnlyList<string> corrections = SettingsValidator.Validate(settings);

        Assert.Equal(expected, settings.Captions.AutoHideSilenceSeconds);
        if (corrected)
        {
            Assert.Contains("captions.autoHideSilenceSeconds", corrections);
        }
        else
        {
            Assert.DoesNotContain("captions.autoHideSilenceSeconds", corrections);
        }
    }

    [Fact]
    public void Integer_ranges_are_clamped()
    {
        var low = new AppSettings();
        low.Captions.MaxLines = 0;
        low.Asr.VadEndMs = 100;
        low.History.RetentionDays = 0;
        var high = new AppSettings();
        high.Captions.MaxLines = 5;
        high.Asr.VadEndMs = 2_000;
        high.History.RetentionDays = 10_000;

        SettingsValidator.Validate(low);
        SettingsValidator.Validate(high);

        Assert.Equal((1, 300, 1), (low.Captions.MaxLines, low.Asr.VadEndMs, low.History.RetentionDays));
        Assert.Equal((2, 800, 365), (high.Captions.MaxLines, high.Asr.VadEndMs, high.History.RetentionDays));
    }

    [Fact]
    public void Undefined_enum_values_reset_to_their_defaults()
    {
        AppSettings settings = SettingsJson.Deserialize("""
            {
              "ui": { "theme": "Neon", "reducedMotion": 7 },
              "captions": { "mode": "Karaoke", "visualStyle": "NeonGlow", "backgroundMode": "SolidNeon" },
              "overlay": { "preset": "Floating" },
              "audio": { "source": "File" },
              "translation": { "provider": "Remote" },
              "compute": { "mode": "Npu", "gpuProbe": { "result": "Maybe" } }
            }
            """);

        IReadOnlyList<string> corrections = SettingsValidator.Validate(settings);

        Assert.Equal(ThemePreference.Dark, settings.Ui.Theme);
        Assert.Equal(ReducedMotionPreference.System, settings.Ui.ReducedMotion);
        Assert.Equal(CaptionMode.Dual, settings.Captions.Mode);
        // Unrecognized visualStyle falls back to Custom (manual plate fields stay effective), not the Minimal default.
        Assert.Equal(CaptionVisualStyle.Custom, settings.Captions.VisualStyle);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, settings.Captions.BackgroundMode);
        Assert.Equal(OverlayPreset.BottomCenter, settings.Overlay.Preset);
        Assert.Equal(AudioSourceKind.System, settings.Audio.Source);
        Assert.Equal(TranslationProvider.Local, settings.Translation.Provider);
        Assert.Equal(ComputeMode.Auto, settings.Compute.Mode);
        Assert.Equal(GpuProbeResult.Unknown, settings.Compute.GpuProbe.Result);
        Assert.Equal(10, corrections.Count);
    }

    [Fact]
    public void Legacy_segoe_ui_variable_font_migrates_to_be_vietnam_pro()
    {
        AppSettings settings = SettingsJson.Deserialize("""
            { "captions": { "fontFamily": "  Segoe UI Variable  " } }
            """);

        IReadOnlyList<string> corrections = SettingsValidator.Validate(settings);

        Assert.Equal(CaptionSettings.BundledFontFamily, settings.Captions.FontFamily);
        Assert.Contains("captions.fontFamily", corrections);
    }

    [Theory]
    [InlineData("Inter")]
    [InlineData("Nunito Sans")]
    [InlineData("Segoe UI")]
    [InlineData("Segoe UI Variable Text")]
    public void Explicit_caption_fonts_are_not_rewritten(string fontFamily)
    {
        AppSettings settings = SettingsJson.Deserialize($$"""{ "captions": { "fontFamily": "{{fontFamily}}" } }""");

        SettingsValidator.Validate(settings);

        Assert.Equal(fontFamily, settings.Captions.FontFamily);
    }

    [Fact]
    public void Null_sections_and_values_are_replaced_with_defaults()
    {
        AppSettings settings = SettingsJson.Deserialize("""
            {
              "ui": null,
              "captions": { "fontFamily": null },
              "overlay": { "placements": null },
              "translation": { "endpoint": null, "glossary": null, "modelId": "  " },
              "compute": { "gpuProbe": null },
              "hotkeys": { "cycleMode": null },
              "history": null,
              "privacy": null,
              "licenceAcceptances": null
            }
            """);

        SettingsValidator.Validate(settings);

        Assert.Equal("vi", settings.Ui.Language);
        Assert.Equal(CaptionSettings.DefaultFontFamily, settings.Captions.FontFamily);
        Assert.Empty(settings.Overlay.Placements);
        Assert.Equal("", settings.Translation.Endpoint.BaseUrl);
        Assert.Empty(settings.Translation.Glossary);
        Assert.Equal("opus-mt-ct2-int8", settings.Translation.ModelId);
        Assert.Equal(GpuProbeResult.Unknown, settings.Compute.GpuProbe.Result);
        Assert.Equal("Ctrl+Alt+M", settings.Hotkeys.CycleMode);
        Assert.True(settings.History.Enabled);
        Assert.False(settings.Privacy.LogTranscripts);
        Assert.Empty(settings.LicenceAcceptances);
    }

    [Fact]
    public void An_empty_hotkey_stays_unbound()
    {
        var settings = new AppSettings();
        settings.Hotkeys.PauseResume = "";

        Assert.Empty(SettingsValidator.Validate(settings));
        Assert.Equal("", settings.Hotkeys.PauseResume);
    }

    [Theory]
    [InlineData("EN", "ja", "en", "ja")]
    [InlineData(" Auto ", "vi", "auto", "vi")]
    [InlineData("", "", "auto", "vi")]
    [InlineData("en", "auto", "en", "vi")]
    [InlineData("not a language", "x", "auto", "vi")]
    [InlineData("zh-Hans", "ko", "zh-hans", "ko")]
    public void Language_codes_are_normalised(string source, string target, string expectedSource, string expectedTarget)
    {
        var settings = new AppSettings();
        settings.Languages.Source = source;
        settings.Languages.Target = target;

        SettingsValidator.Validate(settings);

        Assert.Equal(expectedSource, settings.Languages.Source);
        Assert.Equal(expectedTarget, settings.Languages.Target);
    }

    [Theory]
    [InlineData("en", "en")]
    [InlineData("VI", "vi")]
    [InlineData("fr", "vi")]
    [InlineData("", "vi")]
    public void Ui_language_is_vi_or_en(string value, string expected)
    {
        var settings = new AppSettings();
        settings.Ui.Language = value;

        SettingsValidator.Validate(settings);

        Assert.Equal(expected, settings.Ui.Language);
    }

    [Fact]
    public void Placements_are_clamped_and_unusable_entries_dropped()
    {
        var settings = new AppSettings();
        settings.Overlay.Placements["DISPLAY1"] = new OverlayPlacement { X = -1, Y = 3 };
        settings.Overlay.Placements["DISPLAY2"] = null!;
        settings.Overlay.Placements[" "] = new OverlayPlacement();
        settings.Overlay.Placements["DISPLAY3"] = new OverlayPlacement { X = double.NaN, Y = 0.3 };
        settings.Overlay.MonitorId = "  ";

        SettingsValidator.Validate(settings);

        Assert.Equal(["DISPLAY1", "DISPLAY3"], settings.Overlay.Placements.Keys.Order());
        Assert.Equal((0.0, 1.0), (settings.Overlay.Placements["DISPLAY1"].X, settings.Overlay.Placements["DISPLAY1"].Y));
        Assert.Equal((0.5, 0.3), (settings.Overlay.Placements["DISPLAY3"].X, settings.Overlay.Placements["DISPLAY3"].Y));
        Assert.Null(settings.Overlay.MonitorId);
    }

    [Fact]
    public void Glossary_and_licence_lists_drop_unusable_entries()
    {
        var settings = new AppSettings();
        settings.Translation.Glossary.AddRange(
        [
            new GlossaryEntry { Source = "  Fictional Studio ", Target = " Xưởng Hư Cấu " },
            new GlossaryEntry { Source = " ", Target = "x" },
            null!,
            new GlossaryEntry { Source = "Term", Target = null! },
        ]);
        settings.LicenceAcceptances.AddRange(
        [
            new LicenceAcceptance { ModelId = "whisper-base", Licence = "MIT" },
            new LicenceAcceptance { ModelId = "" },
            null!,
        ]);

        SettingsValidator.Validate(settings);

        Assert.Collection(
            settings.Translation.Glossary,
            entry => Assert.Equal(("Fictional Studio", "Xưởng Hư Cấu"), (entry.Source, entry.Target)),
            entry => Assert.Equal(("Term", ""), (entry.Source, entry.Target)));
        Assert.Equal("whisper-base", Assert.Single(settings.LicenceAcceptances).ModelId);
    }

    [Fact]
    public void Audio_ids_are_tidied()
    {
        var settings = new AppSettings();
        settings.Audio.ProcessId = -4;
        settings.Audio.DeviceId = " ";
        settings.Audio.ProcessName = "";

        SettingsValidator.Validate(settings);

        Assert.Null(settings.Audio.ProcessId);
        Assert.Null(settings.Audio.DeviceId);
        Assert.Null(settings.Audio.ProcessName);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(1, 1, false)]
    [InlineData(2, 2, false)]
    [InlineData(3, 3, false)]
    [InlineData(4, 4, false)]
    [InlineData(-1, 0, true)]
    [InlineData(5, 0, true)]
    [InlineData(99, 0, true)]
    public void Asr_threads_defaults_to_zero_and_clamps_invalid_values_to_auto(int input, int expected, bool corrected)
    {
        Assert.Equal(0, new AppSettings().Asr.Threads);

        AppSettings settings = SettingsJson.Deserialize($$"""{ "asr": { "threads": {{input}} } }""");
        IReadOnlyList<string> corrections = SettingsValidator.Validate(settings);

        Assert.Equal(expected, settings.Asr.Threads);
        if (corrected)
        {
            Assert.Contains("asr.threads", corrections);
        }
        else
        {
            Assert.DoesNotContain("asr.threads", corrections);
        }

        AppSettings roundTrip = SettingsJson.Deserialize(SettingsJson.Serialize(settings));
        Assert.Equal(expected, roundTrip.Asr.Threads);
    }
}
