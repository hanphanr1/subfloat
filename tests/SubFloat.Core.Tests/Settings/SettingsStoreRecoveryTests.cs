using System.Text;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Settings;

[Collection(SettingsIoCollection.Name)]
public sealed class SettingsStoreRecoveryTests : IDisposable
{
    private const string FixtureMarker = "fixture-discarded-setting";
    private const UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private readonly TempDirectory _temp = new();
    private readonly ManualTimeProvider _time = new();

    private string SettingsPath => _temp.Combine("settings.json");

    public void Dispose() => _temp.Dispose();

    [Theory]
    [InlineData("truncated")]
    [InlineData("duplicate")]
    [InlineData("duplicate placement field")]
    [InlineData("duplicate unrelated placement ids")]
    [InlineData("trailing")]
    [InlineData("numeric string")]
    [InlineData("utf8 damage")]
    [InlineData("utf16 le damage")]
    [InlineData("utf16 be damage")]
    [InlineData("wrong type")]
    [InlineData("oversized")]
    [InlineData("older")]
    public void Known_damage_recovers_and_two_subsequent_sessions_can_load_and_write(string damage)
    {
        File.WriteAllBytes(SettingsPath, DamagedFile(damage));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(SettingsPath, OwnerReadWrite);
        }

        string backup;
        using (SettingsStore first = CreateStore())
        {
            SettingsLoadResult recovered = first.Load();
            Assert.Equal(SettingsLoadStatus.Recovered, recovered.Status);
            Assert.False(recovered.IsReadOnly);
            Assert.IsType<SettingsFormatException>(recovered.Error);
            Assert.Equal(28, recovered.Settings.Captions.FontSize);
            Assert.Equal(first.BackupPath, recovered.BackupPath);
            Assert.Equal(SettingsJson.Serialize(new AppSettings()), File.ReadAllText(SettingsPath));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(OwnerReadWrite, File.GetUnixFileMode(first.BackupPath));
                Assert.Equal(OwnerReadWrite, File.GetUnixFileMode(SettingsPath));
            }

            backup = File.ReadAllText(first.BackupPath);
            Assert.DoesNotContain(FixtureMarker, backup, StringComparison.Ordinal);
        }

        using (SettingsStore second = CreateStore())
        {
            SettingsLoadResult loaded = second.Load();
            Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
            Assert.Equal(28, loaded.Settings.Captions.FontSize);
            loaded.Settings.Captions.FontSize = 32;
            second.Save(loaded.Settings);
        }

        using (SettingsStore third = CreateStore())
        {
            SettingsLoadResult loaded = third.Load();
            Assert.Equal(SettingsLoadStatus.Loaded, loaded.Status);
            Assert.Equal(32, loaded.Settings.Captions.FontSize);
            loaded.Settings.Captions.FontSize = 36;
            third.ScheduleSave(loaded.Settings);
            third.Flush();
            Assert.False(third.HasPendingSave);
            Assert.Equal(36, SettingsJson.Deserialize(File.ReadAllText(SettingsPath)).Captions.FontSize);
            Assert.Equal(backup, File.ReadAllText(third.BackupPath));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Save_without_load_can_replace_a_damaged_file_with_a_verified_schema(bool scheduled)
    {
        File.WriteAllBytes(SettingsPath, DamagedFile("truncated"));
        using SettingsStore store = CreateStore();
        var settings = new AppSettings();
        settings.Captions.FontSize = 35;

        Write(store, settings, scheduled);

        Assert.False(store.HasPendingSave);
        Assert.Equal(35, store.Load().Settings.Captions.FontSize);
    }

    [Theory]
    [InlineData("", false, false)]
    [InlineData(" \t\r\n", true, false)]
    [InlineData(" \t\r\n", false, true)]
    public void Empty_and_whitespace_files_are_missing_and_save_normally(string content, bool scheduled, bool utf16)
    {
        File.WriteAllText(SettingsPath, content, utf16 ? Encoding.BigEndianUnicode : new UTF8Encoding(false));
        byte[] original = File.ReadAllBytes(SettingsPath);
        using SettingsStore store = CreateStore();

        SettingsLoadResult missing = store.Load();

        Assert.Equal(SettingsLoadStatus.Missing, missing.Status);
        Assert.False(missing.IsReadOnly);
        Assert.Null(missing.Error);
        Assert.Null(missing.BackupPath);
        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        var settings = new AppSettings();
        settings.Captions.FontSize = 35;
        Write(store, settings, scheduled);
        Assert.Equal(35, store.Load().Settings.Captions.FontSize);
        Assert.False(File.Exists(store.BackupPath));
    }

    [Theory]
    [InlineData("utf8", 32)]
    [InlineData("utf16 le", 32)]
    [InlineData("utf16 be", 32)]
    [InlineData("utf32 le", 28)]
    [InlineData("utf32 be", 28)]
    public void Newer_schema_is_preserved_across_load_and_both_save_paths(string encodingName, int expectedFontSize)
    {
        const string document = """{ "schemaVersion": 9, "captions": { "fontSize": 32 } }""";
        Encoding encoding = encodingName switch
        {
            "utf8" => new UTF8Encoding(false),
            "utf16 le" => Encoding.Unicode,
            "utf16 be" => Encoding.BigEndianUnicode,
            "utf32 le" => new UTF32Encoding(false, true),
            "utf32 be" => new UTF32Encoding(true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(encodingName)),
        };

        AssertPreserved([.. encoding.GetPreamble(), .. encoding.GetBytes(document)], 9, expectedFontSize);
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 1, "SchemaVersion": 9, "end": """, 9)]
    [InlineData("""{ "schemaVersion": 9, "SchemaVersion": "1", "end": """, 9)]
    [InlineData("""{ "schemaVersion": 1, "SchemaVersion": 9, "end": "\""", 9)]
    [InlineData("""{ "schemaVersion": 1, "extra": ], "SchemaVersion": 9 }""", 9)]
    [InlineData("""{ "schemaVersion": 1, "extra": true "SchemaVersion": 9 }""", 9)]
    [InlineData("""{ "schemaVersion": 1, "SchemaVersion": "unknown" }""", -1)]
    [InlineData("""{ "schemaVersion": 1, "SchemaVersion"::9 }""", -1)]
    [InlineData("""{ "schemaVersion": 1 /* unclosed comment""", -1)]
    [InlineData("""{ "schemaVersion": 1]""", -1)]
    [InlineData("""{ "schemaVersion": 1""", -1)]
    [InlineData("""{ "nested": { "schemaVersion": 1 }, "end": """, -1)]
    [InlineData("""{ "schemaVersion": 9.5 }""", -1)]
    [InlineData("""{ "schemaVersion": -1 }""", -1)]
    [InlineData("""{ "version": 1, "end": """, -1)]
    public void Damaged_files_keep_the_highest_credible_root_version_or_remain_indeterminate(string content, int version) =>
        AssertPreserved(Encoding.UTF8.GetBytes(content), version);

    [Theory]
    [InlineData("\", \"duplicate\": 1, \"Duplicate\": 2 }", -1)]
    [InlineData("\", \"nested\": { \"schemaVersion\": 1 }, \"truncated\": ", -1)]
    [InlineData("\", \"trailing\": true } garbage", -1)]
    [InlineData("\\ud800\" }", -1)]
    [InlineData("\", \"schemaVersion\": 1, \"SchemaVersion\": \"9\" }", 9)]
    public void Oversized_unverified_legacy_or_newer_files_are_preserved(string suffix, int version)
    {
        string content = "{\"pad\":\"" + new string('x', 2 * SettingsStore.MaxFileBytes) + suffix;
        AssertPreserved(Encoding.UTF8.GetBytes(content), version);
    }

    [Fact]
    public void Root_version_is_found_after_nesting_deeper_than_the_binding_limit()
    {
        string content = "{\"pad\":" + new string('[', 201) + "{\"schemaVersion\":99}" + new string(']', 201)
            + ",\"schemaVersion\":9}";
        AssertPreserved(Encoding.UTF8.GetBytes(content), 9);
    }

    [Theory]
    [InlineData("mismatched closer", false)]
    [InlineData("mismatched closer", true)]
    [InlineData("missing closer", false)]
    [InlineData("missing closer", true)]
    [InlineData("untracked depth", false)]
    [InlineData("untracked depth", true)]
    [InlineData("stray closer", false)]
    [InlineData("stray closer", true)]
    public void Broken_nesting_after_an_editable_version_remains_indeterminate(string damage, bool oversized) =>
        AssertPreserved(BrokenNestingFile(damage, oversized), -1);

    [Theory]
    [InlineData("mismatched closer", false)]
    [InlineData("mismatched closer", true)]
    [InlineData("missing closer", false)]
    [InlineData("missing closer", true)]
    [InlineData("untracked depth", false)]
    [InlineData("untracked depth", true)]
    [InlineData("stray closer", false)]
    [InlineData("stray closer", true)]
    public void Save_without_load_refuses_a_file_with_broken_nesting_after_an_editable_version(string damage, bool oversized)
    {
        byte[] original = BrokenNestingFile(damage, oversized);
        File.WriteAllBytes(SettingsPath, original);
        using SettingsStore store = CreateStore();

        Assert.Equal(-1, Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings())).FileSchemaVersion);

        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
        Assert.False(File.Exists(store.BackupPath));
    }

    [Fact]
    public void A_newer_root_version_after_broken_nesting_is_still_identified_when_oversized()
    {
        string content = "{\"schemaVersion\": 1, \"pad\": \"" + new string('x', 2 * SettingsStore.MaxFileBytes)
            + "\", \"extra\": ], \"SchemaVersion\": 9 }";
        AssertPreserved(Encoding.UTF8.GetBytes(content), 9);
    }

    [Theory]
    [InlineData("00FF000102FE")]
    [InlineData("EFBB")]
    [InlineData("FFFE00")]
    [InlineData("0000FE")]
    [InlineData("7B22736368656D6156657273696F6E22FF3A317D")] // invalid byte before the colon
    [InlineData("7B22736368656D6156657273696F6E223AC0317D")] // invalid byte before the digit
    [InlineData("7B22736368656D6156657273696F6E223A31FF7D")] // invalid byte after the digit
    public void Unknown_bytes_and_damaged_version_tokens_remain_indeterminate(string hex) =>
        AssertPreserved(Convert.FromHexString(hex), -1);

    [Fact]
    public void A_newer_schema_after_invalid_utf8_remains_identifiable()
    {
        byte[] original = [.. Encoding.UTF8.GetBytes("""{ "bad": "x"""), 0xFF,
            .. Encoding.UTF8.GetBytes("\", \"schemaVersion\": 9 }")];
        AssertPreserved(original, 9);
    }

    [Fact]
    public void An_unpublishable_recovery_backup_keeps_the_damaged_source()
    {
        byte[] original = DamagedFile("truncated");
        File.WriteAllBytes(SettingsPath, original);
        using (SettingsStore store = CreateStore())
        {
            Directory.CreateDirectory(store.BackupPath);
            SettingsLoadResult result = store.Load();
            Assert.Equal(SettingsLoadStatus.Recovered, result.Status);
            Assert.False(result.IsReadOnly);
            Assert.Null(result.BackupPath);
            Assert.False(store.HasPendingSave);
        }

        Assert.Equal(original, File.ReadAllBytes(SettingsPath));
    }

    private SettingsStore CreateStore() => new(SettingsPath, timeProvider: _time);

    private void AssertPreserved(byte[] original, int version, int expectedFontSize = 28)
    {
        File.WriteAllBytes(SettingsPath, original);
        using SettingsStore store = CreateStore();
        SettingsLoadResult loaded = store.Load();
        Assert.Equal(SettingsLoadStatus.ReadOnly, loaded.Status);
        Assert.True(loaded.IsReadOnly);
        Assert.Equal(version == -1 ? null : version, loaded.Migration?.FromVersion);
        Assert.Equal(expectedFontSize, loaded.Settings.Captions.FontSize);
        Assert.Null(loaded.BackupPath);
        AssertUntouched();

        Assert.Equal(version, Assert.Throws<SettingsReadOnlyException>(() => store.Save(new AppSettings())).FileSchemaVersion);
        AssertUntouched();

        store.ScheduleSave(new AppSettings());
        Assert.Equal(version, Assert.Throws<SettingsReadOnlyException>(store.Flush).FileSchemaVersion);
        Assert.False(store.HasPendingSave);
        store.Dispose();
        AssertUntouched();

        void AssertUntouched()
        {
            Assert.Equal(original, File.ReadAllBytes(SettingsPath));
            Assert.False(File.Exists(store.BackupPath));
        }
    }

    private static void Write(SettingsStore store, AppSettings settings, bool scheduled)
    {
        if (scheduled)
        {
            store.ScheduleSave(settings);
            store.Flush();
        }
        else
        {
            store.Save(settings);
        }
    }

    private static byte[] DamagedFile(string damage)
    {
        string prefix = $$"""{"apiKey":"{{FixtureMarker}}","schemaVersion":""";
        return damage switch
        {
            "truncated" => Encoding.UTF8.GetBytes(prefix + """1,"captions":"""),
            "duplicate" => Encoding.UTF8.GetBytes(prefix + """1,"ui":{"language":"vi","Language":"en"}}"""),
            "duplicate placement field" => Encoding.UTF8.GetBytes(prefix + """1,"overlay":{"placements":{"D":{"x":0.1,"X":0.2}}}}"""),
            "duplicate unrelated placement ids" => Encoding.UTF8.GetBytes(prefix + """1,"future":{"overlay":{"placements":{"D":1,"d":2}}}}"""),
            "trailing" => Encoding.UTF8.GetBytes(prefix + "1} trailing garbage"),
            "numeric string" => Encoding.UTF8.GetBytes(prefix + "\"1\"}"),
            "utf8 damage" => [.. Encoding.UTF8.GetBytes("""{"damaged":"x"""), 0xFF,
                .. Encoding.UTF8.GetBytes("\",\"schemaVersion\":1}")],
            "utf16 le damage" => DamagedUtf16(Encoding.Unicode, [0x00, 0xD8]),
            "utf16 be damage" => DamagedUtf16(Encoding.BigEndianUnicode, [0xD8, 0x00]),
            "wrong type" => Encoding.UTF8.GetBytes(prefix + """1,"ui":{"language":42}}"""),
            "oversized" => Encoding.UTF8.GetBytes(prefix + "1,\"pad\":\""
                + new string('x', 2 * SettingsStore.MaxFileBytes) + "\"}"),
            "older" => Encoding.UTF8.GetBytes(prefix + "0,"),
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
    }

    private static byte[] BrokenNestingFile(string damage, bool oversized)
    {
        string rest = damage switch
        {
            "mismatched closer" => "\"a\": [ { \"x\": 1 ], \"schemaVersion\": 9 }",
            "missing closer" => "\"a\": [ \"schemaVersion\": 9 }",
            "untracked depth" => "\"a\": " + new string('[', 1025) + new string(']', 1024) + ", \"schemaVersion\": 9 }",
            "stray closer" => "\"a\": 1]",
            _ => throw new ArgumentOutOfRangeException(nameof(damage)),
        };
        string pad = oversized ? "\"pad\": \"" + new string('x', 2 * SettingsStore.MaxFileBytes) + "\", " : "";
        return Encoding.UTF8.GetBytes("{\"schemaVersion\": 1, " + pad + rest);
    }

    private static byte[] DamagedUtf16(Encoding encoding, byte[] unpairedSurrogate) =>
        [.. encoding.GetPreamble(), .. encoding.GetBytes("""{"damaged":"x"""), .. unpairedSurrogate,
            .. encoding.GetBytes("\",\"schemaVersion\":1}")];
}
