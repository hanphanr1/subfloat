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

    [GeneratedRegex(@"api[-_]?key|secret|token|passw(or)?d|credential|bearer|authori[sz]ation", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretNamePattern();
}
