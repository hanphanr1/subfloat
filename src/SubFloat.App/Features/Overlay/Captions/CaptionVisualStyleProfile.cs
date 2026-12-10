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
    /// <summary>
    /// Variant A outline at the 28 DIP reference size. Thick enough for a dark halo around stems and
    /// Vietnamese diacritics on #FFFFFF (pen width is 2× this value), thin enough to stay sleek on dark scenes.
    /// </summary>
    public const double MinimalReferenceOutline = 1.70;

    public const double FrostedProReferenceOutline = 1.0;
    public const double CinematicReferenceOutline = 1.0;
    public const double CustomFrostedHighlightOpacity = 0.65;
    public const double FrostedProHighlightOpacity = 0.90;

    /// <summary>Shadow alpha scale for Variant B, Variant C, and Custom. Reproduces the historical halo exactly.</summary>
    public const double DefaultDropShadowIntensity = 1.0;

    /// <summary>
    /// Variant A shadow alpha scale. Multiplies the shared core/mid/outer alphas inside the existing three
    /// frozen passes (no extra <c>DrawGeometry</c>). 1.60 keeps the outer pass soft on dark scenes.
    /// </summary>
    public const double MinimalDropShadowIntensity = 1.60;

    /// <summary>
    /// Maps an out-of-range value to <see cref="CaptionVisualStyle.Custom"/>.
    /// Custom keeps the stored background mode, plate opacity, outline, and shadow effective.
    /// Omitted JSON does not come through here: the property initializer is already <see cref="CaptionVisualStyle.Minimal"/>.
    /// </summary>
    public static CaptionVisualStyle Normalize(CaptionVisualStyle style) =>
        Enum.IsDefined(style) ? style : CaptionVisualStyle.Custom;

    /// <summary>1.0 for Frosted Glass Pro, Cinematic, and Custom. <see cref="MinimalDropShadowIntensity"/> for Minimal only.</summary>
    public static double DropShadowIntensity(CaptionVisualStyle style) =>
        Normalize(style) == CaptionVisualStyle.Minimal ? MinimalDropShadowIntensity : DefaultDropShadowIntensity;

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

/// <summary>
/// Alpha scale for the existing three-pass caption drop shadow. A value type so render paths allocate nothing.
/// Intensity <see cref="CaptionVisualStyleProfile.DefaultDropShadowIntensity"/> returns the historical alphas unchanged.
/// </summary>
public readonly record struct CaptionDropShadowProfile
{
    public const double ReferenceCoreFillAlpha = 0.30;
    public const double ReferenceCorePenAlpha = 0.28;
    public const double ReferenceMidPenAlpha = 0.19;
    public const double ReferenceOuterPenAlpha = 0.11;

    public double Intensity { get; }

    public CaptionDropShadowProfile(double intensity)
    {
        Intensity = double.IsFinite(intensity) && intensity > 0.0
            ? intensity
            : CaptionVisualStyleProfile.DefaultDropShadowIntensity;
    }

    public double CoreFillAlpha => Scale(ReferenceCoreFillAlpha);

    public double CorePenAlpha => Scale(ReferenceCorePenAlpha);

    public double MidPenAlpha => Scale(ReferenceMidPenAlpha);

    public double OuterPenAlpha => Scale(ReferenceOuterPenAlpha);

    public static CaptionDropShadowProfile For(CaptionVisualStyle style) =>
        new(CaptionVisualStyleProfile.DropShadowIntensity(style));

    private double Scale(double alpha)
    {
        if (Intensity == CaptionVisualStyleProfile.DefaultDropShadowIntensity)
        {
            return alpha;
        }

        double scaled = alpha * Intensity;
        return scaled >= 1.0 ? 1.0 : scaled;
    }
}
