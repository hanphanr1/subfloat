using System.Text.Json.Nodes;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class SettingsMigratorTests
{
    private const string V0Sample = """
        {
          "uiLanguage": "en",
          "theme": "Light",
          "captionMode": "Source",
          "fontSize": 30,
          "plateOpacity": 0.5,
          "overlayLocked": false,
          "sourceLanguage": "en",
          "targetLanguage": "ja",
          "asrModel": "whisper-tiny",
          "historyDays": 14,
          "prototypeFlag": "kept"
        }
        """;

    [Fact]
    public void Default_chain_reaches_the_current_schema()
    {
        Assert.Equal(AppSettings.CurrentSchemaVersion, SettingsMigrator.Default.CurrentVersion);
    }

    [Fact]
    public void Migrates_the_v0_sample_to_v1()
    {
        JsonObject root = SettingsJson.Parse(V0Sample);

        SettingsMigration result = SettingsMigrator.Default.Migrate(root);
        AppSettings settings = SettingsJson.Bind(root);

        Assert.Equal((0, 1, true), (result.FromVersion, result.ToVersion, result.Changed));
        Assert.Equal(1, settings.SchemaVersion);
        Assert.Equal("en", settings.Ui.Language);
        Assert.Equal(ThemePreference.Light, settings.Ui.Theme);
        Assert.Equal(CaptionMode.Source, settings.Captions.Mode);
        Assert.Equal(30, settings.Captions.FontSize);
        Assert.Equal(0.5, settings.Captions.PlateOpacity);
        Assert.False(settings.Overlay.Locked);
        Assert.Equal(("en", "ja"), (settings.Languages.Source, settings.Languages.Target));
        Assert.Equal("whisper-tiny", settings.Asr.ModelId);
        Assert.Equal(14, settings.History.RetentionDays);
        // The step leaves members it does not know in the raw document; binding (an allowlist) then ignores them.
        Assert.Equal("kept", (string)root["prototypeFlag"]!);
        Assert.Null(root["fontSize"]);
        Assert.Equal(CaptionSettings.DefaultFontFamily, settings.Captions.FontFamily);
    }

    [Fact]
    public void V0_migration_keeps_an_existing_nested_value()
    {
        JsonObject root = SettingsJson.Parse("""{ "fontSize": 30, "captions": { "fontSize": 40, "outline": false } }""");

        SettingsMigrator.Default.Migrate(root);
        AppSettings settings = SettingsJson.Bind(root);

        Assert.Equal(40, settings.Captions.FontSize);
        Assert.False(settings.Captions.Outline);
        Assert.Null(root["fontSize"]);
    }

    [Fact]
    public void V0_migration_rejects_a_section_that_is_not_an_object()
    {
        JsonObject root = SettingsJson.Parse("""{ "fontSize": 30, "captions": 5 }""");

        Assert.Throws<SettingsFormatException>(() => SettingsMigrator.Default.Migrate(root));
    }

    [Fact]
    public void Current_documents_are_left_alone()
    {
        JsonObject root = SettingsJson.Parse(SettingsJson.Serialize(new AppSettings()));
        string before = root.ToJsonString();

        SettingsMigration result = SettingsMigrator.Default.Migrate(root);

        Assert.Equal((1, 1, false, false), (result.FromVersion, result.ToVersion, result.Changed, result.IsFromNewerVersion));
        Assert.Equal(before, root.ToJsonString());
    }

    [Fact]
    public void Documents_from_a_newer_build_are_not_downgraded()
    {
        JsonObject root = SettingsJson.Parse("""{ "schemaVersion": 7, "captions": { "fontSize": 30 } }""");

        SettingsMigration result = SettingsMigrator.Default.Migrate(root);

        Assert.Equal((7, 7, false, true), (result.FromVersion, result.ToVersion, result.Changed, result.IsFromNewerVersion));
        Assert.Equal(7, (int)root["schemaVersion"]!);
    }

    [Fact]
    public void Runs_every_step_of_a_chain_in_order()
    {
        var steps = new List<int>();
        var migrator = new SettingsMigrator(3,
        [
            new RecordingMigration(2, steps),
            new RecordingMigration(0, steps),
            new RecordingMigration(1, steps),
        ]);
        JsonObject root = SettingsJson.Parse("""{ "schemaVersion": 0 }""");

        SettingsMigration result = migrator.Migrate(root);

        Assert.Equal([0, 1, 2], steps);
        Assert.Equal((0, 3), (result.FromVersion, result.ToVersion));
        Assert.Equal(3, (int)root["schemaVersion"]!);
        Assert.Equal("0,1,2", (string)root["trail"]!);
    }

    [Fact]
    public void Starts_the_chain_at_the_document_version()
    {
        var steps = new List<int>();
        var migrator = new SettingsMigrator(3, [new RecordingMigration(0, steps), new RecordingMigration(1, steps), new RecordingMigration(2, steps)]);

        migrator.Migrate(SettingsJson.Parse("""{ "schemaVersion": 2 }"""));

        Assert.Equal([2], steps);
    }

    [Fact]
    public void A_chain_with_a_gap_or_duplicate_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new SettingsMigrator(3, [new RecordingMigration(0, []), new RecordingMigration(2, [])]));
        Assert.Throws<ArgumentException>(() => new SettingsMigrator(2, [new RecordingMigration(0, []), new RecordingMigration(0, []), new RecordingMigration(1, [])]));
        Assert.Throws<ArgumentException>(() => new SettingsMigrator(1, [new RecordingMigration(0, []), new RecordingMigration(1, [])]));
    }

    [Theory]
    [InlineData("""{ "schemaVersion": "one" }""")]
    [InlineData("""{ "schemaVersion": 1.5 }""")]
    [InlineData("""{ "schemaVersion": -1 }""")]
    [InlineData("""{ "schemaVersion": null }""")]
    public void An_unreadable_schema_version_is_a_format_error(string json)
    {
        Assert.Throws<SettingsFormatException>(() => SettingsMigrator.Default.Migrate(SettingsJson.Parse(json)));
    }

    private sealed class RecordingMigration(int fromVersion, List<int> steps) : ISettingsMigration
    {
        public int FromVersion => fromVersion;

        public void Apply(JsonObject root)
        {
            steps.Add(fromVersion);
            string? trail = (string?)root["trail"];
            root["trail"] = trail is null ? $"{fromVersion}" : $"{trail},{fromVersion}";
        }
    }
}
