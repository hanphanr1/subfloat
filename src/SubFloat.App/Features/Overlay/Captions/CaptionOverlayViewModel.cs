using System.Collections.Immutable;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>What an <c>Apply</c> call changed, so the view touches only those parts.</summary>
[Flags]
public enum CaptionChanges
{
    None = 0,
    Lines = 1,
    Pill = 2,
    Badge = 4,
    Plate = 8,

    /// <summary>Mode, font size, font family or line spacing: the fixed block geometry.</summary>
    Layout = 16,

    /// <summary>Background mode, plate opacity, outline, drop shadow, or reduced motion.</summary>
    Style = 32,

    /// <summary>Localised chrome words (drag hint, mini controls, badge, accessible name).</summary>
    Text = 64,

    /// <summary>Auto-hide silence visibility fade for the captions layer.</summary>
    Silence = 128,
}

/// <summary>
/// The overlay caption state between the presenter (SPEC §4.3) and the view: two fixed line slots per track, the status
/// pill, the translation-unavailable badge, the 3-mode background plate, and silence auto-hide state, each with the
/// motion allowed for this change.
/// </summary>
/// <remarks>
/// UI thread only; the host marshals presenter snapshots, app state and culture events here. Snapshots at or below the
/// last applied sequence number are dropped (the presenter may deliver them out of order), and culture events at or
/// below the last applied version are dropped. Motions describe the latest call only. No per-snapshot allocation: the
/// slot arrays are reused and pill copy is resolved only when the pill kind or the language changes.
/// </remarks>
public sealed class CaptionOverlayViewModel
{
    public const string DefaultFontFamily = CaptionSettings.DefaultFontFamily;

    private readonly Localizer _localizer;
    private readonly CaptionLine[] _source = [CaptionLine.Empty, CaptionLine.Empty];
    private readonly CaptionLine[] _translation = [CaptionLine.Empty, CaptionLine.Empty];
    private readonly CaptionMotionKind[] _sourceMotion = new CaptionMotionKind[CaptionMetrics.LinesPerTrack];
    private readonly CaptionMotionKind[] _translationMotion = new CaptionMotionKind[CaptionMetrics.LinesPerTrack];
    private readonly int[] _sourceAppendOffset = new int[CaptionMetrics.LinesPerTrack];
    private readonly int[] _translationAppendOffset = new int[CaptionMetrics.LinesPerTrack];

    private bool _hasPresenter;
    private bool _overlayVisible;
    private bool _presenterBadge;
    private bool _appTranslationIssue;
    private bool _offlineHint;
    private string _sourceOnlyText = string.Empty;
    private string _offlineHintText = string.Empty;
    private bool _hasExplicitSettings;
    private long _lastSequence;
    private long _cultureVersion;
    private string? _pillReason;
    private string? _pillOverrideText;
    private CaptionPlatePadding _padding = CaptionPlatePadding.Default;
    private double _lineSpacingEm = CaptionMetrics.MinLineSpacingEm;

    public CaptionOverlayViewModel(Localizer localizer)
    {
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        Mode = CaptionMode.Dual;
        VisualStyle = CaptionVisualStyle.Minimal;
        FontSize = CaptionMetrics.DefaultFontSize;
        FontFamily = DefaultFontFamily;
        BackgroundMode = OverlayBackgroundMode.TranslucentDark;
        PlateOpacity = CaptionMetrics.DefaultPlateOpacity;
        IsOutlineDrawn = true;
        IsDropShadowDrawn = true;
        ReducedMotion = false;
        AutoHideSilenceSeconds = SettingsLimits.DefaultAutoHideSilenceSeconds;
        SilenceStage = SilenceAutoHideStage.Active;
        PillText = string.Empty;
        ResolveTexts();
        Block = ComputeBlock();
    }

    public CaptionMode Mode { get; private set; }

    public CaptionVisualStyle VisualStyle { get; private set; }

    public CaptionBlockMetrics Block { get; private set; }

    public double FontSize { get; private set; }

    public string FontFamily { get; private set; }

    public OverlayBackgroundMode BackgroundMode { get; private set; }

    /// <summary>Effective background mode after resolving <see cref="VisualStyle"/>.</summary>
    public OverlayBackgroundMode EffectiveBackgroundMode =>
        CaptionVisualStyleProfile.EffectiveBackgroundMode(VisualStyle, BackgroundMode);

    public double PlateOpacity { get; private set; }

    /// <summary>Effective opacity target for the active style and background mode.</summary>
    public double EffectivePlateOpacity =>
        CaptionVisualStyleProfile.EffectivePlateOpacity(VisualStyle, BackgroundMode, PlateOpacity);

    public bool OutlineRequested { get; private set; } = true;

    public bool SubtleDropShadowRequested { get; private set; } = true;

    public bool IsOutlineDrawn { get; private set; }

    public bool IsDropShadowDrawn { get; private set; }

    public bool ReducedMotion { get; private set; }

    public int AutoHideSilenceSeconds { get; private set; }

    public SilenceAutoHideStage SilenceStage { get; private set; }

    public bool AreCaptionsVisible => SilenceStage != SilenceAutoHideStage.Hidden;

    public CaptionMotionKind CaptionsVisibilityMotion { get; private set; }

    public bool IsPlateVisible { get; private set; }

    public CaptionMotionKind PlateMotion { get; private set; }

    public CaptionPillKind PillKind { get; private set; }

    public bool IsPillVisible => PillKind != CaptionPillKind.None;

    /// <summary>The pill's words; kept while it fades out.</summary>
    public string PillText { get; private set; }

    public CaptionMotionKind PillMotion { get; private set; }

    public bool IsBadgeVisible { get; private set; }

    public string BadgeText { get; private set; } = string.Empty;

    public CaptionMotionKind BadgeMotion { get; private set; }

    /// <summary>True when at least one source or translation slot currently holds text.</summary>
    public bool HasAnyCaptionLines =>
        !_source[0].IsEmpty || !_source[1].IsEmpty || !_translation[0].IsEmpty || !_translation[1].IsEmpty;

    /// <summary>The last call cleared every slot at once (captions stopped): drop fading lines without motion.</summary>
    public bool LinesReset { get; private set; }

    public string DragHintText { get; private set; } = string.Empty;

    public string LockButtonText { get; private set; } = string.Empty;

    public string MiniControlDragGripText { get; private set; } = string.Empty;

    public string MiniControlBackgroundModeText { get; private set; } = string.Empty;

    public string MiniControlPauseText { get; private set; } = string.Empty;

    public string MiniControlResumeText { get; private set; } = string.Empty;

    public string MiniControlSettingsText { get; private set; } = string.Empty;

    public string CaptionsName { get; private set; } = string.Empty;

    public CaptionLine SourceLine(int slot) => _source[slot];

    public CaptionLine TranslationLine(int slot) => _translation[slot];

    public CaptionMotionKind SourceMotion(int slot) => _sourceMotion[slot];

    public CaptionMotionKind TranslationMotion(int slot) => _translationMotion[slot];

    public int SourceAppendFrom(int slot) => _sourceAppendOffset[slot];

    public int TranslationAppendFrom(int slot) => _translationAppendOffset[slot];

    /// <summary>Returns the next background mode in quick-cycle order: None -&gt; FrostedGlass -&gt; TranslucentDark -&gt; None.</summary>
    public static OverlayBackgroundMode NextBackgroundMode(OverlayBackgroundMode current) => current switch
    {
        OverlayBackgroundMode.None => OverlayBackgroundMode.FrostedGlass,
        OverlayBackgroundMode.FrostedGlass => OverlayBackgroundMode.TranslucentDark,
        _ => OverlayBackgroundMode.None,
    };

    /// <summary>A presenter now drives the overlay; its sequence numbers start again (its first snapshot is number 0).</summary>
    public void AttachPresenter()
    {
        _hasPresenter = true;
        _lastSequence = -1;
    }

    /// <summary>The presenter is gone (captions off or restarting): lines, plate and pill clear without motion.</summary>
    public CaptionChanges DetachPresenter(CaptionMode mode)
    {
        _hasPresenter = false;
        _overlayVisible = false;
        _presenterBadge = false;
        _lastSequence = 0;
        ResetMotions();
        LinesReset = true;
        CaptionChanges changes = SetMode(mode) | CaptionChanges.Lines;
        ClearTrack(_source);
        ClearTrack(_translation);
        changes |= SetSilenceStage(SilenceAutoHideStage.Active, animate: false);
        changes |= SetPill(CaptionPillKind.None, null, null, animate: false);
        changes |= UpdateBadge(animate: false);
        changes |= UpdatePlate(animate: false);
        return changes;
    }

    /// <summary>Applies a presenter snapshot; stale ones (sequence at or below the last applied) change nothing.</summary>
    public CaptionChanges ApplySnapshot(CaptionPresentationSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (!_hasPresenter || snapshot.SequenceNumber <= _lastSequence)
        {
            return CaptionChanges.None;
        }

        _lastSequence = snapshot.SequenceNumber;
        ResetMotions();
        bool visible = snapshot.IsOverlayVisible;
        CaptionChanges changes = SetMode(snapshot.Mode);
        changes |= ApplyTrack(_source, _sourceMotion, _sourceAppendOffset, visible ? snapshot.SourceLines : default, snapshot.SourceTransition, isTranslation: false);
        changes |= ApplyTrack(_translation, _translationMotion, _translationAppendOffset, visible ? snapshot.TranslationLines : default, snapshot.TranslationTransition, isTranslation: true);

        CaptionPillState pill = visible ? snapshot.Pill : CaptionPillState.Hidden;
        bool badge = pill.IsVisible && pill.Kind == CaptionPillKind.TranslationUnavailable;
        CaptionPillKind pillKind = pill.IsVisible && !badge ? pill.Kind : CaptionPillKind.None;
        changes |= SetPill(pillKind, pill.ReasonCode, null, animate: true);

        // Keyboard actions (the mode hotkey) never animate.
        bool hotkey = snapshot.SourceTransition == CaptionTrackTransition.ModeChanged
            || snapshot.TranslationTransition == CaptionTrackTransition.ModeChanged;

        // New speech or status activity wakes the overlay from silence auto-hide immediately.
        if (HasAnyCaptionLines || pillKind != CaptionPillKind.None)
        {
            changes |= SetSilenceStage(SilenceAutoHideStage.Active, animate: !hotkey);
        }

        _overlayVisible = visible;
        _presenterBadge = badge;
        changes |= UpdateBadge(animate: !hotkey);
        changes |= UpdatePlate(animate: !hotkey);
        return changes;
    }

    /// <summary>Applies a progressive silence auto-hide stage from <see cref="OverlaySilenceAutoHide"/>.</summary>
    public CaptionChanges ApplySilenceAutoHide(SilenceAutoHideStage stage)
    {
        if (stage == SilenceStage)
        {
            return CaptionChanges.None;
        }

        ResetMotions();
        CaptionChanges changes = SetSilenceStage(stage, animate: true);
        changes |= UpdatePlate(animate: true);
        return changes;
    }

    /// <summary>
    /// The controller's "translation unavailable" (no translator loaded: pack downloading, missing or failed). It shows
    /// the same badge as a presenter-level translation failure.
    /// </summary>
    public CaptionChanges SetAppTranslationIssue(bool unavailable)
    {
        if (unavailable == _appTranslationIssue)
        {
            return CaptionChanges.None;
        }

        ResetMotions();
        _appTranslationIssue = unavailable;
        return UpdateBadge(animate: true);
    }

    /// <summary>
    /// The one-shot offline-translation hint (see <see cref="OfflineHintSchedule"/>). It shares the badge; a translation
    /// issue takes precedence.
    /// </summary>
    public CaptionChanges SetOfflineHint(bool visible)
    {
        if (visible == _offlineHint)
        {
            return CaptionChanges.None;
        }

        ResetMotions();
        _offlineHint = visible;
        return UpdateBadge(animate: true);
    }

    /// <summary>The pill while no presenter exists (loading, an app-level error); <paramref name="text"/> overrides the copy.</summary>
    public CaptionChanges ApplyAppPill(CaptionMode mode, CaptionPillKind kind, string? text)
    {
        if (_hasPresenter)
        {
            return CaptionChanges.None;
        }

        ResetMotions();
        CaptionChanges changes = SetMode(mode);
        if (kind != CaptionPillKind.None)
        {
            changes |= SetSilenceStage(SilenceAutoHideStage.Active, animate: true);
        }

        return changes | SetPill(kind == CaptionPillKind.TranslationUnavailable ? CaptionPillKind.None : kind, null, text, animate: true);
    }

    /// <summary>Applies caption appearance; without a presenter (a preview) it also applies the mode.</summary>
    public CaptionChanges ApplySettings(CaptionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _hasExplicitSettings = true;
        return ApplySettingsCore(settings);
    }

    /// <summary>Settings read at startup: ignored when newer ones were already applied through <see cref="ApplySettings"/>.</summary>
    public CaptionChanges ApplyStartupSettings(CaptionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return _hasExplicitSettings ? CaptionChanges.None : ApplySettingsCore(settings);
    }

    private CaptionChanges ApplySettingsCore(CaptionSettings settings)
    {
        ResetMotions();
        double fontSize = CaptionMetrics.ClampFontSize(settings.FontSize);
        string family = string.IsNullOrWhiteSpace(settings.FontFamily) ? DefaultFontFamily : settings.FontFamily.Trim();
        CaptionVisualStyle visualStyle = CaptionVisualStyleProfile.Normalize(settings.VisualStyle);
        OverlayBackgroundMode bgMode = Enum.IsDefined(settings.BackgroundMode)
            ? settings.BackgroundMode
            : OverlayBackgroundMode.TranslucentDark;
        double plate = CaptionMetrics.ClampPlateOpacity(settings.PlateOpacity);
        bool outline = CaptionVisualStyleProfile.IsOutlineDrawn(visualStyle, settings.Outline, plate, bgMode);
        bool dropShadow = CaptionVisualStyleProfile.IsDropShadowDrawn(visualStyle, settings.SubtleDropShadow, bgMode);
        bool reducedMotion = settings.ReducedMotion;
        int autoHide = NormalizeAutoHideSeconds(settings.AutoHideSilenceSeconds);

        CaptionChanges changes = CaptionChanges.None;
        if (!_hasPresenter)
        {
            changes |= SetMode(settings.Mode);
        }

        bool weightChanged = CaptionVisualStyleProfile.UsesBoldTranslationWeight(visualStyle)
            != CaptionVisualStyleProfile.UsesBoldTranslationWeight(VisualStyle);

        if (fontSize != FontSize || !string.Equals(family, FontFamily, StringComparison.Ordinal))
        {
            FontSize = fontSize;
            FontFamily = family;
            Block = ComputeBlock();
            changes |= CaptionChanges.Layout | CaptionChanges.Style;
        }
        else if (weightChanged)
        {
            // Bold glyphs (Variant C Cinematic) have wider advances than SemiBold, so refresh the line-width measurer.
            changes |= CaptionChanges.Layout | CaptionChanges.Style;
        }

        if (visualStyle != VisualStyle
            || bgMode != BackgroundMode
            || plate != PlateOpacity
            || settings.Outline != OutlineRequested
            || settings.SubtleDropShadow != SubtleDropShadowRequested
            || outline != IsOutlineDrawn
            || dropShadow != IsDropShadowDrawn
            || reducedMotion != ReducedMotion
            || autoHide != AutoHideSilenceSeconds)
        {
            VisualStyle = visualStyle;
            BackgroundMode = bgMode;
            PlateOpacity = plate;
            OutlineRequested = settings.Outline;
            SubtleDropShadowRequested = settings.SubtleDropShadow;
            IsOutlineDrawn = outline;
            IsDropShadowDrawn = dropShadow;
            ReducedMotion = reducedMotion;
            AutoHideSilenceSeconds = autoHide;
            changes |= CaptionChanges.Style;
            if (autoHide == 0 && SilenceStage != SilenceAutoHideStage.Active)
            {
                changes |= SetSilenceStage(SilenceAutoHideStage.Active, animate: false);
            }

            changes |= UpdatePlate(animate: false);
        }

        return changes;
    }

    /// <summary>The measured font and the plate padding token, from the view.</summary>
    public CaptionChanges SetLayoutInputs(double lineSpacingEm, CaptionPlatePadding padding)
    {
        double em = CaptionMetrics.NormalizeLineSpacingEm(lineSpacingEm);
        if (em == _lineSpacingEm && padding == _padding)
        {
            return CaptionChanges.None;
        }

        _lineSpacingEm = em;
        _padding = padding;
        Block = ComputeBlock();
        return CaptionChanges.Layout;
    }

    /// <summary>Re-reads the words in the new language; an event at or below the last applied version is stale.</summary>
    public CaptionChanges ApplyCulture(CultureChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        if (change.Version <= _cultureVersion)
        {
            return CaptionChanges.None;
        }

        _cultureVersion = change.Version;
        ResetMotions();
        ResolveTexts();
        if (IsPillVisible && _pillOverrideText is null)
        {
            PillText = _localizer[OverlayCopy.Area, OverlayCopy.PillKey(PillKind, _pillReason)];
        }

        return CaptionChanges.Text | CaptionChanges.Pill | CaptionChanges.Badge;
    }

    /// <summary>Cells per line for a caption width, measured with the largest font the current mode shows.</summary>
    public int CellsPerLine(double captionWidth, double cellEm) =>
        CaptionMetrics.CellsPerLine(captionWidth, _padding, CaptionMetrics.CellFontSize(Mode, FontSize), cellEm);

    private static int NormalizeAutoHideSeconds(int value) => value switch
    {
        <= SettingsLimits.AutoHideSilenceOff => SettingsLimits.AutoHideSilenceOff,
        < SettingsLimits.MinAutoHideSilenceSeconds => SettingsLimits.MinAutoHideSilenceSeconds,
        > SettingsLimits.MaxAutoHideSilenceSeconds => SettingsLimits.MaxAutoHideSilenceSeconds,
        _ => value,
    };

    private static void ClearTrack(CaptionLine[] lines)
    {
        lines[0] = CaptionLine.Empty;
        lines[1] = CaptionLine.Empty;
    }

    private static CaptionChanges ApplyTrack(
        CaptionLine[] current,
        CaptionMotionKind[] motions,
        int[] appendFrom,
        ImmutableArray<CaptionLine> lines,
        CaptionTrackTransition transition,
        bool isTranslation)
    {
        CaptionLine next0 = !lines.IsDefault && lines.Length > 0 ? lines[0] : CaptionLine.Empty;
        CaptionLine next1 = !lines.IsDefault && lines.Length > 1 ? lines[1] : CaptionLine.Empty;
        CaptionTrackTransition effective = lines.IsDefault ? CaptionTrackTransition.Cleared : transition;

        // Both slots are planned against the previous pair before either changes: line 1 may be the old line 2.
        motions[0] = CaptionMotionPlanner.ForSlot(0, current[0], current[1], next0, effective, isTranslation);
        motions[1] = CaptionMotionPlanner.ForSlot(1, current[1], current[1], next1, effective, isTranslation);

        appendFrom[0] = motions[0] == CaptionMotionKind.WordAppend ? current[0].Text.Length : -1;
        appendFrom[1] = motions[1] == CaptionMotionKind.WordAppend ? current[1].Text.Length : -1;

        bool changed = current[0] != next0 || current[1] != next1;
        current[0] = next0;
        current[1] = next1;
        return changed || motions[0] != CaptionMotionKind.None || motions[1] != CaptionMotionKind.None
            ? CaptionChanges.Lines
            : CaptionChanges.None;
    }

    private CaptionChanges SetMode(CaptionMode mode)
    {
        if (mode == Mode)
        {
            return CaptionChanges.None;
        }

        Mode = mode;
        Block = ComputeBlock();
        return CaptionChanges.Layout;
    }

    private CaptionChanges SetSilenceStage(SilenceAutoHideStage stage, bool animate)
    {
        if (stage == SilenceStage)
        {
            return CaptionChanges.None;
        }

        bool wasHidden = SilenceStage == SilenceAutoHideStage.Hidden;
        SilenceStage = stage;
        bool isHidden = stage == SilenceAutoHideStage.Hidden;

        if (wasHidden != isHidden)
        {
            CaptionsVisibilityMotion = animate
                ? (isHidden ? CaptionMotionKind.SilenceHide : CaptionMotionKind.SilenceWake)
                : CaptionMotionKind.None;
            return CaptionChanges.Silence;
        }

        return CaptionChanges.None;
    }

    private CaptionChanges SetPill(CaptionPillKind kind, string? reason, string? overrideText, bool animate)
    {
        if (kind == PillKind
            && string.Equals(reason, _pillReason, StringComparison.Ordinal)
            && string.Equals(overrideText, _pillOverrideText, StringComparison.Ordinal))
        {
            return CaptionChanges.None;
        }

        bool wasVisible = IsPillVisible;
        PillKind = kind;
        _pillReason = reason;
        _pillOverrideText = overrideText;
        if (kind != CaptionPillKind.None)
        {
            PillText = overrideText ?? _localizer[OverlayCopy.Area, OverlayCopy.PillKey(kind, reason)];
        }

        if (animate && wasVisible != IsPillVisible)
        {
            PillMotion = IsPillVisible ? CaptionMotionKind.PillShow : CaptionMotionKind.PillHide;
        }

        return CaptionChanges.Pill;
    }

    private CaptionChanges UpdateBadge(bool animate)
    {
        bool issue = _presenterBadge || _appTranslationIssue;
        bool visible = _hasPresenter && _overlayVisible && Mode != CaptionMode.Source && (issue || _offlineHint);
        bool textChanged = false;
        if (visible)
        {
            // A fading badge keeps its words.
            string text = BadgeCopy(issue);
            textChanged = !string.Equals(text, BadgeText, StringComparison.Ordinal);
            BadgeText = text;
        }

        if (visible == IsBadgeVisible)
        {
            return textChanged ? CaptionChanges.Badge : CaptionChanges.None;
        }

        IsBadgeVisible = visible;
        if (animate)
        {
            BadgeMotion = visible ? CaptionMotionKind.PillShow : CaptionMotionKind.PillHide;
        }

        return CaptionChanges.Badge;
    }

    private CaptionChanges UpdatePlate(bool animate)
    {
        bool visible = HasAnyCaptionLines
            && EffectiveBackgroundMode != OverlayBackgroundMode.None
            && SilenceStage == SilenceAutoHideStage.Active;
        if (visible == IsPlateVisible)
        {
            return CaptionChanges.None;
        }

        IsPlateVisible = visible;
        if (animate)
        {
            PlateMotion = visible ? CaptionMotionKind.PlateShow : CaptionMotionKind.PlateHide;
        }

        return CaptionChanges.Plate;
    }

    private void ResetMotions()
    {
        Array.Clear(_sourceMotion);
        Array.Clear(_translationMotion);
        Array.Fill(_sourceAppendOffset, -1);
        Array.Fill(_translationAppendOffset, -1);
        PlateMotion = CaptionMotionKind.None;
        PillMotion = CaptionMotionKind.None;
        BadgeMotion = CaptionMotionKind.None;
        CaptionsVisibilityMotion = CaptionMotionKind.None;
        LinesReset = false;
    }

    private void ResolveTexts()
    {
        DragHintText = _localizer[OverlayCopy.Area, OverlayCopy.DragHint];
        LockButtonText = _localizer[OverlayCopy.Area, OverlayCopy.LockButton];
        MiniControlDragGripText = _localizer[OverlayCopy.Area, OverlayCopy.MiniControlDragGrip];
        MiniControlBackgroundModeText = _localizer[OverlayCopy.Area, OverlayCopy.MiniControlBackgroundMode];
        MiniControlPauseText = _localizer[OverlayCopy.Area, OverlayCopy.MiniControlPause];
        MiniControlResumeText = _localizer[OverlayCopy.Area, OverlayCopy.MiniControlResume];
        MiniControlSettingsText = _localizer[OverlayCopy.Area, OverlayCopy.MiniControlSettings];
        CaptionsName = _localizer[OverlayCopy.Area, OverlayCopy.CaptionsName];
        _sourceOnlyText = _localizer[OverlayCopy.Area, OverlayCopy.BadgeSourceOnly];
        _offlineHintText = _localizer["Translation", "Hint_OfflineBasic"];
        BadgeText = BadgeCopy(!_offlineHint || _presenterBadge || _appTranslationIssue);
    }

    private string BadgeCopy(bool translationIssue) => translationIssue ? _sourceOnlyText : _offlineHintText;

    private CaptionBlockMetrics ComputeBlock() => CaptionMetrics.Block(Mode, FontSize, _lineSpacingEm, _padding);
}
