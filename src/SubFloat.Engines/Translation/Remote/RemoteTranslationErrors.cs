using System.Globalization;
using System.Net;
using SubFloat.Core.Settings;

namespace SubFloat.Engines.Translation.Remote;

/// <summary>Categorised failure modes for an OpenAI-compatible translation endpoint.</summary>
public enum RemoteTranslationErrorKind
{
    None = 0,
    InvalidConfiguration,
    InsecureEndpoint,
    RedirectRefused,
    KeyRejected,
    RateLimited,
    ServerError,
    ClientError,
    Timeout,
    MalformedResponse,
    ResponseTooLarge,
    NetworkError,

    /// <summary>HTTP 403: the key or account is not allowed to use this endpoint or model (not retried).</summary>
    AccessDenied,

    /// <summary>The requested model ID is unknown, retired, or unsupported by this endpoint.</summary>
    ModelNotFound,

    /// <summary>The account has insufficient balance or credits (for example MiniMax <c>base_resp.status_code = 1008</c>).</summary>
    InsufficientBalance,
}

/// <summary>
/// Typed failure raised by <see cref="OpenAiCompatibleTranslator"/>.
/// Messages and <see cref="ToString"/> never include API keys, headers, raw response bodies, or transcript text.
/// </summary>
public sealed class RemoteTranslationException : Exception
{
    public RemoteTranslationException(
        RemoteTranslationErrorKind errorKind,
        string message,
        HttpStatusCode? statusCode = null)
        : base(message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        ErrorKind = errorKind;
        StatusCode = statusCode;
    }

    public RemoteTranslationErrorKind ErrorKind { get; }

    public HttpStatusCode? StatusCode { get; }

    public override string ToString()
    {
        string status = StatusCode is { } code ? ((int)code).ToString(CultureInfo.InvariantCulture) : "none";
        return $"RemoteTranslationException(ErrorKind={ErrorKind}, StatusCode={status}): {Message}";
    }
}

/// <summary>
/// Outcome of <see cref="OpenAiCompatibleTranslator.TestConnectionAsync"/>.
/// <see cref="ToString"/> contains only safe diagnostic metadata.
/// </summary>
public sealed record RemoteConnectionTestResult
{
    public RemoteConnectionTestResult(
        bool isSuccess,
        RemoteTranslationErrorKind errorKind,
        HttpStatusCode? statusCode,
        TimeSpan latency,
        string message,
        MiniMaxRegion resolvedRegion = MiniMaxRegion.Auto,
        string? resolvedModel = null,
        RemoteTranslationErrorKind? internationalErrorKind = null,
        RemoteTranslationErrorKind? chinaErrorKind = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        IsSuccess = isSuccess;
        ErrorKind = errorKind;
        StatusCode = statusCode;
        Latency = latency < TimeSpan.Zero ? TimeSpan.Zero : latency;
        Message = message;
        ResolvedRegion = resolvedRegion;
        ResolvedModel = string.IsNullOrWhiteSpace(resolvedModel) ? null : resolvedModel.Trim();
        InternationalErrorKind = internationalErrorKind;
        ChinaErrorKind = chinaErrorKind;
    }

    public bool IsSuccess { get; }

    public RemoteTranslationErrorKind ErrorKind { get; }

    public HttpStatusCode? StatusCode { get; }

    public TimeSpan Latency { get; }

    public string Message { get; }

    /// <summary>
    /// Concrete MiniMax region (<see cref="MiniMaxRegion.International"/> or <see cref="MiniMaxRegion.China"/>)
    /// that answered the probe, or <see cref="MiniMaxRegion.Auto"/> when not applicable.
    /// </summary>
    public MiniMaxRegion ResolvedRegion { get; }

    /// <summary>Model identifier that succeeded during the probe (may differ after model fallback).</summary>
    public string? ResolvedModel { get; }

    /// <summary>When an Auto dual-region probe fails, the specific failure reported by MiniMax International (if probed).</summary>
    public RemoteTranslationErrorKind? InternationalErrorKind { get; }

    /// <summary>When an Auto dual-region probe fails, the specific failure reported by MiniMax China (if probed).</summary>
    public RemoteTranslationErrorKind? ChinaErrorKind { get; }

    public static RemoteConnectionTestResult Succeeded(
        TimeSpan latency,
        MiniMaxRegion resolvedRegion = MiniMaxRegion.Auto,
        string? resolvedModel = null) =>
        new(true, RemoteTranslationErrorKind.None, HttpStatusCode.OK, latency, "Connection to translation endpoint succeeded.", resolvedRegion, resolvedModel);

    public static RemoteConnectionTestResult Failed(
        RemoteTranslationErrorKind errorKind,
        string message,
        TimeSpan latency,
        HttpStatusCode? statusCode = null,
        MiniMaxRegion resolvedRegion = MiniMaxRegion.Auto,
        RemoteTranslationErrorKind? internationalErrorKind = null,
        RemoteTranslationErrorKind? chinaErrorKind = null) =>
        new(false, errorKind, statusCode, latency, message, resolvedRegion, resolvedModel: null, internationalErrorKind, chinaErrorKind);

    public override string ToString()
    {
        string status = StatusCode is { } code ? ((int)code).ToString(CultureInfo.InvariantCulture) : "none";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"RemoteConnectionTestResult(IsSuccess={IsSuccess}, ErrorKind={ErrorKind}, StatusCode={status}, Region={ResolvedRegion}, LatencyMs={Latency.TotalMilliseconds:F0})");
    }
}

/// <summary>Severity for lightweight remote translator diagnostic log entries.</summary>
public enum RemoteTranslatorLogLevel
{
    Debug,
    Information,
    Warning,
    Error,
}

/// <summary>
/// Safe structured log entry emitted by <see cref="OpenAiCompatibleTranslator"/>.
/// Never contains API keys, authorization headers, raw endpoint payloads, or transcript text.
/// </summary>
public readonly record struct RemoteTranslatorLogEntry(
    RemoteTranslatorLogLevel Level,
    string EventName,
    string Message)
{
    public override string ToString() => $"[{Level}] {EventName}: {Message}";
}
