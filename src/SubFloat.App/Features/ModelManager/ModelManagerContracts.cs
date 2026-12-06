using System.Diagnostics;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Catalog;

namespace SubFloat.App.Features.ModelManager;

/// <summary>Lifecycle state of one model row in the Model Manager UI.</summary>
public enum ModelRowState
{
    NotInstalled,
    Partial,
    AwaitingLicence,
    Starting,
    Downloading,
    Verifying,
    Paused,
    Installed,
    Verified,
    Corrupt,
    ConfirmDelete,
    Failed,
    NotPublished,
}

/// <summary>Semantic severity mapped to theme brushes in XAML (always paired with vector icon + text).</summary>
public enum ModelStatusSeverity
{
    Neutral,
    Active,
    Success,
    Warning,
    Error,
}

/// <summary>
/// Testable model storage and transfer boundary used by Model Manager and Setup view models.
/// Wraps <see cref="ModelStore"/> and <see cref="IModelInventory"/> in production and fakes cleanly in unit tests.
/// </summary>
public interface IModelTransferService
{
    ModelInstallInfo GetInstallInfo(ModelCatalogEntry entry);

    Task<ModelInstallInfo> VerifyAsync(ModelCatalogEntry entry, CancellationToken cancellationToken);

    Task DownloadAsync(ModelCatalogEntry entry, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken);

    bool Delete(ModelCatalogEntry entry);
}

/// <summary>Opens validated HTTPS licence links without throwing onto the UI thread.</summary>
public interface IModelLinkOpener
{
    bool TryOpenLicenceUrl(string? url);
}

/// <summary>Production <see cref="IModelTransferService"/> delegating to <see cref="ModelStore"/> and <see cref="IModelInventory"/>.</summary>
public sealed class RuntimeModelTransferService(ModelStore store, IModelInventory inventory) : IModelTransferService
{
    private readonly ModelStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly IModelInventory _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));

    public ModelInstallInfo GetInstallInfo(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _store.GetInstallInfo(entry);
    }

    public Task<ModelInstallInfo> VerifyAsync(ModelCatalogEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _store.VerifyAsync(entry, cancellationToken);
    }

    public Task DownloadAsync(ModelCatalogEntry entry, IProgress<ModelDownloadProgress> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(progress);
        return _inventory.DownloadAsync(entry.Id, progress, cancellationToken);
    }

    public bool Delete(ModelCatalogEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return _store.Delete(entry);
    }
}

/// <summary>Opens validated <c>https://</c> licence URLs via the OS shell; refuses all other schemes.</summary>
public sealed class ShellModelLinkOpener : IModelLinkOpener
{
    public static bool TryValidateHttpsUrl(string? url, out Uri? uri)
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

    public bool TryOpenLicenceUrl(string? url)
    {
        if (!TryValidateHttpsUrl(url, out Uri? uri) || uri is null)
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = uri.AbsoluteUri,
                UseShellExecute = true,
            });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
