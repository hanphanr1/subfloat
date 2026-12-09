namespace SubFloat.Core.Settings;

/// <summary>Allowed ranges of numeric settings (SPEC §4.2, §4.8, §5.2). Out-of-range values are clamped on load.</summary>
public static class SettingsLimits
{
    public const double MinFontSize = 16;
    public const double MaxFontSize = 64;

    public const double MinPlateOpacity = 0;
    public const double MaxPlateOpacity = 0.80;

    /// <summary>Below this plate opacity the caption outline is drawn regardless of the setting.</summary>
    public const double ForcedOutlineBelowPlateOpacity = 0.70;

    public const int MinMaxLines = 1;
    public const int MaxMaxLines = 2;

    /// <summary>Auto-hide silence threshold: 0 = off, or 2–30 seconds (default 6 s).</summary>
    public const int AutoHideSilenceOff = 0;
    public const int MinAutoHideSilenceSeconds = 2;
    public const int MaxAutoHideSilenceSeconds = 30;
    public const int DefaultAutoHideSilenceSeconds = 6;

    public const int MinVadEndMs = 300;
    public const int MaxVadEndMs = 800;

    /// <summary>Streaming ASR CPU thread override: 0 = auto, 1–4 = explicit thread count.</summary>
    public const int MinAsrThreads = 0;
    public const int MaxAsrThreads = 4;

    public const int MinRetentionDays = 1;
    public const int MaxRetentionDays = 365;

    public const double MinPlacement = 0;
    public const double MaxPlacement = 1;
}
