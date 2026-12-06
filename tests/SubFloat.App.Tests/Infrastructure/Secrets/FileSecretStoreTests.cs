using System.IO;
using System.Security.Cryptography;
using System.Text;
using SubFloat.App.Infrastructure.Secrets;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure.Secrets;

/// <summary>
/// Cross-platform behaviour of the encrypted secret file. A deterministic fake protector stands in for DPAPI here;
/// the real DPAPI round trip runs on Windows in <see cref="DpapiSecretProtectorWindowsTests"/>.
/// </summary>
public sealed class FileSecretStoreTests
{
    private const string SampleKey = "fixture.key.0123456789.not-real";

    [Fact]
    public void Set_then_TryGet_round_trips_through_the_protector_and_a_fresh_instance()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var protector = new ReversibleTestProtector();

        var store = new FileSecretStore(file, protector);
        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));

        var reopened = new FileSecretStore(file, protector);
        Assert.True(reopened.TryGet(SecretNames.TranslationApiKey, out Secret? secret));
        Assert.Equal(SampleKey, secret!.Reveal());
        Assert.True(reopened.Contains(SecretNames.TranslationApiKey));
        Assert.True(protector.ProtectCalls >= 1);
        Assert.True(protector.UnprotectCalls >= 1);
    }

    [Fact]
    public void Secret_file_never_contains_the_plaintext_in_any_common_encoding()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));

        byte[] bytes = File.ReadAllBytes(file);
        Assert.NotEmpty(bytes);
        AssertNotContained(bytes, Encoding.UTF8.GetBytes(SampleKey));
        AssertNotContained(bytes, Encoding.Unicode.GetBytes(SampleKey));
        AssertNotContained(bytes, Encoding.UTF8.GetBytes(Convert.ToBase64String(Encoding.UTF8.GetBytes(SampleKey))));
        AssertNotContained(bytes, Encoding.UTF8.GetBytes(SecretNames.TranslationApiKey));
    }

    [Fact]
    public void Secret_is_absent_from_settings_json_written_next_to_it()
    {
        using var dir = new TestTempDirectory();
        var paths = AppPaths.Resolve(dir.Path, dataDirOverride: dir.Path);
        var store = new FileSecretStore(paths.SecretsFile, new ReversibleTestProtector());
        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));

        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.Endpoint.BaseUrl = "https://api.example.test/v1";
        settings.Translation.Endpoint.Model = "fictional-model";
        settings.Translation.ConsentGiven = true;
        new SettingsStore(paths.SettingsFile).Save(settings);

        string json = File.ReadAllText(paths.SettingsFile);
        Assert.DoesNotContain(SampleKey, json, StringComparison.Ordinal);
        Assert.NotEqual(Path.GetFullPath(paths.SettingsFile), Path.GetFullPath(paths.SecretsFile));
    }

    [Fact]
    public void Removing_the_last_secret_deletes_the_file()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());
        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        Assert.True(File.Exists(file));

        Assert.True(store.Remove(SecretNames.TranslationApiKey));

        Assert.False(File.Exists(file));
        Assert.False(store.Contains(SecretNames.TranslationApiKey));
        Assert.False(store.TryGet(SecretNames.TranslationApiKey, out _));
        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Removing_one_of_two_secrets_keeps_the_other_and_the_file()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());
        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        store.Set("other.secret", new Secret("value-two"));

        Assert.True(store.Remove(SecretNames.TranslationApiKey));

        Assert.True(File.Exists(file));
        var reopened = new FileSecretStore(file, new ReversibleTestProtector());
        Assert.False(reopened.Contains(SecretNames.TranslationApiKey));
        Assert.True(reopened.TryGet("other.secret", out Secret? other));
        Assert.Equal("value-two", other!.Reveal());
    }

    [Fact]
    public void Remove_of_a_missing_secret_returns_false_and_creates_no_file()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        Assert.False(store.Remove(SecretNames.TranslationApiKey));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Replacing_a_secret_overwrites_it()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());
        store.Set(SecretNames.TranslationApiKey, new Secret("first-key-value"));
        store.Set(SecretNames.TranslationApiKey, new Secret("second-key-value"));

        var reopened = new FileSecretStore(file, new ReversibleTestProtector());
        Assert.True(reopened.TryGet(SecretNames.TranslationApiKey, out Secret? secret));
        Assert.Equal("second-key-value", secret!.Reveal());
    }

    [Fact]
    public void Construction_does_no_file_io_until_first_use()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        File.WriteAllBytes(file, [1, 2, 3]);
        var protector = new ReversibleTestProtector();

        _ = new FileSecretStore(file, protector);

        Assert.Equal(0, protector.UnprotectCalls);
        Assert.Equal(0, protector.ProtectCalls);
    }

    [Fact]
    public void Unreadable_file_reads_as_empty_without_throwing_and_is_replaced_on_next_set()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var writer = new FileSecretStore(file, new ReversibleTestProtector());
        writer.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));

        var otherUser = new FileSecretStore(file, new FailingUnprotectProtector());
        Assert.False(otherUser.TryGet(SecretNames.TranslationApiKey, out _));
        Assert.False(otherUser.Contains(SecretNames.TranslationApiKey));

        otherUser.Set(SecretNames.TranslationApiKey, new Secret("replacement-key"));
        var reader = new FileSecretStore(file, new ReversibleTestProtector());
        Assert.True(reader.TryGet(SecretNames.TranslationApiKey, out Secret? replaced));
        Assert.Equal("replacement-key", replaced!.Reveal());
    }

    [Fact]
    public void Remove_on_an_unreadable_file_deletes_it()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        File.WriteAllBytes(file, Encoding.UTF8.GetBytes("garbage that is not a secret file"));
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        Assert.False(store.Remove(SecretNames.TranslationApiKey));

        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Oversized_file_is_not_read()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        File.WriteAllBytes(file, new byte[FileSecretStore.MaxFileBytes + 1]);
        var protector = new ReversibleTestProtector();
        var store = new FileSecretStore(file, protector);

        Assert.False(store.Contains(SecretNames.TranslationApiKey));
        Assert.Equal(0, protector.UnprotectCalls);
    }

    [Fact]
    public void Oversized_secret_is_rejected_without_touching_the_file()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        Assert.Throws<ArgumentException>(() =>
            store.Set(SecretNames.TranslationApiKey, new Secret(new string('k', FileSecretStore.MaxSecretChars + 1))));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Failed_write_keeps_previous_state_and_leaves_no_temp_file()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var protector = new ReversibleTestProtector();
        var store = new FileSecretStore(file, protector);
        store.Set(SecretNames.TranslationApiKey, new Secret("kept-key-value"));

        protector.FailNextProtect = true;
        Assert.ThrowsAny<Exception>(() => store.Set(SecretNames.TranslationApiKey, new Secret("lost-key-value")));

        Assert.True(store.TryGet(SecretNames.TranslationApiKey, out Secret? kept));
        Assert.Equal("kept-key-value", kept!.Reveal());
        Assert.Single(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Errors_and_ToString_never_carry_the_secret()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var protector = new ReversibleTestProtector { FailNextProtect = true };
        var store = new FileSecretStore(file, protector);

        Exception ex = Assert.ThrowsAny<Exception>(() => store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey)));

        Assert.DoesNotContain(SampleKey, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(SampleKey, store.ToString()!, StringComparison.Ordinal);
        Assert.DoesNotContain(file, store.ToString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Concurrent_set_and_get_stay_consistent()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task[] tasks = Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (int n = 0; n < 20; n++)
            {
                store.Set($"name.{i}", new Secret($"value-{i}-{n}"));
                Assert.True(store.TryGet($"name.{i}", out Secret? s));
                Assert.StartsWith($"value-{i}-", s!.Reveal(), StringComparison.Ordinal);
            }
        }, cts.Token)).ToArray();

        await Task.WhenAll(tasks).WaitAsync(cts.Token);

        var reopened = new FileSecretStore(file, new ReversibleTestProtector());
        for (int i = 0; i < 8; i++)
        {
            Assert.True(reopened.TryGet($"name.{i}", out Secret? s));
            Assert.Equal($"value-{i}-19", s!.Reveal());
        }
    }

    [Fact]
    public void Store_filled_to_every_documented_limit_reads_back_after_reopen()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());
        string value = new('\u5024', FileSecretStore.MaxSecretChars); // 3 UTF-8 bytes per character: the worst case.

        for (int i = 0; i < FileSecretStore.MaxEntries; i++)
        {
            store.Set(LongName(i), new Secret(value));
        }

        Assert.True(new FileInfo(file).Length <= FileSecretStore.MaxFileBytes);
        var reopened = new FileSecretStore(file, new ReversibleTestProtector());
        for (int i = 0; i < FileSecretStore.MaxEntries; i++)
        {
            Assert.True(reopened.TryGet(LongName(i), out Secret? secret));
            Assert.Equal(value, secret!.Reveal());
        }
    }

    [Fact]
    public void Write_that_would_exceed_the_file_cap_is_refused_before_touching_the_file()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var protector = new InflatingProtector();
        var store = new FileSecretStore(file, protector);
        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        byte[] before = File.ReadAllBytes(file);

        protector.Inflate = true;
        Assert.Throws<InvalidOperationException>(() => store.Set("other.name", new Secret("other-value")));

        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Single(Directory.GetFiles(dir.Path));
        Assert.False(store.Contains("other.name"));
        Assert.True(store.TryGet(SecretNames.TranslationApiKey, out Secret? kept));
        Assert.Equal(SampleKey, kept!.Reveal());
        Assert.True(new FileSecretStore(file, new InflatingProtector()).Contains(SecretNames.TranslationApiKey));
    }

    [Fact]
    public void Remove_before_the_settings_folder_exists_returns_false_without_throwing()
    {
        using var dir = new TestTempDirectory();
        string file = Path.Combine(dir.Path, "not-created-yet", "deeper", "secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        Assert.False(store.Remove(SecretNames.TranslationApiKey));
        Assert.False(store.Contains(SecretNames.TranslationApiKey));
        Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
    }

    [Fact]
    public void File_busy_on_first_read_is_read_again_once_released_and_is_never_overwritten_or_deleted_meanwhile()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        new FileSecretStore(file, new ReversibleTestProtector()).Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        byte[] before = File.ReadAllBytes(file);
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(store.Contains(SecretNames.TranslationApiKey));
            Assert.False(store.TryGet(SecretNames.TranslationApiKey, out _));
            Assert.False(store.Remove(SecretNames.TranslationApiKey));
            Assert.Throws<IOException>(() => store.Set("other.name", new Secret("other-value")));
        }

        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.True(store.TryGet(SecretNames.TranslationApiKey, out Secret? secret));
        Assert.Equal(SampleKey, secret!.Reveal());
    }

    [Fact]
    public void Payload_with_a_repeated_name_is_unreadable()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        WriteSealed(file, Payload(("a.name", "first-value"), ("a.name", "second-value")));
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        Assert.False(store.Contains("a.name"));
        Assert.False(store.Remove("a.name"));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Payload_with_invalid_utf8_is_unreadable()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        byte[] payload = Payload(("a.name", "abc"));
        payload[^1] = 0xFF; // "c" becomes a byte that is never valid UTF-8.
        WriteSealed(file, payload);

        Assert.False(new FileSecretStore(file, new ReversibleTestProtector()).Contains("a.name"));
    }

    [Fact]
    public void Payload_value_longer_than_the_character_limit_is_unreadable()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        WriteSealed(file, Payload(("a.name", new string('v', FileSecretStore.MaxSecretChars + 1))));

        Assert.False(new FileSecretStore(file, new ReversibleTestProtector()).Contains("a.name"));
    }

    [Fact]
    public void Removing_the_last_secret_also_clears_temp_files_left_by_an_interrupted_write()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new ReversibleTestProtector());
        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));
        File.WriteAllBytes(file + ".0123456789abcdef.tmp", [1, 2, 3]);

        Assert.True(store.Remove(SecretNames.TranslationApiKey));

        Assert.Empty(Directory.GetFiles(dir.Path));
    }

    [Fact]
    public void Write_uses_a_fresh_temp_name_and_never_opens_a_file_already_at_the_old_fixed_temp_path()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        string squatter = file + ".tmp";
        File.WriteAllBytes(squatter, [9, 9, 9]);
        var store = new FileSecretStore(file, new ReversibleTestProtector());

        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));

        Assert.Equal([9, 9, 9], File.ReadAllBytes(squatter));
        Assert.Equal(new[] { file, squatter }.Order(StringComparer.Ordinal), Directory.GetFiles(dir.Path).Order(StringComparer.Ordinal));
        Assert.True(new FileSecretStore(file, new ReversibleTestProtector()).TryGet(SecretNames.TranslationApiKey, out Secret? read));
        Assert.Equal(SampleKey, read!.Reveal());
    }

    private static string LongName(int index) => $"n{index:D2}.".PadRight(FileSecretStore.MaxNameChars, '\u540d');

    private static byte[] Payload(params (string Name, string Value)[] entries)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(entries.Length);
        foreach ((string name, string value) in entries)
        {
            byte[] n = Encoding.UTF8.GetBytes(name);
            byte[] v = Encoding.UTF8.GetBytes(value);
            writer.Write(n.Length);
            writer.Write(n);
            writer.Write(v.Length);
            writer.Write(v);
        }

        writer.Flush();
        return buffer.ToArray();
    }

    private static void WriteSealed(string file, byte[] payload) =>
        File.WriteAllBytes(file, [.. "SFSE"u8, 1, .. new ReversibleTestProtector().Protect(payload)]);

    private static void AssertNotContained(byte[] haystack, byte[] needle) =>
        Assert.True(haystack.AsSpan().IndexOf(needle) < 0, "Secret file contains a plaintext fragment.");

    /// <summary>Deterministic stand-in for DPAPI: a keyed XOR plus reversal, so the output is never the input.</summary>
    internal sealed class ReversibleTestProtector : ISecretProtector
    {
        private int _protectCalls;
        private int _unprotectCalls;

        public int ProtectCalls => Volatile.Read(ref _protectCalls);

        public int UnprotectCalls => Volatile.Read(ref _unprotectCalls);

        public bool FailNextProtect { get; set; }

        public byte[] Protect(byte[] plaintext)
        {
            Interlocked.Increment(ref _protectCalls);
            if (FailNextProtect)
            {
                FailNextProtect = false;
                throw new CryptographicException("Simulated protection failure.");
            }

            return Transform(plaintext);
        }

        public byte[] Unprotect(byte[] protectedData)
        {
            Interlocked.Increment(ref _unprotectCalls);
            return Transform(protectedData);
        }

        private static byte[] Transform(byte[] input)
        {
            byte[] output = new byte[input.Length];
            for (int i = 0; i < input.Length; i++)
            {
                output[input.Length - 1 - i] = (byte)(input[i] ^ 0xA7);
            }

            return output;
        }
    }

    /// <summary>Protector whose output can be made to grow past the file cap (a stand-in for protector overhead).</summary>
    internal sealed class InflatingProtector : ISecretProtector
    {
        private readonly ReversibleTestProtector _inner = new();

        public bool Inflate { get; set; }

        public byte[] Protect(byte[] plaintext)
        {
            byte[] sealedBytes = _inner.Protect(plaintext);
            return Inflate ? [.. sealedBytes, .. new byte[FileSecretStore.MaxFileBytes]] : sealedBytes;
        }

        public byte[] Unprotect(byte[] protectedData) => _inner.Unprotect(protectedData);
    }

    /// <summary>Simulates a file written by another Windows user: DPAPI refuses to decrypt it.</summary>
    internal sealed class FailingUnprotectProtector : ISecretProtector
    {
        private readonly ReversibleTestProtector _inner = new();

        public byte[] Protect(byte[] plaintext) => _inner.Protect(plaintext);

        public byte[] Unprotect(byte[] protectedData) =>
            throw new CryptographicException("Simulated: key not valid for use in specified state.");
    }
}
