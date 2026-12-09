using SubFloat.App.Features.TranslationPreferences;
using SubFloat.Core.Settings;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.App.Tests.TranslationPreferences;

/// <summary>Network-free checks of the real tester: policy refusals happen before any socket is opened.</summary>
public sealed class EngineConnectionTesterTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(RemoteTranslationErrorKind.None, ConnectionTestState.Ok)]
    [InlineData(RemoteTranslationErrorKind.Timeout, ConnectionTestState.Timeout)]
    [InlineData(RemoteTranslationErrorKind.KeyRejected, ConnectionTestState.KeyRejected)]
    [InlineData(RemoteTranslationErrorKind.AccessDenied, ConnectionTestState.KeyRejected)]
    [InlineData(RemoteTranslationErrorKind.InsecureEndpoint, ConnectionTestState.HttpRefused)]
    [InlineData(RemoteTranslationErrorKind.RedirectRefused, ConnectionTestState.HttpRefused)]
    [InlineData(RemoteTranslationErrorKind.NetworkError, ConnectionTestState.NetworkError)]
    [InlineData(RemoteTranslationErrorKind.InvalidConfiguration, ConnectionTestState.InvalidEndpoint)]
    [InlineData(RemoteTranslationErrorKind.RateLimited, ConnectionTestState.RateLimited)]
    [InlineData(RemoteTranslationErrorKind.ServerError, ConnectionTestState.EndpointError)]
    [InlineData(RemoteTranslationErrorKind.ClientError, ConnectionTestState.EndpointError)]
    [InlineData(RemoteTranslationErrorKind.MalformedResponse, ConnectionTestState.EndpointError)]
    [InlineData(RemoteTranslationErrorKind.ResponseTooLarge, ConnectionTestState.EndpointError)]
    [InlineData(RemoteTranslationErrorKind.ModelNotFound, ConnectionTestState.ModelNotFound)]
    [InlineData(RemoteTranslationErrorKind.InsufficientBalance, ConnectionTestState.InsufficientBalance)]
    public void Engine_error_kinds_map_to_page_states(RemoteTranslationErrorKind kind, ConnectionTestState expected) =>
        Assert.Equal(expected, EngineConnectionTester.Map(kind));

    [Fact]
    public void Every_engine_error_kind_is_mapped() =>
        Assert.All(Enum.GetValues<RemoteTranslationErrorKind>(), kind =>
            Assert.True(Enum.IsDefined(EngineConnectionTester.Map(kind))));

    [Fact]
    public async Task Plain_http_to_a_public_address_is_refused_without_a_connection()
    {
        var tester = new EngineConnectionTester(new InMemorySecretStore(), TimeProvider.System);

        ConnectionTestState state = await tester
            .TestAsync(new ConnectionTestRequest("http://203.0.113.10/v1", "fictional-model"), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.HttpRefused, state);
    }

    [Theory]
    [InlineData("ftp://files.example.test/v1", "m")]
    [InlineData("https://api.example.test/v1", "")]
    [InlineData("", "m")]
    public async Task Unusable_settings_report_invalid_endpoint(string url, string model)
    {
        var tester = new EngineConnectionTester(null, TimeProvider.System);

        ConnectionTestState state = await tester
            .TestAsync(new ConnectionTestRequest(url, model), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.InvalidEndpoint, state);
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        var tester = new EngineConnectionTester(null, TimeProvider.System);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            tester.TestAsync(new ConnectionTestRequest("https://api.example.test/v1", "m"), cts.Token));
    }

    [Fact]
    public void Request_ToString_carries_only_the_scheme_and_host()
    {
        var request = new ConnectionTestRequest("https://api.example.test/v1/private-path", "fictional-model");

        string text = request.ToString();

        Assert.DoesNotContain("private-path", text, StringComparison.Ordinal);
        Assert.Contains("api.example.test", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MiniMax_preset_with_plaintext_public_http_is_refused_without_a_connection()
    {
        var tester = new EngineConnectionTester(new InMemorySecretStore(), TimeProvider.System);

        ConnectionTestState state = await tester
            .TestAsync(
                new ConnectionTestRequest("http://203.0.113.10/v1", RemoteTranslationPresets.MiniMaxDefaultModel, RemoteTranslationPreset.MiniMax),
                TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.Equal(ConnectionTestState.HttpRefused, state);
    }
}
