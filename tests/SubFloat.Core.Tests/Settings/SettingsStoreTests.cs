using System.Text;
using System.Text.Json.Nodes;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

[Collection(SettingsIoCollection.Name)]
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
        // The lock file is expected and permanent; no temporary file may be left behind.
        Assert.Equal(
            ["settings.json", "settings.json.lock"],
            Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!).Select(Path.GetFileName).Order(StringComparer.Ordinal));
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
        Assert.True(File.Exists(SettingsPath + ".bad"));
        Assert.NotEqual("older backup", File.ReadAllText(SettingsPath + ".bad"));
        Assert.Equal(SettingsJson.Serialize(new AppSettings()), SettingsJson.Serialize(result.Settings));
        Assert.Equal(SettingsJson.Serialize(new AppSettings()), File.ReadAllText(SettingsPath));
        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
    }

    [Fact]
    public void Recovery_redacts_secrets_in_parseable_corrupt_files_and_omits_raw_unparseable_input()
    {
        const string marker = "fixture-corrupt-secret-9999";
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);

        // Case 1: parseable JSON with a type error and an embedded API key + URL credentials.
        File.WriteAllText(SettingsPath, $$"""
            {
              "apiKey": "{{marker}}",
              "translation": { "endpoint": { "baseUrl": "https://user:{{marker}}@example.com/v1" } },
              "captions": { "fontSize": "big" }
            }
            """);
        using SettingsStore store = CreateStore();
        SettingsLoadResult parseable = store.Load();
        Assert.Equal(SettingsLoadStatus.Recovered, parseable.Status);
        Assert.Equal(SettingsPath + ".bad", parseable.BackupPath);
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!))
        {
            Assert.DoesNotContain(marker, File.ReadAllText(file), StringComparison.Ordinal);
        }

        // The backup is the salvaged allowlist model: loadable, with the unreadable member at its default.
        AppSettings salvaged = SettingsJson.Deserialize(File.ReadAllText(SettingsPath + ".bad"));
        Assert.Equal(28, salvaged.Captions.FontSize);
        Assert.Equal("", salvaged.Translation.Endpoint.BaseUrl);

        // Case 2: unparseable truncated JSON carrying a plaintext secret.
        File.WriteAllText(SettingsPath, $$"""{ "apiKey": "{{marker}}", "captions": """);
        SettingsLoadResult unparseable = store.Load();
        Assert.Equal(SettingsLoadStatus.Recovered, unparseable.Status);
        Assert.Equal(SettingsPath + ".bad", unparseable.BackupPath);
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!))
        {
            Assert.DoesNotContain(marker, File.ReadAllText(file), StringComparison.Ordinal);
        }

        JsonObject diagnostic = JsonNode.Parse(File.ReadAllText(SettingsPath + ".bad"))!.AsObject();
        Assert.NotNull(diagnostic["reason"]);
        Assert.True((long)diagnostic["originalBytes"]! > 0);
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "captions": { "fontSize": 20 }, "captions": { "fontSize": 30 } }""")]
    [InlineData("""{ "schemaVersion": 1, "captions": { "fontSize": 20 }, "Captions": { "fontSize": 30 } }""")]
    public void Duplicate_json_members_recover_cleanly_instead_of_throwing(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, content);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Recovered, result.Status);
        Assert.IsType<SettingsFormatException>(result.Error);
        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
    }

    [Fact]
    public void Mixed_case_future_schema_is_not_downgraded_and_keeps_original_bytes()
    {
        const string original = """{ "SchemaVersion": 9, "Captions": { "FontSize": 30, "Glow": 3 } }""";
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, original);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.True(result.Migration!.Value.IsFromNewerVersion);
        Assert.Equal(9, result.Settings.SchemaVersion);
        Assert.Equal(original, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void Save_enforces_the_same_size_limit_as_load_and_preserves_existing_file()
    {
        using SettingsStore store = CreateStore();
        AppSettings initial = new();
        initial.Captions.FontSize = 36;
        store.Save(initial);
        string before = File.ReadAllText(SettingsPath);

        // Just under the 1 MiB limit: must save and load back as Loaded.
        AppSettings nearLimit = new();
        nearLimit.Translation.Glossary.Add(new GlossaryEntry
        {
            Source = "fit",
            Target = new string('a', SettingsStore.MaxFileBytes - 4_096),
        });
        store.Save(nearLimit);
        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
        string lastReadable = File.ReadAllText(SettingsPath);

        // Over the 1 MiB limit: must be rejected before modifying pending state or disk.
        AppSettings oversized = new();
        oversized.Translation.Glossary.Add(new GlossaryEntry
        {
            Source = "tooBig",
            Target = new string('b', SettingsStore.MaxFileBytes),
        });
        Assert.Throws<InvalidOperationException>(() => store.Save(oversized));
        Assert.Throws<InvalidOperationException>(() => store.ScheduleSave(oversized));
        Assert.False(store.HasPendingSave);
        Assert.Equal(lastReadable, File.ReadAllText(SettingsPath));
        Assert.NotEqual(before, lastReadable);
    }

    [Fact]
    public async Task Load_write_back_does_not_overwrite_a_newer_concurrent_save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, """{ "fontSize": 20 }""");

        using var enteredMigration = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);
        var migrator = new SettingsMigrator(1, [new PausedV0Migration(enteredMigration, allowFinish)]);
        using var store = new SettingsStore(SettingsPath, TimeSpan.FromMilliseconds(500), _time, migrator);

        Task<SettingsLoadResult> loading = Task.Run(store.Load, TestContext.Current.CancellationToken);
        Assert.True(enteredMigration.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));

        AppSettings newer = new();
        newer.Captions.FontSize = 48;
        Task saving = Task.Run(() => store.Save(newer), TestContext.Current.CancellationToken);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(saving.IsCompleted, "Save must wait for the load-migrate-write to finish.");
        allowFinish.Set();

        SettingsLoadResult loadResult = await loading;
        await saving;
        Assert.Equal(SettingsLoadStatus.Migrated, loadResult.Status);
        Assert.Equal(48, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);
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
        Assert.Equal(["prototypeFlag", "captions.fontSize"], result.Corrections);
        string written = File.ReadAllText(SettingsPath);
        AppSettings onDisk = SettingsJson.Deserialize(written);
        Assert.Equal(1, onDisk.SchemaVersion);
        Assert.Equal(16, onDisk.Captions.FontSize);
        Assert.DoesNotContain("prototypeFlag", written, StringComparison.Ordinal);
        Assert.False(File.Exists(SettingsPath + ".bad"));
    }

    [Fact]
    public void A_file_from_a_newer_build_is_read_only_and_saves_over_it_are_refused()
    {
        const string original = """{ "schemaVersion": 9, "captions": { "fontSize": 30, "glow": 3 } }""";
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, original);
        using SettingsStore store = CreateStore();
        var failures = new List<Exception>();
        store.SaveFailed += (_, args) => failures.Add(args.Error);

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.True(result.IsReadOnly);
        Assert.Equal(30, result.Settings.Captions.FontSize);

        SettingsReadOnlyException refused = Assert.Throws<SettingsReadOnlyException>(() => store.Save(result.Settings));
        Assert.Equal(9, refused.FileSchemaVersion);
        Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings()));

        store.ScheduleSave(new AppSettings());
        _time.Advance(TimeSpan.FromMilliseconds(500));
        Assert.IsType<SettingsReadOnlyException>(Assert.Single(failures));
        Assert.True(store.HasPendingSave);

        Assert.Equal(original, File.ReadAllText(SettingsPath));
        Assert.False(File.Exists(SettingsPath + ".bad"));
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
        using var readerObserved = new ManualResetEventSlim(false);
        var statuses = new List<SettingsLoadStatus>();
        Task reading = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                statuses.Add(reader.Load().Status);
                readerObserved.Set();
            }
        }, cancellation);

        try
        {
            Assert.True(readerObserved.Wait(TimeSpan.FromSeconds(5), cancellation));
            for (int i = 0; i < 150; i++)
            {
                writer.Save(i % 2 == 0 ? large : small);
            }
        }
        finally
        {
            stop.Cancel();
            await reading;
        }

        Assert.NotEmpty(statuses);
        Assert.All(statuses, status => Assert.Equal(SettingsLoadStatus.Loaded, status));
        Assert.False(File.Exists(SettingsPath + ".bad"));
    }

    private sealed class PausedV0Migration(ManualResetEventSlim entered, ManualResetEventSlim allowFinish) : ISettingsMigration
    {
        private readonly SettingsV0ToV1Migration _inner = new();

        public int FromVersion => 0;

        public void Apply(JsonObject root)
        {
            _inner.Apply(root);
            entered.Set();
            allowFinish.Wait(TimeSpan.FromSeconds(5));
        }
    }
}
