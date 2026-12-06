using Microsoft.Extensions.Hosting;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Shell;

/// <summary>
/// Bootstraps the shell on app start: initializes <see cref="IShellController"/> (settings load + cheap file-size check),
/// syncs language, theme, and reduced-motion preferences, binds single-instance activation to
/// <see cref="MainWindowCoordinator.Show"/>, and hooks application exit on the UI thread before the dispatcher stops.
/// </summary>
public sealed class ShellHostedService : IHostedService
{
    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IThemeApplier _themeApplier;
    private readonly ReducedMotionService _reducedMotion;
    private readonly IAppShell _appShell;
    private readonly MainWindowCoordinator _mainWindow;
    private readonly IAppShutdownHook? _shutdownHook;

    public ShellHostedService(
        IShellController controller,
        Localizer localizer,
        IThemeApplier themeApplier,
        ReducedMotionService reducedMotion,
        IAppShell appShell,
        MainWindowCoordinator mainWindow,
        IAppShutdownHook? shutdownHook = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _themeApplier = themeApplier ?? throw new ArgumentNullException(nameof(themeApplier));
        _reducedMotion = reducedMotion ?? throw new ArgumentNullException(nameof(reducedMotion));
        _appShell = appShell ?? throw new ArgumentNullException(nameof(appShell));
        _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
        _shutdownHook = shutdownHook;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _controller.InitializeAsync().ConfigureAwait(false);
        AppSettings settings = _controller.CurrentSettings;

        ApplyUiSettings(settings);
        _controller.SettingsChanged += OnSettingsChanged;
        _appShell.ActivationRequested += OnActivationRequested;
        if (_shutdownHook is not null)
        {
            _shutdownHook.Exiting += OnAppExiting;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (_shutdownHook is not null)
        {
            _shutdownHook.Exiting -= OnAppExiting;
        }

        _appShell.ActivationRequested -= OnActivationRequested;
        _controller.SettingsChanged -= OnSettingsChanged;
        _mainWindow.Shutdown();
        return Task.CompletedTask;
    }

    private void ApplyUiSettings(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.Ui.Language))
        {
            try
            {
                _localizer.SetCulture(settings.Ui.Language);
            }
            catch (Exception)
            {
                // Ignore unrecognized language values from legacy files; keep current culture.
            }
        }

        _reducedMotion.Preference = settings.Ui.ReducedMotion;
        _themeApplier.Apply(settings.Ui.Theme);
    }

    private void OnSettingsChanged(SettingsSnapshot snapshot) =>
        _reducedMotion.Preference = snapshot.Settings.Ui.ReducedMotion;

    private void OnActivationRequested(object? sender, EventArgs e) => _mainWindow.Show();

    private void OnAppExiting(object? sender, EventArgs e) => _mainWindow.Shutdown();
}
