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
    public void Unknown_fields_are_preserved_at_every_level()
    {
        const string json = """
            {
              "schemaVersion": 1,
              "futureRoot": { "nested": [1, 2, 3] },
              "captions": { "fontSize": 30, "futureCaption": "kept" },
              "translation": { "endpoint": { "baseUrl": "", "futureEndpoint": true } }
            }
            """;

        AppSettings settings = SettingsJson.Deserialize(json);
        settings.Captions.FontSize = 32;
        JsonObject root = JsonNode.Parse(SettingsJson.Serialize(settings))!.AsObject();

        Assert.Equal(3, (int)root["futureRoot"]!["nested"]![2]!);
        Assert.Equal("kept", (string)root["captions"]!["futureCaption"]!);
        Assert.Equal(32, (double)root["captions"]!["fontSize"]!);
        Assert.True((bool)root["translation"]!["endpoint"]!["futureEndpoint"]!);
    }

    [Fact]
    public void Missing_sections_and_fields_take_defaults()
    {
        AppSettings settings = SettingsJson.Deserialize("""{ "schemaVersion": 1, "captions": { "fontSize": 40 } }""");

        Assert.Equal(40, settings.Captions.FontSize);
        Assert.Equal(0.72, settings.Captions.PlateOpacity);
        Assert.Equal("vi", settings.Languages.Target);
        Assert.Equal("Ctrl+Alt+P", settings.Hotkeys.PauseResume);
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
