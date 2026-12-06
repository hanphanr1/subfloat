using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;

namespace SubFloat.App.Features.Setup;

/// <summary>
/// Wires <see cref="TrayNavigationTarget.Setup"/> to <see cref="ISetupWindowService"/> (unregistering cleanly on stop/dispose)
/// and opens the Setup window automatically on zero-config first run when <see cref="AppStatus.SetupRequired"/> is reported
/// in interactive mode. Never instantiates Setup during <c>--self-test</c>, <c>--demo</c>, headless runs, or when models are installed.
/// </summary>
public sealed class SetupHostedService : IHostedService, IDisposable
{
    private readonly IShellController _controller;
    private readonly ITrayNavigationService _trayNavigation;
    private readonly SetupCoordinator _coordinator;
    private readonly AppLaunchContext _launchContext;
    private readonly Func<bool> _isInteractive;
    private readonly IAppShutdownHook? _shutdownHook;

    private IDisposable? _trayRegistration;
    private bool _disposed;

    public SetupHostedService(
        IShellController controller,
        ITrayNavigationService trayNavigation,
        SetupCoordinator coordinator,
        AppLaunchContext launchContext,
        Func<bool> isInteractive,
        IAppShutdownHook? shutdownHook = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _trayNavigation = trayNavigation ?? throw new ArgumentNullException(nameof(trayNavigation));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _launchContext = launchContext ?? throw new ArgumentNullException(nameof(launchContext));
        _isInteractive = isInteractive ?? throw new ArgumentNullException(nameof(isInteractive));
        _shutdownHook = shutdownHook;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        _trayRegistration ??= _trayNavigation.RegisterHandler(OnTrayNavigationRequested, TrayNavigationTarget.Setup);

        if (_shutdownHook is not null)
        {
            _shutdownHook.Exiting += OnAppExiting;
        }

        if (_launchContext.Options.Command != ShellCommand.Run || _launchContext.Options.Demo || !_isInteractive())
        {
            return;
        }

        await _controller.InitializeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (!_disposed && _controller.State.Status == AppStatus.SetupRequired)
        {
            _coordinator.Show();
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Cleanup();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Cleanup();
    }

    private void Cleanup()
    {
        if (_shutdownHook is not null)
        {
            _shutdownHook.Exiting -= OnAppExiting;
        }

        IDisposable? reg = Interlocked.Exchange(ref _trayRegistration, null);
        reg?.Dispose();
        _coordinator.Shutdown();
    }

    private void OnTrayNavigationRequested(TrayNavigationTarget target)
    {
        if (!_disposed && target == TrayNavigationTarget.Setup)
        {
            _coordinator.Show();
        }
    }

    private void OnAppExiting(object? sender, EventArgs e) => _coordinator.Shutdown();
}
