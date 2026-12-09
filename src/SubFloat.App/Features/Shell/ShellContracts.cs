using System.Net;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Shell;

/// <summary>Marshals event-driven callbacks from background threads onto the UI thread without polling.</summary>
public interface IUiDispatcher
{
    bool CheckAccess();

    void InvokeAsync(Action action);
}

/// <summary>Notifies shell components on the UI thread just before the WPF dispatcher stops.</summary>
public interface IAppShutdownHook
{
    event EventHandler? Exiting;
}

/// <summary>Applies Dark, Light, or High-Contrast theme dictionaries live without restarting the app.</summary>
public interface IThemeApplier
{
    ResolvedTheme CurrentTheme { get; }

    event EventHandler<ResolvedTheme>? ThemeChanged;

    ResolvedTheme Apply(ThemePreference preference);
}

/// <summary>Clipboard abstraction so diagnostic copy actions remain testable and transcript-free.</summary>
public interface IClipboardService
{
    bool TrySetText(string text);
}

/// <summary>Versioned settings snapshot preventing stale out-of-order continuations from regressing UI bindings.</summary>
public sealed record SettingsSnapshot(long Version, AppSettings Settings);

/// <summary>Navigates the main window to a registered <c>INavPage</c> by id or fix action.</summary>
public interface IShellNavigator
{
    bool CanNavigate(string pageId);

    bool CanNavigateForFix(AppFixAction fix);

    bool Navigate(string pageId);

    bool TryNavigateForFix(AppFixAction fix);
}

/// <summary>
/// Dependency-free router implementing <see cref="IShellNavigator"/> so feature pages can request
/// cross-page navigation without introducing a circular DI reference to <see cref="ShellViewModel"/>.
/// </summary>
public sealed class ShellNavigationRouter : IShellNavigator
{
    private readonly Lock _gate = new();
    private IShellNavigator? _target;

    public void Attach(IShellNavigator target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (_gate)
        {
            _target = target;
        }
    }

    public void Detach(IShellNavigator target)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_target, target))
            {
                _target = null;
            }
        }
    }

    public bool CanNavigate(string pageId)
    {
        IShellNavigator? current = CurrentTarget();
        return current is not null && current.CanNavigate(pageId);
    }

    public bool CanNavigateForFix(AppFixAction fix)
    {
        IShellNavigator? current = CurrentTarget();
        return current is not null && current.CanNavigateForFix(fix);
    }

    public bool Navigate(string pageId)
    {
        IShellNavigator? current = CurrentTarget();
        return current is not null && current.Navigate(pageId);
    }

    public bool TryNavigateForFix(AppFixAction fix)
    {
        IShellNavigator? current = CurrentTarget();
        return current is not null && current.TryNavigateForFix(fix);
    }

    private IShellNavigator? CurrentTarget()
    {
        lock (_gate)
        {
            return _target;
        }
    }
}

/// <summary>
/// Lazy main-window service consumed by single-instance activation (LC-28), tray menu (LC-33),
/// and feature pages (LC-34..LC-39). Never constructs the WPF window until <see cref="Show"/> is called.
/// </summary>
public interface IMainWindowService : IShellNavigator
{
    bool IsOpen { get; }

    string? ActivePageId { get; }

    void Show(string? pageId = null);

    void Hide();
}

/// <summary>Window host seam used by <see cref="MainWindowCoordinator"/> so lifecycle tests run headlessly.</summary>
public interface IMainWindowHost
{
    bool IsVisible { get; }

    event EventHandler<WindowClosingRequest>? ClosingRequested;

    void Show();

    void Activate();

    void Hide();

    void CloseForShutdown();
}

/// <summary>Mutable close-interception token raised by <see cref="IMainWindowHost.ClosingRequested"/>.</summary>
public sealed class WindowClosingRequest
{
    public bool Cancel { get; set; }
}

/// <summary>
/// Narrow facade over <see cref="AppController"/> consumed by Shell, Overview, and Settings view models.
/// Adds a monotonic versioned <see cref="SettingsChanged"/> notification so UI pages stay synchronised without polling.
/// </summary>
public interface IShellController
{
    event Action<AppState>? StateChanged;

    event Action<SettingsSnapshot>? SettingsChanged;

    event Action<CaptionPresenter?>? PresenterChanged;

    AppState State { get; }

    AppSettings CurrentSettings { get; }

    long SettingsVersion { get; }

    CaptionPresenter? Presenter { get; }

    Task<AppSettings> GetSettingsAsync();

    Task<SettingsSnapshot> GetSettingsSnapshotAsync();

    Task InitializeAsync();

    Task StartAsync();

    Task StopAsync();

    Task PauseAsync();

    Task ResumeAsync();

    Task TogglePauseAsync();

    Task SetModeAsync(CaptionMode mode);

    Task SetLockedAsync(bool locked);

    Task SetOverlayVisibleAsync(bool visible);

    Task UpdateSettingsAsync(Action<AppSettings> edit);

    Task<bool> ExecuteFixAsync(AppFixAction fix);

    /// <summary>An online translation key was saved or removed: refreshes state that depends on it, such as the offline hint.</summary>
    Task OnlineKeyChangedAsync() => Task.CompletedTask;
}

/// <summary>
/// Evaluates SPEC §4.4 / §5.3 privacy rule and canonical fix-action routing.
/// </summary>
public static class RemoteEndpointPolicy
{
    public static bool IsNonLoopbackRemoteActive(TranslationSettings? translation)
    {
        if (translation is null
            || translation.Provider != TranslationProvider.OpenAiCompatible
            || !translation.ConsentGiven)
        {
            return false;
        }

        string? raw = translation.Endpoint?.BaseUrl?.Trim();
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        if (!Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (uri.IsLoopback)
        {
            return false;
        }

        string host = uri.IdnHost.TrimEnd('.');
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IPAddress.TryParse(host, out IPAddress? ip) && IPAddress.IsLoopback(ip))
        {
            return false;
        }

        return true;
    }

    public static bool IsControllerOwnedFix(AppFixAction fix) => fix is
        AppFixAction.Retry
        or AppFixAction.DownloadModel
        or AppFixAction.RetryDownload
        or AppFixAction.RedownloadModel
        or AppFixAction.UseSmallerModel;

    public static string? PageIdForFix(AppFixAction fix) => fix switch
    {
        AppFixAction.OpenSetup or AppFixAction.DownloadModel or AppFixAction.RedownloadModel or AppFixAction.RetryDownload or AppFixAction.FreeDiskSpace or AppFixAction.UseSmallerModel => "models",
        AppFixAction.ChooseAudioSource or AppFixAction.OpenPrivacySettings => "audio",
        AppFixAction.OpenHistorySettings => "history",
        AppFixAction.OpenTranslationSettings or AppFixAction.TestConnection => "translation",
        _ => null,
    };
}
