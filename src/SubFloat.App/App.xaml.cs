using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Crash;
using SubFloat.App.Infrastructure.SingleInstance;

namespace SubFloat.App;

/// <summary>
/// The WPF application. A tray app: it lives until <see cref="IAppShell.RequestExit"/> or session end, not until the
/// last window closes. Created by <see cref="AppRunner"/>, which owns the host, logging and shutdown.
/// </summary>
public partial class App : Application, IAppShell
{
    private readonly CrashHandler _crash;
    private readonly ILogger _log;
    private AppHost? _host;

    internal App(CrashHandler crash, ILogger log)
    {
        _crash = crash;
        _log = log;
    }

    public event EventHandler? ActivationRequested;

    public void RequestExit(int exitCode = ShellExitCodes.Ok) =>
        Dispatcher.BeginInvoke(() => Shutdown(exitCode));

    internal void Attach(AppHost host, IInstanceGate gate)
    {
        _host = host;
        gate.ActivationRequested += OnActivationSignal;
    }

    internal void Detach(IInstanceGate gate) => gate.ActivationRequested -= OnActivationSignal;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        _ = StartHostAsync();
    }

    private async Task StartHostAsync()
    {
        try
        {
            // Hosted services start on the UI thread, so a feature may create its UI objects here.
            await _host!.StartAsync();
            _log.LogInformation("SubFloat {Version} started ({Launch}).", _host.Context.Version, _host.Context);
        }
        catch (Exception ex)
        {
            _crash.OnUnhandledException(ex, "AppHost.Start", isTerminating: true);
            Shutdown(ShellExitCodes.Failure);
        }
    }

    private void OnActivationSignal(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(() =>
        {
            _log.LogInformation("Activation requested by another launch.");
            ActivationRequested?.Invoke(this, EventArgs.Empty);
        });

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // Always handled: a burst of failures ends the app through the normal shutdown path (services stopped,
        // pipeline disposed) instead of tearing the process down mid-flight.
        e.Handled = true;
        if (!_crash.OnUiThreadException(e.Exception))
        {
            Shutdown(ShellExitCodes.Failure);
        }
    }
}
