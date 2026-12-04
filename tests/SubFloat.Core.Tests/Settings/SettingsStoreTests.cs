using System.Text;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new();

    public void Dispose() => _temp.Dispose();

    private string SettingsPath => _temp.Combine("roaming", "settings.json");

    private SettingsStore CreateStore() => new(SettingsPath, TimeSpan.FromMilliseconds(500), _time);

    [Fact]
    public void A_missing_file_loads_defaults_without_writing()
    {
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Missing, result.Status);
        Assert.Equal(SettingsJson.Serialize(new AppSettings()), SettingsJson.Serialize(result.Settings));
        Assert.False(File.Exists(SettingsPath));
    }

    [Fact]
    public void Saved_settings_load_back_unchanged()
    {
        using SettingsStore store = CreateStore();
        AppSettings settings = SettingsSamples.FullyPopulated();

        store.Save(settings);
        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Empty(result.Corrections);
        Assert.Equal(SettingsJson.Serialize(settings), SettingsJson.Serialize(result.Settings));
    }

    [Fact]
    public void Save_writes_utf8_without_bom_and_leaves_no_temporary_files()
    {
        using SettingsStore store = CreateStore();

        store.Save(new AppSettings());
        store.Save(SettingsSamples.FullyPopulated());

        byte[] bytes = File.ReadAllBytes(SettingsPath);
        Assert.NotEqual(0xEF, bytes[0]);
        Assert.Equal(SettingsJson.Serialize(SettingsSamples.FullyPopulated()), Encoding.UTF8.GetString(bytes));
        Assert.Equal(["settings.json"], Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!).Select(Path.GetFileName));
    }

    [Fact]
    public void A_file_with_a_byte_order_mark_is_read()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{ "schemaVersion": 1, "captions": { "fontSize": 30 } }""", new UTF8Encoding(true));
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Equal(30, result.Settings.Captions.FontSize);
    }

    [Theory]
    [InlineData("{ \"schemaVersion\": 1, \"captions\": ")]
    [InlineData("not json at all")]
    [InlineData("""{ "captions": { "fontSize": "big" } }""")]
    [InlineData("""{ "schemaVersion": "x" }""")]
    [InlineData("[1, 2]")]
    public void A_corrupt_file_is_renamed_to_bad_and_defaults_load(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, content);
        File.WriteAllText(SettingsPath + ".bad", "older backup");
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Recovered, result.Status);
        Assert.IsType<SettingsFormatException>(result.Error);
        Assert.Equal(SettingsPath + ".bad", result.BackupPath);
        Assert.Equal(content, File.ReadAllText(SettingsPath + ".bad"));
        Assert.Equal(SettingsJson.Serialize(new AppSettings()), SettingsJson.Serialize(result.Settings));
        Assert.Equal(SettingsJson.Serialize(new AppSettings()), File.ReadAllText(SettingsPath));
        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
    }

    [Fact]
    public void An_oversized_file_is_treated_as_corrupt()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, "{\"pad\":\"" + new string('x', SettingsStore.MaxFileBytes) + "\"}");
        using SettingsStore store = CreateStore();

        Assert.Equal(SettingsLoadStatus.Recovered, store.Load().Status);
        Assert.True(File.Exists(SettingsPath + ".bad"));
    }

    [Fact]
    public void Out_of_range_values_are_clamped_on_load()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{ "schemaVersion": 1, "captions": { "fontSize": 4, "plateOpacity": 2 } }""");
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Equal(16, result.Settings.Captions.FontSize);
        Assert.Equal(1, result.Settings.Captions.PlateOpacity);
        Assert.Equal(["captions.fontSize", "captions.plateOpacity"], result.Corrections);
    }

    [Fact]
    public void An_older_schema_is_migrated_validated_and_written_back()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{ "fontSize": 4, "targetLanguage": "en", "prototypeFlag": true }""");
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
        Assert.Equal(new SettingsMigration(0, 1, false), result.Migration);
        Assert.Equal(16, result.Settings.Captions.FontSize);
        Assert.Equal("en", result.Settings.Languages.Target);
        AppSettings onDisk = SettingsJson.Deserialize(File.ReadAllText(SettingsPath));
        Assert.Equal(1, onDisk.SchemaVersion);
        Assert.Equal(16, onDisk.Captions.FontSize);
        Assert.True(onDisk.ExtensionData!["prototypeFlag"].GetBoolean());
        Assert.False(File.Exists(SettingsPath + ".bad"));
    }

    [Fact]
    public void A_file_from_a_newer_build_keeps_its_version_and_unknown_members()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{ "schemaVersion": 9, "captions": { "fontSize": 30, "glow": 3 } }""");
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        store.Save(result.Settings);

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.True(result.Migration!.Value.IsFromNewerVersion);
        string written = File.ReadAllText(SettingsPath);
        Assert.Contains("\"schemaVersion\": 9", written, StringComparison.Ordinal);
        Assert.Contains("\"glow\": 3", written, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failed_write_back_after_migration_is_reported_not_thrown()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Needs a directory the user cannot write to; the Windows read-only attribute does not block file creation.");
            return;
        }

        string directory = _temp.Combine("readonly");
        string path = Path.Combine(directory, "settings.json");
        Directory.CreateDirectory(directory);
        File.WriteAllText(path, """{ "fontSize": 30 }""");
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            using var store = new SettingsStore(path, TimeSpan.FromMilliseconds(500), _time);
            var failures = new List<Exception>();
            store.SaveFailed += (_, args) => failures.Add(args.Error);

            SettingsLoadResult result = store.Load();

            Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
            Assert.Equal(30, result.Settings.Captions.FontSize);
            Assert.Single(failures);
            Assert.True(store.HasPendingSave);
            Assert.Equal("""{ "fontSize": 30 }""", File.ReadAllText(path));
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public void Scheduled_saves_are_debounced_and_write_the_latest_snapshot()
    {
        using SettingsStore store = CreateStore();
        var settings = new AppSettings();

        settings.Captions.FontSize = 30;
        store.ScheduleSave(settings);
        _time.Advance(TimeSpan.FromMilliseconds(400));
        settings.Captions.FontSize = 32;
        store.ScheduleSave(settings);
        _time.Advance(TimeSpan.FromMilliseconds(400));

        Assert.False(File.Exists(SettingsPath));
        Assert.True(store.HasPendingSave);

        settings.Captions.FontSize = 34;
        _time.Advance(TimeSpan.FromMilliseconds(100));

        Assert.False(store.HasPendingSave);
        Assert.Equal(32, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);
    }

    [Fact]
    public void Flush_and_dispose_write_a_pending_save_immediately()
    {
        var settings = new AppSettings();
        using (SettingsStore store = CreateStore())
        {
            settings.Captions.FontSize = 40;
            store.ScheduleSave(settings);
            store.Flush();
            Assert.Equal(40, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);

            settings.Captions.FontSize = 44;
            store.ScheduleSave(settings);
        }

        Assert.Equal(44, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);
        Assert.Equal(0, _time.ActiveTimers);
    }

    [Fact]
    public void An_immediate_save_supersedes_a_pending_one()
    {
        using SettingsStore store = CreateStore();
        var pending = new AppSettings();
        pending.Captions.FontSize = 30;
        var latest = new AppSettings();
        latest.Captions.FontSize = 50;

        store.ScheduleSave(pending);
        store.Save(latest);
        _time.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(50, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);
    }

    [Fact]
    public void A_failed_write_keeps_the_existing_file_and_cleans_up()
    {
        using SettingsStore store = CreateStore();
        store.Save(new AppSettings());
        string before = File.ReadAllText(SettingsPath);
        string blocked = _temp.Combine("roaming", "blocked.json");
        Directory.CreateDirectory(blocked);
        using var blockedStore = new SettingsStore(blocked, TimeSpan.FromMilliseconds(500), _time);

        Exception error = Assert.ThrowsAny<Exception>(() => blockedStore.Save(new AppSettings()));

        Assert.True(error is IOException or UnauthorizedAccessException, error.ToString());
        Assert.Equal(before, File.ReadAllText(SettingsPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public void A_failed_background_save_is_reported_and_retried_on_flush()
    {
        string path = _temp.Combine("roaming", "later.json");
        Directory.CreateDirectory(path);
        using var store = new SettingsStore(path, TimeSpan.FromMilliseconds(500), _time);
        var failures = new List<Exception>();
        store.SaveFailed += (_, args) => failures.Add(args.Error);

        store.ScheduleSave(new AppSettings());
        _time.Advance(TimeSpan.FromMilliseconds(500));

        Assert.Single(failures);
        Assert.True(store.HasPendingSave);

        Directory.Delete(path);
        store.Flush();

        Assert.False(store.HasPendingSave);
        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
    }

    [Fact]
    public async Task Readers_never_see_a_partial_file_while_saves_replace_it()
    {
        using SettingsStore writer = CreateStore();
        using var reader = new SettingsStore(SettingsPath, TimeSpan.FromMilliseconds(500), _time);
        AppSettings small = new();
        AppSettings large = SettingsSamples.FullyPopulated();
        for (int i = 0; i < 200; i++)
        {
            large.Translation.Glossary.Add(new GlossaryEntry { Source = $"term {i}", Target = $"thuật ngữ {i}" });
        }

        writer.Save(small);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var statuses = new List<SettingsLoadStatus>();
        Task reading = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                statuses.Add(reader.Load().Status);
            }
        }, cancellation);

        for (int i = 0; i < 150; i++)
        {
            writer.Save(i % 2 == 0 ? large : small);
        }

        stop.Cancel();
        await reading;

        Assert.NotEmpty(statuses);
        Assert.All(statuses, status => Assert.Equal(SettingsLoadStatus.Loaded, status));
        Assert.False(File.Exists(SettingsPath + ".bad"));
    }
}
