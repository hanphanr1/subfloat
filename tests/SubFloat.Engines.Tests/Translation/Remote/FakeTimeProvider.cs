namespace SubFloat.Engines.Tests.Translation.Remote;

/// <summary>
/// Deterministic <see cref="TimeProvider"/> for unit tests. Advances only when <see cref="Advance"/> is called,
/// exposing active timer inspection and async waiters so fake-time tests never poll or sleep on the real clock.
/// </summary>
internal sealed class FakeTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private readonly List<TimerWaiter> _waiters = [];
    private DateTimeOffset _now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public int ActiveTimerCount
    {
        get
        {
            lock (_gate)
            {
                int count = 0;
                foreach (FakeTimer timer in _timers)
                {
                    if (timer.DueAt is not null)
                    {
                        count++;
                    }
                }

                return count;
            }
        }
    }

    public TimeSpan? NextDueDelay
    {
        get
        {
            lock (_gate)
            {
                DateTimeOffset? earliest = null;
                foreach (FakeTimer timer in _timers)
                {
                    if (timer.DueAt is { } due && (earliest is null || due < earliest.Value))
                    {
                        earliest = due;
                    }
                }

                return earliest is { } target ? target - _now : null;
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp()
    {
        lock (_gate)
        {
            return _now.UtcTicks;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_gate)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public Task WaitForActiveTimerAsync(
        Func<TimeSpan, bool>? delayPredicate = null,
        CancellationToken cancellationToken = default)
    {
        TaskCompletionSource tcs;
        lock (_gate)
        {
            if (HasMatchingActiveTimerLocked(delayPredicate))
            {
                return Task.CompletedTask;
            }

            tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add(new TimerWaiter(delayPredicate, tcs));
        }

        if (!cancellationToken.CanBeCanceled)
        {
            return tcs.Task;
        }

        return WaitWithCancellationAsync(tcs, cancellationToken);
    }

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
            FakeTimer? next = null;
            lock (_gate)
            {
                foreach (FakeTimer timer in _timers)
                {
                    if (timer.DueAt is { } due && due <= target && (next is null || due < next.DueAt!.Value))
                    {
                        next = timer;
                    }
                }

                if (next is null)
                {
                    _now = target;
                    return;
                }

                _now = next.DueAt!.Value;
                next.DueAt = next.Period == Timeout.InfiniteTimeSpan || next.Period <= TimeSpan.Zero
                    ? null
                    : _now + next.Period;
            }

            next.Fire();
        }
    }

    private bool HasMatchingActiveTimerLocked(Func<TimeSpan, bool>? delayPredicate)
    {
        foreach (FakeTimer timer in _timers)
        {
            if (timer.DueAt is not { } due)
            {
                continue;
            }

            TimeSpan delay = due - _now;
            if (delayPredicate is null || delayPredicate(delay))
            {
                return true;
            }
        }

        return false;
    }

    private void NotifyWaitersLocked()
    {
        for (int i = _waiters.Count - 1; i >= 0; i--)
        {
            TimerWaiter waiter = _waiters[i];
            if (HasMatchingActiveTimerLocked(waiter.DelayPredicate))
            {
                _waiters.RemoveAt(i);
                waiter.Completion.TrySetResult();
            }
        }
    }

    private static async Task WaitWithCancellationAsync(TaskCompletionSource tcs, CancellationToken cancellationToken)
    {
        using CancellationTokenRegistration registration = cancellationToken.Register(
            static state => ((TaskCompletionSource)state!).TrySetCanceled(),
            tcs);
        await tcs.Task.ConfigureAwait(false);
    }

    private readonly record struct TimerWaiter(Func<TimeSpan, bool>? DelayPredicate, TaskCompletionSource Completion);

    private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset? DueAt { get; set; }

        public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._gate)
            {
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                Period = period;
                if (DueAt is not null)
                {
                    owner.NotifyWaitersLocked();
                }
            }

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
