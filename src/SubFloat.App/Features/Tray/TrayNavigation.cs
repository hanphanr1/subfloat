using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace SubFloat.App.Features.Tray;

/// <summary>Navigation targets requested from the system tray (left-click, menu items, or conflict fix).</summary>
public enum TrayNavigationTarget
{
    MainWindow,
    History,
    Settings,
    Audio,
    Hotkeys,
    Setup,
}

/// <summary>
/// Decoupled navigation bus between the tray (LC-33) and the main window / setup shell (LC-34, LC-35, LC-37, LC-38).
/// Tracks which targets currently have registered handlers so the tray never exposes clickable inert items.
/// </summary>
public interface ITrayNavigationService
{
    /// <summary>
    /// Raised outside internal locks whenever any navigation target is requested. Subscribing marks all targets as
    /// handled; prefer <see cref="RegisterHandler"/> when handling only specific targets.
    /// </summary>
    event Action<TrayNavigationTarget>? NavigationRequested;

    /// <summary>Raised outside internal locks whenever <see cref="CanNavigate"/> changes for any target.</summary>
    event EventHandler? AvailabilityChanged;

    /// <summary>True when at least one handler is registered for <paramref name="target"/>.</summary>
    bool CanNavigate(TrayNavigationTarget target);

    /// <summary>
    /// Registers <paramref name="handler"/> for <paramref name="targets"/> (or all targets when none are specified).
    /// Dispose the returned token to unregister.
    /// </summary>
    IDisposable RegisterHandler(Action<TrayNavigationTarget> handler, params TrayNavigationTarget[] targets);

    /// <summary>
    /// Requests navigation to <paramref name="target"/>. Handler exceptions are caught and logged so one failing
    /// listener cannot crash the UI thread or skip other listeners. Returns <see langword="true"/> if at least one
    /// handler succeeded.
    /// </summary>
    bool RequestNavigation(TrayNavigationTarget target);
}

public sealed class TrayNavigationService(ILogger<TrayNavigationService>? logger = null) : ITrayNavigationService
{
    private static readonly TrayNavigationTarget[] AllTargets = Enum.GetValues<TrayNavigationTarget>();

    private readonly ILogger logger = logger ?? NullLogger<TrayNavigationService>.Instance;
    private readonly Lock gate = new();
    private readonly List<Action<TrayNavigationTarget>> genericHandlers = [];
    private readonly Dictionary<TrayNavigationTarget, List<Action<TrayNavigationTarget>>> targetedHandlers = [];

    public event Action<TrayNavigationTarget>? NavigationRequested
    {
        add
        {
            if (value is null)
            {
                return;
            }

            lock (gate)
            {
                genericHandlers.Add(value);
            }

            NotifyAvailabilityChanged();
        }
        remove
        {
            if (value is null)
            {
                return;
            }

            bool removed;
            lock (gate)
            {
                removed = genericHandlers.Remove(value);
            }

            if (removed)
            {
                NotifyAvailabilityChanged();
            }
        }
    }

    public event EventHandler? AvailabilityChanged;

    public bool CanNavigate(TrayNavigationTarget target)
    {
        lock (gate)
        {
            if (genericHandlers.Count > 0)
            {
                return true;
            }

            return targetedHandlers.TryGetValue(target, out List<Action<TrayNavigationTarget>>? list) && list.Count > 0;
        }
    }

    public IDisposable RegisterHandler(Action<TrayNavigationTarget> handler, params TrayNavigationTarget[] targets)
    {
        ArgumentNullException.ThrowIfNull(handler);
        TrayNavigationTarget[] effective = targets is { Length: > 0 } ? targets : AllTargets;

        lock (gate)
        {
            foreach (TrayNavigationTarget target in effective)
            {
                if (!targetedHandlers.TryGetValue(target, out List<Action<TrayNavigationTarget>>? list))
                {
                    list = [];
                    targetedHandlers[target] = list;
                }

                list.Add(handler);
            }
        }

        NotifyAvailabilityChanged();
        return new Registration(this, handler, effective);
    }

    public bool RequestNavigation(TrayNavigationTarget target)
    {
        Action<TrayNavigationTarget>[] snapshot;
        lock (gate)
        {
            int count = genericHandlers.Count;
            if (targetedHandlers.TryGetValue(target, out List<Action<TrayNavigationTarget>>? list))
            {
                count += list.Count;
            }

            if (count == 0)
            {
                return false;
            }

            snapshot = new Action<TrayNavigationTarget>[count];
            int idx = 0;
            if (list is not null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    snapshot[idx++] = list[i];
                }
            }

            for (int i = 0; i < genericHandlers.Count; i++)
            {
                snapshot[idx++] = genericHandlers[i];
            }
        }

        bool anySucceeded = false;
        for (int i = 0; i < snapshot.Length; i++)
        {
            try
            {
                snapshot[i](target);
                anySucceeded = true;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Tray navigation handler failed for {Target}.", target);
            }
        }

        return anySucceeded;
    }

    private void Unregister(Action<TrayNavigationTarget> handler, TrayNavigationTarget[] targets)
    {
        bool changed = false;
        lock (gate)
        {
            foreach (TrayNavigationTarget target in targets)
            {
                if (targetedHandlers.TryGetValue(target, out List<Action<TrayNavigationTarget>>? list)
                    && list.Remove(handler))
                {
                    changed = true;
                }
            }
        }

        if (changed)
        {
            NotifyAvailabilityChanged();
        }
    }

    private void NotifyAvailabilityChanged()
    {
        try
        {
            AvailabilityChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Tray navigation availability subscriber failed.");
        }
    }

    private sealed class Registration(
        TrayNavigationService owner,
        Action<TrayNavigationTarget> handler,
        TrayNavigationTarget[] targets) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
            {
                owner.Unregister(handler, targets);
            }
        }
    }
}
