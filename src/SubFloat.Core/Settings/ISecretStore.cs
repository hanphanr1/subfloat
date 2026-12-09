using System.Diagnostics.CodeAnalysis;

namespace SubFloat.Core.Settings;

/// <summary>
/// Secrets kept apart from <c>settings.json</c>. The Windows implementation encrypts with DPAPI (CurrentUser)
/// into <see cref="AppPaths.SecretsFile"/>; tests use <see cref="InMemorySecretStore"/>.
/// </summary>
public interface ISecretStore
{
    bool TryGet(string name, [NotNullWhen(true)] out Secret? secret);

    /// <summary>Stores or replaces the secret under <paramref name="name"/>.</summary>
    void Set(string name, Secret secret);

    /// <returns><c>true</c> if a secret was removed.</returns>
    bool Remove(string name);

    bool Contains(string name);
}

/// <summary>Names (ids) of the secrets in <see cref="ISecretStore"/>. Settings refer to a secret only by one of these names.</summary>
public static class SecretNames
{
    /// <summary>Key for the OpenAI-compatible API endpoint in <see cref="TranslationSettings.Endpoint"/>.</summary>
    public const string TranslationApiKey = "translation.apiKey";

    /// <summary>MiniMax key entered in Setup, scoped to the official HTTPS API.</summary>
    public const string MiniMaxApiKey = "translation.minimax";

    public static string ForTranslationEndpoint(TranslationEndpoint endpoint) =>
        endpoint.UseDedicatedMiniMaxAccount && IsOfficialMiniMaxEndpoint(endpoint) ? MiniMaxApiKey : TranslationApiKey;

    public static bool IsOfficialMiniMaxEndpoint(TranslationEndpoint endpoint) =>
        endpoint.Preset == RemoteTranslationPreset.MiniMax &&
        Uri.TryCreate(endpoint.BaseUrl, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        (uri.IdnHost.Equals("api.minimax.io", StringComparison.OrdinalIgnoreCase) ||
            uri.IdnHost.Equals("api.minimaxi.com", StringComparison.OrdinalIgnoreCase) ||
            uri.IdnHost.Equals("api.minimax.cn", StringComparison.OrdinalIgnoreCase));
}
