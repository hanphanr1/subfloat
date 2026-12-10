using SubFloat.Core.Captions.Presentation;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>Keys of the <c>Overlay</c> resource area: the overlay's own words (SPEC §5.2, §5.3).</summary>
public static class OverlayCopy
{
    public const string Area = "Overlay";

    public const string DragHint = "DragHint";
    public const string LockButton = "LockButton";
    public const string CaptionsName = "CaptionsName";

    public const string MiniControlDragGrip = "MiniControl_DragGrip";
    public const string MiniControlBackgroundMode = "MiniControl_BackgroundMode";
    public const string MiniControlPause = "MiniControl_Pause";
    public const string MiniControlResume = "MiniControl_Resume";
    public const string MiniControlSettings = "MiniControl_Settings";

    public const string BackgroundModeNone = "BackgroundMode_None";
    public const string BackgroundModeFrostedGlass = "BackgroundMode_FrostedGlass";
    public const string BackgroundModeTranslucentDark = "BackgroundMode_TranslucentDark";

    public const string VisualStyleLabel = "VisualStyle_Label";
    public const string VisualStyleHint = "VisualStyle_Hint";
    public const string VisualStyleMinimal = "VisualStyle_Minimal";
    public const string VisualStyleFrostedGlassPro = "VisualStyle_FrostedGlassPro";
    public const string VisualStyleCinematic = "VisualStyle_Cinematic";
    public const string VisualStyleCustom = "VisualStyle_Custom";

    public const string PillLoading = "Pill_Loading";
    public const string PillListening = "Pill_Listening";
    public const string PillPaused = "Pill_Paused";
    public const string BadgeSourceOnly = "Badge_SourceOnly";

    public const string ErrorSourceUnreadable = "Error_SourceUnreadable";
    public const string ErrorSourceFailed = "Error_SourceFailed";
    public const string ErrorTranscriptionFailed = "Error_TranscriptionFailed";
    public const string ErrorHistoryFailed = "Error_HistoryFailed";
    public const string ErrorGeneric = "Error_Generic";

    public static IReadOnlyList<string> AllKeys { get; } =
    [
        DragHint,
        LockButton,
        CaptionsName,
        MiniControlDragGrip,
        MiniControlBackgroundMode,
        MiniControlPause,
        MiniControlResume,
        MiniControlSettings,
        BackgroundModeNone,
        BackgroundModeFrostedGlass,
        BackgroundModeTranslucentDark,
        VisualStyleLabel,
        VisualStyleHint,
        VisualStyleMinimal,
        VisualStyleFrostedGlassPro,
        VisualStyleCinematic,
        VisualStyleCustom,
        PillLoading,
        PillListening,
        PillPaused,
        BadgeSourceOnly,
        ErrorSourceUnreadable,
        ErrorSourceFailed,
        ErrorTranscriptionFailed,
        ErrorHistoryFailed,
        ErrorGeneric,
    ];

    /// <summary>The key of a visible pill. Error reasons are <c>CaptionPipelineError</c> names; unknown ones read generic.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="kind"/> is <see cref="CaptionPillKind.None"/>.</exception>
    public static string PillKey(CaptionPillKind kind, string? reasonCode) => kind switch
    {
        CaptionPillKind.LoadingModel => PillLoading,
        CaptionPillKind.Listening => PillListening,
        CaptionPillKind.Paused => PillPaused,
        CaptionPillKind.TranslationUnavailable => BadgeSourceOnly,
        CaptionPillKind.Error => reasonCode switch
        {
            "SourceUnreadable" => ErrorSourceUnreadable,
            "SourceFailed" => ErrorSourceFailed,
            "TranscriptionFailed" => ErrorTranscriptionFailed,
            "HistoryFailed" => ErrorHistoryFailed,
            _ => ErrorGeneric,
        },
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "A hidden pill has no copy."),
    };
}
