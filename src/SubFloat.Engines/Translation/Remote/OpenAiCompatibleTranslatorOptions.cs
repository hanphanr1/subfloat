using System.Globalization;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;

namespace SubFloat.Engines.Translation.Remote;

/// <summary>
/// Configuration and hard resource bounds for <see cref="OpenAiCompatibleTranslator"/>.
/// Never stores raw API keys (only the <see cref="ISecretStore"/> key name).
/// </summary>
public sealed class OpenAiCompatibleTranslatorOptions
{
    /// <summary>Default per-attempt request timeout (8 seconds).</summary>
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(8);

    /// <summary>Minimum allowed per-attempt request timeout (100 ms).</summary>
    public static readonly TimeSpan MinRequestTimeout = TimeSpan.FromMilliseconds(100);

    /// <summary>Maximum allowed per-attempt request timeout (60 seconds).</summary>
    public static readonly TimeSpan MaxRequestTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Default retry count for HTTP 429 and 5xx responses (2 retries = 3 total attempts).</summary>
    public const int DefaultMaxRetries = 2;

    /// <summary>Hard upper bound on retry count to prevent unbounded retry loops.</summary>
    public const int MaxAllowedRetries = 5;

    /// <summary>Default exponential backoff base delay before jitter (250 ms).</summary>
    public static readonly TimeSpan DefaultBaseRetryDelay = TimeSpan.FromMilliseconds(250);

    /// <summary>Minimum allowed base retry delay (1 ms).</summary>
    public static readonly TimeSpan MinBaseRetryDelay = TimeSpan.FromMilliseconds(1);

    /// <summary>Maximum allowed base retry delay (5 seconds).</summary>
    public static readonly TimeSpan MaxBaseRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>Default cap applied to server-supplied <c>Retry-After</c> headers and backoff delays (5 seconds).</summary>
    public static readonly TimeSpan DefaultMaxRetryAfterDelay = TimeSpan.FromSeconds(5);

    /// <summary>Minimum allowed <c>Retry-After</c> cap (100 ms).</summary>
    public static readonly TimeSpan MinRetryAfterDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Hard upper bound on <c>Retry-After</c> cap (30 seconds).</summary>
    public static readonly TimeSpan MaxAllowedRetryAfterDelay = TimeSpan.FromSeconds(30);

    /// <summary>Default response payload ceiling (64 KiB) to bound memory per translation call.</summary>
    public const int DefaultMaxResponseBytes = 65_536;

    /// <summary>Minimum configurable response payload ceiling (1 KiB).</summary>
    public const int MinResponseBytes = 1_024;

    /// <summary>Hard upper bound on response payload ceiling (256 KiB).</summary>
    public const int MaxAllowedResponseBytes = 262_144;

    public OpenAiCompatibleTranslatorOptions(
        string baseUrl,
        string model,
        string secretName = SecretNames.TranslationApiKey,
        TimeSpan? requestTimeout = null,
        int maxRetries = DefaultMaxRetries,
        TimeSpan? baseRetryDelay = null,
        TimeSpan? maxRetryAfterDelay = null,
        int maxResponseBytes = DefaultMaxResponseBytes,
        PromptBuilder? promptBuilder = null,
        OutputSanitizer? outputSanitizer = null,
        IEndpointAddressResolver? addressResolver = null,
        Func<double>? jitterSample = null,
        Action<RemoteTranslatorLogEntry>? log = null)
    {
        EndpointUri = EndpointAddressPolicy.BuildChatCompletionsUri(baseUrl);
        BaseUrl = baseUrl.Trim();

        string trimmedModel = (model ?? string.Empty).Trim();
        if (trimmedModel.Length == 0 || HasControlChars(trimmedModel))
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.InvalidConfiguration,
                "Translation model name must be a non-empty string without control characters.");
        }

        if (string.IsNullOrWhiteSpace(secretName))
        {
            throw new ArgumentException("Secret name must not be empty.", nameof(secretName));
        }

        TimeSpan timeout = requestTimeout ?? DefaultRequestTimeout;
        if (timeout < MinRequestTimeout || timeout > MaxRequestTimeout)
        {
            throw new ArgumentOutOfRangeException(
                nameof(requestTimeout),
                timeout,
                $"Request timeout must be between {MinRequestTimeout} and {MaxRequestTimeout}.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxRetries, MaxAllowedRetries);

        TimeSpan baseDelay = baseRetryDelay ?? DefaultBaseRetryDelay;
        if (baseDelay < MinBaseRetryDelay || baseDelay > MaxBaseRetryDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(baseRetryDelay),
                baseDelay,
                $"Base retry delay must be between {MinBaseRetryDelay} and {MaxBaseRetryDelay}.");
        }

        TimeSpan maxRetryAfter = maxRetryAfterDelay ?? DefaultMaxRetryAfterDelay;
        if (maxRetryAfter < MinRetryAfterDelay || maxRetryAfter > MaxAllowedRetryAfterDelay)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRetryAfterDelay),
                maxRetryAfter,
                $"Max retry delay must be between {MinRetryAfterDelay} and {MaxAllowedRetryAfterDelay}.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxResponseBytes, MinResponseBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxResponseBytes, MaxAllowedResponseBytes);

        Model = trimmedModel;
        SecretName = secretName.Trim();
        RequestTimeout = timeout;
        MaxRetries = maxRetries;
        BaseRetryDelay = baseDelay;
        MaxRetryAfterDelay = maxRetryAfter;
        MaxResponseBytes = maxResponseBytes;
        PromptBuilder = promptBuilder ?? PromptBuilder.Default;
        OutputSanitizer = outputSanitizer ?? OutputSanitizer.Default;
        AddressResolver = addressResolver ?? SystemEndpointAddressResolver.Instance;
        JitterSample = jitterSample;
        Log = log;
    }

    public string BaseUrl { get; }

    public string Model { get; }

    public string SecretName { get; }

    public TimeSpan RequestTimeout { get; }

    public int MaxRetries { get; }

    public TimeSpan BaseRetryDelay { get; }

    public TimeSpan MaxRetryAfterDelay { get; }

    public int MaxResponseBytes { get; }

    public PromptBuilder PromptBuilder { get; }

    public OutputSanitizer OutputSanitizer { get; }

    public IEndpointAddressResolver AddressResolver { get; }

    public Func<double>? JitterSample { get; }

    public Action<RemoteTranslatorLogEntry>? Log { get; }

    internal Uri EndpointUri { get; }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"OpenAiCompatibleTranslatorOptions(Scheme={EndpointUri.Scheme}, Model={Model}, TimeoutMs={RequestTimeout.TotalMilliseconds:F0}, MaxRetries={MaxRetries}, MaxResponseBytes={MaxResponseBytes})");

    private static bool HasControlChars(string value)
    {
        foreach (char c in value)
        {
            if (char.IsControl(c))
            {
                return true;
            }
        }

        return false;
    }
}
