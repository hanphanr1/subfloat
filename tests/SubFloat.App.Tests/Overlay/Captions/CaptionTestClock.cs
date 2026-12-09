namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>A clock the test advances by hand; one-shot timers fire synchronously when their due time passes.</summary>
internal sealed class CaptionTestClock : TimeProvider
{
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

    public int ActiveTimers => _timers.Count(static t => t.DueAt.HasValue);

    public override DateTimeOffset GetUtcNow() => _now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        _timers.Add(timer);
        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        DateTimeOffset target = _now + by;
        while (true)
        {
            ManualTimer? next = null;
            foreach (ManualTimer timer in _timers)
            {
                if (timer.DueAt is { } due && due <= target && (next is null || due < next.DueAt))
                {
                    next = timer;
                }
            }

            if (next is null)
            {
                break;
            }

            _now = next.DueAt!.Value > _now ? next.DueAt.Value : _now;
            next.Fire();
        }

        _now = target;
    }

    private sealed class ManualTimer(CaptionTestClock clock, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock._now + dueTime;
            return true;
        }

        public void Fire()
        {
            DueAt = null;
            callback(state);
        }

        public void Dispose()
        {
            DueAt = null;
            clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
