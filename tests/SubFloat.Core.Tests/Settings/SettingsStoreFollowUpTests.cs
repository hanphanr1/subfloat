using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

/// <summary>Regression tests for the LC-49 review r3 follow-ups.</summary>
[Collection(SettingsIoCollection.Name)]
public sealed class SettingsStoreFollowUpTests : IDisposable
{
    private const string PaddedNewer = """{ "pad": "PAD", "schemaVersion": 9 }""";

    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new();

    public void Dispose() => _temp.Dispose();

    private string RoamingDirectory => _temp.Combine("roaming");

    private string SettingsPath => _temp.Combine("roaming", "settings.json");

    private SettingsStore CreateStore(TimeSpan? lockTimeout = null) =>
        new(SettingsPath, TimeSpan.FromMilliseconds(500), _time, lockTimeout: lockTimeout);

    private byte[] WriteFile(string content, Encoding? encoding = null)
    {
        Directory.CreateDirectory(RoamingDirectory);
        File.WriteAllText(SettingsPath, content, encoding ?? new UTF8Encoding(false));
        return File.ReadAllBytes(SettingsPath);
    }

    [Fact]
    public void An_unreadable_newer_file_is_never_loaded_destructively_or_overwritten()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes only.");
            return;
        }

        byte[] original = WriteFile("""{ "schemaVersion": 9, "captions": { "fontSize": 32 } }""");
        File.SetUnixFileMode(SettingsPath, UnixFileMode.None);
        try
        {
            SkipIfReadable();
            using SettingsStore store = CreateStore();

            SettingsLoadResult result = store.Load();

            Assert.Equal(SettingsLoadStatus.ReadOnly, result.Status);
            Assert.True(result.IsReadOnly);
            Assert.Null(result.BackupPath);
            Assert.IsType<UnauthorizedAccessException>(result.Error);
            Assert.Equal(28, result.Settings.Captions.FontSize);
            Assert.False(store.HasPendingSave);

            SettingsReadOnlyException refused = Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings()));
            Assert.IsType<UnauthorizedAccessException>(refused.InnerException);
            Assert.False(store.HasPendingSave);
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(SettingsPath));
            Assert.False(File.Exists(store.BackupPath));
            Assert.Empty(Directory.GetFiles(RoamingDirectory, "*.tmp"));
        }
        finally
        {
            File.SetUnixFileMode(SettingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    [Fact]
    public void A_scheduled_save_over_an_unreadable_file_is_reported_once_and_dropped()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix file modes only.");
            return;
        }

        byte[] original = WriteFile("""{ "schemaVersion": 9 }""");
        File.SetUnixFileMode(SettingsPath, UnixFileMode.None);
        try
        {
            SkipIfReadable();
            var failures = new List<Exception>();
            using (SettingsStore store = CreateStore())
            {
                store.SaveFailed += (_, args) => failures.Add(args.Error);
                store.ScheduleSave(new AppSettings());
                _time.Advance(TimeSpan.FromMilliseconds(500));
                Assert.Single(failures);
                Assert.False(store.HasPendingSave);
            }

            SettingsReadOnlyException refusal = Assert.IsType<SettingsReadOnlyException>(Assert.Single(failures));
            Assert.IsType<UnauthorizedAccessException>(refusal.InnerException);
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(SettingsPath));
            Assert.False(File.Exists(SettingsPath + ".bad"));
        }
        finally
        {
            File.SetUnixFileMode(SettingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    private void SkipIfReadable()
    {
        try
        {
            using FileStream _ = File.OpenRead(SettingsPath);
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        Assert.Skip("This user can read a mode 0000 file (running with elevated privileges).");
    }

    [Theory]
    [InlineData("fresh")]
    [InlineData("deserialized")]
    [InlineData("assigned")]
    public void Case_only_duplicate_placement_keys_save_and_load_back_as_one_entry(string origin)
    {
        AppSettings settings = origin == "deserialized"
            ? SettingsJson.Deserialize("""{ "schemaVersion": 1, "overlay": { "placements": { "Display1": { "x": 0.2, "y": 0.2 } } } }""")
            : new AppSettings();
        if (origin == "assigned")
        {
            settings.Overlay.Placements = new Dictionary<string, OverlayPlacement>
            {
                ["Display1"] = new() { X = 0.1, Y = 0.2 },
                ["display1"] = new() { X = 0.3, Y = 0.4 },
            };
        }
        else
        {
            settings.Overlay.Placements["Display1"] = new OverlayPlacement { X = 0.1, Y = 0.2 };
            settings.Overlay.Placements["display1"] = new OverlayPlacement { X = 0.3, Y = 0.4 };
        }

        using SettingsStore store = CreateStore();
        store.Save(settings);
        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Loaded, result.Status);
        Assert.Null(result.Error);
        Assert.Empty(result.Corrections);
        Assert.False(File.Exists(store.BackupPath));
        OverlayPlacement placement = Assert.Single(result.Settings.Overlay.Placements).Value;
        Assert.Equal(0.3, placement.X);
        Assert.Equal(0.4, placement.Y);
        Assert.Same(placement, result.Settings.Overlay.Placements["DISPLAY1"]);
    }

    [Fact]
    public void An_unpaired_surrogate_key_before_a_newer_schema_version_keeps_the_file_read_only()
    {
        byte[] original = WriteFile("""{ "x\ud800": 1, "schemaVersion": 9, "captions": { "fontSize": 32 } }""");
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.ReadOnly, result.Status);
        Assert.True(result.IsReadOnly);
        Assert.Equal(9, result.Migration!.Value.FromVersion);
        Assert.False(File.Exists(store.BackupPath));
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));

        SettingsReadOnlyException refused = Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings()));
        Assert.Equal(9, refused.FileSchemaVersion);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        Assert.False(File.Exists(store.BackupPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_oversized_utf16_newer_file_with_its_version_at_the_end_is_left_alone(bool bigEndian)
    {
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        byte[] originalHash = WritePaddedFile(PaddedNewer, encoding);
        Assert.True(new FileInfo(SettingsPath).Length > SettingsStore.MaxFileBytes);
        using SettingsStore store = CreateStore();

        Assert.Equal(9, store.Load().Migration?.FromVersion);
        AssertRefusesBothWrites(store, 9);
        Assert.Equal(originalHash, HashFile());
    }

    [Fact]
    public void A_file_beyond_the_version_scan_limit_is_left_alone()
    {
        const int scanLimit = 64 << 20;
        byte[] originalHash = WritePaddedFile(PaddedNewer, sparse: true, padding: scanLimit);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        Assert.True(result.IsReadOnly);
        Assert.Null(result.Migration);
        AssertRefusesBothWrites(store, -1);
        Assert.Equal(originalHash, HashFile());
    }

    [Fact]
    public void The_schema_member_at_the_exact_scan_limit_is_detected()
    {
        const int scanLimit = 64 << 20;
        int padding = scanLimit - Encoding.UTF8.GetByteCount(PaddedNewer) + 3;
        WritePaddedFile(PaddedNewer, sparse: true, padding: padding);
        Assert.Equal(scanLimit, new FileInfo(SettingsPath).Length);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        Assert.Equal(SettingsLoadStatus.ReadOnly, result.Status);
        Assert.Equal(9, result.Migration?.FromVersion);
        Assert.False(File.Exists(store.BackupPath));
    }

    private byte[] WritePaddedFile(
        string template, Encoding? encoding = null, bool sparse = false, int padding = SettingsStore.MaxFileBytes)
    {
        encoding ??= new UTF8Encoding(false);
        int marker = template.IndexOf("PAD", StringComparison.Ordinal);
        Directory.CreateDirectory(RoamingDirectory);
        using (FileStream file = File.Create(SettingsPath))
        {
            file.Write(encoding.GetPreamble());
            file.Write(encoding.GetBytes(template[..marker]));
            if (sparse)
            {
                file.Seek(padding, SeekOrigin.Current);
            }
            else
            {
                const int blockChars = 64 * 1024;
                Assert.Equal(0, padding % blockChars);
                byte[] block = encoding.GetBytes(new string('x', blockChars));
                for (int written = 0; written < padding; written += blockChars)
                {
                    file.Write(block);
                }
            }

            file.Write(encoding.GetBytes(template[(marker + 3)..]));
        }

        return HashFile();
    }

    private byte[] HashFile()
    {
        using FileStream file = File.OpenRead(SettingsPath);
        return SHA256.HashData(file);
    }

    [Theory]
    [InlineData("\uFEFF// leading comment\n{ \"pad\": \"PAD\", \"schema\\u0056ersion\": 9 }")]
    [InlineData("""{ "pad": "PAD", /* a */ "SCHEMAVERSION" /* b */ : /* c */ 9 /* d */ }""")]
    [InlineData("""{ "a\ud83d\ude00": "PAD", "x\ud800": [1, "\q"], "schemaVersion": 9 }""")]
    [InlineData("""{ "pad": "PAD \" \\", "schemaVersion": 1, "SchemaVersion": 9, }""")]
    [InlineData("""{ "pad": "PAD", "schemaVersion": "9" }""")]
    public void An_oversized_newer_file_is_recognised_however_its_version_member_is_written(string template)
    {
        byte[] originalHash = WritePaddedFile(template);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.True(result.IsReadOnly);
        Assert.Equal(9, result.Migration!.Value.FromVersion);
        Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings()));
        Assert.Equal(originalHash, HashFile());
        Assert.False(File.Exists(store.BackupPath));
    }

    [Theory]
    [InlineData("""{ "pad": "PAD", "schemaVersion": 9.0 }""")]
    [InlineData("""{ "pad": "PAD" } { "schemaVersion": 9 }""")]
    public void An_oversized_file_with_an_indeterminate_schema_is_preserved(string template)
    {
        byte[] originalHash = WritePaddedFile(template);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.True(result.IsReadOnly);
        Assert.Null(result.Migration);
        AssertRefusesBothWrites(store, -1);
        Assert.Equal(originalHash, HashFile());
    }

    [Theory]
    [InlineData("""{ "pad": "PAD", "schemaVersions": 9 }""")]
    [InlineData("""{ "pad": "PAD", "nested": { "schemaVersion": 9 } }""")]
    [InlineData("""{ "pad": "PAD", "list": [ { "schemaVersion": 9 } ] }""")]
    [InlineData("""{ "pad": "PAD \"schemaVersion\": 9" }""")]
    [InlineData("""{ "pad": "PAD", "note": "schemaVersion", "n": 9 }""")]
    [InlineData("""{ "pad": "PAD" /* "schemaVersion": 9 */ }""")]
    public void A_valid_oversized_legacy_object_is_recovered(string template)
    {
        WritePaddedFile(template);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Recovered, result.Status);
        Assert.False(result.IsReadOnly);
        Assert.Equal(store.BackupPath, result.BackupPath);
    }

    [Theory]
    [InlineData(false, """{ "schemaVersion": 9, "captions": { "fontSize": 32 } }""", 32)]
    [InlineData(true, """{ "schemaVersion": 9, "captions": { "fontSize": 32 } }""", 32)]
    [InlineData(false, """{ "x\ud800": 1, "schemaVersion": 9 }""", 28)]
    [InlineData(true, """{ "x\ud800": 1, "schemaVersion": 9 }""", 28)]
    [InlineData(false, """{ "schemaVersion": 9, "tail": """, 28)]
    [InlineData(true, """{ "schemaVersion": 9, "tail": """, 28)]
    public void Utf16_newer_files_are_read_only(bool bigEndian, string content, int fontSize)
    {
        byte[] original = WriteFile(content, new UnicodeEncoding(bigEndian, byteOrderMark: true));
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        Assert.True(result.IsReadOnly);
        Assert.Equal(9, result.Migration?.FromVersion);
        Assert.Equal(fontSize, result.Settings.Captions.FontSize);
        AssertRefusesBothWrites(store, 9);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void A_save_without_a_prior_load_refuses_a_newer_utf16_file(bool bigEndian, bool scheduled)
    {
        byte[] original = WriteFile("""{ "schemaVersion": 9 }""", new UnicodeEncoding(bigEndian, byteOrderMark: true));
        using SettingsStore store = CreateStore();

        SettingsReadOnlyException refused;
        if (scheduled)
        {
            store.ScheduleSave(new AppSettings());
            refused = Assert.Throws<SettingsReadOnlyException>(store.Flush);
        }
        else
        {
            refused = Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings()));
        }

        Assert.Equal(9, refused.FileSchemaVersion);
        Assert.False(store.HasPendingSave);
        Assert.False(File.Exists(store.BackupPath));
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    [Theory]
    [InlineData(false, """{ "fontSize": 32 }""", SettingsLoadStatus.Migrated)]
    [InlineData(true, """{ "fontSize": 32 }""", SettingsLoadStatus.Migrated)]
    [InlineData(false, """{ "schemaVersion": 1, "captions": { "fontSize": 32 } }""", SettingsLoadStatus.Loaded)]
    [InlineData(true, """{ "schemaVersion": 1, "captions": { "fontSize": 32 } }""", SettingsLoadStatus.Loaded)]
    public void Utf16_supported_files_can_be_loaded_and_replaced(bool bigEndian, string content, SettingsLoadStatus expectedStatus)
    {
        var encoding = new UnicodeEncoding(bigEndian, byteOrderMark: true);
        WriteFile(content, encoding);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        Assert.False(result.IsReadOnly);
        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(32, result.Settings.Captions.FontSize);

        WriteFile(content, encoding);
        result.Settings.Captions.FontSize = 34;
        store.Save(result.Settings);
        Assert.Equal(34, store.Load().Settings.Captions.FontSize);

        WriteFile(content, encoding);
        result.Settings.Captions.FontSize = 36;
        store.ScheduleSave(result.Settings);
        store.Flush();
        Assert.Equal(36, store.Load().Settings.Captions.FontSize);
        Assert.False(store.HasPendingSave);
        Assert.False(File.Exists(store.BackupPath));
    }

    [Theory]
    [InlineData("""{ "schemaVersion" 9 }""")]
    [InlineData("""{ "schemaVersion"::9 }""")]
    [InlineData("""{ "schemaVersion": 9: }""")]
    [InlineData("""{ "schemaVersion": -1 }""")]
    [InlineData("""{ "schemaVersion": 2147483648 }""")]
    public void Malformed_documents_have_no_editable_schema(string content)
    {
        byte[] original = WriteFile(content);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        Assert.True(result.IsReadOnly);
        Assert.Null(result.Migration);
        AssertRefusesBothWrites(store, -1);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    [Theory]
    [InlineData("EF")]
    [InlineData("EFBB")]
    [InlineData("FF")]
    [InlineData("FE")]
    [InlineData("EFBBBF7B2278223A22C0227D")] // UTF-8 BOM, invalid byte in a string
    [InlineData("FFFE7B002200780022003A00220000D822007D00")] // UTF-16 LE BOM, unpaired surrogate
    [InlineData("FEFF007B002200780022003A0022D8000022007D")] // UTF-16 BE BOM, unpaired surrogate
    public void Undecodable_files_cannot_be_replaced(string hex)
    {
        Directory.CreateDirectory(RoamingDirectory);
        byte[] original = Convert.FromHexString(hex);
        if (original.Length <= 2)
        {
            original = [.. original, .. Encoding.UTF8.GetBytes("""{ "schemaVersion": 9 }""")];
        }

        File.WriteAllBytes(SettingsPath, original);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        Assert.True(result.IsReadOnly);
        Assert.Null(result.Migration);
        AssertRefusesBothWrites(store, -1);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    [Theory]
    [InlineData("", SettingsLoadStatus.Migrated)]
    [InlineData(""" "schemaVersion": 0, """, SettingsLoadStatus.Migrated)]
    [InlineData(""" "schemaVersion": 1, """, SettingsLoadStatus.Loaded)]
    public void On_disk_case_variant_placements_load_with_the_last_entry_and_keep_other_entries(
        string version, SettingsLoadStatus expectedStatus)
    {
        WriteFile("{" + version + """
            "Overlay": { "PLACEMENTS": {
                "Display1": { "x": 0.1, "y": 0.2 },
                "Other": { "x": 0.6, "y": 0.7 },
                "display1": { "x": 0.3, "y": 0.4 }
            } } }
            """);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();
        Assert.Equal(expectedStatus, result.Status);
        Assert.Null(result.Error);
        AssertPlacements(result.Settings);
        Assert.Contains("overlay.placements", result.Corrections);
        using JsonDocument normalized = JsonDocument.Parse(File.ReadAllBytes(SettingsPath));
        JsonElement writtenPlacements = normalized.RootElement.GetProperty("overlay").GetProperty("placements");
        Assert.Equal(2, writtenPlacements.EnumerateObject().Count());

        store.Save(result.Settings);
        SettingsLoadResult reloaded = store.Load();
        Assert.Equal(SettingsLoadStatus.Loaded, reloaded.Status);
        AssertPlacements(reloaded.Settings);
        Assert.False(File.Exists(store.BackupPath));
    }

    private static void AssertPlacements(AppSettings settings)
    {
        Dictionary<string, OverlayPlacement> placements = settings.Overlay.Placements;
        Assert.Equal(2, placements.Count);
        Assert.Same(StringComparer.OrdinalIgnoreCase, placements.Comparer);
        Assert.Equal(0.3, placements["DISPLAY1"].X);
        Assert.Equal(0.4, placements["DISPLAY1"].Y);
        Assert.Equal(0.6, placements["other"].X);
        Assert.Equal(0.7, placements["other"].Y);
    }

    private static void AssertRefusesBothWrites(SettingsStore store, int expectedVersion)
    {
        Assert.Equal(expectedVersion, Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings())).FileSchemaVersion);
        store.ScheduleSave(new AppSettings());
        Assert.Equal(expectedVersion, Assert.Throws<SettingsReadOnlyException>(store.Flush).FileSchemaVersion);
        Assert.False(store.HasPendingSave);
        Assert.False(File.Exists(store.BackupPath));
    }

    [Fact]
    public void Loading_a_missing_file_in_an_existing_directory_creates_nothing()
    {
        Directory.CreateDirectory(RoamingDirectory);
        using SettingsStore store = CreateStore();

        SettingsLoadResult result = store.Load();

        Assert.Equal(SettingsLoadStatus.Missing, result.Status);
        Assert.False(File.Exists(store.FilePath));
        Assert.False(File.Exists(store.LockPath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(RoamingDirectory));

        // An existing lock file is still taken (another store may be creating the file), never re-created.
        File.WriteAllBytes(store.LockPath, []);
        Assert.Equal(SettingsLoadStatus.Missing, store.Load().Status);
        Assert.Equal(new[] { store.LockPath }, Directory.GetFiles(RoamingDirectory));
    }

    [Fact]
    public void A_directory_at_the_settings_path_loads_read_only_with_or_without_a_lock_file()
    {
        Directory.CreateDirectory(SettingsPath);
        using SettingsStore store = CreateStore();

        SettingsLoadResult beforeLock = store.Load();
        Assert.False(File.Exists(store.LockPath));
        Assert.Throws<IOException>(() => store.Save(new AppSettings()));
        Assert.True(File.Exists(store.LockPath));
        SettingsLoadResult afterLock = store.Load();

        foreach (SettingsLoadResult result in new[] { beforeLock, afterLock })
        {
            Assert.Equal(SettingsLoadStatus.ReadOnly, result.Status);
            Assert.True(result.IsReadOnly);
            Assert.Null(result.Migration);
            Assert.Equal("A directory occupies the settings file path.", Assert.IsType<IOException>(result.Error).Message);
        }

        Assert.True(Directory.Exists(SettingsPath));
        Assert.Empty(Directory.EnumerateFileSystemEntries(SettingsPath));
    }

    [Fact]
    public void A_save_blocked_by_a_held_lock_waits_one_lock_timeout_and_dispose_does_not_wait_again()
    {
        TimeSpan lockTimeout = TimeSpan.FromMilliseconds(500);
        Directory.CreateDirectory(RoamingDirectory);
        var failures = new List<Exception>();
        TimeSpan saveElapsed;
        Stopwatch watch;
        using (var held = new FileStream(SettingsPath + ".lock", FileMode.OpenOrCreate, FileAccess.Read, FileShare.None))
        {
            watch = Stopwatch.StartNew();
            using (SettingsStore store = CreateStore(lockTimeout))
            {
                store.SaveFailed += (_, args) => failures.Add(args.Error);

                Assert.Throws<IOException>(() => store.Save(new AppSettings()));
                saveElapsed = watch.Elapsed;
                Assert.False(store.HasPendingSave);
            }

            watch.Stop();
        }

        Assert.True(saveElapsed >= lockTimeout * 0.9, $"Save gave up after {saveElapsed}.");
        Assert.True(watch.Elapsed < lockTimeout * 1.8, $"Save and dispose took {watch.Elapsed}.");
        Assert.Empty(failures);
        Assert.False(File.Exists(SettingsPath));
    }

    [Fact]
    public async Task A_refused_flush_keeps_a_snapshot_scheduled_while_it_waits_for_the_lock()
    {
        byte[] original = WriteFile("""{ "schemaVersion": 9 }""");
        using SettingsStore store = CreateStore();
        store.ScheduleSave(new AppSettings());
        Task<SettingsReadOnlyException> flushing;
        using (var held = new FileStream(store.LockPath, FileMode.OpenOrCreate, FileAccess.Read, FileShare.None))
        {
            flushing = Task.Run(() => Assert.Throws<SettingsReadOnlyException>(store.Flush), TestContext.Current.CancellationToken);
            Assert.True(SpinWait.SpinUntil(() => !store.HasPendingSave, TimeSpan.FromSeconds(5)));

            var latest = new AppSettings();
            latest.Captions.FontSize = 36;
            store.ScheduleSave(latest);
        }

        Assert.Equal(9, (await flushing).FileSchemaVersion);
        Assert.True(store.HasPendingSave);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        Assert.False(File.Exists(store.BackupPath));

        File.Delete(SettingsPath);
        store.Flush();
        Assert.Equal(36, store.Load().Settings.Captions.FontSize);
    }

    [Fact]
    public void A_scheduled_save_over_a_newer_file_is_reported_once_and_dropped()
    {
        byte[] original = WriteFile("""{ "schemaVersion": 9, "captions": { "fontSize": 30 } }""");
        var failures = new List<Exception>();
        using (SettingsStore store = CreateStore())
        {
            store.SaveFailed += (_, args) => failures.Add(args.Error);

            store.ScheduleSave(new AppSettings());
            _time.Advance(TimeSpan.FromMilliseconds(500));

            Assert.IsType<SettingsReadOnlyException>(Assert.Single(failures));
            Assert.False(store.HasPendingSave);
        }

        Assert.Single(failures);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        Assert.False(File.Exists(SettingsPath + ".bad"));
    }
}
