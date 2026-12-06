using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using AudioSettingsModel = SubFloat.Core.Settings.AudioSettings;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>Selectable audio source option chip (System / Microphone / Application).</summary>
public sealed partial class AudioSourceOptionViewModel(AudioSourceKind kind, string label, string description) : ObservableObject
{
    public AudioSourceKind Kind { get; } = kind;

    [ObservableProperty]
    private string _label = label;

    [ObservableProperty]
    private string _description = description;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>Selectable microphone endpoint option (null DeviceId = Windows default microphone).</summary>
public sealed partial class AudioDeviceOptionViewModel(string? deviceId, string displayName, bool isSystemDefault) : ObservableObject
{
    public string? DeviceId { get; } = deviceId;

    public bool IsSystemDefault { get; } = isSystemDefault;

    [ObservableProperty]
    private string _displayName = displayName;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>
/// Stable view model for one application audio session row. Reconciled in place by <see cref="ProcessId"/>
/// during refresh so the WPF visual tree never flickers or resets selection.
/// </summary>
public sealed partial class AudioProcessItemViewModel(
    int processId,
    string processName,
    string windowTitle,
    bool isActive,
    bool isElevated,
    string statusLabel,
    string elevatedBadgeLabel) : ObservableObject
{
    public int ProcessId { get; } = processId;

    [ObservableProperty]
    private string _processName = processName;

    [ObservableProperty]
    private string _windowTitle = windowTitle;

    [ObservableProperty]
    private string _displayName = string.IsNullOrWhiteSpace(windowTitle) ? processName : windowTitle;

    [ObservableProperty]
    private bool _isActive = isActive;

    [ObservableProperty]
    private bool _isElevated = isElevated;

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private string _statusLabel = statusLabel;

    [ObservableProperty]
    private string _elevatedBadgeLabel = elevatedBadgeLabel;

    public void UpdateFrom(AudioSessionInfo info, string statusLabel, string elevatedBadgeLabel)
    {
        if (!string.Equals(ProcessName, info.ProcessName, StringComparison.Ordinal))
        {
            ProcessName = info.ProcessName;
        }

        if (!string.Equals(WindowTitle, info.WindowTitle, StringComparison.Ordinal))
        {
            WindowTitle = info.WindowTitle;
        }

        string nextDisplay = info.DisplayName;
        if (!string.Equals(DisplayName, nextDisplay, StringComparison.Ordinal))
        {
            DisplayName = nextDisplay;
        }

        if (IsActive != info.IsActive)
        {
            IsActive = info.IsActive;
        }

        if (IsElevated != info.IsElevated)
        {
            IsElevated = info.IsElevated;
        }

        if (!string.Equals(StatusLabel, statusLabel, StringComparison.Ordinal))
        {
            StatusLabel = statusLabel;
        }

        if (!string.Equals(ElevatedBadgeLabel, elevatedBadgeLabel, StringComparison.Ordinal))
        {
            ElevatedBadgeLabel = elevatedBadgeLabel;
        }
    }
}

/// <summary>
/// View model for the Audio settings page (LC-35): source picker (System / Microphone / Application with
/// OS-build capability gating), in-place reconciled device and process lists (zero flicker, zero polling),
/// no-device and access-denied recovery banners, and an on-demand compositor-only level meter.
/// </summary>
public sealed partial class AudioSettingsViewModel : ObservableObject, IDisposable
{
    public const string ResourceArea = "Audio";

    /// <summary>Bounded auto-stop duration for the live input level test (SPEC §4.9 CPU budget).</summary>
    public static readonly TimeSpan MaxLevelTestDuration = TimeSpan.FromSeconds(60);

    private readonly IShellController _controller;
    private readonly Localizer _localizer;
    private readonly IWindowsAudioDeviceEnumerator _deviceEnumerator;
    private readonly IAudioSessionEnumerator _sessionEnumerator;
    private readonly IAudioCapabilityProvider _capabilityProvider;
    private readonly IAudioLevelMonitor _levelMonitor;
    private readonly ISystemSettingsLauncher _settingsLauncher;
    private readonly IUiDispatcher _dispatcher;
    private readonly ITimer _levelTestTimeoutTimer;
    private readonly ProcessLoopbackCapability _processCapability;
    private readonly Lock _syncGate = new();

    private long _appliedCultureVersion;
    private long _appliedSettingsVersion;
    private long _appliedStateVersion;
    private Task _pendingWriteChain = Task.CompletedTask;
    private int _inFlightWriteCount;
    private SettingsSnapshot? _deferredExternalSnapshot;
    private bool _suppressWrites;
    private bool _disposed;

    private AudioDeviceInfo? _defaultRenderDevice;
    private AudioDeviceInfo? _defaultCaptureDevice;
    private int _renderDeviceCount;
    private int _captureDeviceCount;
    private bool _controllerReportsAccessDenied;
    private bool _controllerReportsDeviceLost;
    private bool _monitorReportsAccessDenied;
    private bool _monitorReportsNoDevice;

    public AudioSettingsViewModel(
        IShellController controller,
        Localizer localizer,
        IWindowsAudioDeviceEnumerator deviceEnumerator,
        IAudioSessionEnumerator sessionEnumerator,
        IAudioCapabilityProvider capabilityProvider,
        IAudioLevelMonitor levelMonitor,
        ISystemSettingsLauncher settingsLauncher,
        IUiDispatcher dispatcher,
        TimeProvider? timeProvider = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _deviceEnumerator = deviceEnumerator ?? throw new ArgumentNullException(nameof(deviceEnumerator));
        _sessionEnumerator = sessionEnumerator ?? throw new ArgumentNullException(nameof(sessionEnumerator));
        _capabilityProvider = capabilityProvider ?? throw new ArgumentNullException(nameof(capabilityProvider));
        _levelMonitor = levelMonitor ?? throw new ArgumentNullException(nameof(levelMonitor));
        _settingsLauncher = settingsLauncher ?? throw new ArgumentNullException(nameof(settingsLauncher));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));

        TimeProvider clock = timeProvider ?? TimeProvider.System;
        _levelTestTimeoutTimer = clock.CreateTimer(
            static state => ((AudioSettingsViewModel)state!).OnLevelTestTimeoutElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        _processCapability = _capabilityProvider.GetProcessLoopbackCapability();
        IsApplicationCaptureSupported = _processCapability.IsSupported;
        ShowApplicationUnsupportedNotice = !_processCapability.IsSupported;

        LevelMeter = new AudioLevelMeterViewModel(_localizer, _dispatcher, clock);

        SourceChoices =
        [
            new AudioSourceOptionViewModel(AudioSourceKind.System, string.Empty, string.Empty),
            new AudioSourceOptionViewModel(AudioSourceKind.Microphone, string.Empty, string.Empty),
        ];

        if (IsApplicationCaptureSupported)
        {
            SourceChoices.Add(new AudioSourceOptionViewModel(AudioSourceKind.Application, string.Empty, string.Empty));
        }

        MicrophoneDevices = [];
        ApplicationSessions = [];

        SelectSourceCommand = new AsyncRelayCommand<AudioSourceKind>(SelectSourceAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        SwitchToSystemAudioCommand = new AsyncRelayCommand(() => SelectSourceAsync(AudioSourceKind.System), AsyncRelayCommandOptions.AllowConcurrentExecutions);
        RefreshDevicesCommand = new RelayCommand(RefreshDevices);
        OpenDeviceFixCommand = new RelayCommand(OpenDeviceFix);
        RefreshProcessesCommand = new RelayCommand(RefreshProcesses);
        SelectProcessCommand = new AsyncRelayCommand<AudioProcessItemViewModel>(SelectProcessAsync, AsyncRelayCommandOptions.AllowConcurrentExecutions);
        ToggleLevelTestCommand = new AsyncRelayCommand(ToggleLevelTestAsync);

        _appliedSettingsVersion = _controller.SettingsVersion;
        _appliedStateVersion = _controller.State.Version;

        ApplySettingsSnapshot(_controller.CurrentSettings.Audio);
        ApplyControllerState(_controller.State);
        RefreshLocalizedText();
        RefreshDevices();
        if (SelectedSource == AudioSourceKind.Application && IsApplicationCaptureSupported)
        {
            RefreshProcesses();
        }

        _levelMonitor.SampleReceived += OnMonitorSampleReceived;
        _levelMonitor.MonitorFailed += OnMonitorFailed;
        _localizer.CultureChanged += OnLocalizerCultureChanged;
        _controller.SettingsChanged += OnControllerSettingsChanged;
        _controller.StateChanged += OnControllerStateChanged;
    }

    public bool IsApplicationCaptureSupported { get; }

    public bool ShowApplicationUnsupportedNotice { get; }

    public AudioLevelMeterViewModel LevelMeter { get; }

    public ObservableCollection<AudioSourceOptionViewModel> SourceChoices { get; }

    public ObservableCollection<AudioDeviceOptionViewModel> MicrophoneDevices { get; }

    public ObservableCollection<AudioProcessItemViewModel> ApplicationSessions { get; }

    public IAsyncRelayCommand<AudioSourceKind> SelectSourceCommand { get; }

    public IAsyncRelayCommand SwitchToSystemAudioCommand { get; }

    public IRelayCommand RefreshDevicesCommand { get; }

    public IRelayCommand OpenDeviceFixCommand { get; }

    public IRelayCommand RefreshProcessesCommand { get; }

    public IAsyncRelayCommand<AudioProcessItemViewModel> SelectProcessCommand { get; }

    public IAsyncRelayCommand ToggleLevelTestCommand { get; }

    [ObservableProperty]
    private AudioSourceKind _selectedSource = AudioSourceKind.System;

    [ObservableProperty]
    private bool _isSystemSectionVisible = true;

    [ObservableProperty]
    private bool _isMicrophoneSectionVisible;

    [ObservableProperty]
    private bool _isApplicationSectionVisible;

    [ObservableProperty]
    private bool _showSwitchToSystemFix;

    [ObservableProperty]
    private string? _selectedMicrophoneDeviceId;

    [ObservableProperty]
    private AudioDeviceOptionViewModel? _selectedMicrophoneOption;

    [ObservableProperty]
    private bool _isSavedMicrophoneMissing;

    [ObservableProperty]
    private string _defaultRenderDeviceName = string.Empty;

    [ObservableProperty]
    private bool _hasNoDevice;

    [ObservableProperty]
    private bool _isAccessDenied;

    [ObservableProperty]
    private string _noDeviceTitle = string.Empty;

    [ObservableProperty]
    private string _noDeviceDetail = string.Empty;

    [ObservableProperty]
    private string _noDeviceFixLabel = string.Empty;

    [ObservableProperty]
    private bool _showOpenSettingsFailedNotice;

    [ObservableProperty]
    private int? _selectedProcessId;

    [ObservableProperty]
    private string? _selectedProcessName;

    [ObservableProperty]
    private bool _includeChildren = true;

    [ObservableProperty]
    private bool _hasApplicationSessions;

    [ObservableProperty]
    private bool _isApplicationListEmpty = true;

    [ObservableProperty]
    private bool _isSelectedProcessElevated;

    [ObservableProperty]
    private bool _isSavedProcessMissing;

    [ObservableProperty]
    private string _savedProcessMissingText = string.Empty;

    // Localized copy properties (all updated live on CultureChanged).
    [ObservableProperty]
    private string _pageHeading = string.Empty;

    [ObservableProperty]
    private string _sourceSectionHeading = string.Empty;

    [ObservableProperty]
    private string _sourceHint = string.Empty;

    [ObservableProperty]
    private string _applicationUnsupportedTitle = string.Empty;

    [ObservableProperty]
    private string _applicationUnsupportedDetail = string.Empty;

    [ObservableProperty]
    private string _switchToSystemActionLabel = string.Empty;

    [ObservableProperty]
    private string _deviceSectionHeading = string.Empty;

    [ObservableProperty]
    private string _systemActiveDeviceLabel = string.Empty;

    [ObservableProperty]
    private string _systemFollowsDefaultHint = string.Empty;

    [ObservableProperty]
    private string _microphoneDeviceLabel = string.Empty;

    [ObservableProperty]
    private string _savedMicrophoneMissingHint = string.Empty;

    [ObservableProperty]
    private string _refreshDevicesLabel = string.Empty;

    [ObservableProperty]
    private string _openSettingsFailedText = string.Empty;

    [ObservableProperty]
    private string _processSectionHeading = string.Empty;

    [ObservableProperty]
    private string _processHint = string.Empty;

    [ObservableProperty]
    private string _refreshProcessesLabel = string.Empty;

    [ObservableProperty]
    private string _includeChildrenLabel = string.Empty;

    [ObservableProperty]
    private string _includeChildrenHint = string.Empty;

    [ObservableProperty]
    private string _processEmptyTitle = string.Empty;

    [ObservableProperty]
    private string _processEmptyDetail = string.Empty;

    [ObservableProperty]
    private string _processElevatedHint = string.Empty;

    [ObservableProperty]
    private string _meterSectionHeading = string.Empty;

    [ObservableProperty]
    private string _meterHint = string.Empty;

    public async Task LoadAsync()
    {
        if (_disposed)
        {
            return;
        }

        SettingsSnapshot snapshot = await _controller.GetSettingsSnapshotAsync().ConfigureAwait(false);
        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || snapshot.Version < _appliedSettingsVersion || _inFlightWriteCount > 0)
                {
                    return;
                }

                _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, snapshot.Version);
            }

            ApplySettingsSnapshot(snapshot.Settings.Audio);
            RefreshDevices();
            if (SelectedSource == AudioSourceKind.Application && IsApplicationCaptureSupported)
            {
                RefreshProcesses();
            }
        });
    }

    /// <summary>Awaits completion of any serialized settings update (deterministic test hook).</summary>
    public Task FlushPendingWritesAsync()
    {
        lock (_syncGate)
        {
            return _pendingWriteChain;
        }
    }

    public async Task SelectSourceAsync(AudioSourceKind kind)
    {
        if (_disposed)
        {
            return;
        }

        if (kind == AudioSourceKind.Application && !IsApplicationCaptureSupported)
        {
            return;
        }

        _monitorReportsAccessDenied = false;
        _monitorReportsNoDevice = false;

        _suppressWrites = true;
        try
        {
            SelectedSource = kind;
            UpdateSourceSelectionState();
        }
        finally
        {
            _suppressWrites = false;
        }

        RefreshDevices();
        if (kind == AudioSourceKind.Application && IsApplicationCaptureSupported)
        {
            RefreshProcesses();
        }

        await EnqueueSettingsWriteAsync(s => s.Audio.Source = kind).ConfigureAwait(false);
        await RestartMonitorIfActiveAsync().ConfigureAwait(false);
    }

    public async Task SelectMicrophoneDeviceAsync(string? deviceId)
    {
        if (_disposed)
        {
            return;
        }

        string? normalized = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim();
        _monitorReportsAccessDenied = false;
        _monitorReportsNoDevice = false;

        _suppressWrites = true;
        try
        {
            SelectedMicrophoneDeviceId = normalized;
            SyncSelectedMicrophoneOption();
        }
        finally
        {
            _suppressWrites = false;
        }

        await EnqueueSettingsWriteAsync(s => s.Audio.DeviceId = normalized).ConfigureAwait(false);
        await RestartMonitorIfActiveAsync().ConfigureAwait(false);
    }

    public async Task SelectProcessAsync(AudioProcessItemViewModel? item)
    {
        if (_disposed || item is null)
        {
            return;
        }

        _suppressWrites = true;
        try
        {
            SelectedProcessId = item.ProcessId;
            SelectedProcessName = item.ProcessName;
            SyncSelectedProcessState();
        }
        finally
        {
            _suppressWrites = false;
        }

        await EnqueueSettingsWriteAsync(s =>
        {
            s.Audio.ProcessId = item.ProcessId;
            s.Audio.ProcessName = item.ProcessName;
        }).ConfigureAwait(false);

        await RestartMonitorIfActiveAsync().ConfigureAwait(false);
    }

    public void RefreshDevices()
    {
        if (_disposed)
        {
            return;
        }

        IReadOnlyList<AudioDeviceInfo> renderDevices = _deviceEnumerator.EnumerateDevices(AudioDeviceFlow.Render);
        AudioDeviceInfo? defaultRender = _deviceEnumerator.GetDefaultDevice(AudioDeviceFlow.Render);

        IReadOnlyList<AudioDeviceInfo> captureDevices = _deviceEnumerator.EnumerateDevices(AudioDeviceFlow.Capture);
        AudioDeviceInfo? defaultCapture = _deviceEnumerator.GetDefaultDevice(AudioDeviceFlow.Capture);

        _renderDeviceCount = renderDevices.Count;
        _captureDeviceCount = captureDevices.Count;
        _defaultRenderDevice = defaultRender ?? (renderDevices.Count > 0 ? renderDevices[0] : null);
        _defaultCaptureDevice = defaultCapture ?? (captureDevices.Count > 0 ? captureDevices[0] : null);

        if (_renderDeviceCount > 0 && SelectedSource == AudioSourceKind.System)
        {
            _monitorReportsNoDevice = false;
        }

        if (_captureDeviceCount > 0 && SelectedSource == AudioSourceKind.Microphone)
        {
            _monitorReportsNoDevice = false;
        }

        DefaultRenderDeviceName = _defaultRenderDevice?.Name ?? string.Empty;

        ReconcileMicrophoneDevices(captureDevices, _defaultCaptureDevice);
        SyncSelectedMicrophoneOption();
        UpdateNoDeviceBannerState();
    }

    /// <summary>
    /// Refreshes the application session list on demand by reconciling <see cref="ApplicationSessions"/> in place
    /// (preserving existing row instances by PID without firing <c>Reset</c>, preventing WPF visual-tree flicker).
    /// </summary>
    public void RefreshProcesses()
    {
        if (_disposed || !IsApplicationCaptureSupported)
        {
            return;
        }

        IReadOnlyList<AudioSessionInfo> latest = _sessionEnumerator.EnumerateSessions();
        string activeText = _localizer[ResourceArea, "Process_StateActive"];
        string inactiveText = _localizer[ResourceArea, "Process_StateInactive"];
        string elevatedBadge = _localizer[ResourceArea, "Process_ElevatedBadge"];

        var desiredPids = new HashSet<int>(latest.Count);
        for (int i = 0; i < latest.Count; i++)
        {
            desiredPids.Add(latest[i].ProcessId);
        }

        // 1. Remove exited PIDs without clearing surviving items.
        for (int i = ApplicationSessions.Count - 1; i >= 0; i--)
        {
            if (!desiredPids.Contains(ApplicationSessions[i].ProcessId))
            {
                ApplicationSessions.RemoveAt(i);
            }
        }

        // 2. Reconcile order and update surviving items in place.
        for (int targetIndex = 0; targetIndex < latest.Count; targetIndex++)
        {
            AudioSessionInfo info = latest[targetIndex];
            string statusLabel = info.IsActive ? activeText : inactiveText;
            int existingIndex = FindSessionIndex(info.ProcessId);

            if (existingIndex < 0)
            {
                var created = new AudioProcessItemViewModel(
                    info.ProcessId,
                    info.ProcessName,
                    info.WindowTitle,
                    info.IsActive,
                    info.IsElevated,
                    statusLabel,
                    elevatedBadge);
                ApplicationSessions.Insert(targetIndex, created);
            }
            else
            {
                AudioProcessItemViewModel existing = ApplicationSessions[existingIndex];
                existing.UpdateFrom(info, statusLabel, elevatedBadge);
                if (existingIndex != targetIndex)
                {
                    ApplicationSessions.Move(existingIndex, targetIndex);
                }
            }
        }

        HasApplicationSessions = ApplicationSessions.Count > 0;
        IsApplicationListEmpty = ApplicationSessions.Count == 0;
        SyncSelectedProcessState();
    }

    public async Task ToggleLevelTestAsync()
    {
        if (_disposed)
        {
            return;
        }

        if (LevelMeter.IsActive || _levelMonitor.IsRunning)
        {
            await StopLevelTestAsync().ConfigureAwait(false);
            return;
        }

        await StartMonitorForCurrentSelectionAsync().ConfigureAwait(false);
    }

    /// <summary>Stops the active input level test (called by button, 60 s auto-stop timer, window minimise, or page unload).</summary>
    public async Task StopLevelTestAsync()
    {
        DisarmLevelTestTimeout();
        if (!LevelMeter.IsActive && !_levelMonitor.IsRunning)
        {
            return;
        }

        try
        {
            await _levelMonitor.StopAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Never propagate stop errors to UI event handlers or timers.
        }

        if (!_disposed)
        {
            LevelMeter.SetActive(false);
        }
    }

    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        lock (_syncGate)
        {
            if (_disposed || e.Version <= _appliedCultureVersion)
            {
                return;
            }

            _appliedCultureVersion = e.Version;
        }

        LevelMeter.ApplyCultureChanged(e);

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            RefreshLocalizedText();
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
            _deferredExternalSnapshot = null;
            _levelTestTimeoutTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        _levelTestTimeoutTimer.Dispose();
        _levelMonitor.SampleReceived -= OnMonitorSampleReceived;
        _levelMonitor.MonitorFailed -= OnMonitorFailed;
        _localizer.CultureChanged -= OnLocalizerCultureChanged;
        _controller.SettingsChanged -= OnControllerSettingsChanged;
        _controller.StateChanged -= OnControllerStateChanged;

        LevelMeter.Dispose();
        DisposeMonitorNonBlocking();
    }

    partial void OnSelectedMicrophoneOptionChanged(AudioDeviceOptionViewModel? value)
    {
        if (_suppressWrites || _disposed || value is null)
        {
            return;
        }

        if (string.Equals(SelectedMicrophoneDeviceId, value.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ = SelectMicrophoneDeviceAsync(value.DeviceId);
    }

    partial void OnIncludeChildrenChanged(bool value)
    {
        if (_suppressWrites || _disposed)
        {
            return;
        }

        _ = UpdateIncludeChildrenAsync(value);
    }

    private async Task UpdateIncludeChildrenAsync(bool value)
    {
        await EnqueueSettingsWriteAsync(s => s.Audio.IncludeChildren = value).ConfigureAwait(false);
        await RestartMonitorIfActiveAsync().ConfigureAwait(false);
    }

    private void OpenDeviceFix()
    {
        if (_disposed)
        {
            return;
        }

        bool opened = IsAccessDenied
            ? _settingsLauncher.TryOpenMicrophonePrivacySettings()
            : _settingsLauncher.TryOpenSoundSettings();
        ShowOpenSettingsFailedNotice = !opened;
    }

    private async Task StartMonitorForCurrentSelectionAsync()
    {
        AudioSettingsModel snapshot = BuildCurrentAudioSettings();
        AudioLevelMonitorFailure failure = await _levelMonitor.StartAsync(snapshot).ConfigureAwait(false);
        if (_disposed)
        {
            return;
        }

        if (failure == AudioLevelMonitorFailure.None)
        {
            _monitorReportsAccessDenied = false;
            _monitorReportsNoDevice = false;
            ArmLevelTestTimeout();
            LevelMeter.SetActive(true);
            _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    UpdateNoDeviceBannerState();
                }
            });
            return;
        }

        DisarmLevelTestTimeout();
        ApplyMonitorFailure(failure);
    }

    private async Task RestartMonitorIfActiveAsync()
    {
        if (_disposed || (!LevelMeter.IsActive && !_levelMonitor.IsRunning))
        {
            return;
        }

        await StartMonitorForCurrentSelectionAsync().ConfigureAwait(false);
    }

    private AudioSettingsModel BuildCurrentAudioSettings() => new()
    {
        Source = SelectedSource,
        DeviceId = SelectedMicrophoneDeviceId,
        ProcessId = SelectedProcessId,
        ProcessName = SelectedProcessName,
        IncludeChildren = IncludeChildren,
    };

    private Task EnqueueSettingsWriteAsync(Action<AppSettings> edit)
    {
        lock (_syncGate)
        {
            if (_disposed)
            {
                return Task.CompletedTask;
            }

            _inFlightWriteCount++;
            Task next = _pendingWriteChain.ContinueWith(
                _ => ExecuteSettingsWriteAsync(edit),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
            _pendingWriteChain = next;
            return next;
        }
    }

    private async Task ExecuteSettingsWriteAsync(Action<AppSettings> edit)
    {
        bool shouldResync = false;
        try
        {
            await _controller.UpdateSettingsAsync(edit).ConfigureAwait(false);
            lock (_syncGate)
            {
                _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, _controller.SettingsVersion);
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or OperationCanceledException)
        {
            // Expected during shutdown or superseded controller stop; do not fault UI commands.
            if (!_disposed)
            {
                shouldResync = true;
            }
        }
        catch (Exception)
        {
            if (!_disposed)
            {
                shouldResync = true;
            }
        }
        finally
        {
            SettingsSnapshot? deferred = null;
            lock (_syncGate)
            {
                _inFlightWriteCount = Math.Max(0, _inFlightWriteCount - 1);
                if (_inFlightWriteCount == 0 && !_disposed && _deferredExternalSnapshot is not null)
                {
                    deferred = _deferredExternalSnapshot;
                    _deferredExternalSnapshot = null;
                }
            }

            if (deferred is not null)
            {
                ReconcileDeferredSnapshot(deferred);
            }
        }

        if (shouldResync)
        {
            await ResyncFromControllerSafeAsync().ConfigureAwait(false);
        }
    }

    private void ReconcileDeferredSnapshot(SettingsSnapshot deferred)
    {
        // Read the controller's latest authoritative settings so both our completed write and any concurrent
        // external edits (such as another field changed while our write was in flight) are preserved together.
        long latestVersion = Math.Max(deferred.Version, _controller.SettingsVersion);
        AppSettings latestSettings = _controller.SettingsVersion >= deferred.Version
            ? _controller.CurrentSettings
            : deferred.Settings;

        lock (_syncGate)
        {
            if (_disposed || _inFlightWriteCount > 0)
            {
                return;
            }

            _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, latestVersion);
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || _inFlightWriteCount > 0 || latestVersion < _appliedSettingsVersion)
                {
                    return;
                }
            }

            ApplySettingsSnapshot(latestSettings.Audio);
        });
    }

    private async Task ResyncFromControllerSafeAsync()
    {
        try
        {
            SettingsSnapshot snapshot = await _controller.GetSettingsSnapshotAsync().ConfigureAwait(false);
            _dispatcher.InvokeAsync(() =>
            {
                lock (_syncGate)
                {
                    if (_disposed || _inFlightWriteCount > 0 || snapshot.Version < _appliedSettingsVersion)
                    {
                        return;
                    }

                    _appliedSettingsVersion = Math.Max(_appliedSettingsVersion, snapshot.Version);
                }

                ApplySettingsSnapshot(snapshot.Settings.Audio);
            });
        }
        catch (Exception)
        {
            // Controller disposed or unavailable during teardown.
        }
    }

    private void ArmLevelTestTimeout()
    {
        lock (_syncGate)
        {
            if (!_disposed)
            {
                _levelTestTimeoutTimer.Change(MaxLevelTestDuration, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void DisarmLevelTestTimeout()
    {
        lock (_syncGate)
        {
            if (!_disposed)
            {
                _levelTestTimeoutTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void OnLevelTestTimeoutElapsed()
    {
        if (!_disposed)
        {
            _ = StopLevelTestAsync();
        }
    }

    private void ApplySettingsSnapshot(AudioSettingsModel audio)
    {
        _suppressWrites = true;
        try
        {
            SelectedSource = audio.Source;
            SelectedMicrophoneDeviceId = string.IsNullOrWhiteSpace(audio.DeviceId) ? null : audio.DeviceId.Trim();
            SelectedProcessId = audio.ProcessId;
            SelectedProcessName = string.IsNullOrWhiteSpace(audio.ProcessName) ? null : audio.ProcessName.Trim();
            IncludeChildren = audio.IncludeChildren;
            UpdateSourceSelectionState();
            SyncSelectedMicrophoneOption();
            SyncSelectedProcessState();
            UpdateNoDeviceBannerState();
        }
        finally
        {
            _suppressWrites = false;
        }
    }

    private void ApplyControllerState(AppState state)
    {
        AppIssueCode? code = state.Issue?.Code;
        _controllerReportsAccessDenied = code == AppIssueCode.AudioAccessDenied;
        _controllerReportsDeviceLost = code == AppIssueCode.AudioDeviceLost;
        UpdateNoDeviceBannerState();
    }

    private void UpdateSourceSelectionState()
    {
        for (int i = 0; i < SourceChoices.Count; i++)
        {
            SourceChoices[i].IsSelected = SourceChoices[i].Kind == SelectedSource;
        }

        IsSystemSectionVisible = SelectedSource == AudioSourceKind.System;
        IsMicrophoneSectionVisible = SelectedSource == AudioSourceKind.Microphone;
        IsApplicationSectionVisible = SelectedSource == AudioSourceKind.Application && IsApplicationCaptureSupported;
        ShowSwitchToSystemFix = !IsApplicationCaptureSupported && SelectedSource == AudioSourceKind.Application;
        ShowOpenSettingsFailedNotice = false;
        UpdateNoDeviceBannerState();
    }

    private void ReconcileMicrophoneDevices(IReadOnlyList<AudioDeviceInfo> captureDevices, AudioDeviceInfo? defaultCapture)
    {
        string defaultLabel = defaultCapture is not null
            ? _localizer.Format(ResourceArea, "Device_SystemDefaultOption", defaultCapture.Name)
            : _localizer[ResourceArea, "Device_SystemDefaultUnknown"];

        var desired = new List<(string? Id, string Label, bool IsDefault)>(captureDevices.Count + 1)
        {
            (null, defaultLabel, true),
        };

        for (int i = 0; i < captureDevices.Count; i++)
        {
            desired.Add((captureDevices[i].Id, captureDevices[i].Name, false));
        }

        var desiredIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 1; i < desired.Count; i++)
        {
            desiredIds.Add(desired[i].Id!);
        }

        for (int i = MicrophoneDevices.Count - 1; i >= 0; i--)
        {
            AudioDeviceOptionViewModel existing = MicrophoneDevices[i];
            if (!existing.IsSystemDefault && (existing.DeviceId is null || !desiredIds.Contains(existing.DeviceId)))
            {
                MicrophoneDevices.RemoveAt(i);
            }
        }

        for (int targetIndex = 0; targetIndex < desired.Count; targetIndex++)
        {
            (string? id, string label, bool isDefault) = desired[targetIndex];
            int existingIndex = FindMicrophoneIndex(id, isDefault);
            if (existingIndex < 0)
            {
                MicrophoneDevices.Insert(targetIndex, new AudioDeviceOptionViewModel(id, label, isDefault));
            }
            else
            {
                AudioDeviceOptionViewModel option = MicrophoneDevices[existingIndex];
                if (!string.Equals(option.DisplayName, label, StringComparison.Ordinal))
                {
                    option.DisplayName = label;
                }

                if (existingIndex != targetIndex)
                {
                    MicrophoneDevices.Move(existingIndex, targetIndex);
                }
            }
        }
    }

    private void SyncSelectedMicrophoneOption()
    {
        AudioDeviceOptionViewModel? matched = null;
        bool savedMissing = false;

        if (!string.IsNullOrWhiteSpace(SelectedMicrophoneDeviceId))
        {
            for (int i = 0; i < MicrophoneDevices.Count; i++)
            {
                if (!MicrophoneDevices[i].IsSystemDefault
                    && string.Equals(MicrophoneDevices[i].DeviceId, SelectedMicrophoneDeviceId, StringComparison.OrdinalIgnoreCase))
                {
                    matched = MicrophoneDevices[i];
                    break;
                }
            }

            if (matched is null)
            {
                savedMissing = _captureDeviceCount > 0;
                matched = MicrophoneDevices.Count > 0 ? MicrophoneDevices[0] : null;
            }
        }
        else if (MicrophoneDevices.Count > 0)
        {
            matched = MicrophoneDevices[0];
        }

        bool previousSuppress = _suppressWrites;
        _suppressWrites = true;
        try
        {
            SelectedMicrophoneOption = matched;
            IsSavedMicrophoneMissing = savedMissing;
            for (int i = 0; i < MicrophoneDevices.Count; i++)
            {
                MicrophoneDevices[i].IsSelected = ReferenceEquals(MicrophoneDevices[i], matched);
            }
        }
        finally
        {
            _suppressWrites = previousSuppress;
        }
    }

    private void SyncSelectedProcessState()
    {
        AudioProcessItemViewModel? selected = null;
        if (SelectedProcessId is > 0 || !string.IsNullOrWhiteSpace(SelectedProcessName))
        {
            for (int i = 0; i < ApplicationSessions.Count; i++)
            {
                AudioProcessItemViewModel item = ApplicationSessions[i];
                if (SelectedProcessId is > 0 && item.ProcessId == SelectedProcessId.Value
                    && (string.IsNullOrWhiteSpace(SelectedProcessName)
                        || string.Equals(item.ProcessName, SelectedProcessName, StringComparison.OrdinalIgnoreCase)))
                {
                    selected = item;
                    break;
                }
            }

            if (selected is null && !string.IsNullOrWhiteSpace(SelectedProcessName))
            {
                for (int i = 0; i < ApplicationSessions.Count; i++)
                {
                    if (string.Equals(ApplicationSessions[i].ProcessName, SelectedProcessName, StringComparison.OrdinalIgnoreCase))
                    {
                        selected = ApplicationSessions[i];
                        break;
                    }
                }
            }
        }

        for (int i = 0; i < ApplicationSessions.Count; i++)
        {
            ApplicationSessions[i].IsSelected = ReferenceEquals(ApplicationSessions[i], selected);
        }

        IsSelectedProcessElevated = selected is { IsElevated: true };
        bool hasSavedName = !string.IsNullOrWhiteSpace(SelectedProcessName);
        IsSavedProcessMissing = SelectedSource == AudioSourceKind.Application && hasSavedName && selected is null;
        SavedProcessMissingText = IsSavedProcessMissing
            ? _localizer.Format(ResourceArea, "Process_SelectedMissingHint", SelectedProcessName!)
            : string.Empty;
    }

    private void UpdateNoDeviceBannerState()
    {
        bool accessDenied = SelectedSource == AudioSourceKind.Microphone
            && (_controllerReportsAccessDenied || _monitorReportsAccessDenied);
        bool noRender = SelectedSource == AudioSourceKind.System
            && (_renderDeviceCount == 0 || _controllerReportsDeviceLost || _monitorReportsNoDevice);
        bool noCapture = SelectedSource == AudioSourceKind.Microphone
            && (_captureDeviceCount == 0 || _controllerReportsDeviceLost || _monitorReportsNoDevice);

        IsAccessDenied = accessDenied;
        HasNoDevice = accessDenied || noRender || noCapture;

        if (accessDenied)
        {
            NoDeviceTitle = _localizer[ResourceArea, "Device_AccessDeniedTitle"];
            NoDeviceDetail = _localizer[ResourceArea, "Device_AccessDeniedDetail"];
            NoDeviceFixLabel = _localizer[ResourceArea, "Device_FixOpenPrivacySettings"];
        }
        else if (noCapture)
        {
            NoDeviceTitle = _localizer[ResourceArea, "Device_NoCaptureTitle"];
            NoDeviceDetail = _localizer[ResourceArea, "Device_NoCaptureDetail"];
            NoDeviceFixLabel = _localizer[ResourceArea, "Device_FixOpenSoundSettings"];
        }
        else if (noRender)
        {
            NoDeviceTitle = _localizer[ResourceArea, "Device_NoRenderTitle"];
            NoDeviceDetail = _localizer[ResourceArea, "Device_NoRenderDetail"];
            NoDeviceFixLabel = _localizer[ResourceArea, "Device_FixOpenSoundSettings"];
        }
        else
        {
            NoDeviceTitle = string.Empty;
            NoDeviceDetail = string.Empty;
            NoDeviceFixLabel = string.Empty;
        }
    }

    private void RefreshLocalizedText()
    {
        PageHeading = _localizer[ResourceArea, "Page_Heading"];
        SourceSectionHeading = _localizer[ResourceArea, "Source_SectionHeading"];
        SourceHint = _localizer[ResourceArea, "Source_Hint"];
        ApplicationUnsupportedTitle = _localizer[ResourceArea, "Source_ApplicationUnsupportedTitle"];
        ApplicationUnsupportedDetail = _localizer.Format(
            ResourceArea,
            "Source_ApplicationUnsupportedDetail",
            _processCapability.MinimumSupportedBuild);
        SwitchToSystemActionLabel = _localizer[ResourceArea, "Source_SwitchToSystemAction"];

        DeviceSectionHeading = _localizer[ResourceArea, "Device_SectionHeading"];
        SystemActiveDeviceLabel = _localizer[ResourceArea, "Device_SystemActiveLabel"];
        SystemFollowsDefaultHint = _localizer[ResourceArea, "Device_SystemFollowsDefaultHint"];
        MicrophoneDeviceLabel = _localizer[ResourceArea, "Device_MicrophoneLabel"];
        SavedMicrophoneMissingHint = _localizer[ResourceArea, "Device_SavedMissingHint"];
        RefreshDevicesLabel = _localizer[ResourceArea, "Device_RefreshAction"];
        OpenSettingsFailedText = _localizer[ResourceArea, "Device_FixOpenSettingsFailed"];

        ProcessSectionHeading = _localizer[ResourceArea, "Process_SectionHeading"];
        ProcessHint = _localizer[ResourceArea, "Process_Hint"];
        RefreshProcessesLabel = _localizer[ResourceArea, "Process_RefreshAction"];
        IncludeChildrenLabel = _localizer[ResourceArea, "Process_IncludeChildrenLabel"];
        IncludeChildrenHint = _localizer[ResourceArea, "Process_IncludeChildrenHint"];
        ProcessEmptyTitle = _localizer[ResourceArea, "Process_EmptyTitle"];
        ProcessEmptyDetail = _localizer[ResourceArea, "Process_EmptyDetail"];
        ProcessElevatedHint = _localizer[ResourceArea, "Process_ElevatedHint"];

        MeterSectionHeading = _localizer[ResourceArea, "Meter_SectionHeading"];
        MeterHint = _localizer[ResourceArea, "Meter_Hint"];

        for (int i = 0; i < SourceChoices.Count; i++)
        {
            AudioSourceOptionViewModel option = SourceChoices[i];
            (string labelKey, string descKey) = option.Kind switch
            {
                AudioSourceKind.System => ("Source_System", "Source_SystemDescription"),
                AudioSourceKind.Microphone => ("Source_Microphone", "Source_MicrophoneDescription"),
                _ => ("Source_Application", "Source_ApplicationDescription"),
            };

            option.Label = _localizer[ResourceArea, labelKey];
            option.Description = _localizer[ResourceArea, descKey];
        }

        if (MicrophoneDevices.Count > 0 && MicrophoneDevices[0].IsSystemDefault)
        {
            MicrophoneDevices[0].DisplayName = _defaultCaptureDevice is not null
                ? _localizer.Format(ResourceArea, "Device_SystemDefaultOption", _defaultCaptureDevice.Name)
                : _localizer[ResourceArea, "Device_SystemDefaultUnknown"];
        }

        string activeText = _localizer[ResourceArea, "Process_StateActive"];
        string inactiveText = _localizer[ResourceArea, "Process_StateInactive"];
        string elevatedBadge = _localizer[ResourceArea, "Process_ElevatedBadge"];
        for (int i = 0; i < ApplicationSessions.Count; i++)
        {
            AudioProcessItemViewModel row = ApplicationSessions[i];
            row.StatusLabel = row.IsActive ? activeText : inactiveText;
            row.ElevatedBadgeLabel = elevatedBadge;
        }

        if (IsSavedProcessMissing && !string.IsNullOrWhiteSpace(SelectedProcessName))
        {
            SavedProcessMissingText = _localizer.Format(ResourceArea, "Process_SelectedMissingHint", SelectedProcessName);
        }

        UpdateNoDeviceBannerState();
        LevelMeter.RefreshLocalizedText();
    }

    private void ApplyMonitorFailure(AudioLevelMonitorFailure failure)
    {
        DisarmLevelTestTimeout();
        LevelMeter.SetError(failure);
        _dispatcher.InvokeAsync(() =>
        {
            if (_disposed)
            {
                return;
            }

            _monitorReportsAccessDenied = failure == AudioLevelMonitorFailure.AccessDenied;
            _monitorReportsNoDevice = failure == AudioLevelMonitorFailure.NoDevice;
            UpdateNoDeviceBannerState();
        });
    }

    private void OnMonitorSampleReceived(AudioLevelSample sample)
    {
        if (!_disposed)
        {
            LevelMeter.PushSample(sample);
        }
    }

    private void OnMonitorFailed(AudioLevelMonitorFailure failure)
    {
        if (!_disposed)
        {
            ApplyMonitorFailure(failure);
        }
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) =>
        ApplyCultureChanged(e);

    private void OnControllerSettingsChanged(SettingsSnapshot snapshot)
    {
        lock (_syncGate)
        {
            if (_disposed || snapshot.Version <= _appliedSettingsVersion)
            {
                return;
            }

            if (_inFlightWriteCount > 0)
            {
                if (_deferredExternalSnapshot is null || snapshot.Version > _deferredExternalSnapshot.Version)
                {
                    _deferredExternalSnapshot = snapshot;
                }

                return;
            }

            _appliedSettingsVersion = snapshot.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || snapshot.Version < _appliedSettingsVersion || _inFlightWriteCount > 0)
                {
                    return;
                }
            }

            ApplySettingsSnapshot(snapshot.Settings.Audio);
        });
    }

    private void OnControllerStateChanged(AppState state)
    {
        lock (_syncGate)
        {
            if (_disposed || state.Version <= _appliedStateVersion)
            {
                return;
            }

            _appliedStateVersion = state.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_syncGate)
            {
                if (_disposed || state.Version < _appliedStateVersion)
                {
                    return;
                }
            }

            ApplyControllerState(state);
        });
    }

    private int FindMicrophoneIndex(string? deviceId, bool isDefault)
    {
        for (int i = 0; i < MicrophoneDevices.Count; i++)
        {
            if (isDefault && MicrophoneDevices[i].IsSystemDefault)
            {
                return i;
            }

            if (!isDefault && !MicrophoneDevices[i].IsSystemDefault
                && string.Equals(MicrophoneDevices[i].DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private int FindSessionIndex(int processId)
    {
        for (int i = 0; i < ApplicationSessions.Count; i++)
        {
            if (ApplicationSessions[i].ProcessId == processId)
            {
                return i;
            }
        }

        return -1;
    }

    private void DisposeMonitorNonBlocking()
    {
        try
        {
            Task stopTask = _levelMonitor.StopAsync();
            if (stopTask.IsCompleted)
            {
                _ = DisposeMonitorAsync(_levelMonitor);
                return;
            }

            _ = stopTask.ContinueWith(
                static (_, state) => _ = DisposeMonitorAsync((IAudioLevelMonitor)state!),
                _levelMonitor,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
        catch (Exception)
        {
            _ = DisposeMonitorAsync(_levelMonitor);
        }
    }

    private static async Task DisposeMonitorAsync(IAudioLevelMonitor monitor)
    {
        try
        {
            await monitor.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Never let disposal exceptions escape to the thread pool.
        }
    }
}
