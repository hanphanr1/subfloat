using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>Progressive silence auto-hide stages for the overlay.</summary>
public enum SilenceAutoHideStage
{
    /// <summary>Speech is active (or auto-hide is off): captions and background plate follow normal visibility.</summary>
    Active = 0,

    /// <summary>Background plate smoothly hides first during silence while text stays legible via outline/shadow.</summary>
    PlateHidden = 1,

    /// <summary>Silence threshold reached: captions smoothly fade out and the silence timer is disarmed (0% idle CPU).</summary>
    Hidden = 2,
}

/// <summary>
/// Event-driven one-shot silence auto-hide controller backed by a single <see cref="TimeProvider"/> timer.
/// Zero polling timers: when disabled (<c>0 s</c>), empty, or already <see cref="SilenceAutoHideStage.Hidden"/>,
/// no timer is armed. Thread-safe; invokes the change callback outside locks.
/// </summary>
public sealed class OverlaySilenceAutoHide : IDisposable
{
    /// <summary>Fraction of the silence window at which the background plate hides before captions fade out.</summary>
    public const double PlateHideFraction = 0.65;

    private readonly Lock _gate = new();
    private readonly ITimer _timer;
    private readonly Action _onStageChanged;

    private int _silenceSeconds = SettingsLimits.DefaultAutoHideSilenceSeconds;
    private SilenceAutoHideStage _stage = SilenceAutoHideStage.Active;
    private bool _hasVisibleCaptions;
    private bool _disposed;

    public OverlaySilenceAutoHide(TimeProvider timeProvider, Action onStageChanged)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _onStageChanged = onStageChanged ?? throw new ArgumentNullException(nameof(onStageChanged));
        _timer = timeProvider.CreateTimer(
            static state => ((OverlaySilenceAutoHide)state!).OnTimerElapsed(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    public SilenceAutoHideStage Stage
    {
        get
        {
            lock (_gate)
            {
                return _stage;
            }
        }
    }

    public int SilenceSeconds
    {
        get
        {
            lock (_gate)
            {
                return _silenceSeconds;
            }
        }
    }

    public static TimeSpan PlateHideDelay(int silenceSeconds)
    {
        int clamped = NormalizeSeconds(silenceSeconds);
        if (clamped <= 0)
        {
            return Timeout.InfiniteTimeSpan;
        }

        double ms = Math.Round(clamped * 1000.0 * PlateHideFraction, MidpointRounding.AwayFromZero);
        return TimeSpan.FromMilliseconds(Math.Max(1.0, ms));
    }

    public static TimeSpan CaptionsFadeRemainder(int silenceSeconds)
    {
        int clamped = NormalizeSeconds(silenceSeconds);
        if (clamped <= 0)
        {
            return Timeout.InfiniteTimeSpan;
        }

        TimeSpan total = TimeSpan.FromSeconds(clamped);
        TimeSpan first = PlateHideDelay(clamped);
        TimeSpan remainder = total - first;
        return remainder > TimeSpan.Zero ? remainder : TimeSpan.FromMilliseconds(1);
    }

    /// <summary>Updates the silence duration (<c>0</c> = off, or <c>2–30 s</c>). Returns true if <see cref="Stage"/> changed.</summary>
    public bool Configure(int silenceSeconds)
    {
        int normalized = NormalizeSeconds(silenceSeconds);
        bool stageChanged;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (_silenceSeconds == normalized)
            {
                return false;
            }

            _silenceSeconds = normalized;
            SilenceAutoHideStage previous = _stage;
            _stage = SilenceAutoHideStage.Active;
            stageChanged = _stage != previous;

            if (_silenceSeconds > 0 && _hasVisibleCaptions)
            {
                _timer.Change(PlateHideDelay(_silenceSeconds), Timeout.InfiniteTimeSpan);
            }
            else
            {
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        return stageChanged;
    }

    /// <summary>
    /// Records live caption or status activity, waking immediately to <see cref="SilenceAutoHideStage.Active"/>.
    /// Arms the one-shot silence countdown only while captions are visible and auto-hide is enabled.
    /// Returns true if <see cref="Stage"/> changed.
    /// </summary>
    public bool NotifyActivity(bool hasVisibleCaptions)
    {
        bool stageChanged;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            _hasVisibleCaptions = hasVisibleCaptions;
            SilenceAutoHideStage previous = _stage;
            _stage = SilenceAutoHideStage.Active;
            stageChanged = _stage != previous;

            if (_silenceSeconds > 0 && hasVisibleCaptions)
            {
                _timer.Change(PlateHideDelay(_silenceSeconds), Timeout.InfiniteTimeSpan);
            }
            else
            {
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        return stageChanged;
    }

    /// <summary>Disarms the timer and returns to <see cref="SilenceAutoHideStage.Active"/> (e.g. captions stopped).</summary>
    public bool Reset() => NotifyActivity(hasVisibleCaptions: false);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _hasVisibleCaptions = false;
            _stage = SilenceAutoHideStage.Active;
        }

        _timer.Dispose();
    }

    private void OnTimerElapsed()
    {
        bool notify = false;
        lock (_gate)
        {
            if (_disposed || _silenceSeconds <= 0 || !_hasVisibleCaptions)
            {
                return;
            }

            if (_stage == SilenceAutoHideStage.Active)
            {
                _stage = SilenceAutoHideStage.PlateHidden;
                _timer.Change(CaptionsFadeRemainder(_silenceSeconds), Timeout.InfiniteTimeSpan);
                notify = true;
            }
            else if (_stage == SilenceAutoHideStage.PlateHidden)
            {
                _stage = SilenceAutoHideStage.Hidden;
                _timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                notify = true;
            }
        }

        if (notify)
        {
            _onStageChanged();
        }
    }

    private static int NormalizeSeconds(int value) => value switch
    {
        <= SettingsLimits.AutoHideSilenceOff => SettingsLimits.AutoHideSilenceOff,
        < SettingsLimits.MinAutoHideSilenceSeconds => SettingsLimits.MinAutoHideSilenceSeconds,
        > SettingsLimits.MaxAutoHideSilenceSeconds => SettingsLimits.MaxAutoHideSilenceSeconds,
        _ => value,
    };
}
