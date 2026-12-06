using System.Windows;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>
/// Activates global hotkeys when the WPF shell starts and releases every hotkey on app exit or host stop.
/// Headless hosts (<c>--self-test</c>, unit tests without <see cref="Application.Current"/>) cleanly no-op.
/// </summary>
internal sealed class HotkeysHostedService : IHostedService, IDisposable
{
    private readonly IGlobalHotkeyService hotkeys;
    private readonly HotkeyCommandDispatcher dispatcher;
    private readonly AppController controller;
    private readonly ILogger logger;
    private Application? attachedApp;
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

        attachedApp = app;
        app.Exit += OnApplicationExit;

        await controller.InitializeAsync().WaitAsync(cancellationToken).ConfigureAwait(true);
        AppSettings settings = await controller.GetSettingsAsync().WaitAsync(cancellationToken).ConfigureAwait(true);
        if (cancellationToken.IsCancellationRequested || Volatile.Read(ref stopped) != 0)
        {
            return;
        }

        HotkeyRegistrationSnapshot snapshot = hotkeys.ApplySettings(settings.Hotkeys);
        if (snapshot.HasConflicts)
        {
            logger.LogWarning("Global hotkey startup reported {Count} conflict(s).", snapshot.Conflicts.Length);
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

        if (attachedApp is { } app)
        {
            app.Exit -= OnApplicationExit;
            attachedApp = null;
        }

        try
        {
            hotkeys.UnregisterAll();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to release global hotkeys during shutdown.");
        }
    }
}
