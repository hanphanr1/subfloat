using System.Net;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Remote;

public sealed class EndpointAddressPolicyTests
{
    [Theory]
    [InlineData("http://127.0.0.1:11434", "http://127.0.0.1:11434/chat/completions")]
    [InlineData("http://127.0.0.1:11434/", "http://127.0.0.1:11434/chat/completions")]
    [InlineData("http://127.0.0.1:11434/v1", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("http://127.0.0.1:11434/v1/", "http://127.0.0.1:11434/v1/chat/completions")]
    [InlineData("http://192.168.1.10:1234", "http://192.168.1.10:1234/chat/completions")]
    [InlineData("https://api.example.com/v1", "https://api.example.com/v1/chat/completions")]
    public void BuildChatCompletionsUri_accepts_valid_base_urls(string baseUrl, string expected)
    {
        Uri result = EndpointAddressPolicy.BuildChatCompletionsUri(baseUrl);
        Assert.Equal(expected, result.AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://127.0.0.1:11434/v1")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:pass@api.example.com/v1")]
    [InlineData("https://api.example.com/v1?api_key=secret")]
    [InlineData("https://api.example.com/v1#fragment")]
    [InlineData("/v1/chat/completions")]
    public void BuildChatCompletionsUri_rejects_disallowed_urls(string baseUrl)
    {
        RemoteTranslationException ex = Assert.Throws<RemoteTranslationException>(
            () => EndpointAddressPolicy.BuildChatCompletionsUri(baseUrl));
        Assert.Equal(RemoteTranslationErrorKind.InvalidConfiguration, ex.ErrorKind);
    }

    [Theory]
    [InlineData("http://127.0.0.1:11434")]
    [InlineData("http://127.255.0.1:8080")]
    [InlineData("http://192.168.1.10:1234")]
    [InlineData("http://10.0.0.5:8080")]
    [InlineData("http://172.16.0.1:8080")]
    [InlineData("http://172.31.255.254:8080")]
    [InlineData("http://[::1]:11434")]
    [InlineData("http://[fc00::1]:11434")]
    [InlineData("http://[fd12:3456::1]:11434")]
    [InlineData("http://[::ffff:127.0.0.1]:11434")]
    [InlineData("http://[::ffff:192.168.1.10]:1234")]
    [InlineData("https://example.com/v1")]
    public async Task ValidateEndpointAsync_accepts_https_and_loopback_or_private_http(string baseUrl)
    {
        Uri uri = EndpointAddressPolicy.BuildChatCompletionsUri(baseUrl);
        var resolver = new ScriptedAddressResolver(_ => [IPAddress.Parse("93.184.216.34")]);

        await EndpointAddressPolicy.ValidateEndpointAsync(uri, resolver, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("http://example.com")]
    [InlineData("http://example.com/v1")]
    [InlineData("http://93.184.216.34:80")]
    [InlineData("http://8.8.8.8:8080")]
    [InlineData("http://172.15.255.255:8080")]
    [InlineData("http://172.32.0.1:8080")]
    [InlineData("http://169.254.169.254")]
    [InlineData("http://0.0.0.0:8080")]
    [InlineData("http://[::]:8080")]
    [InlineData("http://[fe80::1]:8080")]
    [InlineData("http://[::ffff:8.8.8.8]:8080")]
    [InlineData("http://[2001:db8::1]:8080")]
    public async Task ValidateEndpointAsync_rejects_public_or_non_private_http(string baseUrl)
    {
        Uri uri = EndpointAddressPolicy.BuildChatCompletionsUri(baseUrl);
        var resolver = new ScriptedAddressResolver(_ => [IPAddress.Parse("93.184.216.34")]);

        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await EndpointAddressPolicy.ValidateEndpointAsync(uri, resolver, TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.InsecureEndpoint, ex.ErrorKind);
    }

    [Fact]
    public async Task ValidateEndpointAsync_evaluates_policy_on_resolved_addresses()
    {
        Uri uri = EndpointAddressPolicy.BuildChatCompletionsUri("http://local-llm.internal:11434/v1");

        var privateResolver = new ScriptedAddressResolver(_ => [IPAddress.Parse("192.168.1.10")]);
        IPAddress[] resolved = await EndpointAddressPolicy.ValidateEndpointAsync(uri, privateResolver, TestContext.Current.CancellationToken);
        Assert.Single(resolved, IPAddress.Parse("192.168.1.10"));

        // Mixed private + public resolution must be rejected because a connect could pick the public IP.
        var mixedResolver = new ScriptedAddressResolver(_ => [IPAddress.Parse("192.168.1.10"), IPAddress.Parse("93.184.216.34")]);
        RemoteTranslationException mixedEx = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await EndpointAddressPolicy.ValidateEndpointAsync(uri, mixedResolver, TestContext.Current.CancellationToken));
        Assert.Equal(RemoteTranslationErrorKind.InsecureEndpoint, mixedEx.ErrorKind);

        // Empty DNS resolution cannot prove private/loopback and must be rejected.
        var emptyResolver = new ScriptedAddressResolver(_ => []);
        RemoteTranslationException emptyEx = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await EndpointAddressPolicy.ValidateEndpointAsync(uri, emptyResolver, TestContext.Current.CancellationToken));
        Assert.Equal(RemoteTranslationErrorKind.InsecureEndpoint, emptyEx.ErrorKind);
    }

    [Fact]
    public async Task Owned_transport_revalidates_every_new_connection_and_blocks_dns_rebinding_to_public_ip()
    {
        await using var server = new LoopbackTestServer((_, _) =>
            Task.FromResult(new TestHttpResponse(200, "OK", """{"choices":[{"message":{"content":"Xin chào thế giới."}}]}""")));

        int lookupCount = 0;
        var rebindingResolver = new ScriptedAddressResolver(_ =>
            Interlocked.Increment(ref lookupCount) == 1
                ? [IPAddress.Loopback]
                : [IPAddress.Parse("93.184.216.34")]);

        using var translator = new OpenAiCompatibleTranslator(
            new OpenAiCompatibleTranslatorOptions(
                baseUrl: $"http://rebind.test:{server.Port}/v1",
                model: "test-model",
                maxRetries: 0,
                addressResolver: rebindingResolver));
        var request = new TranslationRequest("Hello world", "en", "vi");

        // First connection: the name resolves to loopback once, and the socket connects to exactly that checked
        // address (the system resolver cannot resolve "rebind.test", so a second lookup would fail).
        TranslationResult first = await translator.TranslateAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(TranslationStatus.Success, first.Status);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(1, lookupCount);

        // The test server closes every connection, so the next request opens a new one; the name now rebinds to a
        // public address and the connect-time check refuses it before any byte is sent.
        RemoteTranslationException ex = await Assert.ThrowsAsync<RemoteTranslationException>(
            async () => await translator.TranslateAsync(request, TestContext.Current.CancellationToken));

        Assert.Equal(RemoteTranslationErrorKind.InsecureEndpoint, ex.ErrorKind);
        Assert.Equal(1, server.RequestCount);
        Assert.Equal(2, lookupCount);
    }

    internal sealed class ScriptedAddressResolver(Func<string, IPAddress[]> resolve) : IEndpointAddressResolver
    {
        public ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(resolve(host));
        }
    }
}
