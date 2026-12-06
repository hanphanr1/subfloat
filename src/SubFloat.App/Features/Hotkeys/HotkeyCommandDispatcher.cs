using System.Threading.Channels;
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

/// <summary>
/// Forwards hotkey commands to <see cref="AppController"/>. Invoked from <see cref="HotkeyCommandDispatcher"/>'s
/// background reader worker, never on the Win32 <c>WM_HOTKEY</c> thread.
/// </summary>
public sealed class AppControllerHotkeyTarget(AppController controller) : IHotkeyCommandTarget
{
    private readonly AppController controller = controller ?? throw new ArgumentNullException(nameof(controller));

    public Task ToggleOverlayAsync() => controller.ToggleOverlayAsync();

    public Task ToggleLockAsync() => controller.ToggleLockAsync();

    public Task CycleModeAsync() => controller.CycleModeAsync();

    public Task TogglePauseAsync() => controller.TogglePauseAsync();
}

/// <summary>
/// Connects <see cref="IGlobalHotkeyService.ActionTriggered"/> to <see cref="IHotkeyCommandTarget"/> through a
/// bounded <see cref="Channel{T}"/> (capacity <see cref="QueueCapacity"/>, drop-oldest) read on a background worker.
/// Never executes target code on the Win32 <c>WM_HOTKEY</c> thread, never holds a lock across target calls, and
/// observes each command task independently so a hung command cannot head-of-line block unrelated hotkeys.
/// Concurrent dispatch relies on the target serialising its own state mutations (as <see cref="AppController"/>'s
/// internal command queue does).
/// </summary>
public sealed class HotkeyCommandDispatcher : IDisposable
{
    public const int QueueCapacity = 8;
    private const int MaxInFlightCommands = 8;

    private readonly IGlobalHotkeyService service;
    private readonly IHotkeyCommandTarget target;
    private readonly ILogger logger;
    private readonly Channel<HotkeyAction> queue;
    private readonly Lock idleGate = new();
    private int pendingWork;
    private int inFlightCommands;
    private TaskCompletionSource idleSignal = CreateCompletedIdleSignal();
    private int disposed;

    public HotkeyCommandDispatcher(
        IGlobalHotkeyService service,
        IHotkeyCommandTarget target,
        ILogger<HotkeyCommandDispatcher>? logger = null)
    {
        this.service = service ?? throw new ArgumentNullException(nameof(service));
        this.target = target ?? throw new ArgumentNullException(nameof(target));
        this.logger = logger ?? NullLogger<HotkeyCommandDispatcher>.Instance;

        queue = Channel.CreateBounded<HotkeyAction>(
            new BoundedChannelOptions(QueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            },
            itemDropped: _ => DecrementPendingWork());

        _ = Task.Run(PumpLoopAsync);
        this.service.ActionTriggered += OnActionTriggered;
    }

    /// <summary>Completes once every queued and started command so far has finished (for deterministic tests).</summary>
    public Task WhenIdleAsync()
    {
        lock (idleGate)
        {
            return idleSignal.Task;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
        {
            return;
        }

        service.ActionTriggered -= OnActionTriggered;
        queue.Writer.TryComplete();
    }

    private void OnActionTriggered(HotkeyAction action)
    {
        if (Volatile.Read(ref disposed) != 0)
        {
            return;
        }

        // Track queued item before TryWrite so WhenIdleAsync cannot observe a false idle window.
        IncrementPendingWork();
        if (!queue.Writer.TryWrite(action))
        {
            DecrementPendingWork();
        }
    }

    private async Task PumpLoopAsync()
    {
        try
        {
            await foreach (HotkeyAction action in queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                DispatchOneOnWorker(action);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Hotkey dispatch loop terminated unexpectedly.");
        }
    }

    private void DispatchOneOnWorker(HotkeyAction action)
    {
        int active = Interlocked.Increment(ref inFlightCommands);
        if (active > MaxInFlightCommands)
        {
            Interlocked.Decrement(ref inFlightCommands);
            logger.LogWarning("Dropped hotkey command {Action} because {Limit} commands are already in flight.", action, MaxInFlightCommands);
            DecrementPendingWork();
            return;
        }

        Task command;
        try
        {
            command = action switch
            {
                HotkeyAction.ShowHideCaptions => target.ToggleOverlayAsync(),
                HotkeyAction.ToggleLock => target.ToggleLockAsync(),
                HotkeyAction.CycleMode => target.CycleModeAsync(),
                HotkeyAction.PauseResume => target.TogglePauseAsync(),
                _ => Task.CompletedTask,
            };
        }
        catch (OperationCanceledException)
        {
            Interlocked.Decrement(ref inFlightCommands);
            DecrementPendingWork();
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Hotkey command {Action} failed.", action);
            Interlocked.Decrement(ref inFlightCommands);
            DecrementPendingWork();
            return;
        }

        // Observe asynchronously without blocking the reader loop so a hung command never blocks subsequent hotkeys.
        _ = ObserveCommandAsync(command, action);
    }

    private async Task ObserveCommandAsync(Task command, HotkeyAction action)
    {
        try
        {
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
        finally
        {
            Interlocked.Decrement(ref inFlightCommands);
            DecrementPendingWork();
        }
    }

    private void IncrementPendingWork()
    {
        lock (idleGate)
        {
            if (pendingWork == 0)
            {
                idleSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            pendingWork++;
        }
    }

    private void DecrementPendingWork()
    {
        TaskCompletionSource? toComplete = null;
        lock (idleGate)
        {
            if (pendingWork > 0)
            {
                pendingWork--;
                if (pendingWork == 0)
                {
                    toComplete = idleSignal;
                }
            }
        }

        toComplete?.TrySetResult();
    }

    private static TaskCompletionSource CreateCompletedIdleSignal()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }
}
