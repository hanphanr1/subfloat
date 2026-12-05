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

    public static string GetResourceKey(TrayIconKind kind) => kind switch
    {
        TrayIconKind.Idle => DesignTokenKeys.Icons.TrayIdle,
        TrayIconKind.Listening => DesignTokenKeys.Icons.TrayListening,
        TrayIconKind.Paused => DesignTokenKeys.Icons.TrayPaused,
        TrayIconKind.Loading => DesignTokenKeys.Icons.TrayLoading,
        TrayIconKind.Warning => DesignTokenKeys.Icons.TrayWarning,
        TrayIconKind.Error => DesignTokenKeys.Icons.TrayError,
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
