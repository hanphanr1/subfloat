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

    /// <summary>Plate opacity or outline.</summary>
    Style = 32,

    /// <summary>Localised chrome words (drag hint, lock button, badge, accessible name).</summary>
    Text = 64,
}

/// <summary>
/// The overlay caption state between the presenter (SPEC §4.3) and the view: two fixed line slots per track, the status
/// pill, the translation-unavailable badge and the plate, each with the motion SPEC §5.1 allows for this change.
/// </summary>
/// <remarks>
/// UI thread only; the host marshals presenter snapshots, app state and culture events here. Snapshots at or below the
/// last applied sequence number are dropped (the presenter may deliver them out of order), and culture events at or
/// below the last applied version are dropped. Motions describe the latest call only. No per-snapshot allocation: the
/// slot arrays are reused and pill copy is resolved only when the pill kind or the language changes.
/// </remarks>
public sealed class CaptionOverlayViewModel
{
    public const string DefaultFontFamily = "Be Vietnam Pro";

    private readonly Localizer _localizer;
    private readonly CaptionLine[] _source = [CaptionLine.Empty, CaptionLine.Empty];
    private readonly CaptionLine[] _translation = [CaptionLine.Empty, CaptionLine.Empty];
    private readonly CaptionMotionKind[] _sourceMotion = new CaptionMotionKind[CaptionMetrics.LinesPerTrack];
    private readonly CaptionMotionKind[] _translationMotion = new CaptionMotionKind[CaptionMetrics.LinesPerTrack];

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
        FontSize = CaptionMetrics.DefaultFontSize;
        FontFamily = DefaultFontFamily;
        PlateOpacity = CaptionMetrics.DefaultPlateOpacity;
        IsOutlineDrawn = true;
        PillText = string.Empty;
        ResolveTexts();
        Block = ComputeBlock();
    }

    public CaptionMode Mode { get; private set; }

    public CaptionBlockMetrics Block { get; private set; }

    public double FontSize { get; private set; }

    public string FontFamily { get; private set; }

    public double PlateOpacity { get; private set; }

    public bool IsOutlineDrawn { get; private set; }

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

    /// <summary>The last call cleared every slot at once (captions stopped): drop fading lines without motion.</summary>
    public bool LinesReset { get; private set; }

    public string DragHintText { get; private set; } = string.Empty;

    public string LockButtonText { get; private set; } = string.Empty;

    public string CaptionsName { get; private set; } = string.Empty;

    public CaptionLine SourceLine(int slot) => _source[slot];

    public CaptionLine TranslationLine(int slot) => _translation[slot];

    public CaptionMotionKind SourceMotion(int slot) => _sourceMotion[slot];

    public CaptionMotionKind TranslationMotion(int slot) => _translationMotion[slot];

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
        changes |= ApplyTrack(_source, _sourceMotion, visible ? snapshot.SourceLines : default, snapshot.SourceTransition);
        changes |= ApplyTrack(_translation, _translationMotion, visible ? snapshot.TranslationLines : default, snapshot.TranslationTransition);

        CaptionPillState pill = visible ? snapshot.Pill : CaptionPillState.Hidden;
        bool badge = pill.IsVisible && pill.Kind == CaptionPillKind.TranslationUnavailable;
        CaptionPillKind pillKind = pill.IsVisible && !badge ? pill.Kind : CaptionPillKind.None;
        changes |= SetPill(pillKind, pill.ReasonCode, null, animate: true);

        // Keyboard actions (the mode hotkey) never animate.
        bool hotkey = snapshot.SourceTransition == CaptionTrackTransition.ModeChanged
            || snapshot.TranslationTransition == CaptionTrackTransition.ModeChanged;
        _overlayVisible = visible;
        _presenterBadge = badge;
        changes |= UpdateBadge(animate: !hotkey);
        changes |= UpdatePlate(animate: !hotkey);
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
        double plate = CaptionMetrics.ClampPlateOpacity(settings.PlateOpacity);
        bool outline = CaptionMetrics.IsOutlineDrawn(settings.Outline, plate);

        CaptionChanges changes = CaptionChanges.None;
        if (!_hasPresenter)
        {
            changes |= SetMode(settings.Mode);
        }

        if (fontSize != FontSize || !string.Equals(family, FontFamily, StringComparison.Ordinal))
        {
            FontSize = fontSize;
            FontFamily = family;
            Block = ComputeBlock();
            changes |= CaptionChanges.Layout | CaptionChanges.Style;
        }

        if (plate != PlateOpacity || outline != IsOutlineDrawn)
        {
            PlateOpacity = plate;
            IsOutlineDrawn = outline;
            changes |= CaptionChanges.Style;
        }

        return changes;
    }

    /// <summary>The measured font and the plate padding token, from the view.</summary>
    public CaptionChanges SetLayoutInputs(double lineSpacingEm, CaptionPlatePadding padding)
    {
        double em = double.IsFinite(lineSpacingEm) && lineSpacingEm > 0 ? lineSpacingEm : CaptionMetrics.MinLineSpacingEm;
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

    private static void ClearTrack(CaptionLine[] lines)
    {
        lines[0] = CaptionLine.Empty;
        lines[1] = CaptionLine.Empty;
    }

    private static CaptionChanges ApplyTrack(
        CaptionLine[] current,
        CaptionMotionKind[] motions,
        ImmutableArray<CaptionLine> lines,
        CaptionTrackTransition transition)
    {
        CaptionLine next0 = !lines.IsDefault && lines.Length > 0 ? lines[0] : CaptionLine.Empty;
        CaptionLine next1 = !lines.IsDefault && lines.Length > 1 ? lines[1] : CaptionLine.Empty;
        CaptionTrackTransition effective = lines.IsDefault ? CaptionTrackTransition.Cleared : transition;

        // Both slots are planned against the previous pair before either changes: line 1 may be the old line 2.
        motions[0] = CaptionMotionPlanner.ForSlot(0, current[0], current[1], next0, effective);
        motions[1] = CaptionMotionPlanner.ForSlot(1, current[1], current[1], next1, effective);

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
        bool visible = !_source[0].IsEmpty || !_source[1].IsEmpty || !_translation[0].IsEmpty || !_translation[1].IsEmpty;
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
        PlateMotion = CaptionMotionKind.None;
        PillMotion = CaptionMotionKind.None;
        BadgeMotion = CaptionMotionKind.None;
        LinesReset = false;
    }

    private void ResolveTexts()
    {
        DragHintText = _localizer[OverlayCopy.Area, OverlayCopy.DragHint];
        LockButtonText = _localizer[OverlayCopy.Area, OverlayCopy.LockButton];
        CaptionsName = _localizer[OverlayCopy.Area, OverlayCopy.CaptionsName];
        _sourceOnlyText = _localizer[OverlayCopy.Area, OverlayCopy.BadgeSourceOnly];
        _offlineHintText = _localizer["Translation", "Hint_OfflineBasic"];
        BadgeText = BadgeCopy(!_offlineHint || _presenterBadge || _appTranslationIssue);
    }

    private string BadgeCopy(bool translationIssue) => translationIssue ? _sourceOnlyText : _offlineHintText;

    private CaptionBlockMetrics ComputeBlock() => CaptionMetrics.Block(Mode, FontSize, _lineSpacingEm, _padding);
}
