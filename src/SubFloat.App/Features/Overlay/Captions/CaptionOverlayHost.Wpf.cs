using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// Puts captions in the overlay: follows the controller's state (show/hide, lock, loading and error pills), the running
/// session's presenter (caption snapshots), the UI language and reduced motion, and feeds cells per line back to the
/// controller whenever the overlay width or the caption font changes.
/// </summary>
/// <remarks>
/// <para>
/// Starts on the UI thread (hosted services do) and does all UI work there. Events from other threads only record the
/// latest value under a lock and queue one dispatcher flush; presenter snapshots go through a bounded queue
/// (<see cref="MaxQueuedSnapshots"/>, oldest dropped) so line motions are not lost to coalescing. No timers: an idle
/// overlay costs nothing, and the window and view are created only the first time the overlay is shown.
/// </para>
/// <para>Caption appearance changes made elsewhere (settings page) arrive through <see cref="ApplyCaptionSettings"/>.</para>
/// </remarks>
public sealed class CaptionOverlayHost : IHostedService, IDisposable
{
    public const int MaxQueuedSnapshots = 16;

    /// <summary>At most one overlay update error is logged per this interval, so a failing frame cannot flood the log.</summary>
    public static readonly TimeSpan ErrorLogInterval = TimeSpan.FromSeconds(30);

    private readonly AppController _controller;
    private readonly LocalizedAppState _appText;
    private readonly Localizer _localizer;
    private readonly OverlayWindowService _windows;
    private readonly ReducedMotionService? _reducedMotion;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly IShellController? _shellController;
    private readonly ITrayNavigationService? _navigation;
    private readonly CaptionOverlayViewModel _viewModel;
    private readonly OfflineHintSchedule _offlineHint;
    private readonly OverlaySilenceAutoHide _silenceAutoHide;

    private readonly Lock _gate = new();
    private readonly Queue<QueuedSnapshot> _snapshots = new(MaxQueuedSnapshots);
    private readonly QueuedSnapshot[] _drained = new QueuedSnapshot[MaxQueuedSnapshots];
    private readonly EventHandler<CaptionPresentationSnapshot> _onSnapshot;
    private readonly Action _flush;
    private readonly Action _detachUi;

    // Shared with event threads, guarded by _gate.
    private Dispatcher? _dispatcher;
    private CaptionPresenter? _presenter;
    private bool _presenterChanged;
    private AppState? _pendingState;
    private CultureChangedEventArgs? _pendingCulture;
    private bool _pendingAppText;
    private bool _pendingReducedMotion;
    private bool _pendingOfflineHint;
    private bool _pendingSilenceAutoHide;
    private AppSettings? _pendingSettings;
    private CaptionSettings? _pendingCaptionSettings;
    private OverlayPreset? _pendingOverlayPreset;
    private long _lastSettingsSnapshotVersion;
    private bool _flushQueued;
    private bool _started;
    private bool _stopped;

    // UI thread only.
    private CaptionOverlayView? _view;
    private OverlayWindow? _window;
    private CaptionPresenter? _uiPresenter;
    private AppState? _state;
    private OverlaySettings? _overlaySettings;
    private int _lastCells;
    private CaptionPresenter? _lastMeasurerPresenter;
    private string? _lastMeasurerFontFamily;
    private double _lastMeasurerFontSize;
    private bool _lastMeasurerBoldWeight;
    private double _lastMeasurerMaxWidth;
    private CaptionTextWidthMeasurer? _cachedMeasurer;
    private bool? _loggedShown;
    private bool? _loggedLocked;
    private OverlayPlacementResult? _loggedPlacement;
    private long _lastErrorLog;
    private bool _errorLogged;
    private int _suppressedErrors;

    public CaptionOverlayHost(
        AppController controller,
        LocalizedAppState appText,
        Localizer localizer,
        OverlayWindowService windows,
        ReducedMotionService? reducedMotion = null,
        ILogger<CaptionOverlayHost>? logger = null,
        TimeProvider? time = null,
        IShellController? shellController = null,
        ITrayNavigationService? navigation = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _appText = appText ?? throw new ArgumentNullException(nameof(appText));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _reducedMotion = reducedMotion;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _time = time ?? TimeProvider.System;
        _shellController = shellController;
        _navigation = navigation;
        _viewModel = new CaptionOverlayViewModel(localizer);
        _offlineHint = new OfflineHintSchedule(_time, OnOfflineHintExpired);
        _silenceAutoHide = new OverlaySilenceAutoHide(_time, OnSilenceAutoHideStageChanged);
        _onSnapshot = OnSnapshot;
        _flush = Flush;
        _detachUi = DetachUi;
    }

    public CaptionOverlayViewModel ViewModel => _viewModel;

    /// <summary>The caption view, once the overlay was first shown.</summary>
    public CaptionOverlayView? View => _view;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Dispatcher? dispatcher = ResolveDispatcher(Thread.CurrentThread, Application.Current?.Dispatcher);
        lock (_gate)
        {
            if (_started || _stopped || dispatcher is null)
            {
                return Task.CompletedTask;
            }

            _started = true;
            _dispatcher = dispatcher;
        }

        _controller.StateChanged += OnStateChanged;
        _controller.PresenterChanged += OnPresenterChanged;
        _appText.Changed += OnAppTextChanged;
        _localizer.CultureChanged += OnCultureChanged;
        if (_reducedMotion is not null)
        {
            _reducedMotion.Changed += OnReducedMotionChanged;
        }

        if (_shellController is not null)
        {
            _shellController.SettingsChanged += OnShellSettingsChanged;
        }

        OnPresenterChanged(_controller.Presenter);
        OnStateChanged(_controller.State);
        _ = LoadSettingsAsync();
        return Task.CompletedTask;
    }

    /// <summary>
    /// The UI dispatcher to draw on: the calling thread's (the app's UI thread, or a test's STA thread), else the
    /// application's when an earlier service resumed this start on a pool thread. A headless host (no WPF application,
    /// <c>--self-test</c>) gets none and the overlay stays inert.
    /// </summary>
    internal static Dispatcher? ResolveDispatcher(Thread thread, Dispatcher? application)
    {
        ArgumentNullException.ThrowIfNull(thread);
        if (Dispatcher.FromThread(thread) is { } own)
        {
            return own.HasShutdownStarted ? null : own;
        }

        if (ReferenceEquals(thread, Thread.CurrentThread) && thread.GetApartmentState() == ApartmentState.STA)
        {
            return Dispatcher.CurrentDispatcher;
        }

        return application is { HasShutdownStarted: false } ? application : null;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Stop();
        return Task.CompletedTask;
    }

    public void Dispose() => Stop();

    /// <summary>Applies caption appearance (font, size, plate, outline) from any thread.</summary>
    public void ApplyCaptionSettings(CaptionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        CaptionSettings copy = new()
        {
            Mode = settings.Mode,
            VisualStyle = settings.VisualStyle,
            FontFamily = settings.FontFamily,
            FontSize = settings.FontSize,
            BackgroundMode = settings.BackgroundMode,
            PlateOpacity = settings.PlateOpacity,
            Outline = settings.Outline,
            SubtleDropShadow = settings.SubtleDropShadow,
            ReducedMotion = settings.ReducedMotion,
            AutoHideSilenceSeconds = settings.AutoHideSilenceSeconds,
            MaxLines = settings.MaxLines,
        };
        lock (_gate)
        {
            _pendingCaptionSettings = copy;
        }

        Schedule();
    }

    private void Stop()
    {
        CaptionPresenter? presenter;
        Dispatcher? dispatcher;
        lock (_gate)
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            dispatcher = _dispatcher;
            presenter = _presenter;
            _presenter = null;
            _snapshots.Clear();
        }

        _offlineHint.Dispose();
        _silenceAutoHide.Dispose();
        _controller.StateChanged -= OnStateChanged;
        _controller.PresenterChanged -= OnPresenterChanged;
        _appText.Changed -= OnAppTextChanged;
        _localizer.CultureChanged -= OnCultureChanged;
        if (_reducedMotion is not null)
        {
            _reducedMotion.Changed -= OnReducedMotionChanged;
        }

        if (_shellController is not null)
        {
            _shellController.SettingsChanged -= OnShellSettingsChanged;
        }

        if (presenter is not null)
        {
            presenter.SnapshotChanged -= _onSnapshot;
        }

        // Window and view belong to the UI thread; stopping runs on the pool. Never block on the dispatcher.
        if (dispatcher is null)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            DetachUi();
        }
        else if (!dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(DispatcherPriority.Send, _detachUi);
        }
    }

    /// <summary>Lets go of the window and view: no lock click or drag reaches a stopped host.</summary>
    private void DetachUi()
    {
        if (_window is not null)
        {
            _window.LockChanged -= OnWindowLockChanged;
            _window.PlacementChanged -= OnWindowPlacementChanged;
            _window.BackgroundModeCycleRequested -= OnWindowBackgroundModeCycleRequested;
            _window.PauseResumeRequested -= OnWindowPauseResumeRequested;
            _window.OpenSettingsRequested -= OnWindowOpenSettingsRequested;
            if (ReferenceEquals(_window.CaptionContent, _view))
            {
                _window.CaptionContent = null;
            }

            _window = null;
        }

        if (_view is not null)
        {
            _view.CellInputsChanged -= OnCellInputsChanged;
        }
    }

    private async Task LoadSettingsAsync()
    {
        AppSettings settings;
        try
        {
            settings = await _controller.GetSettingsAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Overlay settings could not be read; using defaults.");
            settings = new AppSettings();
        }

        lock (_gate)
        {
            _pendingSettings = settings;
        }

        Schedule();
    }

    private void OnStateChanged(AppState state)
    {
        lock (_gate)
        {
            if (_pendingState is { } pending && pending.Version >= state.Version)
            {
                return;
            }

            _pendingState = state;
        }

        Schedule();
    }

    internal void OnPresenterChanged(CaptionPresenter? presenter)
    {
        CaptionPresenter? previous;
        lock (_gate)
        {
            if (_stopped || ReferenceEquals(presenter, _presenter))
            {
                return;
            }

            previous = _presenter;
            _presenter = presenter;
            _presenterChanged = true;
            _snapshots.Clear();
        }

        if (previous is not null)
        {
            previous.SnapshotChanged -= _onSnapshot;
        }

        if (presenter is not null)
        {
            presenter.SnapshotChanged += _onSnapshot;
        }

        Schedule();
    }

    private void OnSnapshot(object? sender, CaptionPresentationSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_stopped || sender is not CaptionPresenter presenter || !ReferenceEquals(presenter, _presenter))
            {
                return;
            }

            if (_snapshots.Count == MaxQueuedSnapshots)
            {
                _snapshots.Dequeue();
            }

            _snapshots.Enqueue(new QueuedSnapshot(presenter, snapshot));
        }

        Schedule();
    }

    private void OnAppTextChanged(StateText text)
    {
        lock (_gate)
        {
            _pendingAppText = true;
        }

        Schedule();
    }

    private void OnCultureChanged(object? sender, CultureChangedEventArgs change)
    {
        lock (_gate)
        {
            if (_pendingCulture is { } pending && pending.Version >= change.Version)
            {
                return;
            }

            _pendingCulture = change;
        }

        Schedule();
    }

    private void OnOfflineHintExpired()
    {
        lock (_gate)
        {
            _pendingOfflineHint = true;
        }

        Schedule();
    }

    private void OnSilenceAutoHideStageChanged()
    {
        lock (_gate)
        {
            _pendingSilenceAutoHide = true;
        }

        Schedule();
    }

    private void OnShellSettingsChanged(SettingsSnapshot snapshot)
    {
        lock (_gate)
        {
            if (_stopped || snapshot.Version <= _lastSettingsSnapshotVersion)
            {
                return;
            }

            _lastSettingsSnapshotVersion = snapshot.Version;
            _pendingOverlayPreset = snapshot.Settings.Overlay.Preset;
        }

        ApplyCaptionSettings(snapshot.Settings.Captions);
    }

    private void OnReducedMotionChanged(object? sender, bool reduced)
    {
        lock (_gate)
        {
            _pendingReducedMotion = true;
        }

        Schedule();
    }

    private void Schedule()
    {
        Dispatcher? dispatcher;
        lock (_gate)
        {
            if (_flushQueued || _stopped || _dispatcher is null)
            {
                return;
            }

            _flushQueued = true;
            dispatcher = _dispatcher;
        }

        if (!dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.BeginInvoke(DispatcherPriority.Normal, _flush);
        }
    }

    /// <summary>
    /// Applies everything pending on the UI thread. A failure is logged (rate-limited, type and site only: an exception
    /// message could quote caption text) and the next update retries, so one bad frame never stops captions.
    /// </summary>
    private void Flush()
    {
        try
        {
            FlushCore();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRenderError(ex);
        }
    }

    private void LogRenderError(Exception ex)
    {
        long now = _time.GetTimestamp();
        if (_errorLogged && _time.GetElapsedTime(_lastErrorLog, now) < ErrorLogInterval)
        {
            _suppressedErrors++;
            return;
        }

        _logger.LogError(
            "Overlay update failed ({Error} in {Site}); captions continue with the next update. {Suppressed} similar errors not logged.",
            ex.GetType().Name,
            ex.TargetSite?.Name ?? "unknown",
            _suppressedErrors);
        _errorLogged = true;
        _lastErrorLog = now;
        _suppressedErrors = 0;
    }

    private void FlushCore()
    {
        AppSettings? settings;
        CaptionSettings? captionSettings;
        OverlayPreset? overlayPreset;
        CultureChangedEventArgs? culture;
        AppState? state;
        CaptionPresenter? presenter;
        bool presenterChanged;
        bool appText;
        bool reducedMotion;
        bool offlineHint;
        bool silenceAutoHide;
        int count;
        lock (_gate)
        {
            _flushQueued = false;
            if (_stopped)
            {
                return;
            }

            settings = _pendingSettings;
            captionSettings = _pendingCaptionSettings;
            overlayPreset = _pendingOverlayPreset;
            culture = _pendingCulture;
            state = _pendingState;
            presenter = _presenter;
            presenterChanged = _presenterChanged;
            appText = _pendingAppText;
            reducedMotion = _pendingReducedMotion;
            offlineHint = _pendingOfflineHint;
            silenceAutoHide = _pendingSilenceAutoHide;
            _pendingOfflineHint = false;
            _pendingSilenceAutoHide = false;
            _pendingSettings = null;
            _pendingCaptionSettings = null;
            _pendingOverlayPreset = null;
            _pendingCulture = null;
            _pendingState = null;
            _presenterChanged = false;
            _pendingAppText = false;
            _pendingReducedMotion = false;
            count = _snapshots.Count;
            for (int i = 0; i < count; i++)
            {
                _drained[i] = _snapshots.Dequeue();
            }
        }

        if (reducedMotion)
        {
            _view?.OnReducedMotionChanged();
            ApplyWindowChromeOptions();
        }

        if (settings is not null)
        {
            _overlaySettings ??= settings.Overlay;
            Render(_viewModel.ApplyStartupSettings(settings.Captions));
            _ = _silenceAutoHide.Configure(_viewModel.AutoHideSilenceSeconds);
            ApplyWindowChromeOptions();
        }

        if (captionSettings is not null)
        {
            Render(_viewModel.ApplySettings(captionSettings));
            if (_silenceAutoHide.Configure(_viewModel.AutoHideSilenceSeconds))
            {
                Render(_viewModel.ApplySilenceAutoHide(_silenceAutoHide.Stage));
            }

            ApplyWindowChromeOptions();
        }

        if (overlayPreset is { } preset && _window is not null && preset != OverlayPreset.Custom && _overlaySettings?.Preset != preset)
        {
            _window.ApplyPreset(preset);
        }

        if (culture is not null)
        {
            Render(_viewModel.ApplyCulture(culture));
            ApplyWindowTexts();
        }

        if (presenterChanged && !ReferenceEquals(presenter, _uiPresenter))
        {
            _uiPresenter = presenter;
            _ = _silenceAutoHide.Reset();
            Render(_viewModel.DetachPresenter(_state?.Mode ?? _viewModel.Mode));
            if (presenter is not null)
            {
                _viewModel.AttachPresenter();
                ApplyWidthMeasurer(presenter);
                Render(_viewModel.ApplySnapshot(presenter.CurrentSnapshot));
                _ = _silenceAutoHide.NotifyActivity(_viewModel.HasAnyCaptionLines);
            }
        }

        for (int i = 0; i < count; i++)
        {
            QueuedSnapshot queued = _drained[i];
            _drained[i] = default;
            if (ReferenceEquals(queued.Presenter, _uiPresenter))
            {
                CaptionChanges snapChanges = _viewModel.ApplySnapshot(queued.Snapshot);
                Render(snapChanges);
                if (snapChanges != CaptionChanges.None)
                {
                    _ = _silenceAutoHide.NotifyActivity(_viewModel.HasAnyCaptionLines);
                }
            }
        }

        if (silenceAutoHide)
        {
            Render(_viewModel.ApplySilenceAutoHide(_silenceAutoHide.Stage));
        }

        if (state is not null || appText || settings is not null)
        {
            ApplyState(state ?? _state);
        }
        else if (offlineHint)
        {
            Render(_viewModel.SetOfflineHint(_offlineHint.IsVisible));
        }
    }

    private void ApplyState(AppState? state)
    {
        if (state is null)
        {
            return;
        }

        _state = state;
        CaptionAppStatus status = CaptionAppStatusMap.From(state);
        string? text = status.Pill == CaptionPillKind.Error ? _appText.Text.IssueTitle : null;
        Render(_viewModel.ApplyAppPill(state.Mode, status.Pill, text));
        Render(_viewModel.SetAppTranslationIssue(status.TranslationUnavailable));
        Render(_viewModel.SetOfflineHint(_offlineHint.Update(state.ShowsOfflineHint)));

        if (!state.OverlayShown)
        {
            _ = _silenceAutoHide.Reset();
            _windows.Hide();
            LogShown(false);
            return;
        }

        if (_overlaySettings is null)
        {
            return; // shown once the settings are read, so the window binds the saved placement
        }

        OverlayWindow window = _windows.Show(_overlaySettings);
        AttachWindow(window);
        window.IsCaptionsPaused = state.Status == AppStatus.Paused;
        if (window.IsLocked != state.OverlayLocked)
        {
            window.SetLocked(state.OverlayLocked);
        }

        LogShown(true);
        LogLocked(state.OverlayLocked);
        LogPlacement(window.LastPlacement);
    }

    private void LogShown(bool shown)
    {
        if (_loggedShown != shown)
        {
            _loggedShown = shown;
            _logger.LogInformation(shown ? "Overlay shown." : "Overlay hidden.");
        }
    }

    private void LogLocked(bool locked)
    {
        if (_loggedLocked != locked)
        {
            _loggedLocked = locked;
            _logger.LogInformation(locked ? "Overlay locked (click-through)." : "Overlay unlocked (drag to move).");
        }
    }

    /// <summary>Where the window landed: monitor id, DPI and device-pixel rectangle, and whether it fell back.</summary>
    private void LogPlacement(OverlayPlacementResult? placement)
    {
        if (placement is not { } placed || _loggedPlacement == placed)
        {
            return;
        }

        _loggedPlacement = placed;
        _logger.LogInformation(
            "Overlay placed on {MonitorId} ({Dpi} dpi) at {Left},{Top} size {Width}x{Height}{FellBack}.",
            placed.Monitor.Id,
            placed.Monitor.Dpi,
            placed.Rect.Left,
            placed.Rect.Top,
            placed.Rect.Width,
            placed.Rect.Height,
            placed.FellBack ? " (saved monitor missing: fell back)" : string.Empty);
    }

    private void LogCaptionFont(CaptionOverlayView view)
    {
        if (CaptionOverlayView.IsBundledCaptionFontLoadable())
        {
            _logger.LogInformation("Caption font: {Family}; bundled Be Vietnam Pro loaded.", view.CaptionFontSource);
        }
        else
        {
            _logger.LogWarning(
                "Bundled caption font Be Vietnam Pro could not be loaded; captions use the system fallback fonts ({Family}).",
                view.CaptionFontSource);
        }
    }

    private void AttachWindow(OverlayWindow window)
    {
        if (ReferenceEquals(window, _window))
        {
            return;
        }

        if (_window is not null)
        {
            _window.LockChanged -= OnWindowLockChanged;
            _window.PlacementChanged -= OnWindowPlacementChanged;
            _window.BackgroundModeCycleRequested -= OnWindowBackgroundModeCycleRequested;
            _window.PauseResumeRequested -= OnWindowPauseResumeRequested;
            _window.OpenSettingsRequested -= OnWindowOpenSettingsRequested;
            _window.CaptionContent = null;
        }

        _window = window;
        if (_view is null)
        {
            _view = new CaptionOverlayView(_viewModel, _reducedMotion);
            _view.CellInputsChanged += OnCellInputsChanged;
            LogCaptionFont(_view);
        }

        window.CaptionContent = _view;
        window.LockChanged += OnWindowLockChanged;
        window.PlacementChanged += OnWindowPlacementChanged;
        window.BackgroundModeCycleRequested += OnWindowBackgroundModeCycleRequested;
        window.PauseResumeRequested += OnWindowPauseResumeRequested;
        window.OpenSettingsRequested += OnWindowOpenSettingsRequested;
        ApplyWindowTexts();
        ApplyWindowChromeOptions();
    }

    private void ApplyWindowTexts()
    {
        if (_window is not null)
        {
            _window.DragHintText = _viewModel.DragHintText;
            _window.DragGripTooltip = _viewModel.MiniControlDragGripText;
            _window.LockButtonLabel = _viewModel.LockButtonText;
            _window.BackgroundModeButtonLabel = _viewModel.MiniControlBackgroundModeText;
            _window.SetPauseResumeLabels(_viewModel.MiniControlPauseText, _viewModel.MiniControlResumeText);
            _window.SettingsButtonLabel = _viewModel.MiniControlSettingsText;
        }
    }

    private void ApplyWindowChromeOptions()
    {
        if (_window is not null)
        {
            _window.ReducedMotion = _viewModel.ReducedMotion || (_reducedMotion?.IsReduced ?? false);
            _window.ApplyBackgroundMode(_viewModel.EffectiveBackgroundMode);
        }
    }

    private void Render(CaptionChanges changes)
    {
        if (changes == CaptionChanges.None || _view is null)
        {
            return;
        }

        _view.Render(changes);
        if ((changes & CaptionChanges.Layout) != 0)
        {
            UpdateCellsPerLine();
        }
    }

    private void OnCellInputsChanged(object? sender, EventArgs e) => UpdateCellsPerLine();

    private void UpdateCellsPerLine()
    {
        if (_view is null || _view.ActualWidth <= 0)
        {
            return;
        }

        ApplyWidthMeasurer(_uiPresenter);

        int cells = _view.ComputeCellsPerLine();
        if (cells == _lastCells)
        {
            return;
        }

        _lastCells = cells;
        Observe(_controller.SetCellsPerLineAsync(cells), "cells per line");
    }

    private void ApplyWidthMeasurer(CaptionPresenter? presenter)
    {
        if (presenter is null || _view is null)
        {
            return;
        }

        if (!_view.TryGetWidthMeasurerInputs(out string fontFamily, out double fontSize, out double maxLineWidth))
        {
            return;
        }

        bool usesBold = CaptionVisualStyleProfile.UsesBoldTranslationWeight(_viewModel.VisualStyle);
        bool fontChanged = _cachedMeasurer is null
            || !string.Equals(_lastMeasurerFontFamily, fontFamily, StringComparison.Ordinal)
            || _lastMeasurerFontSize != fontSize
            || _lastMeasurerBoldWeight != usesBold;
        bool widthChanged = Math.Abs(_lastMeasurerMaxWidth - maxLineWidth) >= 0.5;
        bool presenterChanged = !ReferenceEquals(_lastMeasurerPresenter, presenter);

        if (!fontChanged && !widthChanged && !presenterChanged)
        {
            return;
        }

        CaptionTextWidthMeasurer? measurer = _cachedMeasurer;
        if (fontChanged)
        {
            if (!_view.TryCreateWidthMeasurer(out measurer, out maxLineWidth))
            {
                return;
            }

            _cachedMeasurer = measurer;
            _lastMeasurerFontFamily = fontFamily;
            _lastMeasurerFontSize = fontSize;
            _lastMeasurerBoldWeight = usesBold;
        }

        _lastMeasurerPresenter = presenter;
        _lastMeasurerMaxWidth = maxLineWidth;

        try
        {
            presenter.SetLineWidthMeasurer(measurer, maxLineWidth);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void OnWindowLockChanged(object? sender, bool locked)
    {
        if (_state is null || _state.OverlayLocked != locked)
        {
            Observe(_controller.SetLockedAsync(locked), "overlay lock");
        }
    }

    private void OnWindowBackgroundModeCycleRequested(object? sender, EventArgs e)
    {
        OverlayBackgroundMode next = CaptionOverlayViewModel.NextBackgroundMode(_viewModel.EffectiveBackgroundMode);
        var updated = new CaptionSettings
        {
            Mode = _viewModel.Mode,
            VisualStyle = CaptionVisualStyle.Custom,
            FontFamily = _viewModel.FontFamily,
            FontSize = _viewModel.FontSize,
            BackgroundMode = next,
            PlateOpacity = _viewModel.PlateOpacity,
            Outline = _viewModel.OutlineRequested,
            SubtleDropShadow = _viewModel.SubtleDropShadowRequested,
            ReducedMotion = _viewModel.ReducedMotion,
            AutoHideSilenceSeconds = _viewModel.AutoHideSilenceSeconds,
        };
        Render(_viewModel.ApplySettings(updated));
        ApplyWindowChromeOptions();

        Task persist = _shellController is not null
            ? _shellController.UpdateSettingsAsync(s =>
            {
                s.Captions.VisualStyle = CaptionVisualStyle.Custom;
                s.Captions.BackgroundMode = next;
            })
            : _controller.UpdateSettingsAsync(s =>
            {
                s.Captions.VisualStyle = CaptionVisualStyle.Custom;
                s.Captions.BackgroundMode = next;
            });
        Observe(persist, "overlay background mode");
    }

    private void OnWindowPauseResumeRequested(object? sender, EventArgs e) =>
        Observe(_controller.TogglePauseAsync(), "overlay pause/resume");

    private void OnWindowOpenSettingsRequested(object? sender, EventArgs e) =>
        _ = _navigation?.RequestNavigation(TrayNavigationTarget.Settings);

    private void OnWindowPlacementChanged(object? sender, EventArgs e)
    {
        LogPlacement(_window?.LastPlacement);
        if (_overlaySettings is not { } placed)
        {
            return;
        }

        OverlayPreset preset = placed.Preset;
        string? monitor = placed.MonitorId;
        var placements = new Dictionary<string, OverlayPlacement>(placed.Placements, StringComparer.OrdinalIgnoreCase);
        Observe(
            _controller.UpdateSettingsAsync(s =>
            {
                s.Overlay.Preset = preset;
                s.Overlay.MonitorId = monitor;
                s.Overlay.Placements = placements;
            }),
            "overlay placement");
    }

    private void Observe(Task task, string what)
    {
        if (task.IsCompletedSuccessfully)
        {
            return;
        }

        _ = task.ContinueWith(
            static (t, state) =>
            {
                var (logger, name) = ((ILogger, string))state!;
                logger.LogWarning(t.Exception?.GetBaseException(), "Overlay could not update the {Setting}.", name);
            },
            (_logger, what),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private readonly record struct QueuedSnapshot(CaptionPresenter Presenter, CaptionPresentationSnapshot Snapshot);
}

/// <summary>Registers the caption overlay host. It subscribes on start and creates the window only when captions show.</summary>
public sealed class CaptionOverlayModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton(sp => new CaptionOverlayHost(
            sp.GetRequiredService<AppController>(),
            sp.GetRequiredService<LocalizedAppState>(),
            sp.GetRequiredService<Localizer>(),
            sp.GetRequiredService<OverlayWindowService>(),
            sp.GetService<ReducedMotionService>(),
            sp.GetService<ILogger<CaptionOverlayHost>>(),
            sp.GetService<TimeProvider>(),
            sp.GetService<IShellController>(),
            sp.GetService<ITrayNavigationService>()));
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<CaptionOverlayHost>());
    }
}
