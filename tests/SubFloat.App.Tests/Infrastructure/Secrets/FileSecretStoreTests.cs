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

    /// <summary>Simulates a file written by another Windows user: DPAPI refuses to decrypt it.</summary>
    internal sealed class FailingUnprotectProtector : ISecretProtector
    {
        private readonly ReversibleTestProtector _inner = new();

        public byte[] Protect(byte[] plaintext) => _inner.Protect(plaintext);

        public byte[] Unprotect(byte[] protectedData) =>
            throw new CryptographicException("Simulated: key not valid for use in specified state.");
    }
}
