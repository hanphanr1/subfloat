using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Overview;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using CaptionSettingsModel = SubFloat.Core.Settings.CaptionSettings;

namespace SubFloat.App.Features.CaptionSettings;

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

/// <summary>
/// View model for the Captions settings page: mode, font family, font size, plate opacity (with live
/// forced-outline warning below 0.70), outline toggle, non-drag position presets, and a live preview
/// driven by <see cref="CaptionPresenter"/> and <see cref="CaptionRenderStyle"/>.
/// Uses a single-flight coalesced writer (one-shot <see cref="TimeProvider"/> timer, disarmed when idle)
/// and monotonic snapshot version guards so rapid slider drags never jitter or hammer the settings file.
/// </summary>
public sealed partial class CaptionSettingsViewModel : ObservableObject, IDisposable
{
    public static readonly TimeSpan CoalesceWindow = TimeSpan.FromMilliseconds(25);

    private const string ShellArea = ShellViewModel.ResourceArea;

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

    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IFontCatalogProvider _fontCatalog;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly CaptionPreviewPresenter _previewPresenter;
    private readonly ITimer _coalesceTimer;
    private readonly Lock _syncGate = new();

    private long _appliedCultureVersion;
    private long _appliedSettingsVersion;
    private long _localEditGeneration;
    private long _lastWriteCompletedTimestamp;
    private bool _hasLastWriteTimestamp;
    private bool _hasPendingWrite;
    private bool _writeInFlight;
    private bool _coalescePending;
    private bool _isSliderDragging;
    private bool _suppressWrites;
    private bool _disposed;

    private CaptionMode _desiredMode = CaptionMode.Dual;
    private string _desiredFontFamily = CaptionRenderStyle.DefaultFontFamily;
    private double _desiredFontSize = 28.0;
    private double _desiredPlateOpacity = 0.72;
    private bool _desiredOutline = true;
    private OverlayPreset _desiredPreset = OverlayPreset.BottomCenter;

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
        _timeProvider = timeProvider ?? TimeProvider.System;

        _previewPresenter = new CaptionPreviewPresenter(CaptionMode.Dual);
        _coalesceTimer = _timeProvider.CreateTimer(
            static state => ((CaptionSettingsViewModel)state!).OnCoalesceTimerElapsed(),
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

        SelectModeCommand = new AsyncRelayCommand<CaptionMode>(SetModeAsync);
        SelectPresetCommand = new AsyncRelayCommand<OverlayPreset>(SetPositionPresetAsync);
        SelectBackdropCommand = new RelayCommand<CaptionPreviewBackdrop>(SelectBackdrop);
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

    public IAsyncRelayCommand<CaptionMode> SelectModeCommand { get; }

    public IAsyncRelayCommand<OverlayPreset> SelectPresetCommand { get; }

    public IRelayCommand<CaptionPreviewBackdrop> SelectBackdropCommand { get; }

    public IAsyncRelayCommand ResetDefaultsCommand { get; }

    public double MinFontSize => SettingsLimits.MinFontSize;

    public double MaxFontSize => SettingsLimits.MaxFontSize;

    [ObservableProperty]
    private CaptionMode _mode = CaptionMode.Dual;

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

        AppSettings latest = await _controller.GetSettingsAsync().ConfigureAwait(false);
        long latestVersion = _controller.SettingsVersion;

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed
                    || _localEditGeneration != expectedGen
                    || _hasPendingWrite
                    || _writeInFlight
                    || _isSliderDragging
                    || _coalescePending)
                {
                    return;
                }

                _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, latestVersion);
            }

            ApplySettingsSnapshot(latest);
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
            _coalescePending = false;
            _coalesceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Commits the final dragged slider value in a single write when the thumb is released.</summary>
    public void EndSliderDrag()
    {
        bool startWrite;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            _isSliderDragging = false;
            startWrite = _hasPendingWrite && !_writeInFlight;
            if (startWrite)
            {
                _coalescePending = false;
                _coalesceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                _writeInFlight = true;
            }
        }

        if (startWrite)
        {
            _ = PersistSingleFlightSafeAsync();
        }
    }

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

        return FlushDesiredStateNowAsync();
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

        return FlushDesiredStateNowAsync();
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

        return FlushDesiredStateNowAsync();
    }

    public Task SetPlateOpacityAsync(double plateOpacity)
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        double clamped = Math.Clamp(Math.Round(plateOpacity, 2, MidpointRounding.AwayFromZero), SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity);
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

        return FlushDesiredStateNowAsync();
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

        return FlushDesiredStateNowAsync();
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

        return FlushDesiredStateNowAsync();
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

        return FlushDesiredStateNowAsync();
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
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _coalescePending = false;
            _hasPendingWrite = false;
        }

        _coalesceTimer.Dispose();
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

        ScheduleCoalescedWrite();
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

        ScheduleCoalescedWrite();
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

        ScheduleCoalescedWrite();
    }

    partial void OnOutlineChanged(bool value)
    {
        if (_suppressWrites || _disposed)
        {
            return;
        }

        UpdateDerivedAppearance();
        RefreshPreview();
        ScheduleCoalescedWrite();
    }

    private void CaptureDesiredLocked()
    {
        _desiredMode = Mode;
        _desiredFontFamily = FontFamily;
        _desiredFontSize = FontSize;
        _desiredPlateOpacity = PlateOpacity;
        _desiredOutline = Outline;
        _desiredPreset = PositionPreset;
        _localEditGeneration++;
        _hasPendingWrite = true;
    }

    private void ScheduleCoalescedWrite()
    {
        bool startImmediately = false;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            CaptureDesiredLocked();

            if (_isSliderDragging || _writeInFlight)
            {
                return;
            }

            bool withinCooldown = _hasLastWriteTimestamp
                && _timeProvider.GetElapsedTime(_lastWriteCompletedTimestamp) < CoalesceWindow;

            if (_coalescePending || withinCooldown)
            {
                _coalescePending = true;
                _coalesceTimer.Change(CoalesceWindow, Timeout.InfiniteTimeSpan);
                return;
            }

            _writeInFlight = true;
            startImmediately = true;
        }

        if (startImmediately)
        {
            _ = PersistSingleFlightSafeAsync();
        }
    }

    private async Task FlushDesiredStateNowAsync()
    {
        (CaptionMode mode, string fontFamily, double fontSize, double plateOpacity, bool outline, OverlayPreset preset) payload;
        lock (_syncGate)
        {
            if (_disposed)
            {
                return;
            }

            CaptureDesiredLocked();
            _coalescePending = false;
            _coalesceTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _hasPendingWrite = false;
            _writeInFlight = true;
            payload = (_desiredMode, _desiredFontFamily, _desiredFontSize, _desiredPlateOpacity, _desiredOutline, _desiredPreset);
        }

        try
        {
            await ApplyDesiredPayloadAsync(payload).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
        finally
        {
            CompleteWriteAndCheckPending();
        }
    }

    private void OnCoalesceTimerElapsed()
    {
        bool shouldStart = false;
        lock (_syncGate)
        {
            _coalescePending = false;
            if (_disposed || _isSliderDragging || _writeInFlight || !_hasPendingWrite)
            {
                return;
            }

            _writeInFlight = true;
            shouldStart = true;
        }

        if (shouldStart)
        {
            _ = PersistSingleFlightSafeAsync();
        }
    }

    private async Task PersistSingleFlightSafeAsync()
    {
        try
        {
            (CaptionMode mode, string fontFamily, double fontSize, double plateOpacity, bool outline, OverlayPreset preset) payload;
            lock (_syncGate)
            {
                if (_disposed)
                {
                    _writeInFlight = false;
                    return;
                }

                _hasPendingWrite = false;
                payload = (_desiredMode, _desiredFontFamily, _desiredFontSize, _desiredPlateOpacity, _desiredOutline, _desiredPreset);
            }

            await ApplyDesiredPayloadAsync(payload).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
        finally
        {
            CompleteWriteAndCheckPending();
        }
    }

    private Task ApplyDesiredPayloadAsync(
        (CaptionMode Mode, string FontFamily, double FontSize, double PlateOpacity, bool Outline, OverlayPreset Preset) payload) =>
        _controller.UpdateSettingsAsync(s =>
        {
            s.Captions.Mode = payload.Mode;
            s.Captions.FontFamily = payload.FontFamily;
            s.Captions.FontSize = payload.FontSize;
            s.Captions.PlateOpacity = payload.PlateOpacity;
            s.Captions.Outline = payload.Outline;
            s.Overlay.Preset = payload.Preset;
        });

    private void CompleteWriteAndCheckPending()
    {
        lock (_syncGate)
        {
            _writeInFlight = false;
            _lastWriteCompletedTimestamp = _timeProvider.GetTimestamp();
            _hasLastWriteTimestamp = true;
            _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, _controller.SettingsVersion);

            if (!_disposed && _hasPendingWrite && !_isSliderDragging)
            {
                _coalescePending = true;
                _coalesceTimer.Change(CoalesceWindow, Timeout.InfiniteTimeSpan);
            }
        }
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

            _appliedSettingsVersion = snapshot.Version;
            if (_hasPendingWrite || _writeInFlight || _isSliderDragging || _coalescePending)
            {
                return;
            }

            expectedGen = _localEditGeneration;
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed
                    || snapshot.Version < _appliedSettingsVersion
                    || _localEditGeneration != expectedGen
                    || _hasPendingWrite
                    || _writeInFlight
                    || _isSliderDragging
                    || _coalescePending)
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
            EnsureFontPresent(settings.Captions.FontFamily);
            FontFamily = string.IsNullOrWhiteSpace(settings.Captions.FontFamily)
                ? CaptionRenderStyle.DefaultFontFamily
                : settings.Captions.FontFamily;
            FontSize = Math.Clamp(settings.Captions.FontSize, SettingsLimits.MinFontSize, SettingsLimits.MaxFontSize);
            PlateOpacity = Math.Clamp(settings.Captions.PlateOpacity, SettingsLimits.MinPlateOpacity, SettingsLimits.MaxPlateOpacity);
            Outline = settings.Captions.Outline;
            PositionPreset = settings.Overlay.Preset;

            lock (_syncGate)
            {
                _desiredMode = Mode;
                _desiredFontFamily = FontFamily;
                _desiredFontSize = FontSize;
                _desiredPlateOpacity = PlateOpacity;
                _desiredOutline = Outline;
                _desiredPreset = PositionPreset;
            }

            UpdateModeSelection(Mode);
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
        bool forced = PlateOpacity < SettingsLimits.ForcedOutlineBelowPlateOpacity;
        IsForcedOutlineNoticeVisible = forced;
        EffectiveOutline = Outline || forced;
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
            FontFamily = FontFamily,
            FontSize = FontSize,
            PlateOpacity = PlateOpacity,
            Outline = Outline,
            MaxLines = 2,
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

        ModeChoices[0].Label = _localizer[ShellArea, "Mode_Dual"];
        ModeChoices[1].Label = _localizer[ShellArea, "Mode_Source"];
        ModeChoices[2].Label = _localizer[ShellArea, "Mode_Translation"];

        BackdropChoices[0].Label = _localizer[ShellArea, "Captions_BackdropDark"];
        BackdropChoices[1].Label = _localizer[ShellArea, "Captions_BackdropLight"];
        BackdropChoices[2].Label = _localizer[ShellArea, "Captions_BackdropBusy"];

        foreach (PositionPresetOptionViewModel option in PositionPresets)
        {
            option.Label = ResolvePresetLabel(option.Preset);
        }

        UpdateDerivedAppearance();
        UpdateFontCoverageNote();
    }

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
