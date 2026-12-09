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
    /// Full verified MiniMax model chain (including legacy highspeed aliases) used to construct bounded fallbacks
    /// when a region rejects an older or unavailable model identifier.
    /// </summary>
    private static readonly string[] MiniMaxModelCatalogOrder =
    [
        "MiniMax-M2.5-highspeed",
        "MiniMax-M2.7-highspeed",
        MiniMaxDefaultModel,
        "MiniMax-M3",
        "MiniMax-M4",
    ];

    /// <summary>
    /// Returns the official MiniMax OpenAI-compatible base URL for <paramref name="region"/>.
    /// <see cref="MiniMaxRegion.Auto"/> defaults to <see cref="MiniMaxDefaultBaseUrl"/> (International).
    /// </summary>
    public static string GetMiniMaxBaseUrl(MiniMaxRegion region) => region switch
    {
        MiniMaxRegion.China => MiniMaxChinaBaseUrl,
        _ => MiniMaxDefaultBaseUrl,
    };

    /// <summary>
    /// Returns the opposite concrete MiniMax region (<see cref="MiniMaxRegion.International"/> &lt;-&gt;
    /// <see cref="MiniMaxRegion.China"/>).
    /// </summary>
    public static MiniMaxRegion GetAlternateMiniMaxRegion(MiniMaxRegion region) => region switch
    {
        MiniMaxRegion.China => MiniMaxRegion.International,
        _ => MiniMaxRegion.China,
    };

    /// <summary>
    /// Infers the concrete MiniMax region from an official MiniMax <paramref name="baseUrl"/>, or
    /// <see langword="null"/> when <paramref name="baseUrl"/> does not target an official MiniMax host.
    /// </summary>
    public static MiniMaxRegion? TryGetMiniMaxRegion(string? baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl)
            || !Uri.TryCreate(baseUrl.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        string host = uri.IdnHost.TrimEnd('.');
        if (string.Equals(host, "api.minimaxi.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".minimaxi.com", StringComparison.OrdinalIgnoreCase)
            || string.Equals(host, "api.minimax.cn", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".minimax.cn", StringComparison.OrdinalIgnoreCase))
        {
            return MiniMaxRegion.China;
        }

        if (string.Equals(host, "api.minimax.io", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".minimax.io", StringComparison.OrdinalIgnoreCase))
        {
            return MiniMaxRegion.International;
        }

        return null;
    }

    /// <summary>
    /// Picks the initial concrete MiniMax region (<see cref="MiniMaxRegion.International"/> or
    /// <see cref="MiniMaxRegion.China"/>) to contact first: explicit <paramref name="configuredRegion"/> wins,
    /// then cached <paramref name="resolvedRegion"/>, then any official host preserved in <paramref name="baseUrl"/>
    /// (for backward compatibility with saved settings), and finally <see cref="MiniMaxRegion.International"/>.
    /// </summary>
    public static MiniMaxRegion GetInitialMiniMaxRegion(
        MiniMaxRegion configuredRegion,
        MiniMaxRegion resolvedRegion = MiniMaxRegion.Auto,
        string? baseUrl = null)
    {
        if (configuredRegion is MiniMaxRegion.International or MiniMaxRegion.China)
        {
            return configuredRegion;
        }

        if (resolvedRegion is MiniMaxRegion.International or MiniMaxRegion.China)
        {
            return resolvedRegion;
        }

        if (TryGetMiniMaxRegion(baseUrl) is MiniMaxRegion inferred)
        {
            return inferred;
        }

        return MiniMaxRegion.International;
    }

    /// <summary>
    /// Resolves the initial base URL for <paramref name="endpoint"/>. Official or empty MiniMax URLs follow
    /// <see cref="GetInitialMiniMaxRegion"/> once dual-region Auto consent is active or an explicit region is chosen;
    /// single-host grants (for example a saved <c>api.minimax.cn</c> alias) and custom/loopback URLs are preserved verbatim.
    /// </summary>
    public static string ResolveMiniMaxBaseUrl(TranslationEndpoint endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        if (endpoint.Preset != RemoteTranslationPreset.MiniMax)
        {
            return endpoint.BaseUrl;
        }

        if (!string.IsNullOrWhiteSpace(endpoint.BaseUrl)
            && (!IsMiniMaxHost(endpoint.BaseUrl)
                || (endpoint.Region == MiniMaxRegion.Auto && !endpoint.DualRegionConsentGiven)))
        {
            return endpoint.BaseUrl;
        }

        return GetMiniMaxBaseUrl(GetInitialMiniMaxRegion(endpoint.Region, endpoint.ResolvedRegion, endpoint.BaseUrl));
    }

    /// <summary>
    /// Returns a bounded, duplicate-free ordered list of fallback MiniMax models to try when
    /// <paramref name="requestedModel"/> is rejected as unknown or unsupported by the endpoint.
    /// </summary>
    public static IReadOnlyList<string> GetMiniMaxModelFallbacks(string? requestedModel)
    {
        string trimmed = (requestedModel ?? string.Empty).Trim();
        var result = new List<string>(MiniMaxModelCatalogOrder.Length);

        int matchIndex = -1;
        for (int i = 0; i < MiniMaxModelCatalogOrder.Length; i++)
        {
            if (string.Equals(MiniMaxModelCatalogOrder[i], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                matchIndex = i;
                break;
            }
        }

        if (matchIndex >= 0)
        {
            // Advance forward through the upgrade chain first (e.g. M2.5-highspeed -> M2.7-highspeed -> M3.1-Flash -> M3 -> M4).
            for (int i = matchIndex + 1; i < MiniMaxModelCatalogOrder.Length; i++)
            {
                AddCandidate(result, MiniMaxModelCatalogOrder[i], trimmed);
            }

            // If a newer model (such as M3.1-Flash) is unavailable on a specific regional plan, also allow
            // stepping back to verified highspeed aliases in descending order.
            for (int i = matchIndex - 1; i >= 0; i--)
            {
                AddCandidate(result, MiniMaxModelCatalogOrder[i], trimmed);
            }
        }
        else
        {
            // Unknown or custom MiniMax model: start with the lowest-latency verified default, then catalog peers.
            AddCandidate(result, MiniMaxDefaultModel, trimmed);
            for (int i = 0; i < MiniMaxModels.Count; i++)
            {
                AddCandidate(result, MiniMaxModels[i], trimmed);
            }

            AddCandidate(result, "MiniMax-M2.5-highspeed", trimmed);
        }

        return result;
    }

    private static void AddCandidate(List<string> target, string candidate, string excluded)
    {
        if (string.Equals(candidate, excluded, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        for (int i = 0; i < target.Count; i++)
        {
            if (string.Equals(target[i], candidate, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        target.Add(candidate);
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="baseUrl"/> targets an official MiniMax API host.
    /// </summary>
    public static bool IsMiniMaxHost(string? baseUrl) => TryGetMiniMaxRegion(baseUrl).HasValue;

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
