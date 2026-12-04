namespace SubFloat.Core.Settings;

/// <summary>
/// The only URL shape a settings field may hold: an absolute <c>http</c>/<c>https</c> URL with a host and an optional
/// port and path. User-info, a query and a fragment are refused outright, so a credential pasted into a URL
/// (<c>user:pass@</c>, <c>?api_key=</c>, <c>#access_token=</c>) can never be stored; keys belong in <see cref="ISecretStore"/>.
/// </summary>
public static class SettingsUrl
{
    /// <summary>Whether <paramref name="url"/> may be stored. An empty or blank value means "unset" and is allowed.</summary>
    public static bool IsAllowed(string? url)
    {
        string trimmed = (url ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return true;
        }

        // Refuse the delimiters themselves, not only what Uri parses out of them: "https://host/v1?" and "…#" are
        // rejected too, and so is any spelling Uri might normalise differently.
        if (trimmed.AsSpan().IndexOfAny('?', '#', '@') >= 0 || trimmed.AsSpan().IndexOfAny('\\', '\r', '\n') >= 0)
        {
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        bool web = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        return web
            && !trimmed.StartsWith("//", StringComparison.Ordinal)
            && uri.Host.Length > 0
            && uri.UserInfo.Length == 0
            && uri.Query.Length == 0
            && uri.Fragment.Length == 0;
    }
}
