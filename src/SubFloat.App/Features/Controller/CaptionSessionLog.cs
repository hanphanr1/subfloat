using Microsoft.Extensions.Logging;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Metrics;
using SubFloat.Core.Pipeline;

namespace SubFloat.App.Features.Controller;

/// <summary>
/// The running captions session in <c>subfloat.log</c>: every <see cref="Interval"/> while captions run, one Information
/// summary (decodes and real-time factor, audio frames, drops, translations by kind with scheduler drops,
/// commit-to-translation and final-to-translation latency, and failures) and, when
/// anything was dropped, one Warning; a slow-decoding Warning at most once per <see cref="Interval"/>.
/// </summary>
/// <remarks>
/// Numbers only, never transcript text, device names or paths. One <see cref="ITimer"/> from the injected
/// <see cref="TimeProvider"/>, created on <see cref="Resume"/> and disposed on <see cref="Pause"/> and
/// <see cref="Dispose"/>: no timer exists while captions are off or paused, so idle cost is zero. A tick with no
/// decode, translation or drop since the last one (silence) writes nothing. Ticks never throw.
/// </remarks>
internal sealed class CaptionSessionLog : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly ILogger logger;
    private readonly TimeProvider time;
    private readonly Func<CaptionPipelineMetrics?> metrics;
    private readonly string translator;
    private readonly Lock gate = new();
    private ITimer? timer;
    private bool disposed;
    private Counters last;
    private long lastTick;
    private long lastSlowWarning;
    private bool slowWarned;
    private long slowWarnings;
    private bool summaryWritten;

    public CaptionSessionLog(ILogger logger, TimeProvider time, Func<CaptionPipelineMetrics?> metrics, string translator)
    {
        this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.metrics = metrics ?? throw new ArgumentNullException(nameof(metrics));
        this.translator = translator ?? "none";
    }

    /// <summary>Whether the periodic timer exists (captions running).</summary>
    internal bool IsTimerArmed
    {
        get
        {
            lock (gate)
            {
                return timer is not null;
            }
        }
    }

    /// <summary>Captions run: arm the periodic summary.</summary>
    public void Resume()
    {
        lock (gate)
        {
            if (disposed || timer is not null)
            {
                return;
            }

            lastTick = time.GetTimestamp();
            timer = time.CreateTimer(static state => ((CaptionSessionLog)state!).Tick(), this, Interval, Interval);
        }
    }

    /// <summary>Captions paused: write what the current interval saw, then drop the timer.</summary>
    public void Pause()
    {
        ITimer? stopped;
        lock (gate)
        {
            stopped = timer;
            timer = null;
        }

        stopped?.Dispose();
        if (stopped is not null)
        {
            Tick();
        }
    }

    public void Dispose()
    {
        Pause();
        lock (gate)
        {
            disposed = true;
        }
    }

    /// <summary>The pipeline reported Slow: warn, at most once per <see cref="Interval"/>.</summary>
    public void ReportSlow()
    {
        long now = time.GetTimestamp();
        lock (gate)
        {
            if (slowWarned && time.GetElapsedTime(lastSlowWarning, now) < Interval)
            {
                return;
            }

            slowWarned = true;
            lastSlowWarning = now;
            slowWarnings++;
        }

        double rtf = SafeMetrics()?.Decodes.LastRealTimeFactor ?? 0;
        logger.LogWarning("Speech decoding is slower than real time (last RTF {LastRtf:0.00}); captions lag behind the audio.", rtf);
    }

    /// <summary>
    /// Emits one concise privacy-safe <c>Session summary:</c> line at session stop (numbers only, never transcript
    /// text). Idempotent per session and never throws.
    /// </summary>
    public void WriteSessionSummary()
    {
        long totalSlowWarnings;
        lock (gate)
        {
            if (summaryWritten)
            {
                return;
            }

            summaryWritten = true;
            totalSlowWarnings = slowWarnings;
        }

        try
        {
            if (SafeMetrics() is not { } current)
            {
                return;
            }

            CaptionSessionSummary summary = current.SessionSummary ?? CaptionSessionSummary.Empty;
            LatencyStageSnapshot commit = current.Latency.CommitToTranslation;
            LatencyStageSnapshot finalTr = summary.FinalToTranslation.HasSamples
                ? summary.FinalToTranslation
                : current.Latency.FinalToTranslation;
            LatencyStageSnapshot partial = summary.PartialInterval;
            LatencyStageSnapshot firstPartialAfterFinal = summary.FirstPartialAfterFinal;
            CaptionDecodeStats decodes = current.Decodes;

            logger.LogInformation(
                "Session summary: finals={Finals} (forced={ForcedFinals}), " +
                "commitToTrMs={CommitP50}/{CommitP95}/{CommitMax} (n={CommitCount}), " +
                "finalToTrMs={FinalP50}/{FinalP95}/{FinalMax} (n={FinalCount}), " +
                "partialIntervalMs={PartialP50}/{PartialP95}/{PartialMax}, " +
                "firstPartialAfterFinalMs={FirstPartialP50}/{FirstPartialMax}, " +
                "chunkDecodeMs={ChunkP50:0.0}/{ChunkP95:0.0}/{ChunkMax:0.0}, " +
                "asrRtf={RtfP50:0.000}/{RtfP95:0.000}, " +
                "flushes={Flushes}, committedRewrites={CommittedRewrites}, maxChunksBehind={MaxChunksBehind}, " +
                "translations={Translations} (prefix={Prefixes}, final={FinalTranslations}, refine={Refinements}), " +
                "translationFailures={TranslationFailures}, untranslatedFinals={UntranslatedFinals}, " +
                "slowWarnings={SlowWarnings}.",
                summary.Finals,
                summary.ForcedFinals,
                Milliseconds(commit.P50),
                Milliseconds(commit.P95),
                Milliseconds(commit.Max),
                commit.TotalSampleCount,
                Milliseconds(finalTr.P50),
                Milliseconds(finalTr.P95),
                Milliseconds(finalTr.Max),
                finalTr.TotalSampleCount,
                Milliseconds(partial.P50),
                Milliseconds(partial.P95),
                Milliseconds(partial.Max),
                Milliseconds(firstPartialAfterFinal.P50),
                Milliseconds(firstPartialAfterFinal.Max),
                decodes.SessionChunkMsP50,
                decodes.SessionChunkMsP95,
                decodes.SessionChunkMsMax,
                decodes.SessionRtfP50,
                decodes.SessionRtfP95,
                decodes.Flushes,
                summary.CommittedRewrites,
                summary.MaxChunksBehind,
                current.CompletedTranslations,
                current.CompletedPrefixes,
                current.CompletedFinals,
                current.CompletedRefinements,
                current.TranslationFailures,
                summary.UntranslatedFinals,
                totalSlowWarnings);
        }
        catch (Exception)
        {
            // Diagnostics never break shutdown.
        }
    }

    /// <summary>Writes the summary of the interval that just ended. Also called by the timer.</summary>
    internal void Tick()
    {
        try
        {
            if (SafeMetrics() is not { } current)
            {
                return;
            }

            Counters now = Counters.From(current);
            Counters delta;
            double seconds;
            lock (gate)
            {
                delta = now - last;
                last = now;
                long tick = time.GetTimestamp();
                seconds = Math.Round(time.GetElapsedTime(lastTick, tick).TotalSeconds);
                lastTick = tick;
            }

            if (delta.IsQuiet)
            {
                return;
            }

            LatencyStageSnapshot translation = current.Latency.FinalToTranslation;
            LatencyStageSnapshot commit = current.Latency.CommitToTranslation;
            logger.LogInformation(
                "Captions health ({Seconds} s): {Decodes} decodes, RTF avg {AverageRtf:0.00} last {LastRtf:0.00}; " +
                "chunk p95 {ChunkP95Ms:0} ms max {ChunkMaxMs:0} ms; flushes {Flushes}; " +
                "{AudioFrames} audio frames; translations {Translations} via {Translator} " +
                "(prefix {Prefixes}, final {Finals}, refine {Refinements}; dropStale {DroppedStale}, dropRefine {DroppedRefinements}), " +
                "commit->tr p50/p95/last {CommitP50Ms}/{CommitP95Ms}/{CommitLastMs} ms, " +
                "final-to-translation p50 {TranslationP50Ms} ms last {TranslationLastMs} ms, failures {TranslationFailures}.",
                seconds,
                delta.Decodes.Decodes,
                delta.Decodes.AverageRealTimeFactor,
                current.Decodes.LastRealTimeFactor,
                current.Decodes.ChunkMsP95,
                current.Decodes.ChunkMsMax,
                delta.Decodes.Flushes,
                delta.ProcessedFrames,
                delta.Translations,
                translator,
                delta.Prefixes,
                delta.Finals,
                delta.Refinements,
                delta.DroppedStale,
                delta.DroppedRefinements,
                Milliseconds(commit.P50),
                Milliseconds(commit.P95),
                Milliseconds(commit.Last),
                Milliseconds(translation.P50),
                Milliseconds(translation.Last),
                delta.TranslationFailures);

            if (delta.DroppedFrames > 0 || delta.DroppedFinals > 0 || delta.DroppedNotices > 0)
            {
                logger.LogWarning(
                    "Backpressure ({Seconds} s): dropped {DroppedFrames} audio frames, {DroppedFinals} finals, {DroppedNotices} caption updates.",
                    seconds,
                    delta.DroppedFrames,
                    delta.DroppedFinals,
                    delta.DroppedNotices);
            }
        }
        catch (Exception)
        {
            // Diagnostics never break captions.
        }
    }

    private CaptionPipelineMetrics? SafeMetrics()
    {
        try
        {
            return metrics();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static long Milliseconds(TimeSpan? value) => value is { } span ? (long)span.TotalMilliseconds : -1;

    private readonly record struct Counters(
        CaptionDecodeStats Decodes,
        long ProcessedFrames,
        long DroppedFrames,
        long DroppedFinals,
        long DroppedNotices,
        long TranslationFailures,
        long Prefixes,
        long Finals,
        long Refinements,
        long DroppedStale,
        long DroppedRefinements)
    {
        public long Translations => Prefixes + Finals + Refinements;

        public bool IsQuiet => Decodes.Decodes == 0 && Decodes.Flushes == 0 && Translations == 0 && TranslationFailures == 0
            && DroppedFrames == 0 && DroppedFinals == 0 && DroppedNotices == 0 && DroppedStale == 0 && DroppedRefinements == 0;

        public static Counters From(CaptionPipelineMetrics metrics) => new(
            metrics.Decodes,
            metrics.ProcessedAudioFrames,
            metrics.DroppedAudioFrames,
            metrics.DroppedFinalSegments,
            metrics.DroppedNotices,
            metrics.TranslationFailures,
            metrics.CompletedPrefixes,
            metrics.CompletedFinals,
            metrics.CompletedRefinements,
            metrics.DroppedStaleChunks,
            metrics.DroppedRefinements);

        public static Counters operator -(Counters now, Counters before) => new(
            new CaptionDecodeStats(
                now.Decodes.Decodes - before.Decodes.Decodes,
                now.Decodes.DecodeTime - before.Decodes.DecodeTime,
                now.Decodes.Audio - before.Decodes.Audio,
                now.Decodes.LastDecodeTime,
                now.Decodes.LastAudio,
                now.Decodes.RecentRealTimeFactor,
                now.Decodes.Flushes - before.Decodes.Flushes,
                now.Decodes.FlushTime - before.Decodes.FlushTime,
                now.Decodes.ChunkMsP95,
                now.Decodes.ChunkMsMax,
                now.Decodes.SessionChunkMsP50,
                now.Decodes.SessionChunkMsP95,
                now.Decodes.SessionChunkMsMax,
                now.Decodes.SessionRtfP50,
                now.Decodes.SessionRtfP95),
            now.ProcessedFrames - before.ProcessedFrames,
            now.DroppedFrames - before.DroppedFrames,
            now.DroppedFinals - before.DroppedFinals,
            now.DroppedNotices - before.DroppedNotices,
            now.TranslationFailures - before.TranslationFailures,
            Since(now.Prefixes, before.Prefixes),
            Since(now.Finals, before.Finals),
            Since(now.Refinements, before.Refinements),
            Since(now.DroppedStale, before.DroppedStale),
            Since(now.DroppedRefinements, before.DroppedRefinements));

        // A replaced pipeline starts its counters again: never report a negative count.
        private static long Since(long now, long before) => now >= before ? now - before : now;
    }
}
