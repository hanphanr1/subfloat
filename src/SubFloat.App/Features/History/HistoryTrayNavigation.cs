using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;

namespace SubFloat.App.Features.History;

/// <summary>
/// Routes the system tray's "History" menu item to the History page while the app runs.
/// Unregisters cleanly on <see cref="StopAsync"/> and <see cref="Dispose"/> so the tray never exposes an inert item.
/// </summary>
public sealed class HistoryTrayNavigation(ITrayNavigationService navigation, IMainWindowService mainWindow)
    : IHostedService, IDisposable
{
    private readonly ITrayNavigationService _navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
    private readonly IMainWindowService _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
    private readonly Lock _gate = new();
    private IDisposable? _registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        IDisposable registration = _navigation.RegisterHandler(
            _ => _mainWindow.Show(HistoryNavPage.PageId),
            TrayNavigationTarget.History);

        IDisposable? previous;
        lock (_gate)
        {
            previous = _registration;
            _registration = registration;
        }

        previous?.Dispose();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        ReleaseRegistration();
        return Task.CompletedTask;
    }

    public void Dispose() => ReleaseRegistration();

    private void ReleaseRegistration()
    {
        IDisposable? registration;
        lock (_gate)
        {
            registration = _registration;
            _registration = null;
        }

        registration?.Dispose();
    }
}
