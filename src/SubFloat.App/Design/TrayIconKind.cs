namespace SubFloat.App.Design;

/// <summary>
/// Distinct system-tray icon states (SPEC §5.3).
/// Every state has its own geometric silhouette so status is never conveyed by colour alone.
/// </summary>
public enum TrayIconKind
{
    Idle,
    Listening,
    Paused,
    Loading,
    Warning,
    Error,
}

/// <summary>Maps each <see cref="TrayIconKind"/> to its WPF resource key and SVG asset filename.</summary>
public static class TrayIconCatalog
{
    public static readonly TrayIconKind[] All = Enum.GetValues<TrayIconKind>();

    public static string GetResourceKey(TrayIconKind kind, bool lightTaskbar = false) => (kind, lightTaskbar) switch
    {
        (TrayIconKind.Idle, false) => DesignTokenKeys.Icons.TrayIdle,
        (TrayIconKind.Listening, false) => DesignTokenKeys.Icons.TrayListening,
        (TrayIconKind.Paused, false) => DesignTokenKeys.Icons.TrayPaused,
        (TrayIconKind.Loading, false) => DesignTokenKeys.Icons.TrayLoading,
        (TrayIconKind.Warning, false) => DesignTokenKeys.Icons.TrayWarning,
        (TrayIconKind.Error, false) => DesignTokenKeys.Icons.TrayError,
        (TrayIconKind.Idle, true) => DesignTokenKeys.Icons.TrayLightIdle,
        (TrayIconKind.Listening, true) => DesignTokenKeys.Icons.TrayLightListening,
        (TrayIconKind.Paused, true) => DesignTokenKeys.Icons.TrayLightPaused,
        (TrayIconKind.Loading, true) => DesignTokenKeys.Icons.TrayLightLoading,
        (TrayIconKind.Warning, true) => DesignTokenKeys.Icons.TrayLightWarning,
        (TrayIconKind.Error, true) => DesignTokenKeys.Icons.TrayLightError,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown tray icon kind."),
    };

    public static string GetSvgAssetName(TrayIconKind kind) => kind switch
    {
        TrayIconKind.Idle => "tray-idle.svg",
        TrayIconKind.Listening => "tray-listening.svg",
        TrayIconKind.Paused => "tray-paused.svg",
        TrayIconKind.Loading => "tray-loading.svg",
        TrayIconKind.Warning => "tray-warning.svg",
        TrayIconKind.Error => "tray-error.svg",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown tray icon kind."),
    };
}
