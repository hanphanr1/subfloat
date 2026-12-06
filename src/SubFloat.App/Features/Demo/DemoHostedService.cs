using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Features.Controller;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Automatically starts the caption pipeline after the host has started (so Overlay and Tray hosted services never
/// wait on model loading) when the app launches with <c>--demo</c>, selecting an installed ASR model when available
/// and optionally exiting cleanly once the demo clip finishes (<c>--demo-auto-exit</c>).
/// Registered ONLY when <c>--demo</c> is passed (zero overhead in normal launches).
/// </summary>
public sealed class DemoHostedService : IHostedService, IDisposable
{
    private static readonly TimeSpan AutoExitSettleDelay = TimeSpan.FromMilliseconds(1_500);

    private readonly AppController _controller;
    private readonly ModelCatalog _catalog;
    private readonly IModelInventory _inventory;
    private readonly IAppShell _appShell;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly DemoOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stopCts = new();

    private CancellationTokenRegistration _startedRegistration;
    private Task? _launchTask;
    private Task? _exitTask;
    private ITimer? _exitTimer;
    private bool _started;
    private bool _stopped;
    private bool _exitScheduled;

    public DemoHostedService(
        AppController controller,
        ModelCatalog catalog,
        IModelInventory inventory,
        IAppShell appShell,
        IHostApplicationLifetime lifetime,
        DemoOptions options,
        TimeProvider time,
        ILogger<DemoHostedService>? logger = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _appShell = appShell ?? throw new ArgumentNullException(nameof(appShell));
        _lifetime = lifetime ?? throw new ArgumentNullException(nameof(lifetime));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return Task.CompletedTask;
        }

        lock (_gate)
        {
            if (_started || _stopped)
            {
                return Task.CompletedTask;
            }

            _started = true;
            _startedRegistration = _lifetime.ApplicationStarted.Register(OnApplicationStarted);
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        (Task? launch, Task? exit) = BeginCleanup();
        await AwaitPendingTaskAsync(launch, "Demo startup task", cancellationToken).ConfigureAwait(false);
        await AwaitPendingTaskAsync(exit, "Demo auto-exit task", cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _ = BeginCleanup();
        _stopCts.Dispose();
    }

    private async Task AwaitPendingTaskAsync(Task? pending, string taskLabel, CancellationToken cancellationToken)
    {
        if (pending is null)
        {
            return;
        }

        try
        {
            await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "{TaskLabel} ended with an error during shutdown.", taskLabel);
        }
    }

    private void OnApplicationStarted()
    {
        lock (_gate)
        {
            if (_stopped || _launchTask is not null)
            {
                return;
            }

            _launchTask = Task.Run(() => StartDemoPipelineAsync(_stopCts.Token));
        }
    }

    private async Task StartDemoPipelineAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _controller.InitializeAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            AppSettings settings = await _controller.GetSettingsAsync().WaitAsync(cancellationToken).ConfigureAwait(false);

            Func<string, ModelReadiness> realReadiness = _inventory is DemoModelInventory demoInv
                ? demoInv.GetRealReadiness
                : _inventory.GetReadiness;

            string? installedModel = DemoModelSelector.SelectBestInstalledAsrModel(_catalog, settings.Asr.ModelId, realReadiness);
            if (installedModel is not null)
            {
                if (!string.Equals(installedModel, settings.Asr.ModelId, StringComparison.OrdinalIgnoreCase))
                {
                    await _controller.UpdateSettingsAsync(s => s.Asr.ModelId = installedModel)
                        .WaitAsync(cancellationToken)
                        .ConfigureAwait(false);
                }

                _logger.LogInformation("Demo mode starting with real ASR model {ModelId}.", installedModel);
            }
            else if (_inventory is DemoModelInventory { CanUseScriptedFallback: true })
            {
                _logger.LogWarning(
                    "Demo mode starting with explicitly opted-in scripted fallback transcriber ({Marker}; no real ASR model installed).",
                    DemoFallbackTranscriber.ScriptedMarker);
            }
            else
            {
                _logger.LogInformation("Demo mode starting with real ASR requirement; no ready ASR model found on disk.");
            }

            if (_options.AutoExitOnComplete)
            {
                _controller.StateChanged += OnControllerStateChanged;
            }

            await _controller.StartAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host is shutting down.
        }
        catch (ObjectDisposedException)
        {
            // Controller already disposed during shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Demo mode failed to start captions.");
        }
    }

    private void OnControllerStateChanged(AppState state)
    {
        if (state.Issue?.Code != AppIssueCode.SourceEnded)
        {
            return;
        }

        lock (_gate)
        {
            if (_stopped || _exitScheduled)
            {
                return;
            }

            _exitScheduled = true;
            _exitTimer = _time.CreateTimer(
                static s => ((DemoHostedService)s!).TriggerExit(),
                this,
                AutoExitSettleDelay,
                Timeout.InfiniteTimeSpan);
        }
    }

    private void TriggerExit()
    {
        lock (_gate)
        {
            if (_stopped || _exitTask is not null)
            {
                return;
            }

            _exitTask = Task.Run(() => StopControllerAndExitAsync(_stopCts.Token));
        }
    }

    private async Task StopControllerAndExitAsync(CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Demo clip finished; stopping caption controller before requesting clean exit.");
            await _controller.StopAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown took over externally.
            return;
        }
        catch (ObjectDisposedException)
        {
            // Controller was already disposed during shutdown.
            return;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Demo auto-exit failed to stop caption controller cleanly.");
        }

        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }
        }

        _logger.LogInformation("Demo clip finished; requesting clean exit.");
        _appShell.RequestExit(ShellExitCodes.Ok);
    }

    private (Task? Launch, Task? Exit) BeginCleanup()
    {
        ITimer? timer;
        CancellationTokenRegistration reg;
        Task? launch;
        Task? exit;
        lock (_gate)
        {
            if (_stopped)
            {
                return (_launchTask, _exitTask);
            }

            _stopped = true;
            timer = _exitTimer;
            _exitTimer = null;
            reg = _startedRegistration;
            _startedRegistration = default;
            launch = _launchTask;
            exit = _exitTask;
        }

        _controller.StateChanged -= OnControllerStateChanged;
        reg.Dispose();
        timer?.Dispose();
        try
        {
            _stopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        return (launch, exit);
    }
}
