using SubFloat.App.Features.Tray;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Tray;

public sealed class RemoteEndpointIndicatorTests
{
    [Fact]
    public void Local_provider_is_never_reported_as_remote()
    {
        var settings = new TranslationSettings
        {
            Provider = TranslationProvider.Local,
            ConsentGiven = true,
            Endpoint = new TranslationEndpoint { BaseUrl = "https://api.example.com/v1" },
        };

        Assert.False(RemoteEndpointIndicator.IsNonLoopbackActive(settings));
    }

    [Fact]
    public void OpenAiCompatible_without_consent_or_url_is_not_active()
    {
        var noConsent = new TranslationSettings
        {
            Provider = TranslationProvider.OpenAiCompatible,
            ConsentGiven = false,
            Endpoint = new TranslationEndpoint { BaseUrl = "https://api.example.com/v1" },
        };

        var emptyUrl = new TranslationSettings
        {
            Provider = TranslationProvider.OpenAiCompatible,
            ConsentGiven = true,
            Endpoint = new TranslationEndpoint { BaseUrl = "   " },
        };

        var invalidUrl = new TranslationSettings
        {
            Provider = TranslationProvider.OpenAiCompatible,
            ConsentGiven = true,
            Endpoint = new TranslationEndpoint { BaseUrl = "https://user:pass@api.example.com/v1" },
        };

        Assert.False(RemoteEndpointIndicator.IsNonLoopbackActive(noConsent));
        Assert.False(RemoteEndpointIndicator.IsNonLoopbackActive(emptyUrl));
        Assert.False(RemoteEndpointIndicator.IsNonLoopbackActive(invalidUrl));
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434/v1")]
    [InlineData("http://127.0.0.42:8080/v1")]
    [InlineData("http://127.1:8080/v1")]
    [InlineData("http://2130706433:8080/v1")]
    [InlineData("http://localhost:11434/v1")]
    [InlineData("http://LOCALHOST:1234/v1")]
    [InlineData("http://[::1]:11434/v1")]
    [InlineData("http://[0:0:0:0:0:0:0:1]:8080/v1")]
    [InlineData("https://127.0.0.1/v1")]
    [InlineData("http://[::ffff:127.0.0.1]:8080/v1")]
    [InlineData("http://[::ffff:7f00:1]:8080/v1")]
    public void Loopback_endpoints_do_not_trigger_remote_indicator(string baseUrl)
    {
        var settings = new TranslationSettings
        {
            Provider = TranslationProvider.OpenAiCompatible,
            ConsentGiven = true,
            Endpoint = new TranslationEndpoint { BaseUrl = baseUrl },
        };

        Assert.False(RemoteEndpointIndicator.IsNonLoopbackActive(settings));
    }

    [Theory]
    [InlineData("https://api.example.com/v1")]
    [InlineData("https://translate.contoso.invalid/v1")]
    [InlineData("https://api.localhost/v1")]
    [InlineData("http://localhost.:8080/v1")]
    [InlineData("https://127.0.0.1.nip.io/v1")]
    [InlineData("http://0.0.0.0:8080/v1")]
    [InlineData("http://[::]:8080/v1")]
    [InlineData("http://[fe80::1]:8080/v1")]
    [InlineData("http://192.168.1.10:1234/v1")]
    [InlineData("http://10.0.0.5:11434/v1")]
    [InlineData("https://203.0.113.10/v1")]
    public void Non_loopback_consented_endpoints_trigger_remote_indicator(string baseUrl)
    {
        var settings = new TranslationSettings
        {
            Provider = TranslationProvider.OpenAiCompatible,
            ConsentGiven = true,
            Endpoint = new TranslationEndpoint { BaseUrl = baseUrl },
        };

        Assert.True(RemoteEndpointIndicator.IsNonLoopbackActive(settings));
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://api.example.com/v1")]
    public void Disallowed_or_unparseable_urls_are_not_active(string baseUrl)
    {
        var settings = new TranslationSettings
        {
            Provider = TranslationProvider.OpenAiCompatible,
            ConsentGiven = true,
            Endpoint = new TranslationEndpoint { BaseUrl = baseUrl },
        };

        Assert.False(RemoteEndpointIndicator.IsNonLoopbackActive(settings));
    }
}
