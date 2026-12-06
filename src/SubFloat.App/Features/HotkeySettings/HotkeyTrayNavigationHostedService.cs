using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>
/// Registers <see cref="TrayNavigationTarget.Hotkeys"/> with <see cref="ITrayNavigationService"/> to open the Hotkeys
/// page in the main window (for tray conflict-fix navigation), and cleanly unregisters on stop or dispose.
/// </summary>
public sealed class HotkeyTrayNavigationHostedService : IHostedService, IDisposable
{
    private readonly ITrayNavigationService? _trayNavigation;
    private readonly IMainWindowService? _mainWindow;
    private IDisposable? _registration;

    public HotkeyTrayNavigationHostedService(
        ITrayNavigationService? trayNavigation = null,
        IMainWindowService? mainWindow = null)
    {
        _trayNavigation = trayNavigation;
        _mainWindow = mainWindow;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_trayNavigation is not null && _mainWindow is not null && _registration is null)
        {
            _registration = _trayNavigation.RegisterHandler(
                _ => _mainWindow.Show(HotkeySettingsNavPage.PageId),
                TrayNavigationTarget.Hotkeys);
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Unregister();
        return Task.CompletedTask;
    }

    public void Dispose() => Unregister();

    private void Unregister()
    {
        IDisposable? reg = Interlocked.Exchange(ref _registration, null);
        reg?.Dispose();
    }
}
