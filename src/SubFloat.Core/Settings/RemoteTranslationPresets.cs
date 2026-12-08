namespace SubFloat.Core.Settings;

/// <summary>
/// Verified defaults and model catalogue for built-in remote OpenAI-compatible translation presets.
/// </summary>
public static class RemoteTranslationPresets
{
    /// <summary>Verified default international OpenAI-compatible base URL for MiniMax.</summary>
    public const string MiniMaxDefaultBaseUrl = "https://api.minimax.io/v1";

    /// <summary>Verified Mainland China OpenAI-compatible base URL for MiniMax.</summary>
    public const string MiniMaxChinaBaseUrl = "https://api.minimaxi.com/v1";

    /// <summary>Lowest-latency default MiniMax model for live subtitle translation.</summary>
    public const string MiniMaxDefaultModel = "MiniMax-M3.1-Flash";

    /// <summary>
    /// Reasoning effort sent to MiniMax reasoning models.
    /// MiniMax rejects <c>"none"</c> and <c>"disabled"</c> with HTTP 400, so <c>"low"</c> is always used.
    /// </summary>
    public const string MiniMaxReasoningEffort = "low";

    /// <summary>Positive temperature sent for generic OpenAI-compatible parity (MiniMax ignores temperature internally).</summary>
    public const double MiniMaxTemperature = 0.1;

    /// <summary>
    /// Output token budget sent via <c>max_completion_tokens</c> for MiniMax models.
    /// Sized to cover <c>reasoning_effort: "low"</c> thinking tokens plus ~120 visible subtitle tokens;
    /// to be tuned with live measurement.
    /// </summary>
    public const int MiniMaxDefaultMaxTokens = 256;

    /// <summary>Verified selectable MiniMax models ordered from lowest latency to highest capability.</summary>
    public static IReadOnlyList<string> MiniMaxModels { get; } =
    [
        MiniMaxDefaultModel,
        "MiniMax-M2.7-highspeed",
        "MiniMax-M3",
        "MiniMax-M4",
    ];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="baseUrl"/> targets an official MiniMax API host.
    /// </summary>
    public static bool IsMiniMaxHost(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        string host = uri.IdnHost.TrimEnd('.');
        return string.Equals(host, "api.minimax.io", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "api.minimaxi.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".minimax.io", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".minimaxi.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="model"/> is a MiniMax model identifier.
    /// </summary>
    public static bool IsMiniMaxModel(string? model) =>
        !string.IsNullOrWhiteSpace(model)
        && model.Trim().StartsWith("MiniMax-", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns <see langword="true"/> when the endpoint configuration should use MiniMax protocol rules.
    /// </summary>
    public static bool IsMiniMaxEndpoint(RemoteTranslationPreset preset, string? baseUrl, string? model) =>
        preset == RemoteTranslationPreset.MiniMax || IsMiniMaxHost(baseUrl) || IsMiniMaxModel(model);
}
