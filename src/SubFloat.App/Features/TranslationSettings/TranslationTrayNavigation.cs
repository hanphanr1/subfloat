using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;

namespace SubFloat.App.Features.TranslationPreferences;

/// <summary>
/// Routes the tray menu's "Settings" item to the Translation page while the app runs. The registration is dropped on
/// stop, so the tray never shows an item that does nothing.
/// </summary>
public sealed class TranslationTrayNavigation(ITrayNavigationService navigation, IMainWindowService mainWindow) : IHostedService
{
    private readonly ITrayNavigationService _navigation = navigation ?? throw new ArgumentNullException(nameof(navigation));
    private readonly IMainWindowService _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
    private readonly Lock _gate = new();
    private IDisposable? _registration;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        IDisposable registration = _navigation.RegisterHandler(
            _ => _mainWindow.Show(TranslationSettingsNavPage.PageId),
            TrayNavigationTarget.Settings);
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
        IDisposable? registration;
        lock (_gate)
        {
            registration = _registration;
            _registration = null;
        }

        registration?.Dispose();
        return Task.CompletedTask;
    }
}
