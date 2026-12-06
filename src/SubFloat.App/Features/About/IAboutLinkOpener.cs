using System.Diagnostics;
using System.IO;

namespace SubFloat.App.Features.About;

public interface IAboutLinkOpener
{
    void OpenExternalUrl(string url);

    void OpenLocalNoticesFile(string filePath);
}

/// <summary>
/// Opens validated HTTPS links or the bundled notices file via the OS shell.
/// Refuses non-HTTPS URLs and arbitrary local paths.
/// </summary>
public sealed class AboutShellLinkOpener : IAboutLinkOpener
{
    public static bool TryGetAllowedExternalUri(string? url, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? parsed)
            && string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(parsed.Host))
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    public static bool IsAllowedExternalUrl(string? url) => TryGetAllowedExternalUri(url, out _);

    public void OpenExternalUrl(string url)
    {
        if (!TryGetAllowedExternalUri(url, out Uri? uri) || uri is null)
        {
            throw new InvalidOperationException("Only HTTPS links can be opened.");
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = uri.AbsoluteUri,
            UseShellExecute = true,
        });
    }

    public void OpenLocalNoticesFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)
            || !string.Equals(Path.GetFileName(filePath), FileThirdPartyNoticesProvider.NoticesFileName, StringComparison.OrdinalIgnoreCase)
            || !File.Exists(filePath))
        {
            throw new FileNotFoundException("Third-party notices file was not found.", FileThirdPartyNoticesProvider.NoticesFileName);
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = Path.GetFullPath(filePath),
            UseShellExecute = true,
        });
    }
}
