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

    /// <summary>Minimum allowed <c>max_tokens</c> value when explicitly configured.</summary>
    public const int MinMaxTokens = 16;

    /// <summary>Maximum allowed <c>max_tokens</c> value when explicitly configured.</summary>
    public const int MaxAllowedMaxTokens = 2_048;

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
        Action<RemoteTranslatorLogEntry>? log = null,
        RemoteTranslationPreset preset = RemoteTranslationPreset.Custom,
        double? temperature = null,
        int? maxTokens = null,
        string? reasoningEffort = null,
        bool? enableStreaming = null,
        int maxConcurrency = 3,
        MiniMaxRegion region = MiniMaxRegion.Auto,
        MiniMaxRegion resolvedRegion = MiniMaxRegion.Auto,
        Action<MiniMaxRegion>? onRegionResolved = null,
        bool allowCrossRegionFallback = true)
    {
        if (!Enum.IsDefined(preset))
        {
            throw new ArgumentOutOfRangeException(nameof(preset), preset, "Unsupported remote translation preset.");
        }

        if (!Enum.IsDefined(region))
        {
            throw new ArgumentOutOfRangeException(nameof(region), region, "Unsupported MiniMax region.");
        }

        if (!Enum.IsDefined(resolvedRegion))
        {
            throw new ArgumentOutOfRangeException(nameof(resolvedRegion), resolvedRegion, "Unsupported resolved MiniMax region.");
        }

        Uri parsedEndpoint = EndpointAddressPolicy.BuildChatCompletionsUri(baseUrl);
        string trimmedBaseUrl = baseUrl.Trim();
        bool isOfficialMiniMax = preset == RemoteTranslationPreset.MiniMax
            && RemoteTranslationPresets.IsMiniMaxHost(trimmedBaseUrl);
        bool preserveSingleHostOrigin = isOfficialMiniMax
            && !allowCrossRegionFallback
            && region == MiniMaxRegion.Auto;

        if (isOfficialMiniMax && !preserveSingleHostOrigin)
        {
            MiniMaxRegion? savedUrlRegion = RemoteTranslationPresets.TryGetMiniMaxRegion(trimmedBaseUrl);
            InternationalEndpointUri = EndpointAddressPolicy.BuildChatCompletionsUri(RemoteTranslationPresets.MiniMaxDefaultBaseUrl);
            ChinaEndpointUri = region == MiniMaxRegion.China && savedUrlRegion == MiniMaxRegion.China
                ? parsedEndpoint
                : EndpointAddressPolicy.BuildChatCompletionsUri(RemoteTranslationPresets.MiniMaxChinaBaseUrl);
            InitialRegion = RemoteTranslationPresets.GetInitialMiniMaxRegion(region, resolvedRegion, trimmedBaseUrl);
            EndpointUri = InitialRegion == MiniMaxRegion.China ? ChinaEndpointUri : InternationalEndpointUri;
            BaseUrl = InitialRegion == MiniMaxRegion.China && region == MiniMaxRegion.China && savedUrlRegion == MiniMaxRegion.China
                ? trimmedBaseUrl
                : RemoteTranslationPresets.GetMiniMaxBaseUrl(InitialRegion);
            SupportsRegionFallback = region == MiniMaxRegion.Auto && allowCrossRegionFallback;
            HasConcreteMiniMaxRegion = true;
        }
        else if (preserveSingleHostOrigin)
        {
            // Single-host grant (DualRegionConsentGiven == false): keep the exact saved origin verbatim
            // (for example https://api.minimax.cn/v1) so the first request never switches to an unconsented host.
            EndpointUri = parsedEndpoint;
            BaseUrl = trimmedBaseUrl;
            InternationalEndpointUri = parsedEndpoint;
            ChinaEndpointUri = parsedEndpoint;
            InitialRegion = RemoteTranslationPresets.TryGetMiniMaxRegion(trimmedBaseUrl) ?? MiniMaxRegion.Auto;
            SupportsRegionFallback = false;
            HasConcreteMiniMaxRegion = false;
        }
        else
        {
            EndpointUri = parsedEndpoint;
            BaseUrl = trimmedBaseUrl;
            InternationalEndpointUri = parsedEndpoint;
            ChinaEndpointUri = parsedEndpoint;
            InitialRegion = MiniMaxRegion.Auto;
            SupportsRegionFallback = false;
            HasConcreteMiniMaxRegion = false;
        }

        AllowCrossRegionFallback = allowCrossRegionFallback;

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

        bool isMiniMax = RemoteTranslationPresets.IsMiniMaxEndpoint(preset, BaseUrl, trimmedModel);

        double resolvedTemperature = temperature ?? (isMiniMax ? RemoteTranslationPresets.MiniMaxTemperature : 0.0);
        if (!double.IsFinite(resolvedTemperature) || resolvedTemperature < 0.0 || resolvedTemperature > 2.0)
        {
            throw new ArgumentOutOfRangeException(nameof(temperature), resolvedTemperature, "Temperature must be finite and in [0.0, 2.0].");
        }

        if (isMiniMax && resolvedTemperature <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(temperature), resolvedTemperature, "MiniMax requires a positive temperature (for example 0.1).");
        }

        int? resolvedMaxTokens = maxTokens ?? (isMiniMax ? RemoteTranslationPresets.MiniMaxDefaultMaxTokens : null);
        if (resolvedMaxTokens is int tokens)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(tokens, MinMaxTokens, nameof(maxTokens));
            ArgumentOutOfRangeException.ThrowIfGreaterThan(tokens, MaxAllowedMaxTokens, nameof(maxTokens));
        }

        string? resolvedReasoningEffort = reasoningEffort is null
            ? (isMiniMax ? RemoteTranslationPresets.MiniMaxReasoningEffort : null)
            : reasoningEffort.Trim();
        if (resolvedReasoningEffort is { Length: 0 })
        {
            resolvedReasoningEffort = null;
        }

        if (resolvedReasoningEffort is not null && HasControlChars(resolvedReasoningEffort))
        {
            throw new ArgumentException("Reasoning effort must not contain control characters.", nameof(reasoningEffort));
        }

        if (isMiniMax
            && resolvedReasoningEffort is not null
            && (string.Equals(resolvedReasoningEffort, "none", StringComparison.OrdinalIgnoreCase)
                || string.Equals(resolvedReasoningEffort, "disabled", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException(
                "MiniMax reasoning models reject 'none' and 'disabled' with HTTP 400; use 'low'.",
                nameof(reasoningEffort));
        }

        Preset = preset;
        Region = region;
        ResolvedRegion = resolvedRegion;
        OnRegionResolved = onRegionResolved;
        IsMiniMaxProfile = isMiniMax;
        Model = trimmedModel;
        SecretName = secretName.Trim();
        RequestTimeout = timeout;
        MaxRetries = maxRetries;
        BaseRetryDelay = baseDelay;
        MaxRetryAfterDelay = maxRetryAfter;
        MaxResponseBytes = maxResponseBytes;
        Temperature = resolvedTemperature;
        MaxTokens = resolvedMaxTokens;
        ReasoningEffort = resolvedReasoningEffort;
        EnableStreaming = enableStreaming ?? isMiniMax;
        MaxConcurrency = Math.Clamp(maxConcurrency, 1, 3);
        PromptBuilder = promptBuilder ?? (isMiniMax ? PromptBuilder.SubtitleRealtimeCompact : PromptBuilder.Default);
        OutputSanitizer = outputSanitizer ?? OutputSanitizer.Default;
        AddressResolver = addressResolver ?? SystemEndpointAddressResolver.Instance;
        JitterSample = jitterSample;
        Log = log;
    }

    public static OpenAiCompatibleTranslatorOptions CreateMiniMax(
        string? baseUrl = null,
        string? model = null,
        string secretName = SecretNames.TranslationApiKey,
        TimeSpan? requestTimeout = null,
        int maxRetries = DefaultMaxRetries,
        int? maxTokens = null,
        bool enableStreaming = true,
        PromptBuilder? promptBuilder = null,
        OutputSanitizer? outputSanitizer = null,
        IEndpointAddressResolver? addressResolver = null,
        Func<double>? jitterSample = null,
        Action<RemoteTranslatorLogEntry>? log = null,
        int maxConcurrency = 3,
        MiniMaxRegion region = MiniMaxRegion.Auto,
        MiniMaxRegion resolvedRegion = MiniMaxRegion.Auto,
        Action<MiniMaxRegion>? onRegionResolved = null,
        bool allowCrossRegionFallback = true) =>
        new(
            baseUrl: string.IsNullOrWhiteSpace(baseUrl)
                ? RemoteTranslationPresets.GetMiniMaxBaseUrl(RemoteTranslationPresets.GetInitialMiniMaxRegion(region, resolvedRegion))
                : baseUrl,
            model: string.IsNullOrWhiteSpace(model) ? RemoteTranslationPresets.MiniMaxDefaultModel : model,
            secretName: secretName,
            requestTimeout: requestTimeout,
            maxRetries: maxRetries,
            promptBuilder: promptBuilder ?? PromptBuilder.SubtitleRealtimeCompact,
            outputSanitizer: outputSanitizer,
            addressResolver: addressResolver,
            jitterSample: jitterSample,
            log: log,
            preset: RemoteTranslationPreset.MiniMax,
            temperature: RemoteTranslationPresets.MiniMaxTemperature,
            maxTokens: maxTokens ?? RemoteTranslationPresets.MiniMaxDefaultMaxTokens,
            reasoningEffort: RemoteTranslationPresets.MiniMaxReasoningEffort,
            enableStreaming: enableStreaming,
            maxConcurrency: maxConcurrency,
            region: region,
            resolvedRegion: resolvedRegion,
            onRegionResolved: onRegionResolved,
            allowCrossRegionFallback: allowCrossRegionFallback);

    public static OpenAiCompatibleTranslatorOptions FromEndpoint(
        TranslationEndpoint endpoint,
        string secretName = SecretNames.TranslationApiKey,
        TimeSpan? requestTimeout = null,
        int maxRetries = DefaultMaxRetries,
        Action<RemoteTranslatorLogEntry>? log = null,
        Action<MiniMaxRegion>? onRegionResolved = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Preset == RemoteTranslationPreset.MiniMax)
        {
            return CreateMiniMax(
                baseUrl: endpoint.BaseUrl,
                model: endpoint.Model,
                secretName: secretName,
                requestTimeout: requestTimeout,
                maxRetries: maxRetries,
                log: log,
                region: endpoint.Region,
                resolvedRegion: endpoint.ResolvedRegion,
                onRegionResolved: onRegionResolved,
                allowCrossRegionFallback: endpoint.Region == MiniMaxRegion.Auto && endpoint.DualRegionConsentGiven);
        }

        return new OpenAiCompatibleTranslatorOptions(
            baseUrl: endpoint.BaseUrl,
            model: endpoint.Model,
            secretName: secretName,
            requestTimeout: requestTimeout,
            maxRetries: maxRetries,
            log: log,
            preset: endpoint.Preset);
    }

    public RemoteTranslationPreset Preset { get; }

    public MiniMaxRegion Region { get; }

    public MiniMaxRegion ResolvedRegion { get; }

    public MiniMaxRegion InitialRegion { get; private init; }

    public bool SupportsRegionFallback { get; private init; }

    public bool AllowCrossRegionFallback { get; }

    internal bool HasConcreteMiniMaxRegion { get; private init; }

    public Action<MiniMaxRegion>? OnRegionResolved { get; }

    public bool IsMiniMaxProfile { get; }

    public string BaseUrl { get; }

    public string Model { get; }

    public string SecretName { get; }

    public TimeSpan RequestTimeout { get; }

    public int MaxRetries { get; }

    public int MaxConcurrency { get; }

    public TimeSpan BaseRetryDelay { get; }

    public TimeSpan MaxRetryAfterDelay { get; }

    public int MaxResponseBytes { get; }

    public double Temperature { get; }

    public int? MaxTokens { get; }

    public string? ReasoningEffort { get; }

    public bool EnableStreaming { get; }

    public PromptBuilder PromptBuilder { get; }

    public OutputSanitizer OutputSanitizer { get; }

    public IEndpointAddressResolver AddressResolver { get; }

    public Func<double>? JitterSample { get; }

    public Action<RemoteTranslatorLogEntry>? Log { get; }

    internal Uri EndpointUri { get; private init; }

    internal Uri InternationalEndpointUri { get; private init; }

    internal Uri ChinaEndpointUri { get; private init; }

    /// <summary>
    /// Test-only helper that binds International and China region endpoints to local loopback test servers
    /// while still enforcing <see cref="EndpointAddressPolicy"/> and the translator's hardened transport.
    /// </summary>
    internal OpenAiCompatibleTranslatorOptions WithMiniMaxRegionEndpointsForTesting(
        string internationalBaseUrl,
        string chinaBaseUrl)
    {
        Uri intlUri = EndpointAddressPolicy.BuildChatCompletionsUri(internationalBaseUrl);
        Uri chinaUri = EndpointAddressPolicy.BuildChatCompletionsUri(chinaBaseUrl);
        MiniMaxRegion initial = RemoteTranslationPresets.GetInitialMiniMaxRegion(Region, ResolvedRegion);
        Uri primaryUri = initial == MiniMaxRegion.China ? chinaUri : intlUri;
        string primaryBase = initial == MiniMaxRegion.China ? chinaBaseUrl : internationalBaseUrl;

        return new OpenAiCompatibleTranslatorOptions(
            baseUrl: primaryBase,
            model: Model,
            secretName: SecretName,
            requestTimeout: RequestTimeout,
            maxRetries: MaxRetries,
            baseRetryDelay: BaseRetryDelay,
            maxRetryAfterDelay: MaxRetryAfterDelay,
            maxResponseBytes: MaxResponseBytes,
            promptBuilder: PromptBuilder,
            outputSanitizer: OutputSanitizer,
            addressResolver: AddressResolver,
            jitterSample: JitterSample,
            log: Log,
            preset: RemoteTranslationPreset.MiniMax,
            temperature: Temperature,
            maxTokens: MaxTokens,
            reasoningEffort: ReasoningEffort,
            enableStreaming: EnableStreaming,
            maxConcurrency: MaxConcurrency,
            region: Region,
            resolvedRegion: ResolvedRegion,
            onRegionResolved: OnRegionResolved,
            allowCrossRegionFallback: AllowCrossRegionFallback)
        {
            InternationalEndpointUri = intlUri,
            ChinaEndpointUri = chinaUri,
            EndpointUri = primaryUri,
            InitialRegion = initial,
            SupportsRegionFallback = Region == MiniMaxRegion.Auto && AllowCrossRegionFallback,
            HasConcreteMiniMaxRegion = true,
        };
    }

    public override string ToString() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"OpenAiCompatibleTranslatorOptions(Scheme={EndpointUri.Scheme}, Model={Model}, Region={Region}, TimeoutMs={RequestTimeout.TotalMilliseconds:F0}, MaxRetries={MaxRetries}, MaxResponseBytes={MaxResponseBytes})");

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
