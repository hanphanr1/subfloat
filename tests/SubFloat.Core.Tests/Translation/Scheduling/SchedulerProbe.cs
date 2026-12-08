using System.Threading.Channels;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Translation.Scheduling;

internal sealed class SchedulerProbe : IAsyncDisposable
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);
    private readonly Channel<Notice> _notices = Channel.CreateUnbounded<Notice>();
    private readonly Channel<TranslationRequest> _starts = Channel.CreateUnbounded<TranslationRequest>();

    public SchedulerProbe(TranslatorKind kind = TranslatorKind.Local, bool partials = true, int concurrency = 2,
        Func<TranslationRequest, CancellationToken, Task>? gate = null, Glossary? glossary = null,
        TimeSpan? requestDeadline = null, bool coalesceFinals = false)
    {
        Translator = new FakeTranslator(new(kind, partials, concurrency), Clock);
        Translator.SetDelayGate((request, token) =>
        {
            Task wait = gate?.Invoke(request, token) ?? Task.CompletedTask;
            _starts.Writer.TryWrite(request);
            return wait;
        });
        Scheduler = new TranslationScheduler(Translator, "vi", glossary, Clock, requestDeadline, coalesceFinals: coalesceFinals);
        Scheduler.TranslationUpdated += update =>
            _notices.Writer.TryWrite(new Notice(update.SegmentId, update.Text, update.IsFinal, null));
        Scheduler.TranslationUnavailable += unavailable =>
            _notices.Writer.TryWrite(new Notice(unavailable.SegmentId, null, unavailable.IsFinal, unavailable.Reason));
    }

    public ClockForScheduler Clock { get; } = new();
    public FakeTranslator Translator { get; }
    public TranslationScheduler Scheduler { get; }

    public void Final(int id, string text, string? language = "en") =>
        Scheduler.OnFinal(id, text, TimeSpan.Zero, TimeSpan.FromSeconds(1), language);

    public void Partial(int id, string text, string? language = "en") => Scheduler.OnPartial(id, text, language);

    public Task<TranslationRequest> Started() => Within(_starts.Reader.ReadAsync().AsTask());

    public Task<Notice> Next() => Within(_notices.Reader.ReadAsync().AsTask());

    public bool HasNotice => _notices.Reader.TryPeek(out _);

    public async ValueTask DisposeAsync() => await Within(Scheduler.DisposeAsync().AsTask());

    public static Task Within(Task task) => task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

    public static Task<T> Within<T>(Task<T> task) => task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

    public static TaskCompletionSource Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal readonly record struct Notice(int Id, string? Text, bool IsFinal, TranslationUnavailableReason? Reason);

    internal sealed class ClockForScheduler : TimeProvider
    {
        private readonly Lock _gate = new();
        private readonly ManualTimeProvider _clock = new();
        private readonly List<(TimeSpan? Expected, TaskCompletionSource Waiter)> _dueWaiters = [];
        private readonly List<(TimeSpan MaxDue, TaskCompletionSource Waiter)> _maxDueWaiters = [];
        private readonly List<(int AfterCount, TaskCompletionSource Waiter)> _changeWaiters = [];
        private TimeSpan? _currentDue;
        private int _timerChanges;

        public int ActiveTimers => _clock.ActiveTimers;

        public int TimerChanges
        {
            get
            {
                lock (_gate)
                {
                    return _timerChanges;
                }
            }
        }

        public TimeSpan? CurrentDue
        {
            get
            {
                lock (_gate)
                {
                    return _currentDue;
                }
            }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override long GetTimestamp() => GetUtcNow().UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (period != Timeout.InfiniteTimeSpan)
            {
                throw new InvalidOperationException($"Periodic timers are forbidden (period={period}).");
            }

            return new ObservedTimer(this, _clock.CreateTimer(s =>
            {
                OnTimerFired();
                callback(s);
            }, state, dueTime, period));
        }

        public Task WaitForTimerDueAsync(TimeSpan expectedDue) => WaitForStateAsync(expectedDue);

        public Task WaitForDisarmedAsync() => WaitForStateAsync(null);

        public Task WaitForTimerChangeAsync(int afterCount)
        {
            lock (_gate)
            {
                if (_timerChanges > afterCount)
                {
                    return Task.CompletedTask;
                }

                var waiter = Gate();
                _changeWaiters.Add((afterCount, waiter));
                return waiter.Task;
            }
        }

        public Task WaitForTimerAtMostAsync(TimeSpan maxDue)
        {
            lock (_gate)
            {
                if (_currentDue is { } current && current <= maxDue)
                {
                    return Task.CompletedTask;
                }

                var waiter = Gate();
                _maxDueWaiters.Add((maxDue, waiter));
                return waiter.Task;
            }
        }

        public void Advance(int milliseconds) => _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));

        private Task WaitForStateAsync(TimeSpan? expectedDue)
        {
            lock (_gate)
            {
                if (_currentDue == expectedDue)
                {
                    return Task.CompletedTask;
                }

                var waiter = Gate();
                _dueWaiters.Add((expectedDue, waiter));
                return waiter.Task;
            }
        }

        private void OnTimerFired()
        {
            lock (_gate)
            {
                _currentDue = null;
            }
        }

        private void OnTimerChanged(TimeSpan dueTime)
        {
            List<TaskCompletionSource>? matched = null;
            lock (_gate)
            {
                _timerChanges++;
                _currentDue = dueTime == Timeout.InfiniteTimeSpan ? null : dueTime;
                if (_currentDue is { } current && _maxDueWaiters.Count > 0)
                {
                    for (int i = _maxDueWaiters.Count - 1; i >= 0; i--)
                    {
                        if (current <= _maxDueWaiters[i].MaxDue)
                        {
                            matched ??= [];
                            matched.Add(_maxDueWaiters[i].Waiter);
                            _maxDueWaiters.RemoveAt(i);
                        }
                    }
                }

                if (_dueWaiters.Count > 0)
                {
                    for (int i = _dueWaiters.Count - 1; i >= 0; i--)
                    {
                        if (_dueWaiters[i].Expected == _currentDue)
                        {
                            matched ??= [];
                            matched.Add(_dueWaiters[i].Waiter);
                            _dueWaiters.RemoveAt(i);
                        }
                    }
                }

                if (_changeWaiters.Count > 0)
                {
                    for (int i = _changeWaiters.Count - 1; i >= 0; i--)
                    {
                        if (_timerChanges > _changeWaiters[i].AfterCount)
                        {
                            matched ??= [];
                            matched.Add(_changeWaiters[i].Waiter);
                            _changeWaiters.RemoveAt(i);
                        }
                    }
                }
            }

            if (matched is not null)
            {
                foreach (var waiter in matched)
                {
                    waiter.TrySetResult();
                }
            }
        }

        private sealed class ObservedTimer(ClockForScheduler owner, ITimer timer) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                {
                    throw new InvalidOperationException($"Periodic timers are forbidden (period={period}).");
                }

                bool changed = timer.Change(dueTime, period);
                if (changed)
                {
                    owner.OnTimerChanged(dueTime);
                }

                return changed;
            }

            public void Dispose()
            {
                timer.Dispose();
                owner.OnTimerChanged(Timeout.InfiniteTimeSpan);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
