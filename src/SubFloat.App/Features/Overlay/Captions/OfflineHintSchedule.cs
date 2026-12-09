namespace SubFloat.App.Features.Overlay.Captions;

/// <summary>
/// When the overlay shows the offline-translation hint: once per app run, from the first time it applies, for
/// <see cref="Duration"/>, and never after it stops applying.
/// </summary>
/// <remarks>
/// One one-shot <see cref="ITimer"/> exists only while the hint shows, so idle cost is zero. Thread-safe;
/// <paramref name="expired"/> runs on the timer thread, outside the lock.
/// </remarks>
internal sealed class OfflineHintSchedule(TimeProvider time, Action expired) : IDisposable
{
    public static readonly TimeSpan Duration = TimeSpan.FromSeconds(8);

    private readonly TimeProvider _time = time ?? throw new ArgumentNullException(nameof(time));
    private readonly Action _expired = expired ?? throw new ArgumentNullException(nameof(expired));
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private bool _used;
    private bool _visible;
    private bool _disposed;

    public bool IsVisible
    {
        get
        {
            lock (_gate)
            {
                return _visible;
            }
        }
    }

    internal bool IsTimerArmed
    {
        get
        {
            lock (_gate)
            {
                return _timer is not null;
            }
        }
    }

    /// <summary>Whether the hint applies now. Returns <see cref="IsVisible"/>.</summary>
    public bool Update(bool applies)
    {
        ITimer? stopped = null;
        bool visible;
        lock (_gate)
        {
            if (_disposed)
            {
                return false;
            }

            if (applies && !_used)
            {
                _used = true;
                _visible = true;
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                _timer = _time.CreateTimer(static state => ((OfflineHintSchedule)state!).OnExpired(), this, Duration, Timeout.InfiniteTimeSpan);
            }
            else if (!applies && _visible)
            {
                _visible = false;
                stopped = _timer;
                _timer = null;
            }

            visible = _visible;
        }

        stopped?.Dispose();
        return visible;
    }

    public void Dispose()
    {
        ITimer? stopped;
        lock (_gate)
        {
            _disposed = true;
            _visible = false;
            stopped = _timer;
            _timer = null;
        }

        stopped?.Dispose();
    }

    private void OnExpired()
    {
        ITimer? stopped;
        lock (_gate)
        {
            if (!_visible)
            {
                return;
            }

            _visible = false;
            stopped = _timer;
            _timer = null;
        }

        stopped?.Dispose();
        try
        {
            _expired();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The hint is cosmetic: a failing subscriber never escapes to the timer thread.
        }
    }
}
