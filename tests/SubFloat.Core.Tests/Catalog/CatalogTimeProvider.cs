using System.Diagnostics;

namespace SubFloat.Core.Tests.Catalog;

/// <summary>
/// Deterministic fake <see cref="TimeProvider"/> that controls both UTC wall time and high-resolution timestamps,
/// firing due timers synchronously inside <see cref="Advance"/> and tracking active timers so tests can assert
/// zero idle timers.
/// </summary>
internal sealed class CatalogTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<CatalogTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private TimeSpan _wallClockOffset;
    private long _timestampTicks;
    private TaskCompletionSource? _timerRegistered;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public int ActiveTimerCount
    {
        get
        {
            lock (_gate)
            {
                return _timers.Count(timer => timer.DueAt is not null);
            }
        }
    }

    public int TotalTimersCreated { get; private set; }

    public IReadOnlyList<TimeSpan> ScheduledDelays
    {
        get
        {
            lock (_gate)
            {
                return _scheduledDelays.ToArray();
            }
        }
    }

    private readonly List<TimeSpan> _scheduledDelays = [];

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now + _wallClockOffset;
        }
    }

    /// <summary>
    /// Steps only the reported wall clock (e.g. an NTP or manual clock change); timers and
    /// <see cref="GetTimestamp"/> keep running monotonically.
    /// </summary>
    public void ShiftWallClock(TimeSpan offset)
    {
        lock (_gate)
        {
            _wallClockOffset += offset;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _timestampTicks;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new CatalogTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
            TotalTimersCreated++;
        }

        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// Waits until an active timer with the exact <paramref name="expectedDueTime"/> is armed.
    /// Fails fast if <paramref name="observedTask"/> finishes before the timer appears or if the bounded timeout elapses.
    /// </summary>
    public async Task WaitForActiveTimerWithDelayAsync(
        TimeSpan expectedDueTime,
        CancellationToken cancellationToken = default,
        Task? observedTask = null)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

        while (true)
        {
            Task waitTask;
            lock (_gate)
            {
                if (_timers.Any(t => t.DueAt is not null && t.LastDueTime == expectedDueTime))
                {
                    return;
                }

                _timerRegistered ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _timerRegistered.Task;
            }

            if (observedTask is not null)
            {
                Task completed = await Task.WhenAny(waitTask, observedTask).WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                if (ReferenceEquals(completed, observedTask))
                {
                    await observedTask.ConfigureAwait(false);
                    throw new InvalidOperationException(
                        $"Observed task completed before expected timer ({expectedDueTime}) was armed.");
                }
            }
            else
            {
                await waitTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Advances virtual time by <paramref name="duration"/> and fires all due timers in chronological order.</summary>
    public void Advance(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);

        DateTimeOffset target;
        lock (_gate)
        {
            target = _now + duration;
        }

        while (true)
        {
            CatalogTimer? next;
            lock (_gate)
            {
                next = _timers.Where(t => t.DueAt <= target).MinBy(t => t.DueAt);
                if (next is null)
                {
                    TimeSpan remaining = target - _now;
                    _now = target;
                    _timestampTicks += remaining.Ticks;
                    return;
                }

                TimeSpan step = next.DueAt!.Value - _now;
                _now = next.DueAt.Value;
                _timestampTicks += step.Ticks;
                next.DueAt = next.Period == Timeout.InfiniteTimeSpan ? null : _now + next.Period;
            }

            next.Fire();
        }
    }

    private void OnTimerArmed(TimeSpan dueTime)
    {
        TaskCompletionSource? signal = null;
        lock (_gate)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                _scheduledDelays.Add(dueTime);
                signal = _timerRegistered;
                _timerRegistered = null;
            }
        }

        signal?.TrySetResult();
    }

    private sealed class CatalogTimer(CatalogTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; set; }

        public TimeSpan LastDueTime { get; private set; } = Timeout.InfiniteTimeSpan;

        public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                LastDueTime = dueTime;
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                Period = period;
            }

            owner.OnTimerArmed(dueTime);
            return true;
        }

        public void Fire() => callback(state);

        public void Dispose()
        {
            lock (owner._gate)
            {
                DueAt = null;
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
