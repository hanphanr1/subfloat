using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SubFloat.App.Features.Shell;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>
/// View model for the compositor-only audio level meter (<c>ScaleTransform.ScaleX</c>, zero layout animation).
/// Uses a <see cref="TimeProvider"/> decay timer that arms ONLY while the bar or peak indicator is above zero and
/// immediately disarms at zero so idle CPU is 0 %.
/// </summary>
public sealed partial class AudioLevelMeterViewModel : ObservableObject, IDisposable
{
    private const string Area = AudioSettingsViewModel.ResourceArea;
    private static readonly TimeSpan DecayTickInterval = TimeSpan.FromMilliseconds(33);
    private static readonly TimeSpan PeakHoldDuration = TimeSpan.FromMilliseconds(450);
    private static readonly TimeSpan SignalSilentThreshold = TimeSpan.FromMilliseconds(1200);
    private const double LevelDecayPerSecond = 1.8;
    private const double PeakDecayPerSecond = 1.0;
    private const double ZeroEpsilon = 0.002;

    private readonly Localizer _localizer;
    private readonly IUiDispatcher _dispatcher;
    private readonly TimeProvider _timeProvider;
    private readonly ITimer _decayTimer;
    private readonly Lock _gate = new();

    private long _appliedCultureVersion;
    private long _lastTickTimestamp;
    private long _lastSignalTimestamp;
    private long _peakHoldTimestamp;
    private double _currentLevel;
    private double _currentPeak;
    private double _currentDb = AudioMeterMath.DefaultFloorDb;
    private bool _timerArmed;
    private bool _isClippingState;
    private bool _isActiveState;
    private AudioLevelMonitorFailure _errorState = AudioLevelMonitorFailure.None;
    private bool _disposed;

    public AudioLevelMeterViewModel(
        Localizer localizer,
        IUiDispatcher dispatcher,
        TimeProvider? timeProvider = null)
    {
        _localizer = localizer ?? throw new ArgumentNullException(nameof(localizer));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _timeProvider = timeProvider ?? TimeProvider.System;

        _decayTimer = _timeProvider.CreateTimer(
            static state => ((AudioLevelMeterViewModel)state!).OnDecayTick(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);

        RefreshLocalizedText();
        _localizer.CultureChanged += OnLocalizerCultureChanged;
    }

    /// <summary>Normalized meter fill [0, 1] bound directly to <c>ScaleTransform.ScaleX</c> (zero layout pass).</summary>
    [ObservableProperty]
    private double _scaleX;

    /// <summary>Normalized peak-hold marker [0, 1] bound directly to <c>ScaleTransform.ScaleX</c>.</summary>
    [ObservableProperty]
    private double _peakScaleX;

    [ObservableProperty]
    private double _levelDb = AudioMeterMath.DefaultFloorDb;

    [ObservableProperty]
    private string _levelDisplayText = "0 %";

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private bool _isClipping;

    [ObservableProperty]
    private bool _hasError;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _toggleActionLabel = string.Empty;

    public void SetActive(bool active)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _isActiveState = active;
            _errorState = AudioLevelMonitorFailure.None;
            if (!active)
            {
                ResetMeterLocked();
            }
            else
            {
                _lastSignalTimestamp = 0;
            }
        }

        PublishSnapshotToUi();
    }

    public void SetError(AudioLevelMonitorFailure failure)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _isActiveState = false;
            _errorState = failure;
            ResetMeterLocked();
        }

        PublishSnapshotToUi();
    }

    public void PushPcmSamples(ReadOnlySpan<float> samples) =>
        PushSample(AudioMeterMath.ComputeRmsAndPeak(samples));

    public void PushSample(AudioLevelSample sample)
    {
        double rmsNorm = AudioMeterMath.LinearToNormalized(sample.Rms);
        double peakNorm = AudioMeterMath.LinearToNormalized(sample.Peak);
        double db = AudioMeterMath.LinearToDecibels(sample.Rms);
        bool clipping = float.IsFinite(sample.Peak) && sample.Peak >= AudioMeterMath.ClippingThreshold;

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            long now = _timeProvider.GetTimestamp();
            _lastTickTimestamp = now;

            if (rmsNorm > ZeroEpsilon || peakNorm > ZeroEpsilon)
            {
                _lastSignalTimestamp = now;
            }

            if (rmsNorm >= _currentLevel)
            {
                _currentLevel = rmsNorm;
            }
            else
            {
                // Gentle smoothing when consecutive samples arrive faster than decay ticks.
                _currentLevel = Math.Max(rmsNorm, (_currentLevel * 0.7) + (rmsNorm * 0.3));
            }

            if (peakNorm >= _currentPeak)
            {
                _currentPeak = peakNorm;
                _peakHoldTimestamp = now;
            }

            _currentDb = db;
            _isClippingState = clipping;
            _errorState = AudioLevelMonitorFailure.None;

            if ((_currentLevel > ZeroEpsilon || _currentPeak > ZeroEpsilon) && !_timerArmed)
            {
                _timerArmed = true;
                _decayTimer.Change(DecayTickInterval, DecayTickInterval);
            }
        }

        PublishSnapshotToUi();
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _errorState = AudioLevelMonitorFailure.None;
            ResetMeterLocked();
        }

        PublishSnapshotToUi();
    }

    public void ApplyCultureChanged(CultureChangedEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);
        lock (_gate)
        {
            if (_disposed || e.Version <= _appliedCultureVersion)
            {
                return;
            }

            _appliedCultureVersion = e.Version;
        }

        _dispatcher.InvokeAsync(() =>
        {
            lock (_gate)
            {
                if (_disposed || e.Version < _appliedCultureVersion)
                {
                    return;
                }
            }

            RefreshLocalizedText();
        });
    }

    public void RefreshLocalizedText()
    {
        bool active;
        bool clipping;
        AudioLevelMonitorFailure error;
        bool hasRecentSignal;

        lock (_gate)
        {
            active = _isActiveState;
            clipping = _isClippingState;
            error = _errorState;
            hasRecentSignal = _currentLevel > ZeroEpsilon
                || (_lastSignalTimestamp != 0 && _timeProvider.GetElapsedTime(_lastSignalTimestamp) < SignalSilentThreshold);
        }

        ToggleActionLabel = _localizer[Area, active ? "Meter_StopAction" : "Meter_StartAction"];
        StatusText = FormatStatusText(active, clipping, hasRecentSignal, error);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timerArmed = false;
            _decayTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        _decayTimer.Dispose();
        _localizer.CultureChanged -= OnLocalizerCultureChanged;
    }

    private void OnDecayTick()
    {
        bool shouldPublish = false;
        lock (_gate)
        {
            if (_disposed || !_timerArmed)
            {
                return;
            }

            long now = _timeProvider.GetTimestamp();
            double dtSeconds = _lastTickTimestamp == 0
                ? DecayTickInterval.TotalSeconds
                : Math.Clamp(_timeProvider.GetElapsedTime(_lastTickTimestamp, now).TotalSeconds, 0.0, 0.5);
            _lastTickTimestamp = now;

            if (_currentLevel > 0.0)
            {
                _currentLevel = Math.Max(0.0, _currentLevel - (LevelDecayPerSecond * dtSeconds));
                if (_currentLevel <= ZeroEpsilon)
                {
                    _currentLevel = 0.0;
                    _currentDb = AudioMeterMath.DefaultFloorDb;
                    _isClippingState = false;
                }
                else
                {
                    _currentDb = AudioMeterMath.DefaultFloorDb + (_currentLevel * -AudioMeterMath.DefaultFloorDb);
                }

                shouldPublish = true;
            }

            if (_currentPeak > 0.0)
            {
                bool holdExpired = _peakHoldTimestamp == 0
                    || _timeProvider.GetElapsedTime(_peakHoldTimestamp, now) >= PeakHoldDuration;
                if (holdExpired)
                {
                    _currentPeak = Math.Max(0.0, _currentPeak - (PeakDecayPerSecond * dtSeconds));
                    if (_currentPeak <= ZeroEpsilon)
                    {
                        _currentPeak = 0.0;
                    }

                    shouldPublish = true;
                }
            }

            if (_currentLevel <= 0.0 && _currentPeak <= 0.0)
            {
                _timerArmed = false;
                _decayTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                shouldPublish = true;
            }
        }

        if (shouldPublish)
        {
            PublishSnapshotToUi();
        }
    }

    private void ResetMeterLocked()
    {
        _currentLevel = 0.0;
        _currentPeak = 0.0;
        _currentDb = AudioMeterMath.DefaultFloorDb;
        _isClippingState = false;
        _lastSignalTimestamp = 0;
        _peakHoldTimestamp = 0;
        if (_timerArmed)
        {
            _timerArmed = false;
            _decayTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }

    private void PublishSnapshotToUi()
    {
        _dispatcher.InvokeAsync(() =>
        {
            double level;
            double peak;
            double db;
            bool active;
            bool clipping;
            AudioLevelMonitorFailure error;
            bool hasRecentSignal;

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                level = _currentLevel;
                peak = _currentPeak;
                db = _currentDb;
                active = _isActiveState;
                clipping = _isClippingState;
                error = _errorState;
                hasRecentSignal = level > ZeroEpsilon
                    || (_lastSignalTimestamp != 0 && _timeProvider.GetElapsedTime(_lastSignalTimestamp) < SignalSilentThreshold);
            }

            ScaleX = level;
            PeakScaleX = peak;
            LevelDb = db;
            int percent = (int)Math.Round(level * 100.0, MidpointRounding.AwayFromZero);
            LevelDisplayText = string.Format(CultureInfo.InvariantCulture, "{0} %", percent);
            IsActive = active;
            IsClipping = clipping;
            HasError = error != AudioLevelMonitorFailure.None;
            ToggleActionLabel = _localizer[Area, active ? "Meter_StopAction" : "Meter_StartAction"];
            StatusText = FormatStatusText(active, clipping, hasRecentSignal, error);
        });
    }

    private string FormatStatusText(bool active, bool clipping, bool hasRecentSignal, AudioLevelMonitorFailure error)
    {
        if (error != AudioLevelMonitorFailure.None)
        {
            string reasonKey = error switch
            {
                AudioLevelMonitorFailure.NoDevice => "Meter_ErrorNoDevice",
                AudioLevelMonitorFailure.AccessDenied => "Meter_ErrorAccessDenied",
                AudioLevelMonitorFailure.NoProcessSelected => "Meter_ErrorNoProcessSelected",
                AudioLevelMonitorFailure.ElevatedProcess => "Meter_ErrorElevatedProcess",
                AudioLevelMonitorFailure.Unsupported => "Meter_ErrorUnsupported",
                _ => "Meter_ErrorGeneric",
            };

            return _localizer.Format(Area, "Meter_StatusError", _localizer[Area, reasonKey]);
        }

        if (!active)
        {
            return _localizer[Area, "Meter_StatusIdle"];
        }

        if (clipping)
        {
            return _localizer[Area, "Meter_StatusClipping"];
        }

        return _localizer[Area, hasRecentSignal ? "Meter_StatusMeasuring" : "Meter_StatusSilent"];
    }

    private void OnLocalizerCultureChanged(object? sender, CultureChangedEventArgs e) =>
        ApplyCultureChanged(e);
}
