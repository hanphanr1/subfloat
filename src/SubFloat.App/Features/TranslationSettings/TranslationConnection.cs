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
}

/// <summary>The endpoint to probe. Carries no key: the tester reads it from the secret store at the point of use.</summary>
public sealed record ConnectionTestRequest(
    string BaseUrl,
    string Model,
    RemoteTranslationPreset Preset = RemoteTranslationPreset.Custom,
    bool UseDedicatedMiniMaxAccount = false)
{
    /// <summary>Scheme and host only (the path may carry account ids).</summary>
    public override string ToString() =>
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out Uri? uri)
            ? $"ConnectionTestRequest({uri.Scheme}://{uri.Host}, Preset={Preset})"
            : $"ConnectionTestRequest(invalid, Preset={Preset})";
}

/// <summary>One user-initiated probe of an OpenAI-compatible endpoint. Must honour cancellation promptly.</summary>
public interface ITranslationConnectionTester
{
    Task<ConnectionTestState> TestAsync(ConnectionTestRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Probes through the real <see cref="OpenAiCompatibleTranslator"/> (one attempt, its own 8 s timeout, https unless
/// loopback/private, no redirects, key only as a bearer header). Each probe owns and disposes its transport, so nothing
/// stays open after the test.
/// </summary>
public sealed class EngineConnectionTester(ISecretStore? secrets, TimeProvider timeProvider) : ITranslationConnectionTester
{
    private readonly TimeProvider _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    public async Task<ConnectionTestState> TestAsync(ConnectionTestRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        OpenAiCompatibleTranslatorOptions options;
        try
        {
            var endpoint = new TranslationEndpoint
            {
                Preset = request.Preset,
                BaseUrl = request.BaseUrl ?? string.Empty,
                Model = request.Model ?? string.Empty,
                UseDedicatedMiniMaxAccount = request.UseDedicatedMiniMaxAccount,
            };
            options = OpenAiCompatibleTranslatorOptions.FromEndpoint(endpoint, SecretNames.ForTranslationEndpoint(endpoint));
        }
        catch (Exception ex) when (ex is RemoteTranslationException or ArgumentException)
        {
            return ConnectionTestState.InvalidEndpoint;
        }

        using var translator = new OpenAiCompatibleTranslator(options, secrets, _timeProvider);
        try
        {
            RemoteConnectionTestResult result = await translator.TestConnectionAsync(cancellationToken).ConfigureAwait(false);
            return result.IsSuccess ? ConnectionTestState.Ok : Map(result.ErrorKind);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
        {
            return ConnectionTestState.NetworkError;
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
        _ => ConnectionTestState.EndpointError,
    };
}
