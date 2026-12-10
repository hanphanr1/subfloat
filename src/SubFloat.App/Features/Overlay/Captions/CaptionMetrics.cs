using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>Inner padding of the caption plate in DIPs (token <c>Padding.OverlayPlate</c>: 24 horizontal, 12 vertical).</summary>
public readonly record struct CaptionPlatePadding(double Horizontal, double Vertical)
{
    public static CaptionPlatePadding Default => new(24, 12);
}

/// <summary>Fixed geometry of the caption block for one mode and font size. Text never changes it (SPEC §4.3, gate 7).</summary>
public readonly record struct CaptionBlockMetrics(
    CaptionMode Mode,
    double FontSize,
    int SourceSlots,
    int TranslationSlots,
    double SourceLineHeight,
    double TranslationLineHeight,
    double GroupGap,
    CaptionPlatePadding Padding)
{
    /// <summary>Plate height: padding, every reserved line slot, and the gap between the two tracks in Dual.</summary>
    public double Height =>
        (2 * Padding.Vertical)
        + (SourceSlots * SourceLineHeight)
        + (TranslationSlots * TranslationLineHeight)
        + (SourceSlots > 0 && TranslationSlots > 0 ? GroupGap : 0);
}

/// <summary>
/// Pure caption geometry (SPEC §4.3, §5.2): slot heights per mode, the outline width, cells per line from the overlay
/// width and the measured font, and the forced-outline rule. No WPF types, so it is tested on every OS.
/// </summary>
public static class CaptionMetrics
{
    /// <summary>Lines per track the presenter shows (SPEC §4.3: at most 2 lines per language).</summary>
    public const int LinesPerTrack = 2;

    public const double SourceScale = 0.8;
    public const double DefaultFontSize = 28;
    public const double DefaultPlateOpacity = 0.72;

    /// <summary>The outline is 1.25 px at the default 28 px size and scales with the font for crisp cinematic readability.</summary>
    public const double ReferenceOutline = 1.25;

    /// <summary>
    /// Stable line box (1.37×) accommodating all bundled caption fonts (Be Vietnam Pro 1.265 em, Inter 1.210 em,
    /// Nunito Sans 1.364 em) and Segoe UI (1.330 em) at the exact same constant height per mode and font size,
    /// with full headroom for stacked Vietnamese diacritics (e.g. "ế", "ể", "ị", "ữ", "ơ") and outline strokes.
    /// </summary>
    public const double MinLineSpacingEm = 1.37;

    /// <summary>Space between the EN source and VI translation tracks in Dual (token <c>Space.8</c>).</summary>
    public const double GroupGap = 8;

    /// <summary>Broadcast-grade target maximum characters per caption line (~40–42 chars) for tight, balanced pills.</summary>
    public const int TargetCharsPerLine = 42;

    /// <summary>Average advance of Latin and Vietnamese text in the bundled caption font, used until a font is measured.</summary>
    public const double DefaultCellEm = 0.56;

    /// <summary>A wide (East Asian) glyph is one em and counts as 2 cells, so a cell is never narrower than half an em.</summary>
    public const double MinCellEm = 0.5;

    public const double MaxCellEm = 1.0;

    /// <summary>The controller's lower bound for <c>SetCellsPerLineAsync</c>.</summary>
    public const int MinCellsPerLine = 2;

    public static double ClampFontSize(double fontSize) =>
        double.IsFinite(fontSize)
            ? Math.Clamp(fontSize, SettingsLimits.MinFontSize, SettingsLimits.MaxFontSize)
            : DefaultFontSize;

    public static double ClampPlateOpacity(double opacity) =>
        double.IsFinite(opacity)
            ? Math.Clamp(opacity, SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity)
            : DefaultPlateOpacity;

    public static double SourceFontSize(double fontSize) => fontSize * SourceScale;

    public static double OutlineThickness(double fontSize) => ReferenceOutline * fontSize / DefaultFontSize;

    /// <summary>SPEC §5.2: whenever the plate is below 70 % opacity the outline is drawn, whatever the setting says.</summary>
    public static bool IsOutlineDrawn(bool outlineSetting, double plateOpacity) =>
        IsOutlineDrawn(outlineSetting, plateOpacity, OverlayBackgroundMode.TranslucentDark);

    /// <summary>
    /// Outline is always forced on in <see cref="OverlayBackgroundMode.None"/>, or in
    /// <see cref="OverlayBackgroundMode.TranslucentDark"/> whenever plate opacity is below 70 %.
    /// </summary>
    public static bool IsOutlineDrawn(bool outlineSetting, double plateOpacity, OverlayBackgroundMode backgroundMode) =>
        outlineSetting
        || backgroundMode == OverlayBackgroundMode.None
        || (backgroundMode == OverlayBackgroundMode.TranslucentDark && ClampPlateOpacity(plateOpacity) < SettingsLimits.ForcedOutlineBelowPlateOpacity);

    /// <summary>Subtle drop shadow is always forced on in <see cref="OverlayBackgroundMode.None"/> so text stays crisp without a plate.</summary>
    public static bool IsDropShadowDrawn(bool subtleDropShadowSetting, OverlayBackgroundMode backgroundMode) =>
        subtleDropShadowSetting || backgroundMode == OverlayBackgroundMode.None;

    /// <summary>Effective plate opacity for the chosen background mode (0 in None, 1 in FrostedGlass, 0–0.80 in TranslucentDark).</summary>
    public static double EffectivePlateOpacity(OverlayBackgroundMode backgroundMode, double plateOpacity) => backgroundMode switch
    {
        OverlayBackgroundMode.None => 0.0,
        OverlayBackgroundMode.FrostedGlass => 1.0,
        _ => ClampPlateOpacity(plateOpacity),
    };

    /// <summary>
    /// Normalizes a font's reported line spacing to at least <see cref="MinLineSpacingEm"/> so switching between
    /// bundled caption families never changes the overlay's height.
    /// </summary>
    public static double NormalizeLineSpacingEm(double lineSpacingEm) =>
        double.IsFinite(lineSpacingEm) && lineSpacingEm > 0
            ? Math.Max(lineSpacingEm, MinLineSpacingEm)
            : MinLineSpacingEm;

    /// <summary>
    /// Whole-pixel line slot for a font: the font's line spacing (at least <see cref="MinLineSpacingEm"/>) plus room for
    /// the outline on both sides, reserved even while the outline is off so toggling it never moves the block.
    /// </summary>
    public static double LineHeight(double fontSize, double lineSpacingEm)
    {
        double em = NormalizeLineSpacingEm(lineSpacingEm);
        return Math.Ceiling((fontSize * em) + (2 * OutlineThickness(fontSize)));
    }

    public static (int Source, int Translation) SlotCounts(CaptionMode mode) => mode switch
    {
        CaptionMode.Source => (LinesPerTrack, 0),
        CaptionMode.Translation => (0, LinesPerTrack),
        _ => (LinesPerTrack, LinesPerTrack),
    };

    public static CaptionBlockMetrics Block(CaptionMode mode, double fontSize, double lineSpacingEm, CaptionPlatePadding padding)
    {
        double size = ClampFontSize(fontSize);
        (int source, int translation) = SlotCounts(mode);
        return new CaptionBlockMetrics(
            mode,
            size,
            source,
            translation,
            LineHeight(SourceFontSize(size), lineSpacingEm),
            LineHeight(size, lineSpacingEm),
            GroupGap,
            padding);
    }

    /// <summary>Clamps a measured average advance (in em) to a cell width that also fits half of a wide glyph.</summary>
    public static double CellEm(double measuredAverageAdvanceEm) =>
        double.IsFinite(measuredAverageAdvanceEm) && measuredAverageAdvanceEm > 0
            ? Math.Clamp(measuredAverageAdvanceEm, MinCellEm, MaxCellEm)
            : DefaultCellEm;

    /// <summary>The cell grid follows the largest font the mode shows: the translation size, or the source size alone.</summary>
    public static double CellFontSize(CaptionMode mode, double fontSize) =>
        mode == CaptionMode.Source ? SourceFontSize(fontSize) : fontSize;

    /// <summary>Preferred maximum line width in DIPs targeting ~42 characters at the active font size.</summary>
    public static double TargetLineWidth(double fontSize, double cellEm) =>
        TargetCharsPerLine * ClampFontSize(fontSize) * CellEm(cellEm);

    /// <summary>Whole cells that fit the text width: the caption width minus plate padding and the outline on both sides.</summary>
    public static int CellsPerLine(double captionWidth, CaptionPlatePadding padding, double fontSize, double cellEm)
    {
        double size = ClampFontSize(fontSize);
        double cell = size * CellEm(cellEm);
        double textWidth = captionWidth - (2 * padding.Horizontal) - (2 * OutlineThickness(size));
        if (!double.IsFinite(textWidth) || textWidth <= cell * MinCellsPerLine)
        {
            return MinCellsPerLine;
        }

        double cells = Math.Floor(textWidth / cell);
        return cells >= int.MaxValue ? int.MaxValue : Math.Max(MinCellsPerLine, (int)cells);
    }
}
