using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overview;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using CaptionSettingsModel = SubFloat.Core.Settings.CaptionSettings;

namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>Selectable overlay position preset chip (non-drag alternative, SPEC §5.4 gate item 9).</summary>
public sealed partial class PositionPresetOptionViewModel(OverlayPreset preset, string label) : ObservableObject
{
    public OverlayPreset Preset { get; } = preset;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Selectable backdrop swatch for testing caption readability in the live preview.</summary>
public sealed partial class PreviewBackdropOptionViewModel(CaptionPreviewBackdrop backdrop, string label) : ObservableObject
{
    public CaptionPreviewBackdrop Backdrop { get; } = backdrop;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Selectable overlay aesthetic preset chip (Minimal / FrostedGlassPro / Cinematic / Custom).</summary>
public sealed partial class VisualStyleOptionViewModel(CaptionVisualStyle style, string label) : ObservableObject
{
    public CaptionVisualStyle Style { get; } = style;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Selectable overlay background mode chip (None / FrostedGlass / TranslucentDark).</summary>
public sealed partial class BackgroundModeOptionViewModel(OverlayBackgroundMode mode, string label) : ObservableObject
{
    public OverlayBackgroundMode Mode { get; } = mode;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Selectable silence auto-hide duration chip (Off or seconds).</summary>
public sealed partial class AutoHideSilenceOptionViewModel(int seconds, string label) : ObservableObject
{
    public int Seconds { get; } = seconds;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// View model for the Captions settings page: mode, font family, font size, plate opacity (with live
/// forced-outline warning below 0.70), outline toggle, non-drag position presets, and a live preview
/// driven by <see cref="CaptionPresenter"/> and <see cref="CaptionRenderStyle"/>.
/// Uses a true trailing one-shot <see cref="TimeProvider"/> debounce (disarmed when idle, 0% idle CPU),
/// a single-flight serialized writer with a dirty-field bitmask (never clobbering concurrent external edits),
/// idle reconciliation of deferred external snapshots, and a final flush on <see cref="Dispose"/>.
/// </summary>
public sealed partial class CaptionSettingsViewModel : ObservableObject, IDisposable
{
    /// <summary>Trailing debounce covering thumb drags, Windows key auto-repeat (~33 ms), and slider track repeat.</summary>
    public static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(250);

    private const string ShellArea = ShellViewModel.ResourceArea;
    private const string OverlayArea = OverlayCopy.Area;

    private static readonly OverlayPreset[] NamedPresets =
    [
        OverlayPreset.TopLeft,
        OverlayPreset.TopCenter,
        OverlayPreset.TopRight,
        OverlayPreset.Center,
        OverlayPreset.BottomLeft,
        OverlayPreset.BottomCenter,
        OverlayPreset.BottomRight,
    ];

    private static readonly int[] AutoHideSilencePresets = [0, 3, 6, 10, 15];

    [Flags]
    private enum DirtyFields
    {
        None = 0,
        Mode = 1 << 0,
        FontFamily = 1 << 1,
        FontSize = 1 << 2,
        PlateOpacity = 1 << 3,
        Outline = 1 << 4,
        Preset = 1 << 5,
        MaxLines = 1 << 6,
        BackgroundMode = 1 << 7,
        SubtleDropShadow = 1 << 8,
        ReducedMotion = 1 << 9,
        AutoHideSilenceSeconds = 1 << 10,
        VisualStyle = 1 << 11,
        All = Mode | FontFamily | FontSize | PlateOpacity | Outline | Preset | MaxLines
            | BackgroundMode | SubtleDropShadow | ReducedMotion | AutoHideSilenceSeconds | VisualStyle,
    }

    private readonly record struct WriteBatch(
        DirtyFields Fields,
        CaptionMode Mode,
        string FontFamily,
        double FontSize,
        double PlateOpacity,
        bool Outline,
        OverlayPreset Preset,
        int MaxLines,
        OverlayBackgroundMode BackgroundMode,
        bool SubtleDropShadow,
        bool ReducedMotion,
        int AutoHideSilenceSeconds,
        CaptionVisualStyle VisualStyle);

    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IFontCatalogProvider _fontCatalog;
    private readonly IUiDispatcher _dispatcher;
    private readonly CaptionPreviewPresenter _previewPresenter;
    private readonly ITimer _debounceTimer;
    private readonly Lock _syncGate = new();

    private long _appliedCultureVersion;
    private long _appliedSettingsVersion;
    private long _localEditGeneration;
    private DirtyFields _dirtyFields;
    private bool _writeLoopActive;
    private TaskCompletionSource? _writeLoopDone;
    private bool _flushRequestedWhileInFlight;
    private bool _debounceArmed;
    private bool _isSliderDragging;
    private SettingsSnapshot? _deferredExternalSnapshot;
    private bool _suppressWrites;
    private bool _disposed;

    private CaptionMode _desiredMode = CaptionMode.Dual;
    private CaptionVisualStyle _desiredVisualStyle = CaptionVisualStyle.Minimal;
    private string _desiredFontFamily = CaptionRenderStyle.DefaultFontFamily;
    private double _desiredFontSize = 28.0;
    private double _desiredPlateOpacity = 0.72;
    private bool _desiredOutline = true;
    private OverlayPreset _desiredPreset = OverlayPreset.BottomCenter;
    private int _desiredMaxLines = 2;
    private OverlayBackgroundMode _desiredBackgroundMode = OverlayBackgroundMode.TranslucentDark;
    private bool _desiredSubtleDropShadow = true;
    private bool _desiredReducedMotion;
    private int _desiredAutoHideSilenceSeconds = SettingsLimits.DefaultAutoHideSilenceSeconds;

    public CaptionSettingsViewModel(
        IShellController controller,
        Localizer localizer,
        IFontCatalogProvider fontCatalog,
        IUiDispatcher dispatcher,
        TimeProvider? timeProvider = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _fontCatalog = fontCatalog ?? throw new ArgumentNullException(nameof(fontCatalog));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        TimeProvider clock = timeProvider ?? TimeProvider.System;
        _previewPresenter = new CaptionPreviewPresenter(CaptionMode.Dual);
        _debounceTimer = clock.CreateTimer(
            static state => ((CaptionSettingsViewModel)state!).OnDebounceTimerElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        AvailableFonts = new ObservableCollection<CaptionFontEntry>(_fontCatalog.GetAvailableFonts());
        if (AvailableFonts.Count == 0)
        {
            AvailableFonts.Add(new CaptionFontEntry(CaptionRenderStyle.DefaultFontFamily, true, true));
        }

        ModeChoices =
        [
            new ModeChoiceViewModel(CaptionMode.Dual, _localizer[ShellArea, "Mode_Dual"]),
            new ModeChoiceViewModel(CaptionMode.Source, _localizer[ShellArea, "Mode_Source"]),
            new ModeChoiceViewModel(CaptionMode.Translation, _localizer[ShellArea, "Mode_Translation"]),
        ];

        PositionPresets = new ObservableCollection<PositionPresetOptionViewModel>(
            NamedPresets.Select(p => new PositionPresetOptionViewModel(p, ResolvePresetLabel(p))));

        BackdropChoices =
        [
            new PreviewBackdropOptionViewModel(CaptionPreviewBackdrop.Dark, _localizer[ShellArea, "Captions_BackdropDark"]) { IsSelected = true },
            new PreviewBackdropOptionViewModel(CaptionPreviewBackdrop.Light, _localizer[ShellArea, "Captions_BackdropLight"]),
            new PreviewBackdropOptionViewModel(CaptionPreviewBackdrop.Busy, _localizer[ShellArea, "Captions_BackdropBusy"]),
        ];

        VisualStyleChoices =
        [
            new VisualStyleOptionViewModel(CaptionVisualStyle.Minimal, _localizer[OverlayArea, OverlayCopy.VisualStyleMinimal]),
            new VisualStyleOptionViewModel(CaptionVisualStyle.FrostedGlassPro, _localizer[OverlayArea, OverlayCopy.VisualStyleFrostedGlassPro]),
            new VisualStyleOptionViewModel(CaptionVisualStyle.Cinematic, _localizer[OverlayArea, OverlayCopy.VisualStyleCinematic]),
            new VisualStyleOptionViewModel(CaptionVisualStyle.Custom, _localizer[OverlayArea, OverlayCopy.VisualStyleCustom]),
        ];

        BackgroundModeChoices =
        [
            new BackgroundModeOptionViewModel(OverlayBackgroundMode.None, _localizer[ShellArea, "Captions_BackgroundMode_None"]),
            new BackgroundModeOptionViewModel(OverlayBackgroundMode.FrostedGlass, _localizer[ShellArea, "Captions_BackgroundMode_FrostedGlass"]),
            new BackgroundModeOptionViewModel(OverlayBackgroundMode.TranslucentDark, _localizer[ShellArea, "Captions_BackgroundMode_TranslucentDark"]),
        ];

        AutoHideSilenceChoices = new ObservableCollection<AutoHideSilenceOptionViewModel>(
            AutoHideSilencePresets.Select(s => new AutoHideSilenceOptionViewModel(s, ResolveAutoHideLabel(s))));

        SelectModeCommand = new AsyncRelayCommand<CaptionMode>(SetModeAsync);
        SelectPresetCommand = new AsyncRelayCommand<OverlayPreset>(SetPositionPresetAsync);
        SelectBackdropCommand = new RelayCommand<CaptionPreviewBackdrop>(SelectBackdrop);
        SelectVisualStyleCommand = new AsyncRelayCommand<CaptionVisualStyle>(SetVisualStyleAsync);
        SelectBackgroundModeCommand = new AsyncRelayCommand<OverlayBackgroundMode>(SetBackgroundModeAsync);
        SelectAutoHideSilenceCommand = new AsyncRelayCommand<int>(SetAutoHideSilenceSecondsAsync);
        ResetDefaultsCommand = new AsyncRelayCommand(ResetDefaultsAsync);

        _previewStyle = CaptionRenderStyle.FromSettings(new CaptionSettingsModel());
        _previewSnapshot = RenderPreviewSnapshot(CaptionMode.Dual);

        _appliedSettingsVersion = _controller.SettingsVersion;
        ApplySettingsSnapshot(_controller.CurrentSettings);
        RefreshLocalizedLabels();

        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;
    }

    public ObservableCollection<CaptionFontEntry> AvailableFonts { get; }

    public ObservableCollection<ModeChoiceViewModel> ModeChoices { get; }

    public ObservableCollection<PositionPresetOptionViewModel> PositionPresets { get; }

    public ObservableCollection<PreviewBackdropOptionViewModel> BackdropChoices { get; }

    public ObservableCollection<VisualStyleOptionViewModel> VisualStyleChoices { get; }

    public ObservableCollection<BackgroundModeOptionViewModel> BackgroundModeChoices { get; }

    public ObservableCollection<AutoHideSilenceOptionViewModel> AutoHideSilenceChoices { get; }

    public IAsyncRelayCommand<CaptionMode> SelectModeCommand { get; }

    public IAsyncRelayCommand<OverlayPreset> SelectPresetCommand { get; }

    public IRelayCommand<CaptionPreviewBackdrop> SelectBackdropCommand { get; }

    public IAsyncRelayCommand<CaptionVisualStyle> SelectVisualStyleCommand { get; }

    public IAsyncRelayCommand<OverlayBackgroundMode> SelectBackgroundModeCommand { get; }

    public IAsyncRelayCommand<int> SelectAutoHideSilenceCommand { get; }

    public IAsyncRelayCommand ResetDefaultsCommand { get; }

    public double MinFontSize => SettingsLimits.MinFontSize;

    public double MaxFontSize => SettingsLimits.MaxFontSize;

    public double MaxPlateOpacity => SettingsLimits.MaxPlateOpacity;

    [ObservableProperty]
    private CaptionMode _mode = CaptionMode.Dual;

    [ObservableProperty]
    private CaptionVisualStyle _visualStyle = CaptionVisualStyle.Minimal;

    [ObservableProperty]
    private string _fontFamily = CaptionRenderStyle.DefaultFontFamily;

    [ObservableProperty]
    private double _fontSize = 28.0;

    [ObservableProperty]
    private double _plateOpacity = 0.72;

    [ObservableProperty]
    private bool _outline = true;

    [ObservableProperty]
    private bool _effectiveOutline = true;

    [ObservableProperty]
    private bool _isForcedOutlineNoticeVisible;

    [ObservableProperty]
    private OverlayBackgroundMode _backgroundMode = OverlayBackgroundMode.TranslucentDark;

    [ObservableProperty]
    private bool _isPlateOpacityAdjustable = true;

    [ObservableProperty]
    private bool _isBackgroundNoneNoticeVisible;

    [ObservableProperty]
    private bool _isFrostedHintVisible;

    [ObservableProperty]
    private bool _subtleDropShadow = true;

    [ObservableProperty]
    private bool _effectiveDropShadow = true;

    [ObservableProperty]
    private bool _reducedMotion;

    [ObservableProperty]
    private int _autoHideSilenceSeconds = SettingsLimits.DefaultAutoHideSilenceSeconds;

    [ObservableProperty]
    private OverlayPreset _positionPreset = OverlayPreset.BottomCenter;

    [ObservableProperty]
    private bool _isCustomPresetActive;

    [ObservableProperty]
    private CaptionPreviewBackdrop _previewBackdrop = CaptionPreviewBackdrop.Dark;

    [ObservableProperty]
    private CaptionRenderStyle _previewStyle;

    [ObservableProperty]
    private CaptionPresentationSnapshot _previewSnapshot;

    [ObservableProperty]
    private string _fontSizeDisplay = "28 px";

    [ObservableProperty]
    private string _plateOpacityDisplay = "72 %";

    [ObservableProperty]
    private string _selectedFontCoverageNote = string.Empty;

    [ObservableProperty]
    private string _pageHeading = string.Empty;

    [ObservableProperty]
    private string _previewHeading = string.Empty;

    [ObservableProperty]
    private string _backdropLabel = string.Empty;

    [ObservableProperty]
    private string _appearanceSectionHeading = string.Empty;

    [ObservableProperty]
    private string _modeLabel = string.Empty;

    [ObservableProperty]
    private string _fontFamilyLabel = string.Empty;

    [ObservableProperty]
    private string _fontSizeLabel = string.Empty;

    [ObservableProperty]
    private string _plateOpacityLabel = string.Empty;

    [ObservableProperty]
    private string _forcedOutlineNoticeText = string.Empty;

    [ObservableProperty]
    private string _outlineLabel = string.Empty;

    [ObservableProperty]
    private string _outlineDescription = string.Empty;

    [ObservableProperty]
    private string _positionSectionHeading = string.Empty;

    [ObservableProperty]
    private string _positionHint = string.Empty;

    [ObservableProperty]
    private string _customPresetNotice = string.Empty;

    [ObservableProperty]
    private string _resetDefaultsLabel = string.Empty;

    [ObservableProperty]
    private string _visualStyleLabel = string.Empty;

    [ObservableProperty]
    private string _visualStyleHint = string.Empty;

    [ObservableProperty]
    private string _backgroundModeLabel = string.Empty;

    [ObservableProperty]
    private string _backgroundModeNoneNoticeText = string.Empty;

    [ObservableProperty]
    private string _backgroundModeFrostedHintText = string.Empty;

    [ObservableProperty]
    private string _subtleDropShadowLabel = string.Empty;

    [ObservableProperty]
    private string _subtleDropShadowHint = string.Empty;

    [ObservableProperty]
    private string _reducedMotionLabel = string.Empty;

    [ObservableProperty]
    private string _reducedMotionHint = string.Empty;

    [ObservableProperty]
    private string _autoHideSilenceLabel = string.Empty;

    [ObservableProperty]
    private string _autoHideSilenceHint = string.Empty;

    public async Task LoadAsync()
    {
        if (_disposed)
        {
            return;
        }

        long expectedGen;
        lock (_syncGate)
        {
            expectedGen = _localEditGeneration;
        }

        SettingsSnapshot snapshot = await _controller.GetSettingsSnapshotAsync().ConfigureAwait(false);

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed
                    || snapshot.Version < _appliedSettingsVersion
                    || _localEditGeneration != expectedGen
                    || IsLocalEditBusyLocked())
                {
                    return;
                }

                _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, snapshot.Version);
            }

            ApplySettingsSnapshot(snapshot.Settings);
        });
    }

    /// <summary>Defers settings persistence while the user is actively dragging a slider thumb (live preview stays 60 fps).</summary>
    public void BeginSliderDrag()
    {
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            _isSliderDragging = true;
            _debounceArmed = false;
            _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Commits the final dragged slider value in a single write when the thumb is released.</summary>
    public void EndSliderDrag()
    {
        bool shouldFlush;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            _isSliderDragging = false;
            shouldFlush = _dirtyFields != DirtyFields.None;
        }

        if (shouldFlush)
        {
            _ = StartOrJoinFlush();
        }
    }

    /// <summary>Commits any debounced slider value immediately (e.g. on keyboard key-up or focus loss).</summary>
    public void CommitPendingSliderEdit()
    {
        bool shouldFlush;
        lock (_syncGate)
        {
            if (_disposed || _isSliderDragging || _dirtyFields == DirtyFields.None)
            {
                return;
            }

            shouldFlush = true;
        }

        if (shouldFlush)
        {
            _ = StartOrJoinFlush();
        }
    }

    /// <summary>Flushes any pending local edit and awaits completion of the active single-flight write loop.</summary>
    public Task FlushPendingAsync() => StartOrJoinFlush();

    public Task SetModeAsync(CaptionMode mode)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _suppressWrites = true;
        try
        {
            Mode = mode;
            UpdateModeSelection(mode);
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.Mode);
    }

    public Task SetFontFamilyAsync(string fontFamily)
    {
        if (_disposed || string.IsNullOrWhiteSpace(fontFamily))
        {
            return Task.CompletedTask;
        }

        string trimmed = fontFamily.Trim();
        _suppressWrites = true;
        try
        {
            EnsureFontPresent(trimmed);
            FontFamily = trimmed;
            UpdateFontCoverageNote();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.FontFamily);
    }

    public Task SetFontSizeAsync(double fontSize)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        double clamped = Math.Clamp(Math.Round(fontSize, 0, MidpointRounding.AwayFromZero), SettingsLimits.MinFontSize, SettingsLimits.MaxFontSize);
        _suppressWrites = true;
        try
        {
            FontSize = clamped;
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.FontSize);
    }

    public Task SetPlateOpacityAsync(double plateOpacity)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        double clamped = Math.Clamp(Math.Round(plateOpacity, 2, MidpointRounding.AwayFromZero), SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity);
        DirtyFields dirty = DirtyFields.PlateOpacity;
        _suppressWrites = true;
        try
        {
            if (VisualStyle != CaptionVisualStyle.Custom)
            {
                VisualStyle = CaptionVisualStyle.Custom;
                UpdateVisualStyleSelection(VisualStyle);
                dirty |= DirtyFields.VisualStyle;
            }

            PlateOpacity = clamped;
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(dirty);
    }

    public Task SetOutlineAsync(bool outline)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _suppressWrites = true;
        try
        {
            Outline = outline;
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.Outline);
    }

    public Task SetVisualStyleAsync(CaptionVisualStyle style)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        CaptionVisualStyle normalized = CaptionVisualStyleProfile.Normalize(style);
        DirtyFields dirty = DirtyFields.VisualStyle;

        _suppressWrites = true;
        try
        {
            VisualStyle = normalized;
            switch (normalized)
            {
                case CaptionVisualStyle.Minimal:
                    BackgroundMode = OverlayBackgroundMode.None;
                    Outline = true;
                    SubtleDropShadow = true;
                    dirty |= DirtyFields.BackgroundMode | DirtyFields.Outline | DirtyFields.SubtleDropShadow;
                    break;

                case CaptionVisualStyle.FrostedGlassPro:
                    BackgroundMode = OverlayBackgroundMode.FrostedGlass;
                    Outline = true;
                    SubtleDropShadow = true;
                    dirty |= DirtyFields.BackgroundMode | DirtyFields.Outline | DirtyFields.SubtleDropShadow;
                    break;

                case CaptionVisualStyle.Cinematic:
                    BackgroundMode = OverlayBackgroundMode.TranslucentDark;
                    PlateOpacity = SettingsLimits.MaxPlateOpacity;
                    Outline = true;
                    SubtleDropShadow = true;
                    dirty |= DirtyFields.BackgroundMode | DirtyFields.PlateOpacity | DirtyFields.Outline | DirtyFields.SubtleDropShadow;
                    break;
            }

            UpdateVisualStyleSelection(normalized);
            UpdateBackgroundModeSelection(BackgroundMode);
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(dirty);
    }

    public Task SetBackgroundModeAsync(OverlayBackgroundMode backgroundMode)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        OverlayBackgroundMode normalized = Enum.IsDefined(backgroundMode)
            ? backgroundMode
            : OverlayBackgroundMode.TranslucentDark;

        DirtyFields dirty = DirtyFields.BackgroundMode;
        _suppressWrites = true;
        try
        {
            if (VisualStyle != CaptionVisualStyle.Custom)
            {
                VisualStyle = CaptionVisualStyle.Custom;
                UpdateVisualStyleSelection(VisualStyle);
                dirty |= DirtyFields.VisualStyle;
            }

            BackgroundMode = normalized;
            UpdateBackgroundModeSelection(normalized);
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(dirty);
    }

    public Task SetSubtleDropShadowAsync(bool subtleDropShadow)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _suppressWrites = true;
        try
        {
            SubtleDropShadow = subtleDropShadow;
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.SubtleDropShadow);
    }

    public Task SetReducedMotionAsync(bool reducedMotion)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _suppressWrites = true;
        try
        {
            ReducedMotion = reducedMotion;
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.ReducedMotion);
    }

    public Task SetAutoHideSilenceSecondsAsync(int seconds)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        int normalized = seconds <= 0
            ? 0
            : Math.Clamp(seconds, SettingsLimits.MinAutoHideSilenceSeconds, SettingsLimits.MaxAutoHideSilenceSeconds);

        _suppressWrites = true;
        try
        {
            AutoHideSilenceSeconds = normalized;
            UpdateAutoHideSelection(normalized);
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.AutoHideSilenceSeconds);
    }

    public Task SetPositionPresetAsync(OverlayPreset preset)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        _suppressWrites = true;
        try
        {
            PositionPreset = preset;
            UpdatePresetSelection(preset);
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.Preset);
    }

    public void SelectBackdrop(CaptionPreviewBackdrop backdrop)
    {
        if (_disposed)
        {
            return;
        }

        PreviewBackdrop = backdrop;
        foreach (PreviewBackdropOptionViewModel option in BackdropChoices)
        {
            option.IsSelected = option.Backdrop == backdrop;
        }
    }

    public Task ResetDefaultsAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        var defaults = new AppSettings();
        _suppressWrites = true;
        try
        {
            ApplySettingsSnapshot(defaults);
        }
        finally
        {
            _suppressWrites = false;
        }

        return MarkDirtyAndFlushNowAsync(DirtyFields.All);
    }

    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_disposed)
        {
            return;
        }

        lock (_syncGate)
        {
            if (e.Version <= _appliedCultureVersion)
            {
                return;
            }

            _appliedCultureVersion = e.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            lock (_syncGate)
            {
                if (e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            RefreshLocalizedLabels();
            PreviewSnapshot = RenderPreviewSnapshot(Mode);
        });
    }

    public void Dispose()
    {
        bool flushOnDispose = false;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _isSliderDragging = false;
            _debounceArmed = false;
            _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _deferredExternalSnapshot = null;

            // Never drop a pending debounced or in-flight edit when hiding the window or switching pages.
            flushOnDispose = _dirtyFields != DirtyFields.None;
        }

        if (flushOnDispose)
        {
            _ = StartOrJoinFlush();
        }

        _debounceTimer.Dispose();
        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;
        _previewPresenter.Dispose();
    }

    partial void OnFontFamilyChanged(string value)
    {
        if (_suppressWrites || _disposed || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        string trimmed = value.Trim();
        _suppressWrites = true;
        try
        {
            EnsureFontPresent(trimmed);
            FontFamily = trimmed;
            UpdateFontCoverageNote();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        _ = MarkDirtyAndFlushNowAsync(DirtyFields.FontFamily);
    }

    partial void OnFontSizeChanged(double value)
    {
        if (_suppressWrites || _disposed)
        {
            return;
        }

        double clamped = Math.Clamp(Math.Round(value, 0, MidpointRounding.AwayFromZero), SettingsLimits.MinFontSize, SettingsLimits.MaxFontSize);
        _suppressWrites = true;
        try
        {
            FontSize = clamped;
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        MarkDirtyAndDebounce(DirtyFields.FontSize);
    }

    partial void OnPlateOpacityChanged(double value)
    {
        if (_suppressWrites || _disposed)
        {
            return;
        }

        double clamped = Math.Clamp(Math.Round(value, 2, MidpointRounding.AwayFromZero), SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity);
        _suppressWrites = true;
        try
        {
            PlateOpacity = clamped;
            UpdateDerivedAppearance();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }

        MarkDirtyAndDebounce(DirtyFields.PlateOpacity);
    }

    partial void OnOutlineChanged(bool value)
    {
        if (_suppressWrites || _disposed)
        {
            return;
        }

        UpdateDerivedAppearance();
        RefreshPreview();
        _ = MarkDirtyAndFlushNowAsync(DirtyFields.Outline);
    }

    partial void OnSubtleDropShadowChanged(bool value)
    {
        if (_suppressWrites || _disposed)
        {
            return;
        }

        UpdateDerivedAppearance();
        RefreshPreview();
        _ = MarkDirtyAndFlushNowAsync(DirtyFields.SubtleDropShadow);
    }

    partial void OnReducedMotionChanged(bool value)
    {
        if (_suppressWrites || _disposed)
        {
            return;
        }

        RefreshPreview();
        _ = MarkDirtyAndFlushNowAsync(DirtyFields.ReducedMotion);
    }

    private bool IsLocalEditBusyLocked() =>
        _dirtyFields != DirtyFields.None
        || _writeLoopActive
        || _debounceArmed
        || _isSliderDragging;

    private void RecordDesiredFieldLocked(DirtyFields fields)
    {
        if (fields.HasFlag(DirtyFields.Mode))
        {
            _desiredMode = Mode;
        }

        if (fields.HasFlag(DirtyFields.FontFamily))
        {
            _desiredFontFamily = FontFamily;
        }

        if (fields.HasFlag(DirtyFields.FontSize))
        {
            _desiredFontSize = FontSize;
        }

        if (fields.HasFlag(DirtyFields.PlateOpacity))
        {
            _desiredPlateOpacity = PlateOpacity;
        }

        if (fields.HasFlag(DirtyFields.Outline))
        {
            _desiredOutline = Outline;
        }

        if (fields.HasFlag(DirtyFields.Preset))
        {
            _desiredPreset = PositionPreset;
        }

        if (fields.HasFlag(DirtyFields.MaxLines))
        {
            _desiredMaxLines = 2;
        }

        if (fields.HasFlag(DirtyFields.BackgroundMode))
        {
            _desiredBackgroundMode = BackgroundMode;
        }

        if (fields.HasFlag(DirtyFields.SubtleDropShadow))
        {
            _desiredSubtleDropShadow = SubtleDropShadow;
        }

        if (fields.HasFlag(DirtyFields.ReducedMotion))
        {
            _desiredReducedMotion = ReducedMotion;
        }

        if (fields.HasFlag(DirtyFields.AutoHideSilenceSeconds))
        {
            _desiredAutoHideSilenceSeconds = AutoHideSilenceSeconds;
        }

        if (fields.HasFlag(DirtyFields.VisualStyle))
        {
            _desiredVisualStyle = VisualStyle;
        }

        _dirtyFields |= fields;
        _localEditGeneration++;
    }

    private void MarkDirtyAndDebounce(DirtyFields field)
    {
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            RecordDesiredFieldLocked(field);
            if (_isSliderDragging)
            {
                return;
            }

            _debounceArmed = true;
            _debounceTimer.Change(DebounceWindow, Timeout.InfiniteTimeSpan);
        }
    }

    private Task MarkDirtyAndFlushNowAsync(DirtyFields fields)
    {
        lock (_syncGate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            RecordDesiredFieldLocked(fields);
        }

        return StartOrJoinFlush();
    }

    private Task StartOrJoinFlush()
    {
        TaskCompletionSource? waitTcs;
        bool startLoop = false;
        lock (_syncGate)
        {
            _debounceArmed = false;
            if (!_disposed)
            {
                _debounceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }

            if (_dirtyFields == DirtyFields.None)
            {
                return _writeLoopDone?.Task ?? Task.CompletedTask;
            }

            _flushRequestedWhileInFlight = true;
            if (!_writeLoopActive)
            {
                _writeLoopActive = true;
                _writeLoopDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                startLoop = true;
            }

            waitTcs = _writeLoopDone;
        }

        if (startLoop)
        {
            _ = DrainWritesLoopAsync(waitTcs!);
        }

        return waitTcs!.Task;
    }

    private void OnDebounceTimerElapsed()
    {
        bool shouldFlush;
        lock (_syncGate)
        {
            _debounceArmed = false;
            shouldFlush = !_disposed && !_isSliderDragging && _dirtyFields != DirtyFields.None;
        }

        if (shouldFlush)
        {
            _ = StartOrJoinFlush();
        }
    }

    private async Task DrainWritesLoopAsync(TaskCompletionSource loopDone)
    {
        SettingsSnapshot? reconcileSnapshot = null;
        long reconcileGen = 0;
        try
        {
            while (true)
            {
                WriteBatch batch;
                lock (_syncGate)
                {
                    if (_dirtyFields == DirtyFields.None)
                    {
                        _writeLoopActive = false;
                        _writeLoopDone = null;
                        _flushRequestedWhileInFlight = false;
                        (reconcileSnapshot, reconcileGen) = TakeDeferredReconcileLocked();
                        break;
                    }

                    if (!_disposed && (_isSliderDragging || (_debounceArmed && !_flushRequestedWhileInFlight)))
                    {
                        _writeLoopActive = false;
                        _writeLoopDone = null;
                        break;
                    }

                    batch = new WriteBatch(
                        _dirtyFields,
                        _desiredMode,
                        _desiredFontFamily,
                        _desiredFontSize,
                        _desiredPlateOpacity,
                        _desiredOutline,
                        _desiredPreset,
                        _desiredMaxLines,
                        _desiredBackgroundMode,
                        _desiredSubtleDropShadow,
                        _desiredReducedMotion,
                        _desiredAutoHideSilenceSeconds,
                        _desiredVisualStyle);
                    _dirtyFields = DirtyFields.None;
                    _flushRequestedWhileInFlight = false;
                }

                try
                {
                    await ApplyBatchAsync(batch).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    lock (_syncGate)
                    {
                        _writeLoopActive = false;
                        _writeLoopDone = null;
                        _dirtyFields = DirtyFields.None;
                        _flushRequestedWhileInFlight = false;
                        _deferredExternalSnapshot = null;
                    }

                    break;
                }

                lock (_syncGate)
                {
                    _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, _controller.SettingsVersion);

                    if (_disposed)
                    {
                        if (_dirtyFields == DirtyFields.None)
                        {
                            _writeLoopActive = false;
                            _writeLoopDone = null;
                            break;
                        }

                        _flushRequestedWhileInFlight = true;
                        continue;
                    }

                    if (_dirtyFields != DirtyFields.None)
                    {
                        if (_isSliderDragging || (_debounceArmed && !_flushRequestedWhileInFlight))
                        {
                            _writeLoopActive = false;
                            _writeLoopDone = null;
                            break;
                        }

                        continue;
                    }

                    _writeLoopActive = false;
                    _writeLoopDone = null;
                    (reconcileSnapshot, reconcileGen) = TakeDeferredReconcileLocked();
                    break;
                }
            }
        }
        finally
        {
            if (reconcileSnapshot is not null)
            {
                DispatchReconcile(reconcileSnapshot, reconcileGen);
            }

            loopDone.TrySetResult();
        }
    }

    private Task ApplyBatchAsync(WriteBatch batch) =>
        _controller.UpdateSettingsAsync(s =>
        {
            if (batch.Fields.HasFlag(DirtyFields.Mode))
            {
                s.Captions.Mode = batch.Mode;
            }

            if (batch.Fields.HasFlag(DirtyFields.FontFamily))
            {
                s.Captions.FontFamily = batch.FontFamily;
            }

            if (batch.Fields.HasFlag(DirtyFields.FontSize))
            {
                s.Captions.FontSize = batch.FontSize;
            }

            if (batch.Fields.HasFlag(DirtyFields.PlateOpacity))
            {
                s.Captions.PlateOpacity = batch.PlateOpacity;
            }

            if (batch.Fields.HasFlag(DirtyFields.Outline))
            {
                s.Captions.Outline = batch.Outline;
            }

            if (batch.Fields.HasFlag(DirtyFields.Preset))
            {
                s.Overlay.Preset = batch.Preset;
            }

            if (batch.Fields.HasFlag(DirtyFields.MaxLines))
            {
                s.Captions.MaxLines = batch.MaxLines;
            }

            if (batch.Fields.HasFlag(DirtyFields.BackgroundMode))
            {
                s.Captions.BackgroundMode = batch.BackgroundMode;
            }

            if (batch.Fields.HasFlag(DirtyFields.SubtleDropShadow))
            {
                s.Captions.SubtleDropShadow = batch.SubtleDropShadow;
            }

            if (batch.Fields.HasFlag(DirtyFields.ReducedMotion))
            {
                s.Captions.ReducedMotion = batch.ReducedMotion;
            }

            if (batch.Fields.HasFlag(DirtyFields.AutoHideSilenceSeconds))
            {
                s.Captions.AutoHideSilenceSeconds = batch.AutoHideSilenceSeconds;
            }

            if (batch.Fields.HasFlag(DirtyFields.VisualStyle))
            {
                s.Captions.VisualStyle = batch.VisualStyle;
            }
        });

    private (SettingsSnapshot? Snapshot, long ExpectedGen) TakeDeferredReconcileLocked()
    {
        if (_disposed || _deferredExternalSnapshot is not { } pending)
        {
            return (null, 0);
        }

        _deferredExternalSnapshot = null;
        _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, pending.Version);
        return (pending, _localEditGeneration);
    }

    private void DispatchReconcile(SettingsSnapshot pending, long expectedGen)
    {
        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed
                    || pending.Version < _appliedSettingsVersion
                    || _localEditGeneration != expectedGen
                    || IsLocalEditBusyLocked())
                {
                    return;
                }
            }

            ApplySettingsSnapshot(pending.Settings);
        });
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) =>
        ApplyCultureChanged(e);

    private void OnControllerSettingsChanged(SettingsSnapshot snapshot)
    {
        long expectedGen;
        lock (_syncGate)
        {
            if (_disposed || snapshot.Version <= _appliedSettingsVersion)
            {
                return;
            }

            if (IsLocalEditBusyLocked())
            {
                // Keep the newest external snapshot so we reconcile cleanly once local writes settle.
                if (_deferredExternalSnapshot is null || snapshot.Version > _deferredExternalSnapshot.Version)
                {
                    _deferredExternalSnapshot = snapshot;
                }

                return;
            }

            _appliedSettingsVersion = snapshot.Version;
            expectedGen = _localEditGeneration;
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed
                    || snapshot.Version < _appliedSettingsVersion
                    || _localEditGeneration != expectedGen
                    || IsLocalEditBusyLocked())
                {
                    return;
                }
            }

            ApplySettingsSnapshot(snapshot.Settings);
        });
    }

    private void ApplySettingsSnapshot(AppSettings settings)
    {
        _suppressWrites = true;
        try
        {
            Mode = settings.Captions.Mode;
            VisualStyle = CaptionVisualStyleProfile.Normalize(settings.Captions.VisualStyle);
            EnsureFontPresent(settings.Captions.FontFamily);
            FontFamily = string.IsNullOrWhiteSpace(settings.Captions.FontFamily)
                ? CaptionRenderStyle.DefaultFontFamily
                : settings.Captions.FontFamily;
            FontSize = Math.Clamp(settings.Captions.FontSize, SettingsLimits.MinFontSize, SettingsLimits.MaxFontSize);
            PlateOpacity = Math.Clamp(settings.Captions.PlateOpacity, SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity);
            Outline = settings.Captions.Outline;
            BackgroundMode = Enum.IsDefined(settings.Captions.BackgroundMode)
                ? settings.Captions.BackgroundMode
                : OverlayBackgroundMode.TranslucentDark;
            SubtleDropShadow = settings.Captions.SubtleDropShadow;
            ReducedMotion = settings.Captions.ReducedMotion;
            AutoHideSilenceSeconds = settings.Captions.AutoHideSilenceSeconds <= 0
                ? 0
                : Math.Clamp(settings.Captions.AutoHideSilenceSeconds, SettingsLimits.MinAutoHideSilenceSeconds, SettingsLimits.MaxAutoHideSilenceSeconds);
            PositionPreset = settings.Overlay.Preset;

            lock (_syncGate)
            {
                _desiredMode = Mode;
                _desiredVisualStyle = VisualStyle;
                _desiredFontFamily = FontFamily;
                _desiredFontSize = FontSize;
                _desiredPlateOpacity = PlateOpacity;
                _desiredOutline = Outline;
                _desiredPreset = PositionPreset;
                _desiredMaxLines = Math.Clamp(settings.Captions.MaxLines, SettingsLimits.MinMaxLines, SettingsLimits.MaxMaxLines);
                _desiredBackgroundMode = BackgroundMode;
                _desiredSubtleDropShadow = SubtleDropShadow;
                _desiredReducedMotion = ReducedMotion;
                _desiredAutoHideSilenceSeconds = AutoHideSilenceSeconds;
            }

            UpdateModeSelection(Mode);
            UpdateVisualStyleSelection(VisualStyle);
            UpdateBackgroundModeSelection(BackgroundMode);
            UpdateAutoHideSelection(AutoHideSilenceSeconds);
            UpdatePresetSelection(PositionPreset);
            UpdateDerivedAppearance();
            UpdateFontCoverageNote();
            RefreshPreview();
        }
        finally
        {
            _suppressWrites = false;
        }
    }

    private void UpdateDerivedAppearance()
    {
        OverlayBackgroundMode effectiveMode = CaptionVisualStyleProfile.EffectiveBackgroundMode(VisualStyle, BackgroundMode);
        bool isNone = effectiveMode == OverlayBackgroundMode.None;
        bool isTranslucentDark = effectiveMode == OverlayBackgroundMode.TranslucentDark;
        bool isFrosted = effectiveMode == OverlayBackgroundMode.FrostedGlass;
        bool lowOpacityForced = VisualStyle == CaptionVisualStyle.Custom
            && isTranslucentDark
            && PlateOpacity < SettingsLimits.ForcedOutlineBelowPlateOpacity;
        bool forced = CaptionVisualStyleProfile.IsOutlineForced(VisualStyle, PlateOpacity, BackgroundMode);

        IsPlateOpacityAdjustable = VisualStyle == CaptionVisualStyle.Custom && isTranslucentDark;
        IsBackgroundNoneNoticeVisible = isNone;
        IsFrostedHintVisible = isFrosted;
        IsForcedOutlineNoticeVisible = lowOpacityForced;
        EffectiveOutline = CaptionVisualStyleProfile.IsOutlineDrawn(VisualStyle, Outline, PlateOpacity, BackgroundMode);
        EffectiveDropShadow = CaptionVisualStyleProfile.IsDropShadowDrawn(VisualStyle, SubtleDropShadow, BackgroundMode);
        FontSizeDisplay = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(FontSize):0} px");
        PlateOpacityDisplay = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(PlateOpacity * 100.0):0} %");
        OutlineDescription = forced
            ? _localizer[ShellArea, "Captions_OutlineForcedHint"]
            : _localizer[ShellArea, "Captions_OutlineHint"];
    }

    private void RefreshPreview()
    {
        var current = new CaptionSettingsModel
        {
            Mode = Mode,
            VisualStyle = VisualStyle,
            FontFamily = FontFamily,
            FontSize = FontSize,
            PlateOpacity = PlateOpacity,
            Outline = Outline,
            MaxLines = 2,
            BackgroundMode = BackgroundMode,
            SubtleDropShadow = SubtleDropShadow,
            ReducedMotion = ReducedMotion,
            AutoHideSilenceSeconds = AutoHideSilenceSeconds,
        };

        PreviewStyle = CaptionRenderStyle.FromSettings(current);
        PreviewSnapshot = _previewPresenter.SetMode(Mode);
    }

    private CaptionPresentationSnapshot RenderPreviewSnapshot(CaptionMode mode) =>
        _previewPresenter.RenderSample(
            mode,
            _localizer[ShellArea, "Captions_PreviewSampleSource"],
            _localizer[ShellArea, "Captions_PreviewSampleSourceTail"],
            _localizer[ShellArea, "Captions_PreviewSampleTranslation"],
            _localizer[ShellArea, "Captions_PreviewSampleTranslationTail"]);

    private void UpdateModeSelection(CaptionMode active)
    {
        foreach (ModeChoiceViewModel choice in ModeChoices)
        {
            choice.IsSelected = choice.Mode == active;
        }
    }

    private void UpdateVisualStyleSelection(CaptionVisualStyle active)
    {
        foreach (VisualStyleOptionViewModel choice in VisualStyleChoices)
        {
            choice.IsSelected = choice.Style == active;
        }
    }

    private void UpdateBackgroundModeSelection(OverlayBackgroundMode active)
    {
        foreach (BackgroundModeOptionViewModel choice in BackgroundModeChoices)
        {
            choice.IsSelected = choice.Mode == active;
        }
    }

    private void UpdateAutoHideSelection(int activeSeconds)
    {
        foreach (AutoHideSilenceOptionViewModel option in AutoHideSilenceChoices)
        {
            option.IsSelected = option.Seconds == activeSeconds;
        }
    }

    private void UpdatePresetSelection(OverlayPreset active)
    {
        IsCustomPresetActive = active == OverlayPreset.Custom;
        foreach (PositionPresetOptionViewModel option in PositionPresets)
        {
            option.IsSelected = option.Preset == active;
        }
    }

    private void EnsureFontPresent(string? familyName)
    {
        if (string.IsNullOrWhiteSpace(familyName))
        {
            return;
        }

        string trimmed = familyName.Trim();
        foreach (CaptionFontEntry entry in AvailableFonts)
        {
            if (string.Equals(entry.FamilyName, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        AvailableFonts.Add(new CaptionFontEntry(trimmed, IsBundledDefault: false, HasVerifiedVietnameseCoverage: false));
    }

    private void UpdateFontCoverageNote()
    {
        bool covered = _fontCatalog.HasVerifiedVietnameseCoverage(FontFamily);
        SelectedFontCoverageNote = covered
            ? _localizer[ShellArea, "Captions_FontCoverageFull"]
            : _localizer[ShellArea, "Captions_FontCoverageFallback"];
    }

    private void RefreshLocalizedLabels()
    {
        PageHeading = _localizer[ShellArea, "Captions_Heading"];
        PreviewHeading = _localizer[ShellArea, "Captions_PreviewHeading"];
        BackdropLabel = _localizer[ShellArea, "Captions_BackdropLabel"];
        AppearanceSectionHeading = _localizer[ShellArea, "Captions_AppearanceSection"];
        ModeLabel = _localizer[ShellArea, "Captions_ModeLabel"];
        FontFamilyLabel = _localizer[ShellArea, "Captions_FontFamilyLabel"];
        FontSizeLabel = _localizer[ShellArea, "Captions_FontSizeLabel"];
        PlateOpacityLabel = _localizer[ShellArea, "Captions_PlateOpacityLabel"];
        ForcedOutlineNoticeText = _localizer[ShellArea, "Captions_ForcedOutlineNotice"];
        OutlineLabel = _localizer[ShellArea, "Captions_OutlineLabel"];
        PositionSectionHeading = _localizer[ShellArea, "Captions_PositionSection"];
        PositionHint = _localizer[ShellArea, "Captions_PositionHint"];
        CustomPresetNotice = _localizer[ShellArea, "Captions_PresetCustomNotice"];
        ResetDefaultsLabel = _localizer[ShellArea, "Captions_ActionResetDefaults"];
        VisualStyleLabel = _localizer[OverlayArea, OverlayCopy.VisualStyleLabel];
        VisualStyleHint = _localizer[OverlayArea, OverlayCopy.VisualStyleHint];
        BackgroundModeLabel = _localizer[ShellArea, "Captions_BackgroundModeLabel"];
        BackgroundModeNoneNoticeText = _localizer[ShellArea, "Captions_BackgroundModeNoneNotice"];
        BackgroundModeFrostedHintText = _localizer[ShellArea, "Captions_BackgroundModeFrostedHint"];
        SubtleDropShadowLabel = _localizer[ShellArea, "Captions_SubtleDropShadowLabel"];
        SubtleDropShadowHint = _localizer[ShellArea, "Captions_SubtleDropShadowHint"];
        ReducedMotionLabel = _localizer[ShellArea, "Captions_ReducedMotionLabel"];
        ReducedMotionHint = _localizer[ShellArea, "Captions_ReducedMotionHint"];
        AutoHideSilenceLabel = _localizer[ShellArea, "Captions_AutoHideSilenceLabel"];
        AutoHideSilenceHint = _localizer[ShellArea, "Captions_AutoHideSilenceHint"];

        ModeChoices[0].Label = _localizer[ShellArea, "Mode_Dual"];
        ModeChoices[1].Label = _localizer[ShellArea, "Mode_Source"];
        ModeChoices[2].Label = _localizer[ShellArea, "Mode_Translation"];

        BackdropChoices[0].Label = _localizer[ShellArea, "Captions_BackdropDark"];
        BackdropChoices[1].Label = _localizer[ShellArea, "Captions_BackdropLight"];
        BackdropChoices[2].Label = _localizer[ShellArea, "Captions_BackdropBusy"];

        VisualStyleChoices[0].Label = _localizer[OverlayArea, OverlayCopy.VisualStyleMinimal];
        VisualStyleChoices[1].Label = _localizer[OverlayArea, OverlayCopy.VisualStyleFrostedGlassPro];
        VisualStyleChoices[2].Label = _localizer[OverlayArea, OverlayCopy.VisualStyleCinematic];
        VisualStyleChoices[3].Label = _localizer[OverlayArea, OverlayCopy.VisualStyleCustom];

        BackgroundModeChoices[0].Label = _localizer[ShellArea, "Captions_BackgroundMode_None"];
        BackgroundModeChoices[1].Label = _localizer[ShellArea, "Captions_BackgroundMode_FrostedGlass"];
        BackgroundModeChoices[2].Label = _localizer[ShellArea, "Captions_BackgroundMode_TranslucentDark"];

        foreach (AutoHideSilenceOptionViewModel option in AutoHideSilenceChoices)
        {
            option.Label = ResolveAutoHideLabel(option.Seconds);
        }

        foreach (PositionPresetOptionViewModel option in PositionPresets)
        {
            option.Label = ResolvePresetLabel(option.Preset);
        }

        UpdateDerivedAppearance();
        UpdateFontCoverageNote();
    }

    private string ResolveAutoHideLabel(int seconds) => seconds <= 0
        ? _localizer[ShellArea, "Captions_AutoHideOff"]
        : string.Format(CultureInfo.CurrentCulture, _localizer[ShellArea, "Captions_AutoHideSecondsFormat"], seconds);

    private string ResolvePresetLabel(OverlayPreset preset) => preset switch
    {
        OverlayPreset.TopLeft => _localizer[ShellArea, "Preset_TopLeft"],
        OverlayPreset.TopCenter => _localizer[ShellArea, "Preset_TopCenter"],
        OverlayPreset.TopRight => _localizer[ShellArea, "Preset_TopRight"],
        OverlayPreset.Center => _localizer[ShellArea, "Preset_Center"],
        OverlayPreset.BottomLeft => _localizer[ShellArea, "Preset_BottomLeft"],
        OverlayPreset.BottomCenter => _localizer[ShellArea, "Preset_BottomCenter"],
        OverlayPreset.BottomRight => _localizer[ShellArea, "Preset_BottomRight"],
        _ => _localizer[ShellArea, "Preset_BottomCenter"],
    };
}
