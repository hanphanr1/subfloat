using System.Globalization;
using System.Net;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.TranslationPreferences;

public enum EndpointProblem
{
    None,
    Required,
    Invalid,
    ModelRequired,
}

public enum KeyProblem
{
    None,
    Empty,
    TooLong,
    InvalidCharacters,
}

public enum GlossaryProblem
{
    None,
    Required,
    TooLong,
    Duplicate,
    Full,
}

/// <summary>
/// Pure input rules of the Translation page: endpoint shape, consent, API key shape and glossary limits. Consent follows
/// <see cref="RemoteEndpointPolicy.IsNonLoopbackRemoteActive"/> exactly, so "needs a dialog" and "shows the remote
/// indicator" can never disagree.
/// </summary>
public static class TranslationInputRules
{
    /// <summary>Longest API key accepted (UTF-16 code units).</summary>
    public const int MaxKeyChars = 4096;

    /// <summary>Most glossary terms (each one is sent with every remote request, so the list is kept short).</summary>
    public const int MaxGlossaryEntries = 200;

    /// <summary>Longest glossary term or translation.</summary>
    public const int MaxGlossaryTermChars = 100;

    /// <summary>Longest model name.</summary>
    public const int MaxModelChars = 200;

    public static EndpointProblem ValidateEndpoint(string? baseUrl, string? model)
    {
        string url = (baseUrl ?? string.Empty).Trim();
        if (url.Length == 0)
        {
            return EndpointProblem.Required;
        }

        if (!SettingsUrl.IsAllowed(url) || !Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return EndpointProblem.Invalid;
        }

        string name = (model ?? string.Empty).Trim();
        if (name.Length == 0 || name.Length > MaxModelChars || name.Any(char.IsControl))
        {
            return EndpointProblem.ModelRequired;
        }

        return EndpointProblem.None;
    }

    /// <summary>True when text sent to <paramref name="baseUrl"/> would leave this device (not localhost / loopback IP).</summary>
    public static bool RequiresConsent(string? baseUrl) =>
        RemoteEndpointPolicy.IsNonLoopbackRemoteActive(new TranslationSettings
        {
            Provider = TranslationProvider.OpenAiCompatible,
            ConsentGiven = true,
            Endpoint = new TranslationEndpoint { BaseUrl = baseUrl ?? string.Empty },
        });

    /// <summary>Same scheme, host and port. Consent is given to an origin; any other origin asks again.</summary>
    public static bool IsSameOrigin(string? first, string? second)
    {
        if (!Uri.TryCreate((first ?? string.Empty).Trim(), UriKind.Absolute, out Uri? a)
            || !Uri.TryCreate((second ?? string.Empty).Trim(), UriKind.Absolute, out Uri? b))
        {
            return false;
        }

        return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.IdnHost.TrimEnd('.'), b.IdnHost.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port;
    }

    /// <summary>
    /// Host for display in the consent dialog and the remote indicator, with the port when it is not the scheme's
    /// default (consent is per origin, so a new port must look different).
    /// </summary>
    public static string HostOf(string? baseUrl)
    {
        if (!Uri.TryCreate((baseUrl ?? string.Empty).Trim(), UriKind.Absolute, out Uri? uri))
        {
            return string.Empty;
        }

        return uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>
    /// Plain <c>http</c> to a host that is not loopback and not a private-range IP literal. The engine refuses it unless
    /// the name resolves to a private address, so the page explains this before the user tests.
    /// </summary>
    public static bool IsPlainHttpBeyondThisNetwork(string? baseUrl)
    {
        string url = (baseUrl ?? string.Empty).Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || !RequiresConsent(url))
        {
            return false;
        }

        string host = uri.IdnHost.Trim('[', ']');
        return !(IPAddress.TryParse(host, out IPAddress? ip) && Engines.Translation.Remote.EndpointAddressPolicy.IsLoopbackOrPrivate(ip));
    }

    public static KeyProblem ValidateKey(string? raw, out string trimmed)
    {
        trimmed = (raw ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return KeyProblem.Empty;
        }

        if (trimmed.Length > MaxKeyChars)
        {
            trimmed = string.Empty;
            return KeyProblem.TooLong;
        }

        // Same rule the translator applies before building the bearer header.
        foreach (char c in trimmed)
        {
            if (c <= 0x20 || c >= 0x7F)
            {
                trimmed = string.Empty;
                return KeyProblem.InvalidCharacters;
            }
        }

        return KeyProblem.None;
    }

    /// <param name="existing">The saved glossary.</param>
    /// <param name="editedOriginal">When editing, the saved term being replaced (it may keep its own spelling).</param>
    public static GlossaryProblem ValidateGlossary(
        string source,
        string target,
        IReadOnlyList<GlossaryEntry> existing,
        string? editedOriginal = null)
    {
        ArgumentNullException.ThrowIfNull(existing);
        if (string.IsNullOrWhiteSpace(source) || string.IsNullOrWhiteSpace(target))
        {
            return GlossaryProblem.Required;
        }

        if (source.Trim().Length > MaxGlossaryTermChars || target.Trim().Length > MaxGlossaryTermChars)
        {
            return GlossaryProblem.TooLong;
        }

        if (editedOriginal is null && existing.Count >= MaxGlossaryEntries)
        {
            return GlossaryProblem.Full;
        }

        string trimmed = source.Trim();
        foreach (GlossaryEntry entry in existing)
        {
            if (editedOriginal is not null && string.Equals(entry.Source, editedOriginal, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(entry.Source?.Trim(), trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return GlossaryProblem.Duplicate;
            }
        }

        return GlossaryProblem.None;
    }
}
