using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Localization;
using SubFloat.Core.Metrics;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overview;

/// <summary>Semantic severity mapped to dynamic theme brushes in XAML (always paired with icon + text).</summary>
public enum OverviewStatusSeverity
{
    Neutral,
    Live,
    Warning,
    Error,
}

/// <summary>One fixed-width tabular latency metric row (median p50, tail p95, latest).</summary>
public sealed partial class LatencyMetricRowViewModel(string stageLabel) : ObservableObject
{
    [ObservableProperty]
    private string _stageLabel = stageLabel;

    [ObservableProperty]
    private string _p50Text = LatencyReadoutFormatter.EmptyPlaceholder;

    [ObservableProperty]
    private string _p95Text = LatencyReadoutFormatter.EmptyPlaceholder;

    [ObservableProperty]
    private string _lastText = LatencyReadoutFormatter.EmptyPlaceholder;

    public void Update(LatencyStageSnapshot stage)
    {
        P50Text = LatencyReadoutFormatter.FormatDuration(stage.P50);
        P95Text = LatencyReadoutFormatter.FormatDuration(stage.P95);
        LastText = LatencyReadoutFormatter.FormatDuration(stage.Last);
    }
}

/// <summary>Selectable caption mode chip for Overview quick controls.</summary>
public sealed partial class ModeChoiceViewModel(CaptionMode mode, string label) : ObservableObject
{
    public CaptionMode Mode { get; } = mode;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// View model for the Overview page: live SPEC §5.3 status banner with actionable fix dispatch,
/// quick Start/Pause/Stop + Mode + Overlay visibility/lock controls, and event-driven tabular
/// latency read-outs with zero polling timers.
/// </summary>
public sealed partial class OverviewViewModel : ObservableObject, IDisposable
{
    private const string ShellArea = ShellViewModel.ResourceArea;

    private readonly IShellController _controller;
    private readonly LocalizedAppState _localizedState;
    private readonly Localizer _localizer;
    private readonly ILatencyReadoutSource _latencySource;
    private readonly IShellNavigator _navigator;
    private readonly IClipboardService _clipboard;
    private readonly IUiDispatcher _dispatcher;
    private readonly Lock _versionGate = new();

    private AppState _latestState;
    private TranslationSettings _translationSettings;
    private long _appliedTranslationSettingsVersion = -1;
    private long _appliedStateVersion = -1;
    private long _appliedCultureVersion;
    private bool _disposed;

    public OverviewViewModel(
        IShellController controller,
        LocalizedAppState localizedState,
        Localizer localizer,
        ILatencyReadoutSource latencySource,
        IShellNavigator navigator,
        IClipboardService clipboard,
        IUiDispatcher dispatcher)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizedState = localizedState ?? throw new ArgumentNullException(nameof(localizedState));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _latencySource = latencySource ?? throw new ArgumentNullException(nameof(latencySource));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _clipboard = clipboard ?? throw new ArgumentNullException(nameof(clipboard));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        _latestState = _controller.State;
        _translationSettings = _controller.CurrentSettings.Translation;

        ModeChoices =
        [
            new ModeChoiceViewModel(CaptionMode.Dual, _localizer[ShellArea, "Mode_Dual"]),
            new ModeChoiceViewModel(CaptionMode.Source, _localizer[ShellArea, "Mode_Source"]),
            new ModeChoiceViewModel(CaptionMode.Translation, _localizer[ShellArea, "Mode_Translation"]),
        ];

        LatencyRows =
        [
            new LatencyMetricRowViewModel(_localizer[ShellArea, "Overview_LatencyFirstPartial"]),
            new LatencyMetricRowViewModel(_localizer[ShellArea, "Overview_LatencyFinal"]),
            new LatencyMetricRowViewModel(_localizer[ShellArea, "Overview_LatencyTranslation"]),
            new LatencyMetricRowViewModel(_localizer[ShellArea, "Overview_LatencyEndToEnd"]),
        ];

        StartOrResumeCommand = new AsyncRelayCommand(StartOrResumeAsync);
        PauseCommand = new AsyncRelayCommand(PauseAsync);
        StopCommand = new AsyncRelayCommand(StopAsync);
        ToggleOverlayVisibleCommand = new AsyncRelayCommand(ToggleOverlayVisibleAsync);
        ToggleOverlayLockedCommand = new AsyncRelayCommand(ToggleOverlayLockedAsync);
        SelectModeCommand = new AsyncRelayCommand<CaptionMode>(SelectModeAsync);
        PrimaryFixCommand = new AsyncRelayCommand(ExecutePrimaryFixAsync, () => CanExecutePrimaryFix);
        TranslationFixCommand = new AsyncRelayCommand(ExecuteTranslationFixAsync, () => CanExecuteTranslationFix);
        CopyDiagnosticsCommand = new RelayCommand(CopyDiagnostics);

        RefreshLocalizedLabels();
        ApplyStateSnapshot(_controller.State, force: true);
        ApplyLatencySnapshot(_latencySource.Current);

        _controller.StateChanged += OnControllerStateChanged;
        _controller.SettingsChanged += OnTranslationSettingsChanged;
        _localizedState.Changed += OnLocalizedStateChanged;
        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _latencySource.Changed += OnLatencyChanged;
    }

    public ObservableCollection<ModeChoiceViewModel> ModeChoices { get; }

    public ObservableCollection<LatencyMetricRowViewModel> LatencyRows { get; }

    public IAsyncRelayCommand StartOrResumeCommand { get; }

    public IAsyncRelayCommand PauseCommand { get; }

    public IAsyncRelayCommand StopCommand { get; }

    public IAsyncRelayCommand ToggleOverlayVisibleCommand { get; }

    public IAsyncRelayCommand ToggleOverlayLockedCommand { get; }

    public IAsyncRelayCommand<CaptionMode> SelectModeCommand { get; }

    public IAsyncRelayCommand PrimaryFixCommand { get; }

    public IAsyncRelayCommand TranslationFixCommand { get; }

    public IRelayCommand CopyDiagnosticsCommand { get; }

    [ObservableProperty]
    private AppStatus _status;

    [ObservableProperty]
    private TrayIconKind _statusIcon = TrayIconKind.Idle;

    [ObservableProperty]
    private OverviewStatusSeverity _statusSeverity = OverviewStatusSeverity.Neutral;

    [ObservableProperty]
    private bool _isLiveIndicatorVisible;

    [ObservableProperty]
    private string _statusTitle = string.Empty;

    [ObservableProperty]
    private bool _hasIssue;

    [ObservableProperty]
    private string _issueTitle = string.Empty;

    [ObservableProperty]
    private string _issueDetail = string.Empty;

    [ObservableProperty]
    private string _fixButtonLabel = string.Empty;

    [ObservableProperty]
    private bool _canExecutePrimaryFix;

    [ObservableProperty]
    private bool _showPrimaryFixUnavailableHint;

    [ObservableProperty]
    private string _primaryFixUnavailableHint = string.Empty;

    [ObservableProperty]
    private string _translationProviderLabel = string.Empty;

    [ObservableProperty]
    private bool _hasTranslationBadge;

    [ObservableProperty]
    private string _translationBadgeLabel = string.Empty;

    [ObservableProperty]
    private string _translationBadgeDetail = string.Empty;

    [ObservableProperty]
    private string _translationBadgeFixLabel = string.Empty;

    [ObservableProperty]
    private bool _canExecuteTranslationFix;

    [ObservableProperty]
    private bool _showTranslationFixUnavailableHint;

    [ObservableProperty]
    private string _translationFixUnavailableHint = string.Empty;

    [ObservableProperty]
    private bool _isDownloading;

    [ObservableProperty]
    private double _downloadFraction;

    [ObservableProperty]
    private string _downloadProgressText = string.Empty;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _loadingDetailText = string.Empty;

    [ObservableProperty]
    private bool _canCopyDiagnostics;

    [ObservableProperty]
    private bool _diagnosticsCopied;

    [ObservableProperty]
    private string _copyDiagnosticsLabel = string.Empty;

    [ObservableProperty]
    private bool _canStartOrResume = true;

    [ObservableProperty]
    private bool _canPause;

    [ObservableProperty]
    private bool _canStop;

    [ObservableProperty]
    private string _startOrResumeLabel = string.Empty;

    [ObservableProperty]
    private string _pauseLabel = string.Empty;

    [ObservableProperty]
    private string _stopLabel = string.Empty;

    [ObservableProperty]
    private CaptionMode _selectedMode = CaptionMode.Dual;

    [ObservableProperty]
    private bool _isOverlayVisible = true;

    [ObservableProperty]
    private string _overlayVisibleLabel = string.Empty;

    [ObservableProperty]
    private bool _isOverlayLocked = true;

    [ObservableProperty]
    private string _overlayLockedLabel = string.Empty;

    [ObservableProperty]
    private bool _hasLatencySamples;

    [ObservableProperty]
    private string _latencyEmptyMessage = string.Empty;

    [ObservableProperty]
    private string _sampleCountText = string.Empty;

    [ObservableProperty]
    private string _pageHeading = string.Empty;

    [ObservableProperty]
    private string _statusSectionHeading = string.Empty;

    [ObservableProperty]
    private string _controlsSectionHeading = string.Empty;

    [ObservableProperty]
    private string _modeSectionHeading = string.Empty;

    [ObservableProperty]
    private string _latencySectionHeading = string.Empty;

    [ObservableProperty]
    private string _latencyStageHeader = string.Empty;

    [ObservableProperty]
    private string _latencyP50Header = string.Empty;

    [ObservableProperty]
    private string _latencyP95Header = string.Empty;

    [ObservableProperty]
    private string _latencyLastHeader = string.Empty;

    public async Task StartOrResumeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (Status == AppStatus.Paused)
            {
                await _controller.ResumeAsync();
            }
            else
            {
                await _controller.StartAsync();
            }
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    public Task PauseAsync() => ExecuteControllerCommandAsync(_controller.PauseAsync);

    public Task StopAsync() => ExecuteControllerCommandAsync(_controller.StopAsync);

    public Task SelectModeAsync(CaptionMode mode) =>
        ExecuteControllerCommandAsync(() => _controller.SetModeAsync(mode));

    public Task ToggleOverlayVisibleAsync() =>
        ExecuteControllerCommandAsync(() => _controller.SetOverlayVisibleAsync(!IsOverlayVisible));

    public Task ToggleOverlayLockedAsync() =>
        ExecuteControllerCommandAsync(() => _controller.SetLockedAsync(!IsOverlayLocked));

    public async Task ExecutePrimaryFixAsync()
    {
        if (_disposed || _latestState.Issue is not { } issue || !CanExecutePrimaryFix)
        {
            return;
        }

        try
        {
            bool handled = await _controller.ExecuteFixAsync(issue.Fix);
            if (!handled && !_disposed)
            {
                NavigateForFixOnUiThread(issue.Fix);
            }
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    public async Task ExecuteTranslationFixAsync()
    {
        if (_disposed || _latestState.TranslationIssue is not { } issue || !CanExecuteTranslationFix)
        {
            return;
        }

        try
        {
            bool handled = await _controller.ExecuteFixAsync(issue.Fix);
            if (!handled && !_disposed)
            {
                NavigateForFixOnUiThread(issue.Fix);
            }
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    public void CopyDiagnostics()
    {
        if (_disposed)
        {
            return;
        }

        var sb = new StringBuilder(128);
        sb.Append("Status: ").AppendLine(_latestState.Status.ToString());
        if (_latestState.Issue is { } issue)
        {
            sb.Append("Issue: ").AppendLine(issue.Code.ToString());
            sb.Append("Fix: ").AppendLine(issue.Fix.ToString());
            if (!string.IsNullOrWhiteSpace(issue.ModelId))
            {
                sb.Append("Model: ").AppendLine(issue.ModelId);
            }
        }

        if (_latestState.TranslationIssue is { } translationIssue)
        {
            sb.Append("TranslationIssue: ").AppendLine(translationIssue.Code.ToString());
        }

        sb.Append("Mode: ").AppendLine(_latestState.Mode.ToString());
        sb.Append("OverlayVisible: ").AppendLine(_latestState.OverlayVisible.ToString());
        sb.Append("OverlayLocked: ").Append(_latestState.OverlayLocked.ToString());

        if (_clipboard.TrySetText(sb.ToString()))
        {
            DiagnosticsCopied = true;
            CopyDiagnosticsLabel = _localizer[ShellArea, "Overview_ActionCopiedDetails"];
        }
    }

    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        if (_disposed)
        {
            return;
        }

        lock (_versionGate)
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

            lock (_versionGate)
            {
                if (e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            RefreshLocalizedLabels();
            if (_latestState.Download is { } download)
            {
                DownloadProgressText = FormatDownload(download);
            }
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _controller.StateChanged -= OnControllerStateChanged;
        _controller.SettingsChanged -= OnTranslationSettingsChanged;
        _localizedState.Changed -= OnLocalizedStateChanged;
        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _latencySource.Changed -= OnLatencyChanged;
    }

    private async Task ExecuteControllerCommandAsync(Func<Task> action)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await action();
        }
        catch (ObjectDisposedException)
        {
            // Host is shutting down.
        }
    }

    private void NavigateForFixOnUiThread(AppFixAction fix)
    {
        if (_dispatcher.CheckAccess())
        {
            _navigator.TryNavigateForFix(fix);
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                _navigator.TryNavigateForFix(fix);
            }
        });
    }

    private bool IsFixActionable(AppFixAction fix) =>
        RemoteEndpointPolicy.IsControllerOwnedFix(fix) || _navigator.CanNavigateForFix(fix);

    private void OnControllerStateChanged(AppState state)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ApplyStateSnapshot(state, force: false);
            }
        });
    }

    private void OnTranslationSettingsChanged(SettingsSnapshot snapshot)
    {
        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed || snapshot.Version <= _appliedTranslationSettingsVersion)
            {
                return;
            }

            _appliedTranslationSettingsVersion = snapshot.Version;
            _translationSettings = snapshot.Settings.Translation;
            RefreshTranslationProviderLabel();
        });
    }

    private void RefreshTranslationProviderLabel()
    {
        if (!_latestState.IsActive || _latestState.Mode == CaptionMode.Source)
        {
            TranslationProviderLabel = string.Empty;
            return;
        }

        TranslationEndpoint endpoint = _translationSettings.Endpoint;
        TranslationProviderLabel = _translationSettings.Provider == TranslationProvider.Local
            ? _localizer["Translation", "Provider_Local"]
            : RemoteTranslationPresets.IsMiniMaxEndpoint(endpoint.Preset, endpoint.BaseUrl, endpoint.Model)
                ? _localizer["Translation", "Preset_MiniMax"]
                : _localizer["Translation", "Provider_Remote"];
    }

    private void OnLocalizedStateChanged(StateText _)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ApplyStateText(_latestState, _localizedState.Text);
            }
        });
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) =>
        ApplyCultureChanged(e);

    private void OnLatencyChanged(LatencySnapshot snapshot)
    {
        if (_disposed)
        {
            return;
        }

        _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                ApplyLatencySnapshot(snapshot);
            }
        });
    }

    private void ApplyStateSnapshot(AppState state, bool force)
    {
        lock (_versionGate)
        {
            if (!force && state.Version <= _appliedStateVersion)
            {
                return;
            }

            _appliedStateVersion = state.Version;
            _latestState = state;
        }

        Status = state.Status;
        RefreshTranslationProviderLabel();
        StatusIcon = MapStatusIcon(state.Status);
        StatusSeverity = MapStatusSeverity(state.Status);
        IsLiveIndicatorVisible = state.Status == AppStatus.Listening;
        IsDownloading = state.Download is not null;
        IsLoading = state.Status == AppStatus.Loading;
        CanCopyDiagnostics = state.Status == AppStatus.Error;
        DiagnosticsCopied = false;

        if (state.Download is { } download)
        {
            DownloadFraction = download.Fraction;
            DownloadProgressText = FormatDownload(download);
        }
        else
        {
            DownloadFraction = 0.0;
            DownloadProgressText = string.Empty;
        }

        CanExecutePrimaryFix = state.Issue is { } issue && IsFixActionable(issue.Fix);
        ShowPrimaryFixUnavailableHint = state.Issue is not null && !CanExecutePrimaryFix;
        PrimaryFixUnavailableHint = ShowPrimaryFixUnavailableHint && state.Issue is { } primaryIssue
            ? ResolveUnavailableFixHint(primaryIssue.Fix)
            : string.Empty;

        CanExecuteTranslationFix = state.TranslationIssue is { } badge && IsFixActionable(badge.Fix);
        ShowTranslationFixUnavailableHint = state.TranslationIssue is not null && !CanExecuteTranslationFix;
        TranslationFixUnavailableHint = ShowTranslationFixUnavailableHint && state.TranslationIssue is { } transIssue
            ? ResolveUnavailableFixHint(transIssue.Fix)
            : string.Empty;

        PrimaryFixCommand.NotifyCanExecuteChanged();
        TranslationFixCommand.NotifyCanExecuteChanged();

        CanStartOrResume = state.Status is AppStatus.Off or AppStatus.Paused or AppStatus.Error or AppStatus.SetupRequired;
        CanPause = state.Status is AppStatus.Listening or AppStatus.Silence or AppStatus.Slow;
        CanStop = state.Status is not AppStatus.Off;

        SelectedMode = state.Mode;
        foreach (ModeChoiceViewModel choice in ModeChoices)
        {
            choice.IsSelected = choice.Mode == state.Mode;
        }

        IsOverlayVisible = state.OverlayVisible;
        IsOverlayLocked = state.OverlayLocked;

        UpdateDynamicActionLabels();
        ApplyStateText(state, StateCopy.Render(state, _localizer));
    }

    private void ApplyStateText(AppState state, StateText copy)
    {
        StatusTitle = copy.Status;

        HasIssue = state.Issue is not null;
        IssueTitle = copy.IssueTitle ?? string.Empty;
        IssueDetail = copy.IssueDetail ?? string.Empty;
        FixButtonLabel = copy.FixLabel ?? string.Empty;

        HasTranslationBadge = state.TranslationIssue is not null;
        TranslationBadgeLabel = copy.Badge ?? string.Empty;
        TranslationBadgeDetail = copy.BadgeDetail ?? string.Empty;
        TranslationBadgeFixLabel = copy.BadgeFixLabel ?? string.Empty;

        if (state.Download is { } download)
        {
            DownloadProgressText = FormatDownload(download);
        }
    }

    private void ApplyLatencySnapshot(LatencySnapshot snapshot)
    {
        LatencyRows[0].Update(snapshot.OnsetToFirstPartial);
        LatencyRows[1].Update(snapshot.OnsetToFinal);
        LatencyRows[2].Update(snapshot.FinalToTranslation);
        LatencyRows[3].Update(snapshot.OnsetToTranslation);

        long totalSamples = Math.Max(
            Math.Max(snapshot.OnsetToFirstPartial.TotalSampleCount, snapshot.OnsetToFinal.TotalSampleCount),
            Math.Max(snapshot.FinalToTranslation.TotalSampleCount, snapshot.OnsetToTranslation.TotalSampleCount));

        HasLatencySamples = totalSamples > 0;
        SampleCountText = totalSamples > 0
            ? _localizer.Format(ShellArea, "Overview_SampleCount", totalSamples)
            : string.Empty;
    }

    private void RefreshLocalizedLabels()
    {
        RefreshTranslationProviderLabel();
        PageHeading = _localizer[ShellArea, "Overview_Heading"];
        StatusSectionHeading = _localizer[ShellArea, "Overview_StatusSection"];
        ControlsSectionHeading = _localizer[ShellArea, "Overview_ControlsSection"];
        ModeSectionHeading = _localizer[ShellArea, "Overview_ModeSection"];
        LatencySectionHeading = _localizer[ShellArea, "Overview_LatencySection"];
        LatencyStageHeader = _localizer[ShellArea, "Overview_LatencyStageHeader"];
        LatencyP50Header = _localizer[ShellArea, "Overview_LatencyP50Header"];
        LatencyP95Header = _localizer[ShellArea, "Overview_LatencyP95Header"];
        LatencyLastHeader = _localizer[ShellArea, "Overview_LatencyLastHeader"];
        LoadingDetailText = _localizer[ShellArea, "Overview_LoadingDetail"];
        PauseLabel = _localizer[ShellArea, "Overview_ActionPause"];
        StopLabel = _localizer[ShellArea, "Overview_ActionStop"];

        ModeChoices[0].Label = _localizer[ShellArea, "Mode_Dual"];
        ModeChoices[1].Label = _localizer[ShellArea, "Mode_Source"];
        ModeChoices[2].Label = _localizer[ShellArea, "Mode_Translation"];

        LatencyRows[0].StageLabel = _localizer[ShellArea, "Overview_LatencyFirstPartial"];
        LatencyRows[1].StageLabel = _localizer[ShellArea, "Overview_LatencyFinal"];
        LatencyRows[2].StageLabel = _localizer[ShellArea, "Overview_LatencyTranslation"];
        LatencyRows[3].StageLabel = _localizer[ShellArea, "Overview_LatencyEndToEnd"];

        UpdateDynamicActionLabels();
    }

    private void UpdateDynamicActionLabels()
    {
        StartOrResumeLabel = Status == AppStatus.Paused
            ? _localizer[ShellArea, "Overview_ActionResume"]
            : _localizer[ShellArea, "Overview_ActionStart"];

        OverlayVisibleLabel = IsOverlayVisible
            ? _localizer[ShellArea, "Overview_ActionHideOverlay"]
            : _localizer[ShellArea, "Overview_ActionShowOverlay"];

        OverlayLockedLabel = IsOverlayLocked
            ? _localizer[ShellArea, "Overview_ActionUnlockOverlay"]
            : _localizer[ShellArea, "Overview_ActionLockOverlay"];

        CopyDiagnosticsLabel = DiagnosticsCopied
            ? _localizer[ShellArea, "Overview_ActionCopiedDetails"]
            : _localizer[ShellArea, "Overview_ActionCopyDetails"];

        LatencyEmptyMessage = Status is AppStatus.Listening or AppStatus.Silence or AppStatus.Slow
            ? _localizer[ShellArea, "Overview_LatencyWaiting"]
            : _localizer[ShellArea, "Overview_LatencyEmpty"];

        PrimaryFixUnavailableHint = ShowPrimaryFixUnavailableHint && _latestState.Issue is { } primaryIssue
            ? ResolveUnavailableFixHint(primaryIssue.Fix)
            : string.Empty;

        TranslationFixUnavailableHint = ShowTranslationFixUnavailableHint && _latestState.TranslationIssue is { } transIssue
            ? ResolveUnavailableFixHint(transIssue.Fix)
            : string.Empty;
    }

    private string ResolveUnavailableFixHint(AppFixAction fix) => fix switch
    {
        AppFixAction.ChooseAudioSource or AppFixAction.OpenPrivacySettings =>
            _localizer[ShellArea, "Overview_FixUnavailable_Audio"],
        AppFixAction.OpenTranslationSettings or AppFixAction.TestConnection =>
            _localizer[ShellArea, "Overview_FixUnavailable_Translation"],
        AppFixAction.OpenSetup or AppFixAction.DownloadModel or AppFixAction.RedownloadModel or AppFixAction.RetryDownload or AppFixAction.FreeDiskSpace or AppFixAction.UseSmallerModel =>
            _localizer[ShellArea, "Overview_FixUnavailable_Models"],
        AppFixAction.OpenHistorySettings =>
            _localizer[ShellArea, "Overview_FixUnavailable_History"],
        _ => _localizer[ShellArea, "Overview_FixUnavailable_Default"],
    };

    private string FormatDownload(DownloadStatus download)
    {
        if (download.IsVerifying)
        {
            return _localizer[StateCopy.Area, "Download_Verifying"];
        }

        string bytes = download.TotalBytes > 0
            ? $"{LatencyReadoutFormatter.FormatBytes(download.BytesDownloaded)} / {LatencyReadoutFormatter.FormatBytes(download.TotalBytes)}"
            : LatencyReadoutFormatter.FormatBytes(download.BytesDownloaded);
        string speed = LatencyReadoutFormatter.FormatSpeed(download.BytesPerSecond);
        string detail = string.IsNullOrEmpty(speed)
            ? bytes
            : string.Create(CultureInfo.InvariantCulture, $"{bytes} ({speed})");
        return _localizer.Format(ShellArea, "Overview_DownloadProgress", download.Index, download.Count, detail);
    }

    private static TrayIconKind MapStatusIcon(AppStatus status) => status switch
    {
        AppStatus.Listening => TrayIconKind.Listening,
        AppStatus.Paused => TrayIconKind.Paused,
        AppStatus.Downloading or AppStatus.Loading => TrayIconKind.Loading,
        AppStatus.SetupRequired or AppStatus.Slow => TrayIconKind.Warning,
        AppStatus.Error => TrayIconKind.Error,
        _ => TrayIconKind.Idle,
    };

    private static OverviewStatusSeverity MapStatusSeverity(AppStatus status) => status switch
    {
        AppStatus.Listening or AppStatus.Downloading or AppStatus.Loading => OverviewStatusSeverity.Live,
        AppStatus.SetupRequired or AppStatus.Slow => OverviewStatusSeverity.Warning,
        AppStatus.Error => OverviewStatusSeverity.Error,
        _ => OverviewStatusSeverity.Neutral,
    };
}
