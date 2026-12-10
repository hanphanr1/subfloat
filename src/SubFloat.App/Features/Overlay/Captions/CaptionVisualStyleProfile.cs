using SubFloat.App.Design;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// Frozen resource-key bundle for one overlay visual style + background mode pair.
/// Value type so style resolution allocates zero bytes in render paths.
/// </summary>
public readonly record struct CaptionVisualStyleBrushes(
    string TranslationBrushKey,
    string SourceBrushKey,
    string OutlineBrushKey,
    string PlateBackgroundBrushKey,
    string PlateBorderBrushKey,
    string FrostedHighlightBrushKey,
    bool ShowFrostedHighlight,
    double FrostedHighlightOpacity);

/// <summary>
/// Pure aesthetic preset rules shared by the live caption overlay and the Captions settings preview.
/// Preserves all three existing background modes under <see cref="CaptionVisualStyle.Custom"/> while
/// providing three cohesive preset styles: Variant A (<see cref="CaptionVisualStyle.Minimal"/>),
/// Variant B (<see cref="CaptionVisualStyle.FrostedGlassPro"/>), and Variant C (<see cref="CaptionVisualStyle.Cinematic"/>).
/// </summary>
public static class CaptionVisualStyleProfile
{
    public const double MinimalReferenceOutline = 1.15;
    public const double FrostedProReferenceOutline = 1.0;
    public const double CinematicReferenceOutline = 1.0;
    public const double CustomFrostedHighlightOpacity = 0.65;
    public const double FrostedProHighlightOpacity = 0.90;

    public static CaptionVisualStyle Normalize(CaptionVisualStyle style) =>
        Enum.IsDefined(style) ? style : CaptionVisualStyle.Custom;

    public static OverlayBackgroundMode EffectiveBackgroundMode(
        CaptionVisualStyle style,
        OverlayBackgroundMode backgroundMode) => Normalize(style) switch
        {
            CaptionVisualStyle.Minimal => OverlayBackgroundMode.None,
            CaptionVisualStyle.FrostedGlassPro => OverlayBackgroundMode.FrostedGlass,
            CaptionVisualStyle.Cinematic => OverlayBackgroundMode.TranslucentDark,
            _ => Enum.IsDefined(backgroundMode) ? backgroundMode : OverlayBackgroundMode.TranslucentDark,
        };

    public static double EffectivePlateOpacity(
        CaptionVisualStyle style,
        OverlayBackgroundMode backgroundMode,
        double plateOpacity) => Normalize(style) switch
        {
            CaptionVisualStyle.Minimal => 0.0,
            CaptionVisualStyle.FrostedGlassPro => 1.0,
            CaptionVisualStyle.Cinematic => 1.0,
            _ => CaptionMetrics.EffectivePlateOpacity(backgroundMode, plateOpacity),
        };

    public static bool IsOutlineForced(
        CaptionVisualStyle style,
        double plateOpacity,
        OverlayBackgroundMode backgroundMode) => Normalize(style) switch
        {
            CaptionVisualStyle.Minimal => true,
            CaptionVisualStyle.FrostedGlassPro => false,
            CaptionVisualStyle.Cinematic => false,
            _ => backgroundMode == OverlayBackgroundMode.None
                || (backgroundMode == OverlayBackgroundMode.TranslucentDark
                    && CaptionMetrics.ClampPlateOpacity(plateOpacity) < SettingsLimits.ForcedOutlineBelowPlateOpacity),
        };

    public static bool IsOutlineDrawn(
        CaptionVisualStyle style,
        bool outlineSetting,
        double plateOpacity,
        OverlayBackgroundMode backgroundMode) => Normalize(style) switch
        {
            CaptionVisualStyle.Minimal => true,
            CaptionVisualStyle.FrostedGlassPro => outlineSetting,
            CaptionVisualStyle.Cinematic => outlineSetting,
            _ => CaptionMetrics.IsOutlineDrawn(outlineSetting, plateOpacity, backgroundMode),
        };

    public static bool IsDropShadowDrawn(
        CaptionVisualStyle style,
        bool subtleDropShadowSetting,
        OverlayBackgroundMode backgroundMode) => Normalize(style) switch
        {
            CaptionVisualStyle.Minimal => true,
            CaptionVisualStyle.FrostedGlassPro => subtleDropShadowSetting,
            CaptionVisualStyle.Cinematic => subtleDropShadowSetting,
            _ => CaptionMetrics.IsDropShadowDrawn(subtleDropShadowSetting, backgroundMode),
        };

    public static double ReferenceOutlineThickness(CaptionVisualStyle style) => Normalize(style) switch
    {
        CaptionVisualStyle.Minimal => MinimalReferenceOutline,
        CaptionVisualStyle.FrostedGlassPro => FrostedProReferenceOutline,
        CaptionVisualStyle.Cinematic => CinematicReferenceOutline,
        _ => CaptionMetrics.ReferenceOutline,
    };

    public static double OutlineThickness(CaptionVisualStyle style, double fontSize) =>
        ReferenceOutlineThickness(style) * CaptionMetrics.ClampFontSize(fontSize) / CaptionMetrics.DefaultFontSize;

    public static bool UsesBoldTranslationWeight(CaptionVisualStyle style) =>
        Normalize(style) == CaptionVisualStyle.Cinematic;

    public static CaptionVisualStyleBrushes ResolveBrushes(
        CaptionVisualStyle style,
        OverlayBackgroundMode backgroundMode)
    {
        return Normalize(style) switch
        {
            CaptionVisualStyle.Minimal => new CaptionVisualStyleBrushes(
                TranslationBrushKey: DesignTokenKeys.Brushes.OverlayMinimalTranslation,
                SourceBrushKey: DesignTokenKeys.Brushes.OverlayMinimalSource,
                OutlineBrushKey: DesignTokenKeys.Brushes.OverlayMinimalOutline,
                PlateBackgroundBrushKey: DesignTokenKeys.Brushes.Transparent,
                PlateBorderBrushKey: DesignTokenKeys.Brushes.Transparent,
                FrostedHighlightBrushKey: DesignTokenKeys.Brushes.Transparent,
                ShowFrostedHighlight: false,
                FrostedHighlightOpacity: 0.0),

            CaptionVisualStyle.FrostedGlassPro => new CaptionVisualStyleBrushes(
                TranslationBrushKey: DesignTokenKeys.Brushes.OverlayFrostedProTranslation,
                SourceBrushKey: DesignTokenKeys.Brushes.OverlayFrostedProSource,
                OutlineBrushKey: DesignTokenKeys.Brushes.OverlayFrostedProOutline,
                PlateBackgroundBrushKey: DesignTokenKeys.Brushes.OverlayFrostedProFill,
                PlateBorderBrushKey: DesignTokenKeys.Brushes.Transparent,
                FrostedHighlightBrushKey: DesignTokenKeys.Brushes.OverlayFrostedProBorder,
                ShowFrostedHighlight: true,
                FrostedHighlightOpacity: FrostedProHighlightOpacity),

            CaptionVisualStyle.Cinematic => new CaptionVisualStyleBrushes(
                TranslationBrushKey: DesignTokenKeys.Brushes.OverlayCinematicTranslation,
                SourceBrushKey: DesignTokenKeys.Brushes.OverlayCinematicSource,
                OutlineBrushKey: DesignTokenKeys.Brushes.OverlayCinematicOutline,
                PlateBackgroundBrushKey: DesignTokenKeys.Brushes.OverlayCinematicPlate,
                PlateBorderBrushKey: DesignTokenKeys.Brushes.OverlayCinematicPlateBorder,
                FrostedHighlightBrushKey: DesignTokenKeys.Brushes.Transparent,
                ShowFrostedHighlight: false,
                FrostedHighlightOpacity: 0.0),

            _ => ResolveCustomBrushes(backgroundMode),
        };
    }

    private static CaptionVisualStyleBrushes ResolveCustomBrushes(OverlayBackgroundMode backgroundMode) => backgroundMode switch
    {
        OverlayBackgroundMode.None => new CaptionVisualStyleBrushes(
            TranslationBrushKey: DesignTokenKeys.Brushes.OverlayTranslation,
            SourceBrushKey: DesignTokenKeys.Brushes.OverlaySource,
            OutlineBrushKey: DesignTokenKeys.Brushes.OverlayOutline,
            PlateBackgroundBrushKey: DesignTokenKeys.Brushes.Transparent,
            PlateBorderBrushKey: DesignTokenKeys.Brushes.Transparent,
            FrostedHighlightBrushKey: DesignTokenKeys.Brushes.OverlayFrostedHighlight,
            ShowFrostedHighlight: false,
            FrostedHighlightOpacity: CustomFrostedHighlightOpacity),

        OverlayBackgroundMode.FrostedGlass => new CaptionVisualStyleBrushes(
            TranslationBrushKey: DesignTokenKeys.Brushes.OverlayTranslation,
            SourceBrushKey: DesignTokenKeys.Brushes.OverlaySource,
            OutlineBrushKey: DesignTokenKeys.Brushes.OverlayOutline,
            PlateBackgroundBrushKey: DesignTokenKeys.Brushes.OverlayFrostedTint,
            PlateBorderBrushKey: DesignTokenKeys.Brushes.OverlayFrostedHighlight,
            FrostedHighlightBrushKey: DesignTokenKeys.Brushes.OverlayFrostedHighlight,
            ShowFrostedHighlight: true,
            FrostedHighlightOpacity: CustomFrostedHighlightOpacity),

        _ => new CaptionVisualStyleBrushes(
            TranslationBrushKey: DesignTokenKeys.Brushes.OverlayTranslation,
            SourceBrushKey: DesignTokenKeys.Brushes.OverlaySource,
            OutlineBrushKey: DesignTokenKeys.Brushes.OverlayOutline,
            PlateBackgroundBrushKey: DesignTokenKeys.Brushes.OverlayPlate,
            PlateBorderBrushKey: DesignTokenKeys.Brushes.OverlayPlateBorder,
            FrostedHighlightBrushKey: DesignTokenKeys.Brushes.OverlayFrostedHighlight,
            ShowFrostedHighlight: false,
            FrostedHighlightOpacity: CustomFrostedHighlightOpacity),
    };
}
