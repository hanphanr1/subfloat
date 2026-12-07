using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// Captions a run with a streaming recognizer: each VAD chunk is decoded once, as it arrives, so partials follow the
/// model's chunk cadence (about 320 ms for the shipped English model) and a final is ready as soon as speech ends.
/// </summary>
/// <remarks>
/// <para>
/// Threading: the pipeline's processing loop calls <see cref="Feed(SpeechChunkEvent)"/> and the other feeds, one at a
/// time, and disposes the engine only after that loop has ended, so the session needs no lock. Decoding runs inline on
/// that loop; it is bounded by the pipeline's audio queue (two seconds, oldest dropped), so a stalled decode can never
/// grow memory. Events are raised on the feeding thread, outside any lock. <see cref="DecodeStats"/> may be read from
/// any thread.
/// </para>
/// <para>
/// Segments: a VAD segment opens a recognizer utterance (the native session is created lazily on the first speech,
/// so a silent run allocates nothing). The model text only grows, so every word but the last is stable. Continuous
/// speech is committed without waiting for a pause: once the uncommitted text would fill the two visible lines, or
/// <see cref="SoftCommitSamples"/> of audio has passed, the complete words are published as a final and the rest
/// continues under a new, negative continuation id. Speech end flushes the model's look-ahead, publishes the final and
/// resets the utterance. Empty finals are not published.
/// </para>
/// <para>
/// Rollover: the pipeline keeps a VAD segment open through continuous speech, so the engine bounds the native stream
/// itself. Once <see cref="MaxUtteranceSamples"/> of audio went into the session, the first model chunk that adds no
/// text (a pause between words) flushes the model, publishes all text not yet shown as a final, and resets the
/// session; the speech continues under a new continuation id. Without a pause, the first due commit after
/// <see cref="ForcedRolloverSamples"/> rolls over instead; a due commit that finds no word boundary, or
/// <see cref="HardCapSamples"/> of audio, rolls over at once. Every word is published exactly once; a word spoken
/// across a forced rollover may be split in two.
/// </para>
/// <para>
/// Errors: a failing session reports <see cref="CaptionEngineState.Error"/>, is disposed, and a new one is opened at the
/// next segment, so the engine recovers by itself. Slow is reported when the recent decode time exceeds 0.8 of the
/// audio it covered and clears below 0.7, like <see cref="CaptionEngine"/>.
/// </para>
/// <para>
/// Bounds: one native session per run, holding at most <see cref="HardCapSamples"/> (45 s) of audio state; a few
/// counters and one ring of <see cref="RecentDecodes"/> decode records; the last model text (the words of at most 45 s).
/// Each decoded model chunk reads the text once and a partial allocates its strings only when the text changed. No
/// timers, no worker, no queue.
/// </para>
/// </remarks>
internal sealed class StreamingCaptionEngine : ICaptionRunEngine
{
    /// <summary>Continuous speech is committed as a final at least every eight seconds.</summary>
    public const int SoftCommitSamples = 8 * AudioFormat.CaptionSampleRate;

    /// <summary>After 30 s of audio in one session, the first model chunk that adds no text rolls the session over.</summary>
    public const int MaxUtteranceSamples = 30 * AudioFormat.CaptionSampleRate;

    /// <summary>Without such a pause, the first due commit after 38 s rolls the session over.</summary>
    public const int ForcedRolloverSamples = MaxUtteranceSamples + SoftCommitSamples;

    /// <summary>The session rolls over after 45 s of audio whatever its text.</summary>
    public const int HardCapSamples = 45 * AudioFormat.CaptionSampleRate;

    /// <summary>Decode records in the recent real-time factor.</summary>
    public const int RecentDecodes = 16;

    private const double SlowFactor = 0.8;
    private const double RecoveredFactor = 0.7;

    private readonly IStreamingRecognizer recognizer;
    private readonly TimeProvider time;
    private readonly int commitCells;
    private readonly string language;

    // Owned by the feeding thread.
    private IStreamingRecognizerSession? session;
    private bool running;
    private bool active;
    private bool disposed;
    private bool failed;
    private int vadSegment;
    private int publishId;
    private int nextContinuation = -1;
    private TimeSpan commitStart;
    private TimeSpan audioEnd;
    private long samplesSinceCommit;
    private long samplesSinceReset;
    private bool midSentence;
    private int committedLength;
    private string lastRaw = string.Empty;
    private string lastPartial = string.Empty;
    private long pendingSamples;
    private long pendingTicks;

    private readonly Lock statsGate = new();
    private readonly long[] recentTicks = new long[RecentDecodes];
    private readonly long[] recentSamples = new long[RecentDecodes];
    private int recentCount;
    private int recentNext;
    private bool warmedUp;
    private bool slow;
    private long decodes;
    private long decodeTicks;
    private long decodedSamples;
    private long lastTicks;
    private long lastSamples;
    private double recentFactor;

    public StreamingCaptionEngine(IStreamingRecognizer recognizer, TimeProvider time, int visibleCellsPerLine)
    {
        ArgumentNullException.ThrowIfNull(recognizer);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(visibleCellsPerLine, 2);
        this.recognizer = recognizer;
        this.time = time;
        commitCells = 2 * visibleCellsPerLine;
        language = string.IsNullOrWhiteSpace(recognizer.Language) ? "en" : recognizer.Language.Trim();
    }

    public event Action<PartialUpdatedEvent>? PartialUpdated;

    public event Action<FinalizedEvent>? Finalized;

    public event Action<CaptionEngineStateChange>? StateChanged;

    public long DroppedFinalCount => 0;

    public CaptionDecodeStats DecodeStats
    {
        get
        {
            lock (statsGate)
            {
                return new CaptionDecodeStats(decodes, TimeSpan.FromTicks(decodeTicks), SampleTime(decodedSamples),
                    TimeSpan.FromTicks(lastTicks), SampleTime(lastSamples), recentFactor);
            }
        }
    }

    /// <summary>Whether a native session is open (for tests).</summary>
    internal bool HasSession => session is not null;

    public void Start()
    {
        if (disposed || running)
        {
            return;
        }

        running = true;
        Raise(StateChanged, new CaptionEngineStateChange(CaptionEngineState.Listening));
    }

    public void Feed(SpeechStartedEvent value)
    {
        if (!running || disposed)
        {
            return;
        }

        if (active)
        {
            // A segment that never ended: publish what it heard before the new one starts.
            EndSegment(audioEnd, endSentence: false);
        }

        if (session is null && !TryOpenSession(value.SegmentId))
        {
            return;
        }

        active = true;
        vadSegment = value.SegmentId;
        publishId = value.SegmentId;
        commitStart = value.StartTime;
        audioEnd = value.StartTime;
        samplesSinceCommit = 0;
        samplesSinceReset = 0;
        midSentence = false;
        committedLength = 0;
        pendingSamples = 0;
        pendingTicks = 0;
        lastRaw = string.Empty;
        lastPartial = string.Empty;
    }

    public void Feed(SpeechChunkEvent value)
    {
        if (!active || value.SegmentId != vadSegment || value.Samples.IsEmpty)
        {
            return;
        }

        int count = value.Samples.Length;
        audioEnd = value.StartTime + SampleTime(count);
        samplesSinceCommit += count;
        samplesSinceReset += count;
        pendingSamples += count;
        bool decoded;
        long started = time.GetTimestamp();
        try
        {
            decoded = session!.Accept(value.Samples.Span);
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        // Feature extraction between model chunks costs CPU too: it counts towards the next decode.
        pendingTicks += time.GetElapsedTime(started).Ticks;
        if (!decoded)
        {
            return;
        }

        RecordDecode(recent: true);
        if (samplesSinceReset >= HardCapSamples)
        {
            // Also when the text stopped changing (noise the model hears as nothing), so the stream stays bounded.
            Rollover();
            return;
        }

        Publish();
    }

    public void Feed(SpeechEndedEvent value)
    {
        if (!active || value.SegmentId != vadSegment)
        {
            return;
        }

        audioEnd = value.EndTime;
        long started = time.GetTimestamp();
        try
        {
            session!.Flush();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        // The flush decodes look-ahead padding, not live audio: it counts in the totals but not in the speed check.
        pendingTicks += time.GetElapsedTime(started).Ticks;
        RecordDecode(recent: false);
        EndSegment(value.EndTime, endSentence: !value.MaxLengthReached);
    }

    public ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            disposed = true;
            running = false;
            active = false;
            CloseSession();
            Raise(StateChanged, new CaptionEngineStateChange(CaptionEngineState.Stopped));
        }

        return ValueTask.CompletedTask;
    }

    private bool TryOpenSession(int segment)
    {
        try
        {
            session = recognizer.CreateSession();
            return true;
        }
        catch (Exception error)
        {
            ReportError(segment, error);
            return false;
        }
    }

    /// <summary>Reads the model text and publishes a partial (or a soft commit) when it changed.</summary>
    private void Publish()
    {
        string raw;
        try
        {
            raw = session!.ReadText();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        if (string.Equals(raw, lastRaw, StringComparison.Ordinal))
        {
            // A model chunk that added no text is usually a pause between words: the best place to roll over.
            if (samplesSinceReset >= MaxUtteranceSamples)
            {
                Rollover();
            }

            return;
        }

        lastRaw = raw;
        if (committedLength > raw.Length)
        {
            // The model restarted its text (it never should): keep going from the start.
            committedLength = 0;
        }

        string text = StreamingCaptionText.Format(raw, committedLength, sentenceStart: !midSentence, endSentence: false);
        if (text.Length == 0)
        {
            return;
        }

        bool due = text.Length > commitCells || samplesSinceCommit >= SoftCommitSamples;
        if (due && samplesSinceReset >= ForcedRolloverSamples)
        {
            Rollover();
            return;
        }

        if (due)
        {
            if (!SoftCommit(raw))
            {
                // No word boundary to cut at: publish everything rather than let the line grow without bound.
                Rollover();
                return;
            }

            text = StreamingCaptionText.Format(raw, committedLength, sentenceStart: false, endSentence: false);
            if (text.Length == 0)
            {
                return;
            }
        }

        if (string.Equals(text, lastPartial, StringComparison.Ordinal))
        {
            return;
        }

        lastPartial = text;
        ClearFailure();
        (string committed, string tail) = StreamingCaptionText.SplitPartial(text);
        Raise(PartialUpdated, new PartialUpdatedEvent(publishId, committed, tail, language));
    }

    /// <summary>Publishes the complete words as a final and continues the rest under a continuation id.</summary>
    private bool SoftCommit(string raw)
    {
        int cut = raw.LastIndexOf(' ');
        if (cut <= committedLength || raw.AsSpan(committedLength, cut - committedLength).IsWhiteSpace())
        {
            // Not one complete word yet.
            return false;
        }

        string text = StreamingCaptionText.Format(raw, committedLength, cut - committedLength, !midSentence, endSentence: false);
        committedLength = cut + 1;
        PublishCommit(text);
        return true;
    }

    /// <summary>
    /// Flushes the model, publishes every word not yet shown as a final, and resets the session so its native state
    /// never covers more than <see cref="HardCapSamples"/> of audio. The speech continues under a continuation id.
    /// </summary>
    private void Rollover()
    {
        long started = time.GetTimestamp();
        string raw;
        try
        {
            session!.Flush();
            raw = session.ReadText();
            session.Reset();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        pendingTicks += time.GetElapsedTime(started).Ticks;
        RecordDecode(recent: false);
        if (committedLength > raw.Length)
        {
            committedLength = 0;
        }

        string text = StreamingCaptionText.Format(raw, committedLength, !midSentence, endSentence: false);
        committedLength = 0;
        samplesSinceReset = 0;
        lastRaw = string.Empty;
        if (text.Length == 0)
        {
            lastPartial = string.Empty;
            return;
        }

        PublishCommit(text);
    }

    /// <summary>Publishes committed text as a final and continues the segment under the next continuation id.</summary>
    private void PublishCommit(string text)
    {
        var final = new FinalizedEvent(publishId, text, commitStart, audioEnd, language);
        commitStart = audioEnd;
        samplesSinceCommit = 0;
        midSentence = true;
        publishId = nextContinuation;
        nextContinuation = nextContinuation == int.MinValue ? -1 : nextContinuation - 1;
        lastPartial = string.Empty;
        ClearFailure();
        Raise(Finalized, final);
    }

    private void EndSegment(TimeSpan end, bool endSentence)
    {
        active = false;
        string raw;
        try
        {
            raw = session!.ReadText();
            session.Reset();
        }
        catch (Exception error)
        {
            Fail(error);
            return;
        }

        lastRaw = string.Empty;
        lastPartial = string.Empty;
        if (committedLength > raw.Length)
        {
            committedLength = 0;
        }

        string text = StreamingCaptionText.Format(raw, committedLength, !midSentence, endSentence);
        committedLength = 0;
        samplesSinceReset = 0;
        midSentence = false;
        if (text.Length == 0)
        {
            return;
        }

        ClearFailure();
        Raise(Finalized, new FinalizedEvent(publishId, text, commitStart, end, language));
    }

    /// <summary>Reports the failure as state and drops the session; the next segment opens a fresh one.</summary>
    private void Fail(Exception error)
    {
        int segment = publishId;
        active = false;
        lastRaw = string.Empty;
        lastPartial = string.Empty;
        committedLength = 0;
        samplesSinceReset = 0;
        midSentence = false;
        pendingSamples = 0;
        pendingTicks = 0;
        CloseSession();
        ReportError(segment, error);
    }

    private void ReportError(int segment, Exception error)
    {
        failed = true;
        Raise(StateChanged, new CaptionEngineStateChange(CaptionEngineState.Error, segment, error));
    }

    private void ClearFailure()
    {
        if (failed)
        {
            failed = false;
            Raise(StateChanged, new CaptionEngineStateChange(slow ? CaptionEngineState.Slow : CaptionEngineState.Listening));
        }
    }

    private void CloseSession()
    {
        var closing = session;
        session = null;
        try
        {
            closing?.Dispose();
        }
        catch (Exception)
        {
            // A session that cannot close cleanly has nothing left to report.
        }
    }

    /// <summary>Counts one decode: the time spent since the previous one against the audio fed since then.</summary>
    private void RecordDecode(bool recent)
    {
        long samples = pendingSamples;
        long ticks = pendingTicks;
        pendingSamples = 0;
        pendingTicks = 0;
        CaptionEngineState? change = null;
        lock (statsGate)
        {
            decodes++;
            decodeTicks += ticks;
            decodedSamples += samples;
            lastTicks = ticks;
            lastSamples = samples;
            if (!recent)
            {
                return;
            }

            if (!warmedUp)
            {
                // The first decode pays for first-touch paging, like the windowed engine's warm-up decode.
                warmedUp = true;
                return;
            }

            recentTicks[recentNext] = ticks;
            recentSamples[recentNext] = samples;
            recentNext = (recentNext + 1) % RecentDecodes;
            recentCount = Math.Min(recentCount + 1, RecentDecodes);
            long tickSum = 0;
            long sampleSum = 0;
            for (int i = 0; i < recentCount; i++)
            {
                tickSum += recentTicks[i];
                sampleSum += recentSamples[i];
            }

            recentFactor = sampleSum > 0 ? (double)tickSum / SampleTime(sampleSum).Ticks : 0;
            if (!slow && recentCount >= RecentDecodes / 2 && recentFactor > SlowFactor)
            {
                slow = true;
                change = CaptionEngineState.Slow;
            }
            else if (slow && recentFactor < RecoveredFactor)
            {
                slow = false;
                change = CaptionEngineState.Listening;
            }
        }

        if (change is { } state && !failed)
        {
            Raise(StateChanged, new CaptionEngineStateChange(state));
        }
    }

    private static TimeSpan SampleTime(long samples) =>
        TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);

    /// <summary>Raises an event; one failing subscriber never stops the others or the engine.</summary>
    private static void Raise<T>(Action<T>? handlers, T value)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (Action<T> handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(value);
            }
            catch (Exception)
            {
                // Isolated: see the summary.
            }
        }
    }
}
