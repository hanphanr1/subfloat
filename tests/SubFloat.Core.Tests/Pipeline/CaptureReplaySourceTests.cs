using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Tests.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class CaptureReplaySourceTests
{
    private const int Packet = 160;

    [Fact]
    public async Task Delivers_10_ms_packets_on_the_clock_and_bursts_after_a_stall()
    {
        using var folder = new TempDirectory();
        float[] samples = Speech.Tone(1_205);
        string path = folder.Combine("input.wav");
        using (var stream = File.Create(path))
        {
            WavWriter.Write(stream, AudioFormat.Caption, WavEncoding.Float32, samples);
        }

        var clock = new StallClock();
        await using var source = new CaptureReplaySource(path, clock);
        var token = TestContext.Current.CancellationToken;
        await using var frames = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        // Nothing is due before the first packet's worth of time has passed.
        var first = frames.MoveNextAsync();
        Assert.False(first.IsCompleted);
        clock.AdvanceMs(10);
        Assert.True(await first.AsTask().WaitAsync(PipelineProbe.Timeout, token));
        Assert.Equal(0, frames.Current.StartSample);
        Assert.Equal(Packet, frames.Current.FrameCount);
        Assert.Equal(samples.AsSpan(0, Packet).ToArray(), frames.Current.Samples.ToArray());

        // A one-second stall: like a capture device, everything that came due arrives at once, it does not slow down.
        var second = frames.MoveNextAsync();
        Assert.False(second.IsCompleted);
        clock.AdvanceMs(1_000);
        Assert.True(await second.AsTask().WaitAsync(PipelineProbe.Timeout, token));
        long expected = Packet;
        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(expected, frames.Current.StartSample);
            Assert.Equal(Packet, frames.Current.FrameCount);
            expected += Packet;
            if (i < 99)
            {
                Assert.True(frames.MoveNextAsync().IsCompleted);
            }
        }

        Assert.Equal(101 * Packet, expected);
        Assert.Equal(TimeSpan.FromMilliseconds(1_000), source.LongestBurst);

        // The tail is shorter than a packet and ends the stream once it is due.
        var tail = frames.MoveNextAsync();
        clock.AdvanceMs(200);
        Assert.True(await tail.AsTask().WaitAsync(PipelineProbe.Timeout, token));
        int tailStart = 101 * Packet;
        while (frames.Current.StartSample + frames.Current.FrameCount < samples.Length)
        {
            Assert.True(await frames.MoveNextAsync());
        }

        Assert.Equal(samples.Length - (samples.Length % Packet), frames.Current.StartSample);
        Assert.True(frames.Current.StartSample >= tailStart);
        Assert.False(await frames.MoveNextAsync());
    }

    [Fact]
    public async Task Rejects_a_second_enumeration_and_bad_arguments()
    {
        using var folder = new TempDirectory();
        string path = folder.Combine("input.wav");
        using (var stream = File.Create(path))
        {
            WavWriter.Write(stream, AudioFormat.Caption, WavEncoding.Pcm16, Speech.Tone(100));
        }

        var clock = new PipelineClock();
        await using var source = new CaptureReplaySource(path, clock);
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var frames = source.ReadFramesAsync(stop.Token).GetAsyncEnumerator(stop.Token);
        var pending = frames.MoveNextAsync().AsTask();

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (AudioFrame _ in source.ReadFramesAsync(token))
            {
            }
        });

        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(PipelineProbe.Timeout, token));

        Assert.Throws<ArgumentException>(() => new CaptureReplaySource(" ", clock));
        Assert.Throws<ArgumentNullException>(() => new CaptureReplaySource(path, null!));
    }

    /// <summary>A clock that jumps: due timers fire once at the new time, like a timer on a thread that was stalled.</summary>
    private sealed class StallClock : TimeProvider
    {
        private readonly Lock gate = new();
        private readonly List<StallTimer> timers = [];
        private long now;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            lock (gate)
            {
                return now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new StallTimer(this, callback, state);
            timer.Change(dueTime, period);
            lock (gate)
            {
                timers.Add(timer);
            }

            return timer;
        }

        public void AdvanceMs(int milliseconds)
        {
            List<StallTimer> due;
            lock (gate)
            {
                now += TimeSpan.FromMilliseconds(milliseconds).Ticks;
                due = [.. timers.Where(t => t.DueAt is { } at && at <= now)];
                foreach (StallTimer timer in due)
                {
                    timer.DueAt = timer.Period == Timeout.InfiniteTimeSpan ? null : now + timer.Period.Ticks;
                }
            }

            foreach (StallTimer timer in due)
            {
                timer.Fire();
            }
        }

        private sealed class StallTimer(StallClock owner, TimerCallback callback, object? state) : ITimer
        {
            public long? DueAt { get; set; }

            public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.gate)
                {
                    DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime.Ticks;
                    Period = period;
                }

                return true;
            }

            public void Fire() => callback(state);

            public void Dispose()
            {
                lock (owner.gate)
                {
                    owner.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
