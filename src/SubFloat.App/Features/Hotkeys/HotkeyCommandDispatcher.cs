using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Hotkeys;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>Controller commands invoked by SubFloat's four global hotkeys (SPEC §4.8).</summary>
public interface IHotkeyCommandTarget
{
    Task ToggleOverlayAsync();

    Task ToggleLockAsync();

    Task CycleModeAsync();

    Task TogglePauseAsync();
}

/// <summary>Forwards hotkey commands to <see cref="AppController"/> (all commands run off the UI thread).</summary>
public sealed class AppControllerHotkeyTarget(AppController controller) : IHotkeyCommandTarget
{
    private readonly AppController controller = controller ?? throw new ArgumentNullException(nameof(controller));

    public Task ToggleOverlayAsync() => controller.ToggleOverlayAsync();

    public Task ToggleLockAsync() => controller.ToggleLockAsync();

    public Task CycleModeAsync() => controller.CycleModeAsync();

    public Task TogglePauseAsync() => controller.TogglePauseAsync();
}

/// <summary>
/// Connects <see cref="IGlobalHotkeyService.ActionTriggered"/> to <see cref="IHotkeyCommandTarget"/> without blocking
/// the Win32 message loop and without allowing command failures to escape unhandled.
/// </summary>
public sealed class HotkeyCommandDispatcher : IDisposable
{
    private readonly IGlobalHotkeyService service;
    private readonly IHotkeyCommandTarget target;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private Task tail = Task.CompletedTask;
    private bool disposed;

    public HotkeyCommandDispatcher(
        IGlobalHotkeyService service,
        IHotkeyCommandTarget target,
        ILogger<HotkeyCommandDispatcher>? logger = null)
    {
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        this.logger = logger ?? NullLogger<HotkeyCommandDispatcher>.Instance;

        this.service.ActionTriggered += OnActionTriggered;
    }

    /// <summary>Completes once all commands dispatched so far have finished (for deterministic tests and shutdown).</summary>
    public Task WhenIdleAsync()
    {
        lock (gate)
        {
            return tail;
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        service.ActionTriggered -= OnActionTriggered;
    }

    private void OnActionTriggered(HotkeyAction action)
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            Task previous = tail;
            tail = DispatchAfterAsync(previous, action);
        }
    }

    private async Task DispatchAfterAsync(Task previous, HotkeyAction action)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // Previous failure already logged.
        }

        try
        {
            Task command = action switch
            {
                HotkeyAction.ShowHideCaptions => target.ToggleOverlayAsync(),
                HotkeyAction.ToggleLock => target.ToggleLockAsync(),
                HotkeyAction.CycleMode => target.CycleModeAsync(),
                HotkeyAction.PauseResume => target.TogglePauseAsync(),
                _ => Task.CompletedTask,
            };

            await command.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown or superseded operation.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Hotkey command {Action} failed.", action);
        }
    }
}
