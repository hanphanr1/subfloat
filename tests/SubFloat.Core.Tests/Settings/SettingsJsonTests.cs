using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class SettingsJsonTests
{
    [Fact]
    public void Round_trips_every_section()
    {
        var settings = SettingsSamples.FullyPopulated();

        string json = SettingsJson.Serialize(settings);
        AppSettings copy = SettingsJson.Deserialize(json);

        Assert.Equal(json, SettingsJson.Serialize(copy));
        Assert.Equal(ThemePreference.Light, copy.Ui.Theme);
        Assert.Equal(CaptionMode.Source, copy.Captions.Mode);
        Assert.Equal(CaptionVisualStyle.Cinematic, copy.Captions.VisualStyle);
        Assert.Equal(0.55, copy.Captions.PlateOpacity);
        Assert.Equal(0.25, copy.Overlay.Placements["DISPLAY2"].Y);
        Assert.Equal(4242, copy.Audio.ProcessId);
        Assert.Equal("http://127.0.0.1:18080/v1", copy.Translation.Endpoint.BaseUrl);
        Assert.Equal("Fictional Studio", Assert.Single(copy.Translation.Glossary).Source);
        Assert.Equal(GpuProbeResult.Passed, copy.Compute.GpuProbe.Result);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 8, 30, 0, TimeSpan.Zero), copy.Compute.GpuProbe.ProbedAt);
        Assert.Equal("whisper-small", Assert.Single(copy.LicenceAcceptances).ModelId);
    }

    [Fact]
    public void Uses_camel_case_names_and_enum_names()
    {
        JsonObject root = JsonNode.Parse(SettingsJson.Serialize(new AppSettings()))!.AsObject();

        Assert.Equal(1, (int)root["schemaVersion"]!);
        Assert.Equal("Dark", (string)root["ui"]!["theme"]!);
        Assert.Equal("Dual", (string)root["captions"]!["mode"]!);
        Assert.Equal("Minimal", (string)root["captions"]!["visualStyle"]!);
        Assert.Equal(CaptionSettings.BundledFontFamily, (string)root["captions"]!["fontFamily"]!);
        Assert.Equal("BottomCenter", (string)root["overlay"]!["preset"]!);
        Assert.Equal("Ctrl+Alt+C", (string)root["hotkeys"]!["showHideCaptions"]!);
        Assert.NotNull(root["licenceAcceptances"]);
        Assert.DoesNotContain("\r", SettingsJson.Serialize(new AppSettings()), StringComparison.Ordinal);
    }

    [Fact]
    public void Text_stays_readable_for_hand_editing()
    {
        string json = SettingsJson.Serialize(SettingsSamples.FullyPopulated());

        Assert.Contains("\"Ctrl+Shift+C\"", json, StringComparison.Ordinal);
        Assert.Contains("\"Xưởng Hư Cấu\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Number_formatting_is_culture_invariant()
    {
        CultureInfo original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("vi-VN");
            string json = SettingsJson.Serialize(new AppSettings());
            Assert.Contains("0.72", json, StringComparison.Ordinal);
            Assert.DoesNotContain("0,72", json, StringComparison.Ordinal);

            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(0.72, SettingsJson.Deserialize(json).Captions.PlateOpacity);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void Only_schema_members_are_written_and_unknown_fields_are_dropped_at_every_level()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "futureRoot": { "nested": [1, 2, 3] },
              "captions": { "fontSize": 30, "futureCaption": "dropped" },
              "overlay": { "placements": { "DISPLAY1": { "x": 0.5, "y": 0.9, "futurePlacement": 1 } } },
              "translation": {
                "endpoint": { "baseUrl": "", "futureEndpoint": true },
                "glossary": [ { "source": "a", "target": "b", "futureEntry": 2 } ]
              },
              "licenceAcceptances": [ { "modelId": "m", "futureLicence": 3 } ]
            }
            """;

        AppSettings settings = SettingsJson.Deserialize(json);
        settings.Captions.FontSize = 32;
        string written = SettingsJson.Serialize(settings);

        Assert.Equal(SettingsJson.Serialize(new AppSettings()), SettingsJson.Serialize(SettingsJson.Deserialize("""{ "future": 1 }""")));
        Assert.DoesNotContain("future", written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dropped", written, StringComparison.Ordinal);
        JsonObject root = JsonNode.Parse(written)!.AsObject();
        Assert.Equal(32, (double)root["captions"]!["fontSize"]!);
        Assert.Equal(0.9, (double)root["overlay"]!["placements"]!["DISPLAY1"]!["y"]!);
        Assert.Equal("b", (string)root["translation"]!["glossary"]![0]!["target"]!);
    }

    [Fact]
    public void The_schema_version_written_is_always_this_builds()
    {
        AppSettings settings = SettingsJson.Deserialize("""{ "schemaVersion": 9, "captions": { "fontSize": 30 } }""");

        Assert.Equal(9, settings.SchemaVersion);
        Assert.Equal(AppSettings.CurrentSchemaVersion, (int)JsonNode.Parse(SettingsJson.Serialize(settings))!["schemaVersion"]!);
    }

    [Fact]
    public void A_dictionary_key_or_display_name_that_resembles_a_secret_name_round_trips_untouched()
    {
        var settings = new AppSettings();
        settings.Overlay.Placements["Secretary desk"] = new OverlayPlacement { X = 0.25, Y = 0.75 };
        settings.Overlay.Placements["token-monitor"] = new OverlayPlacement { X = 0.5, Y = 0.5 };
        settings.Overlay.MonitorId = "Secretary desk";
        settings.Audio.ProcessName = "password-manager-player";
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "api key", Target = "khoá API" });

        AppSettings copy = SettingsJson.Deserialize(SettingsJson.Serialize(settings));

        Assert.Empty(SettingsValidator.Validate(copy));
        Assert.Equal((0.25, 0.75), (copy.Overlay.Placements["Secretary desk"].X, copy.Overlay.Placements["Secretary desk"].Y));
        Assert.True(copy.Overlay.Placements.ContainsKey("token-monitor"));
        Assert.Equal("Secretary desk", copy.Overlay.MonitorId);
        Assert.Equal("password-manager-player", copy.Audio.ProcessName);
        Assert.Equal("api key", Assert.Single(copy.Translation.Glossary).Source);
    }

    [Fact]
    public void Missing_sections_and_fields_take_defaults()
    {
        AppSettings settings = SettingsJson.Deserialize("""{ "schemaVersion": 1, "captions": { "fontSize": 40 } }""");

        Assert.Equal(40, settings.Captions.FontSize);
        Assert.Equal(CaptionVisualStyle.Minimal, settings.Captions.VisualStyle);
        Assert.Equal(CaptionSettings.BundledFontFamily, settings.Captions.FontFamily);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, settings.Captions.BackgroundMode);
        Assert.Equal(0.72, settings.Captions.PlateOpacity);
        Assert.True(settings.Captions.SubtleDropShadow);
        Assert.False(settings.Captions.ReducedMotion);
        Assert.Equal(6, settings.Captions.AutoHideSilenceSeconds);
        Assert.Equal("vi", settings.Languages.Target);
        Assert.Equal("Ctrl+Alt+P", settings.Hotkeys.PauseResume);
    }

    [Fact]
    public void Explicit_visual_style_and_font_values_round_trip_and_omitted_fields_use_variant_a()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "captions": { "visualStyle": "FrostedGlassPro", "fontFamily": "Inter" }
            }
            """;

        AppSettings frosted = SettingsJson.Deserialize(json);
        Assert.Equal(CaptionVisualStyle.FrostedGlassPro, frosted.Captions.VisualStyle);
        Assert.Equal("Inter", frosted.Captions.FontFamily);

        AppSettings cinematic = SettingsJson.Deserialize("""{ "captions": { "visualStyle": "Cinematic", "fontFamily": "Nunito Sans" } }""");
        Assert.Equal(CaptionVisualStyle.Cinematic, cinematic.Captions.VisualStyle);
        Assert.Equal("Nunito Sans", cinematic.Captions.FontFamily);

        AppSettings legacyFont = SettingsJson.Deserialize("""{ "captions": { "visualStyle": "Custom", "fontFamily": "Segoe UI Variable" } }""");
        Assert.Equal(CaptionVisualStyle.Custom, legacyFont.Captions.VisualStyle);
        SettingsValidator.Validate(legacyFont);
        Assert.Equal(CaptionSettings.BundledFontFamily, legacyFont.Captions.FontFamily);

        AppSettings segoe = SettingsJson.Deserialize("""{ "captions": { "fontFamily": "Segoe UI" } }""");
        SettingsValidator.Validate(segoe);
        Assert.Equal("Segoe UI", segoe.Captions.FontFamily);

        SettingsValidator.Validate(frosted);
        SettingsValidator.Validate(cinematic);
        Assert.Equal("Inter", frosted.Captions.FontFamily);
        Assert.Equal("Nunito Sans", cinematic.Captions.FontFamily);

        AppSettings omitted = SettingsJson.Deserialize("""{ "schemaVersion": 1 }""");
        Assert.Equal(CaptionVisualStyle.Minimal, omitted.Captions.VisualStyle);
        Assert.Equal("Be Vietnam Pro", omitted.Captions.FontFamily);
        Assert.True(omitted.Captions.EffectiveOutline);
        Assert.True(omitted.Captions.EffectiveDropShadow);
    }

    [Fact]
    public void Legacy_settings_without_background_mode_infer_none_when_plate_opacity_is_zero()
    {
        AppSettings zeroPlate = SettingsJson.Deserialize("""{ "schemaVersion": 1, "captions": { "plateOpacity": 0 } }""");
        AppSettings positivePlate = SettingsJson.Deserialize("""{ "schemaVersion": 1, "captions": { "plateOpacity": 0.45 } }""");
        AppSettings explicitDarkZero = SettingsJson.Deserialize(
            """{ "schemaVersion": 1, "captions": { "backgroundMode": "TranslucentDark", "plateOpacity": 0 } }""");

        Assert.Equal(OverlayBackgroundMode.None, zeroPlate.Captions.BackgroundMode);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, positivePlate.Captions.BackgroundMode);
        Assert.Equal(OverlayBackgroundMode.TranslucentDark, explicitDarkZero.Captions.BackgroundMode);
    }

    [Fact]
    public void Reading_is_case_insensitive_and_tolerates_comments_and_trailing_commas()
    {
        const string json = """
            {
              // hand-edited
              "SchemaVersion": 1,
              "Captions": { "Mode": "translation", "FontSize": 30, },
            }
            """;

        AppSettings settings = SettingsJson.Deserialize(json);

        Assert.Equal(CaptionMode.Translation, settings.Captions.Mode);
        Assert.Equal(30, settings.Captions.FontSize);
    }

    [Fact]
    public void Unknown_enum_values_read_as_undefined_instead_of_failing()
    {
        AppSettings settings = SettingsJson.Deserialize("""{ "ui": { "theme": "Neon" }, "captions": { "mode": 9 } }""");

        Assert.False(Enum.IsDefined(settings.Ui.Theme));
        Assert.False(Enum.IsDefined(settings.Captions.Mode));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{ "captions": { "fontSize": "big" } }""")]
    public void Malformed_documents_throw_a_typed_error(string json)
    {
        Assert.Throws<SettingsFormatException>(() => SettingsJson.Deserialize(json));
    }
}
