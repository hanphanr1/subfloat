using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Features.Controller;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Demo;

/// <summary>
/// Automatically starts the caption pipeline when the app launches with <c>--demo</c>, selecting an installed ASR
/// model when available and optionally exiting cleanly once the demo clip finishes (<c>--demo-auto-exit</c>).
/// Registered ONLY when <c>--demo</c> is passed (zero overhead in normal launches).
/// </summary>
public sealed class DemoHostedService : IHostedService, IDisposable
{
    private static readonly TimeSpan AutoExitSettleDelay = TimeSpan.FromMilliseconds(1_500);

    private readonly AppController _controller;
    private readonly ModelCatalog _catalog;
    private readonly IModelInventory _inventory;
    private readonly IAppShell _appShell;
    private readonly DemoOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();

    private ITimer? _exitTimer;
    private bool _started;
    private bool _stopped;
    private bool _exitScheduled;

    public DemoHostedService(
        AppController controller,
        ModelCatalog catalog,
        IModelInventory inventory,
        IAppShell appShell,
        DemoOptions options,
        TimeProvider time,
        ILogger<DemoHostedService>? logger = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _inventory = inventory ?? throw new ArgumentNullException(nameof(inventory));
        _appShell = appShell ?? throw new ArgumentNullException(nameof(appShell));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
        {
            return;
        }

        lock (_gate)
        {
            if (_started || _stopped)
            {
                return;
            }

            _started = true;
        }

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
        else if (!_options.RequireRealAsr)
        {
            _logger.LogInformation("Demo mode starting with offline scripted fallback transcriber (no ASR model installed).");
        }
        else
        {
            _logger.LogWarning("Demo mode requires a real ASR model, but none is installed.");
        }

        if (_options.AutoExitOnComplete)
        {
            _controller.StateChanged += OnControllerStateChanged;
        }

        await _controller.StartAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Cleanup();
        return Task.CompletedTask;
    }

    public void Dispose() => Cleanup();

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
            if (_stopped)
            {
                return;
            }
        }

        _logger.LogInformation("Demo clip finished; requesting clean exit.");
        _appShell.RequestExit(ShellExitCodes.Ok);
    }

    private void Cleanup()
    {
        ITimer? timer;
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            timer = _exitTimer;
            _exitTimer = null;
        }

        _controller.StateChanged -= OnControllerStateChanged;
        timer?.Dispose();
    }
}
