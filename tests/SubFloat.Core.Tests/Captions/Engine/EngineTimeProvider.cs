using System.Threading.Channels;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Engine;

internal sealed class EngineTimeProvider : TimeProvider
{
    private readonly ManualTimeProvider clock = new();
    private readonly Channel<TimeSpan> armedTimers = Channel.CreateUnbounded<TimeSpan>();
    private readonly long origin;
    private long timestampOffset;
    private Exception? timestampFailure;
    private Exception? timerFailure;

    public EngineTimeProvider() => origin = clock.GetUtcNow().Ticks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() =>
        Interlocked.Exchange(ref timestampFailure, null) is { } failure
            ? throw failure
            : clock.GetUtcNow().Ticks - origin + Interlocked.Read(ref timestampOffset);

    public Action? LastTimerCallback { get; private set; }
    public int ActiveTimers => clock.ActiveTimers;
    public bool HasTimerArm => armedTimers.Reader.TryPeek(out _);

    public void SetTimestampOffset(TimeSpan offset) => Interlocked.Exchange(ref timestampOffset, offset.Ticks);
    public void FailNextTimestamp(Exception failure) => Interlocked.Exchange(ref timestampFailure, failure);
    public void FailNextTimer(Exception failure) => Interlocked.Exchange(ref timerFailure, failure);

    public void Advance(int milliseconds) => clock.Advance(TimeSpan.FromMilliseconds(milliseconds));

    public async Task AssertTimerAsync(long milliseconds) =>
        Assert.Equal(TimeSpan.FromMilliseconds(milliseconds), await ReadAsync(armedTimers.Reader));

    /// <summary>Waits for the next timer to be armed, then advances the clock until it fires.</summary>
    public async Task AdvanceToNextTimerAsync() => clock.Advance(await ReadAsync(armedTimers.Reader));

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        if (Interlocked.Exchange(ref timerFailure, null) is { } failure)
        {
            throw failure;
        }

        LastTimerCallback = () => callback(state);
        var timer = new ObservedTimer(clock.CreateTimer(callback, state, dueTime, period), armedTimers.Writer);
        timer.Observe(dueTime);
        return timer;
    }

    // The timeout detects a stuck test. All scheduling assertions use the manual clock.
    public static async Task<T> ReadAsync<T>(ChannelReader<T> reader) =>
        await reader.ReadAsync(TestContext.Current.CancellationToken).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    private sealed class ObservedTimer(ITimer inner, ChannelWriter<TimeSpan> armed) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            bool changed = inner.Change(dueTime, period);
            if (changed)
            {
                Observe(dueTime);
            }

            return changed;
        }

        public void Observe(TimeSpan dueTime)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                armed.TryWrite(dueTime);
            }
        }

        public void Dispose() => inner.Dispose();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
