using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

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

public static partial class SecretNames
{
    /// <summary>Key for the OpenAI-compatible API endpoint in <see cref="TranslationSettings.Endpoint"/>.</summary>
    public const string TranslationApiKey = "translation.apiKey";

    /// <summary>Whether a JSON member or log field name suggests it carries a secret.</summary>
    public static bool LooksLikeSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return SecretNamePattern().IsMatch(name);
    }

    /// <summary>Whether a URL query parameter name suggests it carries a credential.</summary>
    public static bool LooksLikeSecretQueryParameter(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return LooksLikeSecretName(name) || string.Equals(name, "key", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns true if a URL embeds user-info or a secret-looking query parameter.</summary>
    public static bool UrlContainsEmbeddedCredentials(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return true;
        }

        return HasSecretQueryParameter(uri.Query);
    }

    /// <summary>Strips embedded user-info and secret-looking query parameters from an absolute URL.</summary>
    public static string StripUrlCredentials(string url, out bool stripped)
    {
        stripped = false;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return url;
        }

        bool hasUserInfo = !string.IsNullOrEmpty(uri.UserInfo);
        bool hasSecretQuery = HasSecretQueryParameter(uri.Query);
        if (!hasUserInfo && !hasSecretQuery)
        {
            return url;
        }

        stripped = true;
        var builder = new UriBuilder(uri)
        {
            UserName = "",
            Password = "",
        };

        if (hasSecretQuery)
        {
            string[] kept = uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Where(pair =>
                {
                    int eq = pair.IndexOf('=');
                    string rawKey = eq >= 0 ? pair[..eq] : pair;
                    string decodedKey = Uri.UnescapeDataString(rawKey);
                    return !LooksLikeSecretQueryParameter(decodedKey);
                })
                .ToArray();
            builder.Query = string.Join('&', kept);
        }

        // Preserve default-port omission (UriBuilder emits ":443" / ":80" if Port is left set).
        if (uri.IsDefaultPort)
        {
            builder.Port = -1;
        }

        string rebuilt = builder.Uri.AbsoluteUri;
        if (!url.TrimEnd().EndsWith('/') && rebuilt.EndsWith('/') && uri.AbsolutePath == "/")
        {
            rebuilt = rebuilt.TrimEnd('/');
        }

        return rebuilt;
    }

    private static bool HasSecretQueryParameter(string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return false;
        }

        foreach (string pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = pair.IndexOf('=');
            string rawKey = eq >= 0 ? pair[..eq] : pair;
            string decodedKey = Uri.UnescapeDataString(rawKey);
            if (LooksLikeSecretQueryParameter(decodedKey))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"api[-_]?key|secret|passw(?:or)?d|credential|bearer|authori[sz]ation|(?:^|[-_])(?:access|refresh|auth|bearer|id|api|session|oauth)[-_]?tokens?$|^(?:access|refresh|auth|bearer|id|api|session|oauth)?[-_]?token$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretNamePattern();
}
