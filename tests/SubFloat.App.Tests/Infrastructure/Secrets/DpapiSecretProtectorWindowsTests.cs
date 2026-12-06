using System.IO;
using System.Security.Cryptography;
using System.Text;
using SubFloat.App.Infrastructure.Secrets;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Infrastructure.Secrets;

/// <summary>Real Windows DPAPI (CurrentUser scope + app entropy) behind <see cref="FileSecretStore"/>. Runs on CI Windows.</summary>
public sealed class DpapiSecretProtectorWindowsTests
{
    private const string SampleKey = "fixture.dpapi.roundtrip.not-real";

    [Fact]
    public void Protect_then_Unprotect_round_trips_and_ciphertext_differs_from_plaintext()
    {
        var protector = new DpapiSecretProtector();
        byte[] plain = Encoding.UTF8.GetBytes(SampleKey);

        byte[] sealedBytes = protector.Protect(plain);
        byte[] opened = protector.Unprotect(sealedBytes);

        Assert.Equal(plain, opened);
        Assert.True(sealedBytes.AsSpan().IndexOf(plain) < 0);
    }

    [Fact]
    public void Tampered_ciphertext_is_refused()
    {
        var protector = new DpapiSecretProtector();
        byte[] sealedBytes = protector.Protect(Encoding.UTF8.GetBytes(SampleKey));
        sealedBytes[^1] ^= 0xFF;

        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(sealedBytes));
    }

    [Fact]
    public void Store_round_trips_through_dpapi_and_file_is_not_plaintext()
    {
        using var dir = new TestTempDirectory();
        string file = dir.Combine("secrets.dat");
        var store = new FileSecretStore(file, new DpapiSecretProtector());

        store.Set(SecretNames.TranslationApiKey, new Secret(SampleKey));

        byte[] bytes = File.ReadAllBytes(file);
        Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(SampleKey)) < 0);
        Assert.True(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(SampleKey)) < 0);

        var reopened = new FileSecretStore(file, new DpapiSecretProtector());
        Assert.True(reopened.TryGet(SecretNames.TranslationApiKey, out Secret? secret));
        Assert.Equal(SampleKey, secret!.Reveal());

        Assert.True(reopened.Remove(SecretNames.TranslationApiKey));
        Assert.False(File.Exists(file));
    }
}
