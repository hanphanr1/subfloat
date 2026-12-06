using SubFloat.App.Design;
using SubFloat.App.Features.Controller;

namespace SubFloat.App.Features.Tray;

/// <summary>
/// Maps <see cref="AppState"/> and hotkey conflict status to a distinct geometric <see cref="TrayIconKind"/>
/// and its dark/light taskbar WPF resource key from LC-29 (<see cref="TrayIconCatalog"/>).
/// </summary>
public static class TrayIconResolver
{
    public static TrayIconKind ResolveKind(AppState state, bool hasHotkeyConflict)
    {
        ArgumentNullException.ThrowIfNull(state);

        return state.Status switch
        {
            AppStatus.Error => TrayIconKind.Error,
            AppStatus.Downloading or AppStatus.Loading => TrayIconKind.Loading,
            AppStatus.Paused => TrayIconKind.Paused,
            AppStatus.Slow => TrayIconKind.Warning,
            AppStatus.Listening when state.TranslationIssue is not null => TrayIconKind.Warning,
            AppStatus.Listening => TrayIconKind.Listening,
            AppStatus.Silence when state.TranslationIssue is not null => TrayIconKind.Warning,
            AppStatus.Off or AppStatus.SetupRequired or AppStatus.Silence when hasHotkeyConflict => TrayIconKind.Warning,
            _ => TrayIconKind.Idle,
        };
    }

    public static string ResolveResourceKey(AppState state, bool hasHotkeyConflict, bool lightTaskbar) =>
        TrayIconCatalog.GetResourceKey(ResolveKind(state, hasHotkeyConflict), lightTaskbar);
}
