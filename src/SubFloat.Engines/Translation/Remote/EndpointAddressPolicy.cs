using System.Net;
using System.Net.Sockets;
using SubFloat.Core.Settings;

namespace SubFloat.Engines.Translation.Remote;

/// <summary>Resolves hostnames to IP addresses for endpoint policy validation and direct socket connection.</summary>
public interface IEndpointAddressResolver
{
    ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default);
}

/// <summary>Stateless DNS resolver backed by <see cref="Dns.GetHostAddressesAsync(string, CancellationToken)"/>.</summary>
public sealed class SystemEndpointAddressResolver : IEndpointAddressResolver
{
    public static SystemEndpointAddressResolver Instance { get; } = new();

    private SystemEndpointAddressResolver()
    {
    }

    public async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return [literal];
        }

        return await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Enforces the remote translation endpoint transport policy: <c>https</c> is allowed for any valid host, while
/// plaintext <c>http</c> is allowed only when every resolved IP address is loopback or RFC 1918 / IPv6 ULA private.
/// </summary>
/// <remarks>
/// Evaluating policy on resolved addresses alone has a DNS-rebinding TOCTOU window if the HTTP stack performs a second
/// lookup at connect time. <see cref="OpenAiCompatibleTranslator"/> therefore owns its transport and applies this policy
/// inside <see cref="SocketsHttpHandler.ConnectCallback"/>, connecting directly to the validated
/// <see cref="IPAddress"/>. <see cref="ValidateEndpointAsync"/> is an advisory check (for example for settings UI); it
/// does not by itself protect a separate HTTP stack.
/// </remarks>
public static class EndpointAddressPolicy
{
    private const string ChatCompletionsSuffix = "/chat/completions";

    /// <summary>
    /// Validates <paramref name="baseUrl"/> against <see cref="SettingsUrl"/> rules (absolute <c>http</c>/<c>https</c>,
    /// no user-info, query, or fragment) and returns the <c>{base}/chat/completions</c> endpoint <see cref="Uri"/>.
    /// </summary>
    public static Uri BuildChatCompletionsUri(string baseUrl)
    {
        string trimmed = (baseUrl ?? string.Empty).Trim();
        if (trimmed.Length == 0 || !SettingsUrl.IsAllowed(trimmed))
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.InvalidConfiguration,
                "Translation endpoint base URL must be an absolute http or https URL without credentials, query, or fragment.");
        }

        string normalizedBase = trimmed.TrimEnd('/');
        if (!Uri.TryCreate(normalizedBase + ChatCompletionsSuffix, UriKind.Absolute, out Uri? uri)
            || uri.Host.Length == 0
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.InvalidConfiguration,
                "Translation endpoint base URL could not be resolved to a valid chat completions URI.");
        }

        return uri;
    }

    /// <summary>Returns <c>true</c> for IPv4 <c>127.0.0.0/8</c> or IPv6 <c>::1</c> (including IPv4-mapped IPv6).</summary>
    public static bool IsLoopback(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        IPAddress normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            return normalized.TryWriteBytes(bytes, out int written) && written == 4 && bytes[0] == 127;
        }

        return IPAddress.IsLoopback(normalized);
    }

    /// <summary>
    /// Returns <c>true</c> for loopback (<c>127.0.0.0/8</c>, <c>::1</c>) and private ranges
    /// (<c>10.0.0.0/8</c>, <c>172.16.0.0/12</c>, <c>192.168.0.0/16</c>, IPv6 ULA <c>fc00::/7</c>).
    /// Explicitly rejects unspecified (<c>0.0.0.0</c>, <c>::</c>) and link-local (<c>169.254.0.0/16</c>, <c>fe80::/10</c>).
    /// </summary>
    public static bool IsLoopbackOrPrivate(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        IPAddress normalized = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

        if (normalized.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> bytes = stackalloc byte[4];
            if (!normalized.TryWriteBytes(bytes, out int written) || written != 4)
            {
                return false;
            }

            return bytes[0] == 127
                || bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
                || (bytes[0] == 192 && bytes[1] == 168);
        }

        if (normalized.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(normalized))
            {
                return true;
            }

            Span<byte> bytes = stackalloc byte[16];
            if (!normalized.TryWriteBytes(bytes, out int written) || written != 16)
            {
                return false;
            }

            // RFC 4193 Unique Local Addresses: fc00::/7 (fc00:: through fdff::)
            return (bytes[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    /// <summary>
    /// Validates <paramref name="uri"/> against the transport policy. For <c>http</c>, resolves the host via
    /// <paramref name="resolver"/> and requires every resolved address to be loopback or private.
    /// </summary>
    public static async ValueTask<IPAddress[]> ValidateEndpointAsync(
        Uri uri,
        IEndpointAddressResolver? resolver = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);

        if (!uri.IsAbsoluteUri
            || uri.Host.Length == 0
            || uri.UserInfo.Length > 0
            || uri.Query.Length > 0
            || uri.Fragment.Length > 0)
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.InvalidConfiguration,
                "Translation endpoint URI is invalid.");
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new RemoteTranslationException(
                RemoteTranslationErrorKind.InvalidConfiguration,
                "Translation endpoint URI must use http or https.");
        }

        return await ResolveAndValidateAddressesAsync(
            uri.DnsSafeHost,
            requirePrivateOrLoopback: true,
            resolver ?? SystemEndpointAddressResolver.Instance,
            cancellationToken).ConfigureAwait(false);
    }

    internal static async ValueTask<IPAddress[]> ResolveAndValidateAddressesAsync(
        string host,
        bool requirePrivateOrLoopback,
        IEndpointAddressResolver resolver,
        CancellationToken cancellationToken)
    {
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            addresses = [literal];
        }
        else
        {
            try
            {
                addresses = await resolver.ResolveAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (requirePrivateOrLoopback)
            {
                throw new RemoteTranslationException(
                    RemoteTranslationErrorKind.InsecureEndpoint,
                    "Plaintext HTTP endpoint host could not be resolved to a loopback or private address.");
            }
        }

        if (addresses is null || addresses.Length == 0)
        {
            if (requirePrivateOrLoopback)
            {
                throw new RemoteTranslationException(
                    RemoteTranslationErrorKind.InsecureEndpoint,
                    "Plaintext HTTP endpoint host resolved to no addresses.");
            }

            throw new SocketException((int)SocketError.HostNotFound);
        }

        if (requirePrivateOrLoopback)
        {
            foreach (IPAddress address in addresses)
            {
                if (address is null || !IsLoopbackOrPrivate(address))
                {
                    throw new RemoteTranslationException(
                        RemoteTranslationErrorKind.InsecureEndpoint,
                        "Plaintext HTTP endpoints are only permitted for loopback or private-range addresses.");
                }
            }
        }

        return addresses;
    }
}
