using System.Text;
using System.Text.Json.Nodes;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

[Collection(SettingsIoCollection.Name)]
public sealed class SettingsStoreHardeningTests : IDisposable
{
    private const UnixFileMode Mode0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private const UnixFileMode Mode0400 = UnixFileMode.UserRead;

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new();

    public void Dispose() => _temp.Dispose();

    private string SettingsPath => _temp.Combine("roaming", "settings.json");

    private SettingsStore CreateStore(SettingsMigrator? migrator = null) => new(SettingsPath, TimeSpan.FromMilliseconds(500), _time, migrator);

    private void WriteFile(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, content);
    }

    [Fact]
    public void A_newer_schema_with_an_incompatible_member_type_loads_read_only_and_keeps_its_bytes()
    {
        byte[] original = Encoding.UTF8.GetBytes(
            """{ "SchemaVersion": 9, "captions": { "fontSize": "big", "mode": "Translation" }, "ui": { "theme": "Light" }, "shiny": { "new": true } }""");
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllBytes(SettingsPath, original);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.ReadOnly, result.Status);
        Assert.True(result.IsReadOnly);
        Assert.Equal(9, result.Migration!.Value.FromVersion);
        Assert.Equal(28, result.Settings.Captions.FontSize);
        Assert.Equal(CaptionMode.Translation, result.Settings.Captions.Mode);
        Assert.Equal(ThemePreference.Light, result.Settings.Ui.Theme);
        Assert.False(File.Exists(SettingsPath + ".bad"));
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));

        store.Dispose();
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 9, "captions": { "fontSize": 20 }, "captions": { "fontSize": 30 } }""")]
    [InlineData("""{ "schemaVersion": 9, "captions": """)]
    [InlineData("""{ "schemaVersion": 9, "x\ud800": 1 }""")]
    public void A_damaged_file_of_a_newer_schema_is_never_recovered_or_rewritten(string content)
    {
        WriteFile(content);
        byte[] original = File.ReadAllBytes(SettingsPath);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.ReadOnly, result.Status);
        Assert.True(result.IsReadOnly);
        Assert.NotNull(result.Error);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        Assert.False(File.Exists(SettingsPath + ".bad"));
    }

    [Fact]
    public void An_oversized_file_of_a_newer_schema_is_left_alone()
    {
        WriteFile("{\"schemaVersion\": 9, \"pad\":\"" + new string('x', SettingsStore.MaxFileBytes) + "\"}");
        long before = new FileInfo(SettingsPath).Length;
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.True(result.IsReadOnly);
        Assert.Equal(before, new FileInfo(SettingsPath).Length);
        Assert.False(File.Exists(SettingsPath + ".bad"));
    }

    [Fact]
    public void A_compact_v0_file_near_the_limit_migrates_by_falling_back_to_compact_json()
    {
        // ~980 KB of compact v0 glossary entries: indented, the v1 document is well over 1 MiB.
        var glossary = new StringBuilder();
        int i = 0;
        while (glossary.Length < 975_000)
        {
            glossary.Append(i == 0 ? "" : ",").Append("{\"source\":\"t").Append(i).Append("\",\"target\":\"d").Append(i).Append("\"}");
            i++;
        }

        string v0 = "{\"fontSize\":30,\"translation\":{\"glossary\":[" + glossary + "]}}";
        Assert.InRange(Encoding.UTF8.GetByteCount(v0), 950_000, SettingsStore.MaxFileBytes);
        WriteFile(v0);
        using SettingsStore store = CreateStore();
        var failures = new List<Exception>();
        store.SaveFailed += (_, args) => failures.Add(args.Error);

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
        Assert.Empty(failures);
        Assert.Equal(i, result.Settings.Translation.Glossary.Count);
        string written = File.ReadAllText(SettingsPath);
        Assert.InRange(Encoding.UTF8.GetByteCount(written), 1, SettingsStore.MaxFileBytes);
        Assert.DoesNotContain("\n", written, StringComparison.Ordinal);
        Assert.Equal(30, SettingsJson.Deserialize(written).Captions.FontSize);
        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
    }

    [Fact]
    public void A_write_back_too_large_even_when_compact_is_reported_not_thrown()
    {
        // Under the limit as written (empty targets are omitted by the v0 shape), over it once every entry gains its
        // default members: the clean document cannot be written in any form.
        var glossary = new StringBuilder();
        int i = 0;
        while (glossary.Length < 1_000_000)
        {
            glossary.Append(i == 0 ? "" : ",").Append("{\"source\":\"").Append(i).Append("\"}");
            i++;
        }

        string v0 = "{\"translation\":{\"glossary\":[" + glossary + "]}}";
        Assert.True(Encoding.UTF8.GetByteCount(v0) <= SettingsStore.MaxFileBytes);
        WriteFile(v0);
        using SettingsStore store = CreateStore();
        var failures = new List<Exception>();
        store.SaveFailed += (_, args) => failures.Add(args.Error);

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Migrated, result.Status);
        Assert.IsType<InvalidOperationException>(Assert.Single(failures));
        Assert.False(store.HasPendingSave);
        Assert.Equal(v0, File.ReadAllText(SettingsPath));
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "x\ud800": 1 }""", SettingsLoadStatus.Recovered)]
    [InlineData("""{ "schemaVersion": 1, "captions": { "fontFamily": "\ud800" } }""", SettingsLoadStatus.Recovered)]
    [InlineData("""{ "schemaVersion": 1, "captions": { "fontFamily": "\ud800" }, "captions": { "fontFamily": "\udc00" } }""", SettingsLoadStatus.Recovered)]
    [InlineData("""{ "fontSize": 30, "\udfff": { "\ud800": 1 } }""", SettingsLoadStatus.ReadOnly)]
    public void Malformed_utf16_escapes_are_recovered_only_with_an_editable_schema(string content, SettingsLoadStatus expected)
    {
        WriteFile(content);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(expected, result.Status);
        Assert.IsType<SettingsFormatException>(result.Error);
        if (expected == SettingsLoadStatus.ReadOnly)
        {
            Assert.False(File.Exists(SettingsPath + ".bad"));
            Assert.Equal(content, File.ReadAllText(SettingsPath));
        }
        else
        {
            Assert.True(File.Exists(SettingsPath + ".bad"));
            Assert.Equal(SettingsJson.Serialize(new AppSettings()), File.ReadAllText(SettingsPath));
        }
    }

    [Fact]
    public void A_monitor_named_like_a_secret_round_trips_through_the_store()
    {
        var settings = new AppSettings();
        settings.Overlay.Placements["Secretary desk"] = new OverlayPlacement { X = 0.2, Y = 0.3 };
        settings.Overlay.MonitorId = "Secretary desk";
        using SettingsStore store = CreateStore();

        store.Save(settings);
        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Empty(result.Corrections);
        Assert.Equal((0.2, 0.3), (result.Settings.Overlay.Placements["Secretary desk"].X, result.Settings.Overlay.Placements["Secretary desk"].Y));
        Assert.Equal("Secretary desk", result.Settings.Overlay.MonitorId);
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "translation": { "glossary": [ { "source": "", "target": "x", "apiKey": "fixture-g" } ] } }""", "translation.glossary")]
    [InlineData("""{ "schemaVersion": 1, "licenceAcceptances": [ { "modelId": "", "apiKey": "fixture-l" } ] }""", "licenceAcceptances")]
    [InlineData("""{ "schemaVersion": 1, "overlay": { "placements": { "": { "x": 0.5, "apiKey": "fixture-p" } } } }""", "overlay.placements")]
    [InlineData("""{ "schemaVersion": 1, "translation": { "glossary": [ { "source": "fixture-only-entry" }, { "source": " " } ] } }""", "translation.glossary")]
    public void Every_correction_rewrites_the_file_so_dropped_entries_leave_nothing_behind(string content, string correction)
    {
        WriteFile(content);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Contains(correction, result.Corrections);
        string onDisk = File.ReadAllText(SettingsPath);
        Assert.Equal(SettingsJson.Serialize(result.Settings), onDisk);
        Assert.DoesNotContain("apiKey", onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-g", onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-l", onDisk, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-p", onDisk, StringComparison.Ordinal);
    }

    [Fact]
    public void A_clean_current_file_is_not_rewritten()
    {
        using (SettingsStore writer = CreateStore())
        {
            writer.Save(SettingsSamples.FullyPopulated());
        }

        DateTime stamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(SettingsPath, stamp);
        using SettingsStore store = CreateStore();

        Assert.Equal(SettingsLoadStatus.Loaded, store.Load().Status);
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(SettingsPath));
    }

    [Fact]
    public void Unix_modes_are_never_widened_for_settings_or_backup()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes only.");
            return;
        }

        string directory = Path.GetDirectoryName(SettingsPath)!;
        using SettingsStore store = CreateStore();

        // New file: 0600.
        store.Save(new AppSettings());
        Assert.Equal(Mode0600, File.GetUnixFileMode(SettingsPath));
        Assert.Equal(Mode0600, File.GetUnixFileMode(store.LockPath));

        // 0644 is narrowed to 0600; 0600 stays 0600.
        File.SetUnixFileMode(SettingsPath, Mode0600 | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        store.Save(SettingsSamples.FullyPopulated());
        Assert.Equal(Mode0600, File.GetUnixFileMode(SettingsPath));
        store.Save(new AppSettings());
        Assert.Equal(Mode0600, File.GetUnixFileMode(SettingsPath));

        // 0400 stays 0400.
        File.SetUnixFileMode(SettingsPath, Mode0400);
        store.Save(SettingsSamples.FullyPopulated());
        Assert.Equal(Mode0400, File.GetUnixFileMode(SettingsPath));

        // A corrupt 0400 file: the backup is capped at 0400, and the recovered file stays 0400.
        File.SetUnixFileMode(SettingsPath, Mode0600);
        File.WriteAllText(SettingsPath, """{ "schemaVersion": 1, "captions": { "fontSize": "big" } }""");
        File.SetUnixFileMode(SettingsPath, Mode0400);
        Assert.Equal(SettingsLoadStatus.Recovered, store.Load().Status);
        Assert.Equal(Mode0400, File.GetUnixFileMode(SettingsPath + ".bad"));
        Assert.Equal(Mode0400, File.GetUnixFileMode(SettingsPath));

        // 0000 is never widened, nor replaced: its schema cannot be read, so the save is refused and the file left as is.
        File.SetUnixFileMode(SettingsPath, Mode0600);
        store.Save(SettingsSamples.FullyPopulated());
        byte[] unreadable = File.ReadAllBytes(SettingsPath);
        File.SetUnixFileMode(SettingsPath, UnixFileMode.None);
        if (!CanRead(SettingsPath))
        {
            SettingsReadOnlyException refused = Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings()));
            Assert.IsType<UnauthorizedAccessException>(refused.InnerException);
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(SettingsPath));
        }

        File.SetUnixFileMode(SettingsPath, Mode0600);
        Assert.Equal(unreadable, File.ReadAllBytes(SettingsPath));

        Assert.Empty(Directory.GetFiles(directory, "*.tmp"));
    }

    // False unless the process ignores file modes (root): then a 0000 file is readable and simply saved over.
    private static bool CanRead(string path)
    {
        try
        {
            File.ReadAllBytes(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Two_stores_serialise_a_paused_migration_against_a_newer_save()
    {
        WriteFile("""{ "fontSize": 20 }""");
        using var enteredMigration = new ManualResetEventSlim(false);
        using var allowFinish = new ManualResetEventSlim(false);
        var pausedMigrator = new SettingsMigrator(1, [new PausedV0Migration(enteredMigration, allowFinish)]);
        using SettingsStore loader = CreateStore(pausedMigrator);
        using SettingsStore saver = CreateStore();
        CancellationToken cancellation = TestContext.Current.CancellationToken;

        Task<SettingsLoadResult> loading = Task.Run(loader.Load, cancellation);
        Assert.True(enteredMigration.Wait(TimeSpan.FromSeconds(5), cancellation));

        var newer = new AppSettings();
        newer.Captions.FontSize = 48;
        Task saving = Task.Run(() => saver.Save(newer), cancellation);
        await Task.Delay(200, cancellation);
        Assert.False(saving.IsCompleted, "The other store's save must wait for the lock.");
        allowFinish.Set();

        Assert.Equal(SettingsLoadStatus.Migrated, (await loading).Status);
        await saving;
        Assert.Equal(48, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);
    }

    [Theory]
    [InlineData("""{ "fontSize": 20, "prototypeFlag": true }""")]
    [InlineData("""{ "schemaVersion": 1, "captions": { "fontSize": "big" } }""")]
    public async Task Two_stores_racing_load_against_save_never_lose_the_newer_save(string initial)
    {
        using SettingsStore loader = CreateStore();
        using SettingsStore saver = CreateStore();
        var newer = new AppSettings();
        newer.Captions.FontSize = 48;
        string expected = SettingsJson.Serialize(newer);
        CancellationToken cancellation = TestContext.Current.CancellationToken;
        int lost = 0;

        for (int round = 0; round < 60; round++)
        {
            WriteFile(initial);
            using var start = new Barrier(2);
            Task<SettingsLoadResult> loading = Task.Run(() =>
            {
                start.SignalAndWait(cancellation);
                return loader.Load();
            }, cancellation);
            Task saving = Task.Run(() =>
            {
                start.SignalAndWait(cancellation);
                saver.Save(newer);
            }, cancellation);
            await Task.WhenAll(loading, saving);

            if (File.ReadAllText(SettingsPath) != expected)
            {
                lost++;
            }
        }

        Assert.Equal(0, lost);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(SettingsPath)!, "*.tmp"));
    }

    [Fact]
    public async Task A_lock_held_by_another_handle_blocks_until_released()
    {
        using SettingsStore store = CreateStore();
        store.Save(new AppSettings());
        var held = new FileStream(store.LockPath, FileMode.Open, FileAccess.Read, FileShare.None);
        var newer = new AppSettings();
        newer.Captions.FontSize = 40;

        Task saving = Task.Run(() => store.Save(newer), TestContext.Current.CancellationToken);
        await Task.Delay(150, TestContext.Current.CancellationToken);
        Assert.False(saving.IsCompleted);
        held.Dispose();
        await saving.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal(40, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);
        Assert.True(File.Exists(store.LockPath));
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
