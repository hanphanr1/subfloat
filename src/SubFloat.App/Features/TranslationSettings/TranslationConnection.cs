using System.IO;
using System.Net.Http;
using System.Net.Sockets;
using SubFloat.Core.Settings;
using SubFloat.Engines.Translation.Remote;

namespace SubFloat.App.Features.TranslationPreferences;

/// <summary>What the "Test connection" button shows. Each value has its own vi/en copy.</summary>
public enum ConnectionTestState
{
    Idle,
    Testing,
    Ok,
    Timeout,
    KeyRejected,
    HttpRefused,
    NetworkError,
    InvalidEndpoint,
    EndpointError,
    Cancelled,
    ModelNotFound,
    InsufficientBalance,
    RateLimited,
}

/// <summary>Structured outcome of a connection probe, including resolved region and per-region failure states.</summary>
public sealed record ConnectionTestOutcome(
    ConnectionTestState State,
    MiniMaxRegion ResolvedRegion = MiniMaxRegion.Auto,
    string? ResolvedModel = null,
    ConnectionTestState? InternationalState = null,
    ConnectionTestState? ChinaState = null);

/// <summary>The endpoint to probe. Carries no key: the tester reads it from the secret store at the point of use.</summary>
public sealed record ConnectionTestRequest(
    string BaseUrl,
    string Model,
    RemoteTranslationPreset Preset = RemoteTranslationPreset.Custom,
    bool UseDedicatedMiniMaxAccount = false,
    MiniMaxRegion Region = MiniMaxRegion.Auto,
    MiniMaxRegion ResolvedRegion = MiniMaxRegion.Auto,
    bool DualRegionConsentGiven = false)
{
    /// <summary>Scheme and host only (the path may carry account ids).</summary>
    public override string ToString() =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri? uri)
            ? $"ConnectionTestRequest({uri.Scheme}://{uri.Host}, Preset={Preset}, Region={Region})"
            : $"ConnectionTestRequest(invalid, Preset={Preset}, Region={Region})";
}

/// <summary>One user-initiated probe of an OpenAI-compatible endpoint. Must honour cancellation promptly.</summary>
public interface ITranslationConnectionTester
{
    Task<ConnectionTestState> TestAsync(ConnectionTestRequest request, CancellationToken cancellationToken);

    async Task<ConnectionTestOutcome> TestDetailedAsync(ConnectionTestRequest request, CancellationToken cancellationToken) =>
        new(await TestAsync(request, cancellationToken).ConfigureAwait(false));
}

/// <summary>
/// Probes through the real <see cref="OpenAiCompatibleTranslator"/> (one attempt, its own 8 s timeout, https unless
/// loopback/private, no redirects, key only as a bearer header). Each probe owns and disposes its transport, so nothing
/// stays open after the test.
/// </summary>
public sealed class EngineConnectionTester(ISecretStore? secrets, TimeProvider timeProvider) : ITranslationConnectionTester
{
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<ConnectionTestState> TestAsync(ConnectionTestRequest request, CancellationToken cancellationToken) =>
        (await TestDetailedAsync(request, cancellationToken).ConfigureAwait(false)).State;

    public async Task<ConnectionTestOutcome> TestDetailedAsync(ConnectionTestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        OpenAiCompatibleTranslatorOptions options;
        try
        {
            var endpoint = new TranslationEndpoint
            {
                Preset = request.Preset,
                Region = request.Region,
                ResolvedRegion = request.ResolvedRegion,
                DualRegionConsentGiven = request.DualRegionConsentGiven,
                BaseUrl = request.BaseUrl ?? string.Empty,
                Model = request.Model ?? string.Empty,
                UseDedicatedMiniMaxAccount = request.UseDedicatedMiniMaxAccount,
            };
            options = OpenAiCompatibleTranslatorOptions.FromEndpoint(endpoint, SecretNames.ForTranslationEndpoint(endpoint));
        }
        catch (Exception ex) when (ex is RemoteTranslationException or ArgumentException)
        {
            return new ConnectionTestOutcome(ConnectionTestState.InvalidEndpoint);
        }

        using var translator = new OpenAiCompatibleTranslator(options, secrets, _timeProvider);
        try
        {
            RemoteConnectionTestResult result = await translator.TestConnectionAsync(cancellationToken).ConfigureAwait(false);
            ConnectionTestState? intlState = result.InternationalErrorKind is { } ik ? Map(ik) : null;
            ConnectionTestState? chinaState = result.ChinaErrorKind is { } ck ? Map(ck) : null;
            return result.IsSuccess
                ? new ConnectionTestOutcome(ConnectionTestState.Ok, result.ResolvedRegion, result.ResolvedModel)
                : new ConnectionTestOutcome(Map(result.ErrorKind), result.ResolvedRegion, result.ResolvedModel, intlState, chinaState);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            return new ConnectionTestOutcome(ConnectionTestState.NetworkError);
        }
    }

    public static ConnectionTestState Map(RemoteTranslationErrorKind kind) => kind switch
    {
        RemoteTranslationErrorKind.None => ConnectionTestState.Ok,
        RemoteTranslationErrorKind.Timeout => ConnectionTestState.Timeout,
        RemoteTranslationErrorKind.KeyRejected or RemoteTranslationErrorKind.AccessDenied => ConnectionTestState.KeyRejected,
        RemoteTranslationErrorKind.InsecureEndpoint or RemoteTranslationErrorKind.RedirectRefused => ConnectionTestState.HttpRefused,
        RemoteTranslationErrorKind.NetworkError => ConnectionTestState.NetworkError,
        RemoteTranslationErrorKind.InvalidConfiguration => ConnectionTestState.InvalidEndpoint,
        RemoteTranslationErrorKind.ModelNotFound => ConnectionTestState.ModelNotFound,
        RemoteTranslationErrorKind.InsufficientBalance => ConnectionTestState.InsufficientBalance,
        RemoteTranslationErrorKind.RateLimited => ConnectionTestState.RateLimited,
        _ => ConnectionTestState.EndpointError,
    };
}
