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
/// </summary>
public interface ITrayNavigationService
{
    /// <summary>Raised outside internal locks whenever the user asks to open a window or settings page from the tray.</summary>
    event Action<TrayNavigationTarget>? NavigationRequested;

    void RequestNavigation(TrayNavigationTarget target);
}

public sealed class TrayNavigationService : ITrayNavigationService
{
    public event Action<TrayNavigationTarget>? NavigationRequested;

    public void RequestNavigation(TrayNavigationTarget target) => NavigationRequested?.Invoke(target);
}
