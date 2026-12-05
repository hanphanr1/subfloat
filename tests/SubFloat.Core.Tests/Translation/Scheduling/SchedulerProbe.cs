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

    public SchedulerProbe(TranslatorKind kind = TranslatorKind.Local, bool partials = true, int concurrency = 8,
        Func<TranslationRequest, CancellationToken, Task>? gate = null, Glossary? glossary = null)
    {
        Translator = new FakeTranslator(new(kind, partials, concurrency), Clock);
        Translator.SetDelayGate((request, token) =>
        {
            Task wait = gate?.Invoke(request, token) ?? Task.CompletedTask;
            _starts.Writer.TryWrite(request);
            return wait;
        });
        Scheduler = new TranslationScheduler(Translator, "vi", glossary, Clock);
        Scheduler.TranslationUpdated += update =>
            _notices.Writer.TryWrite(new Notice(update.SegmentId, update.Text, update.IsFinal, null));
        Scheduler.TranslationUnavailable += unavailable =>
            _notices.Writer.TryWrite(new Notice(unavailable.SegmentId, null, false, unavailable.Reason));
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
        private readonly ManualTimeProvider _clock = new();
        private readonly TaskCompletionSource _timerArmed = Gate();

        public int ActiveTimers => _clock.ActiveTimers;

        public Task TimerArmed => _timerArmed.Task;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _clock.GetUtcNow();

        public override long GetTimestamp() => GetUtcNow().UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ObservedTimer(_clock.CreateTimer(callback, state, dueTime, period), _timerArmed);

        public void Advance(int milliseconds) => _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));

        private sealed class ObservedTimer(ITimer timer, TaskCompletionSource armed) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                bool changed = timer.Change(dueTime, period);
                if (changed && dueTime != Timeout.InfiniteTimeSpan)
                {
                    armed.TrySetResult();
                }

                return changed;
            }

            public void Dispose() => timer.Dispose();

            public ValueTask DisposeAsync() => timer.DisposeAsync();
        }
    }
}
