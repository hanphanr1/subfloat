using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Metrics;
using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>
/// LC-P0-1 (Bug #5): the periodic captions health summary — Information while captions run, a Warning for drops and
/// slow decoding (rate-limited), and no timer at all while captions are off or paused.
/// </summary>
public sealed class CaptionSessionLogTests
{
    private readonly ListLogSink sink = new();
    private readonly SessionClock clock = new();
    private CaptionPipelineMetrics? metrics = Metrics();

    private CaptionSessionLog Create()
    {
        var provider = new RedactingLoggerProvider(sink, new LogPrivacy(), new LogRedactor(), LogLevel.Information, clock);
        return new CaptionSessionLog(provider.CreateLogger("SubFloat.App.Features.Controller.AppController"), clock, () => metrics, "Local");
    }

    [Fact]
    public void Every_interval_while_captions_run_writes_one_information_summary_with_numbers()
    {
        using CaptionSessionLog log = Create();
        log.Resume();
        Assert.True(log.IsTimerArmed);

        metrics = Metrics(decodes: 12, frames: 1_500, translations: 5, failures: 1, flushes: 2, chunkMsP95: 58, chunkMsMax: 112,
            prefixes: 7, refinements: 2, droppedStale: 3, droppedRefinements: 1);
        clock.Advance(CaptionSessionLog.Interval);

        string line = Assert.Single(sink.Lines);
        Assert.Contains(" INF ", line, StringComparison.Ordinal);
        Assert.Contains("Captions health (30 s): 12 decodes, RTF avg 0.25 last 0.50; chunk p95 58 ms max 112 ms; flushes 2;", line, StringComparison.Ordinal);
        Assert.Contains("1500 audio frames", line, StringComparison.Ordinal);
        Assert.Contains(
            "translations 14 via Local (prefix 7, final 5, refine 2; dropStale 3, dropRefine 1), " +
            "commit->tr p50/p95/last 300/700/500 ms, final-to-translation p50 400 ms last 900 ms, failures 1",
            line, StringComparison.Ordinal);

        // The next interval reports only what happened in it.
        metrics = Metrics(decodes: 15, frames: 2_000, translations: 6, failures: 1, flushes: 3, chunkMsP95: 44, chunkMsMax: 61,
            prefixes: 9, refinements: 2, droppedStale: 3, droppedRefinements: 1);
        clock.Advance(CaptionSessionLog.Interval);
        Assert.Equal(2, sink.Lines.Count);
        Assert.Contains("3 decodes", sink.Lines[1], StringComparison.Ordinal);
        Assert.Contains("chunk p95 44 ms max 61 ms; flushes 1;", sink.Lines[1], StringComparison.Ordinal);
        Assert.Contains("500 audio frames", sink.Lines[1], StringComparison.Ordinal);
        Assert.Contains("translations 3 via Local (prefix 2, final 1, refine 0; dropStale 0, dropRefine 0)", sink.Lines[1], StringComparison.Ordinal);
        Assert.Contains("failures 0", sink.Lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Health_summary_is_numbers_only()
    {
        using CaptionSessionLog log = Create();
        log.Resume();
        metrics = Metrics(decodes: 3, frames: 900, translations: 2, prefixes: 4, refinements: 1, droppedStale: 1);
        clock.Advance(CaptionSessionLog.Interval);

        Assert.Matches(
            @"Captions health \(30 s\): \d+ decodes, RTF avg \d+\.\d\d last \d+\.\d\d; chunk p95 \d+ ms max \d+ ms; flushes \d+; " +
            @"\d+ audio frames; translations \d+ via Local \(prefix \d+, final \d+, refine \d+; dropStale \d+, dropRefine \d+\), " +
            @"commit->tr p50/p95/last -?\d+/-?\d+/-?\d+ ms, final-to-translation p50 -?\d+ ms last -?\d+ ms, failures \d+\.\s*$",
            Assert.Single(sink.Lines));
    }

    [Fact]
    public void Scheduler_drops_alone_still_write_a_summary()
    {
        using CaptionSessionLog log = Create();
        log.Resume();
        metrics = Metrics(droppedRefinements: 2);
        clock.Advance(CaptionSessionLog.Interval);

        Assert.Contains("translations 0 via Local (prefix 0, final 0, refine 0; dropStale 0, dropRefine 2), " +
            "commit->tr p50/p95/last -1/-1/-1 ms", Assert.Single(sink.Lines), StringComparison.Ordinal);
    }

    [Fact]
    public void Drops_add_a_backpressure_warning_and_a_quiet_interval_writes_nothing()
    {
        using CaptionSessionLog log = Create();
        log.Resume();

        clock.Advance(CaptionSessionLog.Interval);
        Assert.Empty(sink.Lines);

        metrics = Metrics(decodes: 1, droppedFrames: 7, droppedFinals: 1, droppedNotices: 2);
        clock.Advance(CaptionSessionLog.Interval);

        Assert.Equal(2, sink.Lines.Count);
        Assert.Contains(" INF ", sink.Lines[0], StringComparison.Ordinal);
        Assert.Contains(" WRN ", sink.Lines[1], StringComparison.Ordinal);
        Assert.Contains("Backpressure (30 s): dropped 7 audio frames, 1 finals, 2 caption updates.", sink.Lines[1], StringComparison.Ordinal);
    }

    [Fact]
    public void Pause_and_dispose_remove_the_timer_after_writing_the_open_interval()
    {
        CaptionSessionLog log = Create();
        Assert.False(log.IsTimerArmed);
        Assert.Equal(0, clock.ActiveTimers);

        log.Resume();
        Assert.Equal(1, clock.ActiveTimers);
        metrics = Metrics(decodes: 2);
        clock.Advance(TimeSpan.FromSeconds(10));

        log.Pause();
        Assert.False(log.IsTimerArmed);
        Assert.Equal(0, clock.ActiveTimers);
        Assert.Contains("Captions health (10 s): 2 decodes", Assert.Single(sink.Lines), StringComparison.Ordinal);

        // Paused: nothing ticks, however long it stays paused.
        metrics = Metrics(decodes: 9);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Single(sink.Lines);

        log.Resume();
        Assert.Equal(1, clock.ActiveTimers);
        log.Dispose();
        Assert.Equal(0, clock.ActiveTimers);
        Assert.Equal(2, sink.Lines.Count);

        log.Resume();
        Assert.False(log.IsTimerArmed);
    }

    [Fact]
    public void Slow_decoding_warns_at_most_once_per_interval()
    {
        using CaptionSessionLog log = Create();
        metrics = Metrics(decodes: 1);

        log.ReportSlow();
        log.ReportSlow();
        clock.Advance(TimeSpan.FromSeconds(29));
        log.ReportSlow();
        Assert.Contains(" WRN ", Assert.Single(sink.Lines), StringComparison.Ordinal);
        Assert.Contains("slower than real time (last RTF 0.50)", sink.Lines[0], StringComparison.Ordinal);

        clock.Advance(TimeSpan.FromSeconds(2));
        log.ReportSlow();
        Assert.Equal(2, sink.Lines.Count);
    }

    [Fact]
    public void Failing_metrics_never_break_captions()
    {
        using var log = new CaptionSessionLog(
            new RedactingLoggerProvider(sink, new LogPrivacy(), new LogRedactor(), LogLevel.Information, clock).CreateLogger("SubFloat.Tests"),
            clock,
            () => throw new InvalidOperationException("gone"),
            "Local");
        log.Resume();

        clock.Advance(CaptionSessionLog.Interval);
        log.ReportSlow();
        log.Pause();

        Assert.Contains("last RTF 0.00", Assert.Single(sink.Lines), StringComparison.Ordinal);
    }

    private static CaptionPipelineMetrics Metrics(
        long decodes = 0,
        long frames = 0,
        long translations = 0,
        long failures = 0,
        long droppedFrames = 0,
        long droppedFinals = 0,
        long droppedNotices = 0,
        long flushes = 0,
        double chunkMsP95 = 0,
        double chunkMsMax = 0,
        long prefixes = 0,
        long refinements = 0,
        long droppedStale = 0,
        long droppedRefinements = 0)
    {
        var translation = new LatencyStageSnapshot(
            (int)Math.Min(translations, 64),
            translations,
            translations > 0 ? TimeSpan.FromMilliseconds(400) : null,
            null,
            null,
            null,
            translations > 0 ? TimeSpan.FromMilliseconds(900) : null);
        long commits = prefixes + translations;
        var commit = commits == 0
            ? LatencyStageSnapshot.Empty
            : new LatencyStageSnapshot((int)Math.Min(commits, 64), commits, TimeSpan.FromMilliseconds(300),
                TimeSpan.FromMilliseconds(700), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(900), TimeSpan.FromMilliseconds(500));
        var latency = new LatencySnapshot(
            64, LatencyStageSnapshot.Empty, LatencyStageSnapshot.Empty, translation, LatencyStageSnapshot.Empty, 0, 0, 0, commit);

        // Each decode: 250 ms for 1 s of audio (RTF 0.25); the last one 500 ms for 1 s (RTF 0.5).
        var stats = new CaptionDecodeStats(
            decodes,
            TimeSpan.FromMilliseconds(250 * decodes),
            TimeSpan.FromSeconds(decodes),
            TimeSpan.FromMilliseconds(500),
            TimeSpan.FromSeconds(1),
            RecentRealTimeFactor: 0,
            Flushes: flushes,
            FlushTime: TimeSpan.FromMilliseconds(100 * flushes),
            ChunkMsP95: chunkMsP95,
            ChunkMsMax: chunkMsMax);
        return new CaptionPipelineMetrics(latency, frames, droppedFrames, droppedFinals, droppedNotices, stats, failures,
            DroppedStaleChunks: droppedStale, DroppedRefinements: droppedRefinements, CompletedRefinements: refinements,
            CompletedPrefixes: prefixes, CompletedFinals: translations);
    }

    /// <summary>Manual time: timestamps follow the clock and periodic timers fire as it is advanced.</summary>
    private sealed class SessionClock : TimeProvider
    {
        private readonly List<Timer> timers = [];
        private DateTimeOffset now = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

        public int ActiveTimers => timers.Count;

        public override DateTimeOffset GetUtcNow() => now;

        public override long GetTimestamp() => now.UtcTicks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            timers.Add(timer);
            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            DateTimeOffset target = now + by;
            while (timers.Where(t => t.DueAt <= target).MinBy(t => t.DueAt) is { } next)
            {
                now = next.DueAt!.Value;
                next.Fire();
            }

            now = target;
        }

        private sealed class Timer(SessionClock clock, TimerCallback callback, object? state) : ITimer
        {
            private TimeSpan period;

            public DateTimeOffset? DueAt { get; private set; }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                this.period = period;
                DueAt = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
                return true;
            }

            public void Fire()
            {
                DueAt = period > TimeSpan.Zero && period != Timeout.InfiniteTimeSpan ? clock.now + period : null;
                callback(state);
            }

            public void Dispose()
            {
                DueAt = null;
                clock.timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
