using System.Buffers;
using SubFloat.Core.Audio;
using SubFloat.Core.Text;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Captions.Engine;

/// <summary>Re-decodes growing VAD segments into stabilised partials, soft commits and VAD finals.</summary>
/// <remarks>
/// Feed and lifecycle operations are thread-safe. Supply each VAD stream in source order, including
/// contiguous chunks, and keep the chunk memory valid until Feed returns. Feed copies it into engine
/// storage. An input chunk that would exceed capacity fails with an error. Capacity is the VAD
/// length rounded to frames plus pre-roll and endpoint silence (491,200 samples by default).
/// Continuous speech rolls into continuations, whose negative IDs are reserved by the engine.
/// The caller owns the transcriber and can release it after StopAsync or DisposeAsync drains it.
/// A single worker serialises decodes and event delivery. Event subscribers run outside the lock, can call
/// back into the engine, and are isolated from each other's exceptions. An event already selected for
/// delivery can finish concurrently with input or lifecycle changes. Stop waits for the decoder and
/// its cancellation callbacks. It can complete while notification handlers are still running.
/// Only the current segment can publish a partial. Ended segments are finalised in order before
/// another partial decode starts. Continuous speech never waits for a VAD pause: once the active window
/// reaches the soft-commit length (eight seconds), or its committed text fills the two visible lines, the
/// window is split at the quietest 100 ms of its last two seconds (a word gap) and the audio before the
/// cut is queued as a final, so every sample is decoded exactly once as a final and no word is cut in
/// half. If the decoder is so slow that the window reaches 20 seconds, the split happens on input and the
/// stale partial decode is cancelled; the audio is still kept. The final backlog is capped by segment
/// count and written samples (default: sixteen segments and 30 seconds of audio, which bounds the lag).
/// These limits exclude active speech and the in-flight decode. Only a decoder that stays slower than
/// real time can fill it: the oldest queued finals are then released to keep the newest audio, counted
/// in <see cref="DroppedFinalCount"/>, and the engine reports <see cref="CaptionEngineState.Slow"/>.
/// A segment larger than the entire sample budget is dropped on its own. At most one active buffer and
/// one decoder snapshot sit outside the queue.
/// Slow means sustained real-time factor above 0.8 over the last four completed decodes (the first
/// decode after start is warm-up), a single decode of five seconds or more that overruns its audio,
/// two finals in a row more than ten seconds behind live input, or a dropped final. It clears once the
/// recent factor falls below 0.7. A partial whose decode would carry the window past the commit length
/// is skipped and the window committed at once, so no audio is decoded twice.
/// Pending state notifications keep the latest transition of each kind (at most four).
/// Acoustic cuts use a shared two-second ring. At most 4,096 UTF-16 code units from any one
/// hypothesis are considered, bounding stored decoder text, including continuation prompts.
/// Audio uses pooled arrays. Appending within capacity allocates no audio storage, and growth rents
/// larger arrays as needed up to the segment capacity. Each segment has one set of bookkeeping objects,
/// and each decode and timer arm allocates its own small state.
/// </remarks>
public sealed partial class CaptionEngine : IAsyncDisposable
{
    private const int FirstPartialSamples = AudioFormat.CaptionSampleRate * 600 / 1_000;
    private static readonly TimeSpan MinimumStep = TimeSpan.FromMilliseconds(500);
    private const double MaximumStepFactor = 10;
    private static readonly TimeSpan MaximumScalableDecodeTime = TimeSpan.MaxValue / MaximumStepFactor;

    private readonly Lock gate = new();
    private readonly ITranscriber transcriber;
    private readonly TimeProvider timeProvider;
    private readonly TranscriptionOptions options;
    private readonly CaptionEngineOptions engineOptions;
    private readonly FrameEnergy energy;
    private readonly float initialNoiseFloor;
    private readonly HallucinationFilter hallucinations = new();
    private readonly int maxSegmentSamples;
    private readonly int maxWindowSamples;
    private readonly int softCommitSamples;
    private readonly int initialSegmentSamples;
    private readonly Queue<Segment> pendingFinals = new();
    private readonly List<CaptionEngineStateChange> stateChanges = new(4);
    private readonly long[] recentDecodeTicks = new long[RecentDecodes];
    private readonly long[] recentAudioTicks = new long[RecentDecodes];
    private int recentCount;
    private int recentNext;
    private bool warmedUp;
    private int queuedFinalSamples;
    private long droppedFinalCount;
    private long decodeCount;
    private long decodeTicks;
    private long decodedSamples;
    private long lastDecode;
    private long recentRealTimeFactor;
    private long liveSample;
    private int laggingFinals;
    private CaptionEngineState state;
    private Segment? active;
    private Decode? inFlight;
    private ITimer? timer;
    private long timerGeneration;
    private bool workerRunning;
    private bool running;
    private bool disposed;
    private int nextContinuationId = int.MinValue;
    private bool slow;

    public CaptionEngine(
        ITranscriber transcriber, TimeProvider timeProvider, TranscriptionOptions? options = null, VadOptions? vad = null,
        CaptionEngineOptions? engineOptions = null)
    {
        ArgumentNullException.ThrowIfNull(transcriber);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.transcriber = transcriber;
        this.timeProvider = timeProvider;
        this.options = options ?? new TranscriptionOptions();
        this.engineOptions = engineOptions ?? new CaptionEngineOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(this.engineOptions.MaxQueuedFinalSegments, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(this.engineOptions.MaxQueuedFinalSamples, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(this.engineOptions.VisibleCellsPerLine, 2);

        vad ??= new VadOptions();
        vad.Validate();
        if (vad.SampleRate != AudioFormat.CaptionSampleRate)
        {
            throw new ArgumentException("Caption input must be 16 kHz.", nameof(vad));
        }

        // LC-7 signals its limit at a frame boundary and leaves the actual endpoint to the caller.
        long speechFrames = (vad.MaxSegmentSamples + vad.FrameSize - 1) / vad.FrameSize;
        maxSegmentSamples = checked(vad.PreRollSamples +
            (int)(Math.Max(speechFrames, vad.SpeechStartFrames) + vad.EndSilenceFrames) * vad.FrameSize);
        maxWindowSamples = Math.Min(MaxWindowSamples, maxSegmentSamples);
        softCommitSamples = Math.Min(SoftCommitSamples, maxWindowSamples);
        initialSegmentSamples = vad.PreRollSamples + vad.SpeechStartFrames * vad.FrameSize;
        energy = new FrameEnergy(vad.FrameSize);
        initialNoiseFloor = Math.Max(vad.MinNoiseFloorRms, vad.InitialNoiseFloorRms);
    }

    public event Action<PartialUpdatedEvent>? PartialUpdated;
    public event Action<FinalizedEvent>? Finalized;
    public event Action<CaptionEngineStateChange>? StateChanged;

    /// <summary>Number of finals dropped because of queue limits or age, cumulative across starts and stops.</summary>
    public long DroppedFinalCount => Interlocked.Read(ref droppedFinalCount);

    /// <summary>Completed decodes and their real-time factor, cumulative across starts and stops (diagnostics only).</summary>
    public CaptionDecodeStats DecodeStats
    {
        get
        {
            long last = Interlocked.Read(ref lastDecode);
            return new CaptionDecodeStats(
                Interlocked.Read(ref decodeCount),
                TimeSpan.FromTicks(Interlocked.Read(ref decodeTicks)),
                SamplesToTime(Interlocked.Read(ref decodedSamples)),
                TimeSpan.FromTicks(last >>> 24),
                SamplesToTime(last & 0xFF_FFFF),
                RecentRealTimeFactor);
        }
    }

    /// <summary>Whether the worker has work in hand (a decode, a notification or more queued work).</summary>
    internal bool WorkerRunning
    {
        get
        {
            lock (gate)
            {
                return workerRunning;
            }
        }
    }

    /// <summary>Written samples across queued finals (never above <see cref="CaptionEngineOptions.MaxQueuedFinalSamples"/>).</summary>
    internal int QueuedFinalSamples
    {
        get
        {
            lock (gate)
            {
                return queuedFinalSamples;
            }
        }
    }

    /// <summary>How many earlier finals the active window keeps reachable through its predecessor links.</summary>
    internal int PredecessorChainLength
    {
        get
        {
            lock (gate)
            {
                int length = 0;
                for (var segment = active?.Predecessor; segment is not null; segment = segment.Predecessor)
                {
                    length++;
                }

                return length;
            }
        }
    }

    /// <summary>Real-time factor over the last four completed decodes of this run, or 0 before they complete.</summary>
    public double RecentRealTimeFactor => BitConverter.Int64BitsToDouble(Interlocked.Read(ref recentRealTimeFactor));

    /// <summary>Begins accepting VAD events. Safe to call again after stopping.</summary>
    public void Start()
    {
        lock (gate)
        {
            if (disposed || running)
            {
                return;
            }

            running = true;
            ChangeStateLocked(new(CaptionEngineState.Listening));
            ScheduleLocked();
        }
    }

    public void Feed(SpeechStartedEvent value)
    {
        lock (gate)
        {
            if (!running || active?.Source == value)
            {
                return;
            }

            CancelPartialLocked();
            DisarmTimerLocked();
            ReleaseActiveLocked();
            active = new Segment(value, ArrayPool<float>.Shared.Rent(initialSegmentSamples), initialNoiseFloor, options);
            energy.Reset();
            ChangeStateLocked(new(ReadyState));
            ScheduleLocked();
        }
    }

    public void Feed(SpeechChunkEvent value) => Feed(value, initialNoiseFloor);

    /// <summary>Feeds audio with the current VAD noise-floor RMS for filtering decoder results.</summary>
    public void Feed(SpeechChunkEvent value, float noiseFloorRms)
    {
        lock (gate)
        {
            if (active is not { } segment || segment.Source.SegmentId != value.SegmentId ||
                value.StartSample - segment.Start.StartSample != segment.SampleCount || value.Samples.IsEmpty)
            {
                return;
            }

            // A decoder too slow to commit in time must not grow the window without bound: commit
            // the backlog as a final now (keeping its audio) and continue from a word gap near live.
            if (segment.SampleCount > 0 && value.Samples.Length > maxWindowSamples - segment.SampleCount)
            {
                if (inFlight is { End: null } stale && ReferenceEquals(stale.Segment, segment))
                {
                    stale.Discard = DecodeDiscard.Backlog;
                }

                SplitLocked(segment);
                segment = active!;
            }

            if (value.Samples.Length > maxSegmentSamples - segment.SampleCount)
            {
                FailActiveLocked(new InvalidOperationException("Speech exceeded the caption engine's segment capacity."));
            }
            else
            {
                AppendAudioLocked(segment, value.Samples.Span);
                segment.NoiseFloor = noiseFloorRms;
                liveSample = value.StartSample + value.Samples.Length;
            }

            ScheduleLocked();
        }
    }

    public void Feed(SpeechEndedEvent value)
    {
        lock (gate)
        {
            if (active is not { } segment || segment.Source.SegmentId != value.SegmentId ||
                segment.Source.StartSample != value.StartSample)
            {
                return;
            }

            if (value.EndSample - segment.Start.StartSample != segment.SampleCount)
            {
                FailActiveLocked(new InvalidOperationException("The speech endpoint does not match the buffered audio."));
            }
            else if (segment.SampleCount == 0)
            {
                ReleaseActiveLocked();
            }
            else
            {
                CancelPartialLocked();
                DisarmTimerLocked();
                segment.End = value with
                {
                    SegmentId = segment.Start.SegmentId,
                    StartSample = segment.Start.StartSample,
                    StartTime = segment.Start.StartTime,
                };
                segment.Rms = energy.Rms(segment.SampleCount);
                active = null;
                EnqueueFinalLocked(segment);
            }

            ScheduleLocked();
        }
    }

    /// <summary>Discards buffered speech and drains any in-flight decode.</summary>
    public Task StopAsync()
    {
        lock (gate)
        {
            return StopLocked();
        }
    }

    /// <summary>Permanently stops the engine and drains any in-flight decode.</summary>
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            disposed = true;
            return new ValueTask(StopLocked());
        }
    }

    private Task StopLocked()
    {
        running = false;
        slow = false;
        ResetRecentLocked();
        ReleaseActiveLocked();
        while (pendingFinals.Count > 0)
        {
            ReleaseAudioLocked(DequeueFinalLocked());
        }

        DisarmTimerLocked();

        if (inFlight is { } decode)
        {
            decode.Discard = DecodeDiscard.Stop;
            decode.Cancel();
        }

        ChangeStateLocked(new(CaptionEngineState.Stopped));
        ScheduleLocked();
        return inFlight?.Drained.Task ?? Task.CompletedTask;
    }

    private void FailActiveLocked(Exception error)
    {
        int id = active!.Start.SegmentId;
        CancelPartialLocked();
        DisarmTimerLocked();
        ReleaseActiveLocked();
        ChangeStateLocked(new(CaptionEngineState.Error, id, error));
    }

    private void CancelPartialLocked()
    {
        if (inFlight is { End: null } decode && ReferenceEquals(active, decode.Segment))
        {
            decode.Cancel();
        }
    }

    private void AppendAudioLocked(Segment segment, ReadOnlySpan<float> samples)
    {
        int required = segment.SampleCount + samples.Length;
        var buffer = segment.Buffer!;
        if (required > buffer.Length)
        {
            int capacity = (int)Math.Min(maxSegmentSamples, Math.Max(required, 2L * buffer.Length));
            var replacement = ArrayPool<float>.Shared.Rent(capacity);
            buffer.AsSpan(0, segment.SampleCount).CopyTo(replacement);
            ReleaseAudioLocked(segment);
            segment.Buffer = buffer = replacement;
        }

        samples.CopyTo(buffer.AsSpan(segment.SampleCount));
        energy.Append(samples);
        segment.SampleCount = required;
    }

    private void ReleaseActiveLocked()
    {
        if (active is { } segment)
        {
            ReleaseAudioLocked(segment);
            active = null;
        }
    }

    private void ReleaseAudioLocked(Segment segment)
    {
        var buffer = segment.Buffer;
        segment.Buffer = null;
        // The single decode pins its snapshot. If the segment lets go first, the decode returns it.
        if (buffer is not null && !ReferenceEquals(inFlight?.Buffer, buffer))
        {
            ArrayPool<float>.Shared.Return(buffer);
        }
    }

    private void EnqueueFinalLocked(Segment segment)
    {
        if (segment.SampleCount > engineOptions.MaxQueuedFinalSamples)
        {
            DropFinalLocked(segment);
            return;
        }

        while (pendingFinals.Count == engineOptions.MaxQueuedFinalSegments ||
               segment.SampleCount > engineOptions.MaxQueuedFinalSamples - queuedFinalSamples)
        {
            var dropped = DequeueFinalLocked();
            DropFinalLocked(dropped);
            if (ReferenceEquals(segment.Predecessor, dropped))
            {
                segment.Predecessor = null;
            }
        }

        pendingFinals.Enqueue(segment);
        queuedFinalSamples += segment.SampleCount;
    }

    private Segment DequeueFinalLocked()
    {
        var segment = pendingFinals.Dequeue();
        queuedFinalSamples -= segment.SampleCount;
        // Everything before it has been decoded or dropped already.
        segment.Predecessor = null;
        return segment;
    }

    /// <summary>Only a decoder that stays behind real time overflows the backlog; losing audio is never silent.</summary>
    private void DropFinalLocked(Segment segment)
    {
        ReleaseAudioLocked(segment);
        segment.Predecessor = null;
        DetachSuccessorLocked(segment);
        Interlocked.Increment(ref droppedFinalCount);
        if (!slow)
        {
            slow = true;
            ChangeStateLocked(new(CaptionEngineState.Slow));
        }
    }

    private void ChangeStateLocked(CaptionEngineStateChange change)
    {
        if (state == change.State && change.State != CaptionEngineState.Error)
        {
            return;
        }

        state = change.State;
        // Retain at most one transition per kind, in the order of their latest occurrences.
        for (int index = 0; index < stateChanges.Count; index++)
        {
            if (stateChanges[index].State == change.State)
            {
                stateChanges.RemoveAt(index);
                break;
            }
        }

        stateChanges.Add(change);
    }

    // Returns null until there is new audio worth decoding. The step runs from the last
    // decode's start timestamp, so decoder work consumes part of the scheduling interval.
    private TimeSpan? PartialDelayLocked()
    {
        if (active is not { } segment || segment.SampleCount < FirstPartialSamples ||
            segment.SampleCount == segment.DecodedSamples)
        {
            return null;
        }

        if (segment.DecodedSamples == 0 || segment.SampleCount >= softCommitSamples)
        {
            return TimeSpan.Zero;
        }

        try
        {
            var remaining = segment.Step - timeProvider.GetElapsedTime(segment.LastDecodeStart);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }
        catch (Exception failure)
        {
            FailActiveLocked(failure);
            return null;
        }
    }

    private void ScheduleLocked()
    {
        if (workerRunning)
        {
            return;
        }

        if (stateChanges.Count == 0 && pendingFinals.Count == 0)
        {
            TimeSpan? delay = PartialDelayLocked();
            if (delay != TimeSpan.Zero && stateChanges.Count == 0)
            {
                try
                {
                    if (delay is { } wait && timer is null)
                    {
                        ArmTimerLocked(wait);
                    }

                    return;
                }
                catch (Exception failure)
                {
                    FailActiveLocked(failure);
                }
            }
        }

        DisarmTimerLocked();
        workerRunning = true;
        _ = Task.Run(RunWorkerAsync);
    }

    private void ArmTimerLocked(TimeSpan wait)
    {
        // Timer implementations have millisecond granularity; round up to avoid a zero-delay spin.
        double milliseconds = Math.Clamp(Math.Ceiling(wait.TotalMilliseconds), 1, uint.MaxValue - 1d);
        long generation = ++timerGeneration;
        timer = timeProvider.CreateTimer(_ => TimerElapsed(generation), null,
            TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
    }

    private void TimerElapsed(long generation)
    {
        lock (gate)
        {
            if (timer is not null && generation == timerGeneration)
            {
                DisarmTimerLocked();
                ScheduleLocked();
            }
        }
    }

    private void DisarmTimerLocked()
    {
        var armed = timer;
        timer = null;
        armed?.Dispose();
    }

    private async Task RunWorkerAsync()
    {
        try
        {
            while (true)
            {
                CaptionEngineStateChange? change = null;
                Decode? decode = null;
                lock (gate)
                {
                    if (stateChanges.Count > 0)
                    {
                        change = stateChanges[0];
                        stateChanges.RemoveAt(0);
                    }
                    else if (pendingFinals.Count > 0)
                    {
                        var ended = DequeueFinalLocked();
                        inFlight = decode = new Decode(ended, ended.Rms);
                        ReleaseAudioLocked(ended);
                    }
                    else if (PartialDelayLocked() == TimeSpan.Zero)
                    {
                        var segment = active!;
                        if (segment.SampleCount >= softCommitSamples || PartialWouldOvershootLocked(segment))
                        {
                            // The window is long enough: decode it once as a final instead of again as a partial.
                            SplitLocked(segment);
                        }
                        else
                        {
                            inFlight = decode = new Decode(segment, energy.Rms(segment.SampleCount));
                        }
                    }
                    else
                    {
                        return;
                    }
                }

                if (change is not null)
                {
                    Publish(StateChanged, change);
                }
                else if (decode is not null)
                {
                    await DecodeAsync(decode).ConfigureAwait(false);
                }
            }
        }
        catch (Exception failure)
        {
            lock (gate)
            {
                ChangeStateLocked(new(CaptionEngineState.Error, Error: failure));
            }
        }
        finally
        {
            lock (gate)
            {
                workerRunning = false;
                ScheduleLocked();
            }
        }
    }

    private static TimeSpan SamplesToTime(long samples) =>
        TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);

    /// <summary>Lock-free and allocation-free: four interlocked writes per completed decode.</summary>
    private void RecordDecode(TimeSpan elapsed, int samples)
    {
        long ticks = Math.Max(0, elapsed.Ticks);
        Interlocked.Increment(ref decodeCount);
        Interlocked.Add(ref decodeTicks, ticks);
        Interlocked.Add(ref decodedSamples, samples);

        // The last decode packs its time (upper 39 bits, ~15 h) and samples (lower 24 bits, ~17 min) into one word.
        long packed = (Math.Min(ticks, (1L << 39) - 1) << 24) | (long)(uint)Math.Clamp(samples, 0, 0xFF_FFFF);
        Interlocked.Exchange(ref lastDecode, packed);
    }

    private async Task DecodeAsync(Decode decode)
    {
        var segment = decode.Segment;
        var token = decode.Cancellation.Token;
        long startedAt = 0;
        bool started = false;
        TimeSpan elapsed = TimeSpan.Zero;
        PartialUpdatedEvent? partial = null;
        FinalizedEvent? final = null;
        Exception? error = null;
        (int Samples, int TextLength) wordCut = default;
        bool completed = false;
        bool publish;

        try
        {
            try
            {
                token.ThrowIfCancellationRequested();
                startedAt = timeProvider.GetTimestamp();
                started = true;
                TranscriptionResult result;
                try
                {
                    result = await transcriber.TranscribeAsync(
                        decode.Buffer.AsMemory(0, decode.SampleCount), OptionsFor(decode), token).ConfigureAwait(false);
                }
                finally
                {
                    // Backlog cancellations also provide a duration for the slow streak.
                    elapsed = timeProvider.GetElapsedTime(startedAt);
                }

                token.ThrowIfCancellationRequested();
                completed = true;
                RecordDecode(elapsed, decode.SampleCount);

                string? language = string.IsNullOrWhiteSpace(result.Language) ? options.Language : result.Language;
                string hypothesis = PrepareHypothesis(decode, result, language);
                if (decode.End is { } end)
                {
                    if (hypothesis.Length > 0)
                    {
                        string text = decode.Stabilizer.Finalize(hypothesis, language).Committed;
                        final = new(end.SegmentId, text, end.StartTime, end.EndTime, language);
                    }
                }
                else
                {
                    var stabilized = decode.Stabilizer.Update(hypothesis, language);
                    if (hypothesis.Length > 0)
                    {
                        partial = new(decode.Start.SegmentId, stabilized.Committed, stabilized.Tail, language);
                        wordCut = FindWordCut(decode, result, hypothesis, stabilized.Committed, language);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Ending speech or stopping can cancel a decode.
            }
            catch (Exception failure)
            {
                error = failure;
            }

            Task? cancelling;
            lock (gate)
            {
                decode.Returned = true;
                cancelling = decode.Cancelling;
            }

            if (cancelling is not null)
            {
                try
                {
                    await cancelling.ConfigureAwait(false);
                }
                catch (AggregateException)
                {
                    // CancelAsync runs every callback even if a decoder's callback throws.
                }
            }

            lock (gate)
            {
                bool stillCurrent = ReferenceEquals(active, segment);
                bool discarded = decode.Discard != DecodeDiscard.None;
                publish = !discarded && (decode.End.HasValue || stillCurrent);
                // Finals take priority, so the only pending final for an in-flight partial
                // can be at the head of the queue.
                bool ending = error is not null && pendingFinals.TryPeek(out var firstFinal) &&
                    ReferenceEquals(firstFinal, segment);

                if (!discarded && error is not null && (publish || ending))
                {
                    if (stillCurrent)
                    {
                        ReleaseActiveLocked();
                    }

                    if (ending)
                    {
                        ReleaseAudioLocked(DequeueFinalLocked());
                    }

                    ChangeStateLocked(new(CaptionEngineState.Error, segment.Start.SegmentId, error));
                    if (active is not null || pendingFinals.Count > 0)
                    {
                        ChangeStateLocked(new(ReadyState));
                    }
                }
                else if (publish && completed)
                {
                    ObserveDecodeLocked(elapsed, decode.SampleCount);
                    if (decode.End is { } finished)
                    {
                        HandOverPromptLocked(segment, final?.Text);
                        ObserveLagLocked(finished.EndSample);
                    }
                    else if (partial is not null && ExceedsVisibleLines(partial.Committed, partial.Language))
                    {
                        if (wordCut.Samples > 0)
                        {
                            final = CommitWordsLocked(segment, partial, wordCut);
                            partial = null;
                        }
                        else
                        {
                            // The partial still shows until the final of the same audio replaces it.
                            SplitLocked(segment);
                        }
                    }
                    else
                    {
                        segment.DecodedSamples = decode.SampleCount;
                        segment.LastDecodeStart = startedAt;
                        segment.Step = CalculatePartialStep(elapsed);
                        if (segment.SampleCount >= softCommitSamples - CommitLookaheadSamples &&
                            segment.SampleCount + StepSamples(segment.Step - elapsed) >= softCommitSamples)
                        {
                            // The next partial would already reach the commit length: commit now, a step earlier.
                            SplitLocked(segment);
                        }
                    }
                }
                else if (decode.Discard == DecodeDiscard.Backlog && started)
                {
                    // A partial overtaken by its window still spent decoder time on that audio.
                    ObserveDecodeLocked(elapsed, decode.SampleCount);
                }

                if (decode.End is not null && (error is not null || !completed))
                {
                    DetachSuccessorLocked(segment);
                }
            }
        }
        finally
        {
            lock (gate)
            {
                inFlight = null;
                try
                {
                    decode.Cancellation.Dispose();
                    if (!ReferenceEquals(decode.Buffer, segment.Buffer))
                    {
                        ArrayPool<float>.Shared.Return(decode.Buffer!);
                    }

                    decode.Buffer = null;
                }
                finally
                {
                    decode.Drained.TrySetResult();
                }
            }
        }

        if (publish && partial is not null)
        {
            Publish(PartialUpdated, partial);
        }
        else if (publish && final is not null)
        {
            Publish(Finalized, final);
        }
    }

    private static long StepSamples(TimeSpan wait) =>
        wait <= TimeSpan.Zero ? 0 : (long)Math.Min(int.MaxValue, wait.TotalSeconds * AudioFormat.CaptionSampleRate);

    /// <summary>
    /// Spaces partials by 1.2 times their decode time, and further apart when the decoder is near real time: each
    /// second of audio needs one final decode of about the recent factor, so partials only use what is left over.
    /// A busy decoder skips intermediate partials instead of falling behind on finals.
    /// </summary>
    private TimeSpan CalculatePartialStep(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
        {
            return MinimumStep;
        }

        double load = RecentRealTimeFactor;
        double factor = load >= 0.9 ? MaximumStepFactor : Math.Clamp(1 / (1 - load), 1.2, MaximumStepFactor);
        var measured = elapsed >= MaximumScalableDecodeTime ? TimeSpan.MaxValue : elapsed * factor;
        return measured > MinimumStep ? measured : MinimumStep;
    }

    private static void Publish<T>(Action<T>? handlers, T value)
    {
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(value);
            }
            catch (Exception)
            {
                // One subscriber must not prevent other subscribers or the next decode from running.
            }
        }
    }

    private sealed class Segment(
        SpeechStartedEvent source, float[]? buffer, float noiseFloor, TranscriptionOptions options)
    {
        public SpeechStartedEvent Source { get; } = source;
        public SpeechStartedEvent Start { get; set; } = source;
        public SpeechEndedEvent? End { get; set; }
        public float[]? Buffer { get; set; } = buffer;
        public int SampleCount { get; set; }
        public float NoiseFloor { get; set; } = noiseFloor;
        public float Rms { get; set; }
        public TranscriptionOptions Options { get; set; } = options;
        public HypothesisStabilizer Stabilizer { get; set; } = new();
        public int DecodedSamples { get; set; }
        public string? PreviousFinal { get; set; }

        /// <summary>The split-off final whose text becomes this window's prompt once it is decoded.</summary>
        public Segment? Predecessor { get; set; }
        public long LastDecodeStart { get; set; }
        public TimeSpan Step { get; set; }
    }

    private enum DecodeDiscard
    {
        None,
        Backlog,
        Stop,
    }

    private sealed class Decode(Segment segment, float rms)
    {
        public Segment Segment { get; } = segment;
        public SpeechStartedEvent Start { get; } = segment.Start;
        public SpeechEndedEvent? End { get; } = segment.End;
        public float[]? Buffer { get; set; } = segment.Buffer;
        public int SampleCount { get; } = segment.SampleCount;
        public HypothesisStabilizer Stabilizer { get; } = segment.Stabilizer;
        public TranscriptionOptions Options { get; } = segment.Options;
        public string? PreviousText { get; } = segment.PreviousFinal;
        public float Rms { get; } = rms;
        public float NoiseFloor { get; } = segment.NoiseFloor;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Cancelling { get; private set; }
        public bool Returned { get; set; }
        public DecodeDiscard Discard { get; set; }

        public void Cancel()
        {
            if (!Returned)
            {
                Cancelling ??= Cancellation.CancelAsync();
            }
        }
    }
}
