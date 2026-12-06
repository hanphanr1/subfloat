using System.Net;
using SubFloat.Core.Settings;
using SubFloat.Engines.Translation.Remote;

namespace SubFloat.App.Features.Tray;

/// <summary>
/// Pure, network-free classifier for AC11 / SPEC §4.4: determines whether a configured translation endpoint is an
/// active non-loopback remote endpoint (meaning transcript text leaves this device). Never performs DNS or sockets I/O.
/// </summary>
public static class RemoteEndpointIndicator
{
    public static bool IsNonLoopbackActive(TranslationSettings? translation)
    {
        if (translation is null
            || translation.Provider != TranslationProvider.OpenAiCompatible
            || !translation.ConsentGiven)
        {
            return false;
        }

        string baseUrl = (translation.Endpoint?.BaseUrl ?? string.Empty).Trim();
        if (baseUrl.Length == 0 || !SettingsUrl.IsAllowed(baseUrl))
        {
            return false;
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) || uri.Host.Length == 0)
        {
            return false;
        }

        return !IsLoopbackHost(uri.DnsSafeHost);
    }

    public static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        string trimmed = host.Trim().Trim('[', ']');
        if (string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase)
            || trimmed.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(trimmed, out IPAddress? ip) && EndpointAddressPolicy.IsLoopback(ip);
    }
}
