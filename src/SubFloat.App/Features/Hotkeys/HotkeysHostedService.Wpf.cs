using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>
/// Activates global hotkeys when the WPF shell starts and releases every hotkey on app exit or host stop.
/// Marshals all <see cref="Application"/> event subscriptions onto the WPF UI <see cref="Dispatcher"/> so
/// <see cref="IHostedService.StartAsync"/> and <see cref="IHostedService.StopAsync"/> are safe from any thread.
/// Headless hosts (<c>--self-test</c>, unit tests without <see cref="Application.Current"/>) cleanly no-op.
/// </summary>
internal sealed class HotkeysHostedService : IHostedService, IDisposable
{
    private readonly IGlobalHotkeyService hotkeys;
    private readonly HotkeyCommandDispatcher dispatcher;
    private readonly AppController controller;
    private readonly ILogger logger;
    private Application? attachedApp;
    private Dispatcher? appDispatcher;
    private int stopped;

    public HotkeysHostedService(
        IGlobalHotkeyService hotkeys,
        HotkeyCommandDispatcher dispatcher,
        AppController controller,
        ILogger<HotkeysHostedService>? logger = null)
    {
        this.hotkeys = hotkeys ?? throw new ArgumentNullException(nameof(hotkeys));
        this.dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        this.controller = controller ?? throw new ArgumentNullException(nameof(controller));
        this.logger = logger ?? NullLogger<HotkeysHostedService>.Instance;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Application? app = Application.Current;
        if (app is null)
        {
            // Headless host (--self-test / non-UI tests): create no Win32 window and register no hotkeys.
            return;
        }

        Dispatcher ui = app.Dispatcher;
        if (ui.HasShutdownStarted || ui.HasShutdownFinished)
        {
            return;
        }

        await RunOnDispatcherAsync(ui, () =>
        {
            if (Volatile.Read(ref stopped) != 0)
            {
                return;
            }

            attachedApp = app;
            appDispatcher = ui;
            app.Exit += OnApplicationExit;
        }, cancellationToken).ConfigureAwait(false);

        await controller.InitializeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        AppSettings settings = await controller.GetSettingsAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested || Volatile.Read(ref stopped) != 0 || ui.HasShutdownStarted || ui.HasShutdownFinished)
        {
            return;
        }

        // ApplySettings marshals onto the UI dispatcher via IHotkeyBackend.InvokeOnOwner before taking operationGate.
        HotkeyRegistrationSnapshot snapshot = hotkeys.ApplySettings(settings.Hotkeys);
        if (snapshot.HasConflicts)
        {
            string details = string.Join(", ", snapshot.Conflicts.Select(c => $"{c.Action} ({c.DisplayGesture}: {c.Status})"));
            logger.LogWarning(
                "Global hotkey startup reported {Count} conflict(s): {Conflicts}. Open Hotkey Settings to retry or rebind.",
                snapshot.Conflicts.Length,
                details);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        ReleaseHotkeys();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        ReleaseHotkeys();
        dispatcher.Dispose();
    }

    private void OnApplicationExit(object sender, ExitEventArgs e) => ReleaseHotkeys();

    private void ReleaseHotkeys()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0)
        {
            return;
        }

        DetachApplicationExit();

        try
        {
            hotkeys.UnregisterAll();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release global hotkeys during shutdown.");
        }
    }

    private void DetachApplicationExit()
    {
        Application? app = Interlocked.Exchange(ref attachedApp, null);
        Dispatcher? ui = appDispatcher;
        if (app is null || ui is null)
        {
            return;
        }

        if (ui.CheckAccess())
        {
            app.Exit -= OnApplicationExit;
        }
        else if (!ui.HasShutdownStarted && !ui.HasShutdownFinished)
        {
            try
            {
                ui.BeginInvoke(DispatcherPriority.Normal, () => app.Exit -= OnApplicationExit);
            }
            catch (InvalidOperationException)
            {
                // Dispatcher shut down concurrently.
            }
        }
    }

    private static Task RunOnDispatcherAsync(Dispatcher ui, Action action, CancellationToken cancellationToken)
    {
        if (ui.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return ui.InvokeAsync(action, DispatcherPriority.Normal, cancellationToken).Task;
    }
}
