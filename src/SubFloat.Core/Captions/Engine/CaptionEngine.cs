using System.Buffers;
using SubFloat.Core.Audio;
using SubFloat.Core.Text;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Captions.Engine;

/// <summary>Re-decodes growing VAD segments into stabilised partials and whole-segment finals.</summary>
/// <remarks>
/// Feed and lifecycle operations are thread-safe. Supply each VAD stream in source order, including
/// contiguous chunks, and keep the chunk memory valid until Feed returns. Feed copies it into engine
/// storage. A segment that exceeds the configured VAD length plus pre-roll and endpoint silence fails
/// with an error. The caller owns the transcriber and can release it after StopAsync or DisposeAsync drains it.
/// A single worker serialises decodes and event delivery. Event subscribers run outside the lock, can call
/// back into the engine, and are isolated from each other's exceptions. An event already selected for
/// delivery can finish concurrently with input or lifecycle changes. Stop waits for the decoder and
/// its cancellation callbacks. It can complete while notification handlers are still running.
/// Only the current segment can publish a partial. Ended segments are finalised in order before
/// another partial decode starts. The final backlog is capped by segment count and written samples
/// (default: eight segments and 60 seconds of audio). These limits exclude active speech and the in-flight
/// decode. At capacity, the oldest queued finals are released to keep the newest audio. A segment larger
/// than the entire sample budget is dropped on its own.
/// Pending state notifications keep the latest transition of each kind, including the latest undelivered error.
/// Audio uses pooled arrays. Appending within capacity allocates no audio storage, and growth rents
/// larger arrays as needed up to the segment capacity. Each segment has one set of bookkeeping objects,
/// and each decode and timer arm allocates its own small state.
/// </remarks>
public sealed class CaptionEngine : IAsyncDisposable
{
    private const int FirstPartialSamples = AudioFormat.CaptionSampleRate * 600 / 1_000;
    private static readonly TimeSpan MinimumStep = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MaximumScalableDecodeTime = TimeSpan.MaxValue / 1.2;

    private readonly Lock gate = new();
    private readonly ITranscriber transcriber;
    private readonly TimeProvider timeProvider;
    private readonly TranscriptionOptions options;
    private readonly int maxSegmentSamples;
    private readonly int initialSegmentSamples;
    private readonly Queue<Segment> pendingFinals = new();
    private readonly List<CaptionEngineStateChange> stateChanges = new(3);
    private int queuedFinalSamples;
    private long droppedFinalCount;
    private CaptionEngineState state;
    private Segment? active;
    private Decode? inFlight;
    private ITimer? timer;
    private long timerGeneration;
    private bool workerRunning;
    private bool running;
    private bool disposed;

    public CaptionEngine(
        ITranscriber transcriber, TimeProvider timeProvider, TranscriptionOptions? options = null, VadOptions? vad = null)
    {
        ArgumentNullException.ThrowIfNull(transcriber);
        ArgumentNullException.ThrowIfNull(timeProvider);
        this.transcriber = transcriber;
        this.timeProvider = timeProvider;
        this.options = options ?? new TranscriptionOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(this.options.MaxQueuedFinalSegments, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(this.options.MaxQueuedFinalSamples, 1);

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
        initialSegmentSamples = Math.Max(vad.PreRollSamples, vad.FrameSize);
    }

    public event Action<PartialUpdatedEvent>? PartialUpdated;
    public event Action<FinalizedEvent>? Finalized;
    public event Action<CaptionEngineStateChange>? StateChanged;

    /// <summary>Number of finals dropped because of the queue limits, cumulative across starts and stops.</summary>
    public long DroppedFinalCount => Interlocked.Read(ref droppedFinalCount);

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
            if (!running || active?.Start == value)
            {
                return;
            }

            CancelPartialLocked();
            DisarmTimerLocked();
            ReleaseActiveLocked();
            active = new Segment(value, ArrayPool<float>.Shared.Rent(initialSegmentSamples));
            ChangeStateLocked(new(CaptionEngineState.Listening));
            ScheduleLocked();
        }
    }

    public void Feed(SpeechChunkEvent value)
    {
        lock (gate)
        {
            if (active is not { } segment || segment.Start.SegmentId != value.SegmentId ||
                value.StartSample - segment.Start.StartSample != segment.SampleCount || value.Samples.IsEmpty)
            {
                return;
            }

            if (value.Samples.Length > maxSegmentSamples - segment.SampleCount)
            {
                FailActiveLocked(new InvalidOperationException("Speech exceeded the caption engine's segment capacity."));
            }
            else
            {
                AppendAudioLocked(segment, value.Samples.Span);
            }

            ScheduleLocked();
        }
    }

    public void Feed(SpeechEndedEvent value)
    {
        lock (gate)
        {
            if (active is not { } segment || segment.Start.SegmentId != value.SegmentId ||
                segment.Start.StartSample != value.StartSample)
            {
                return;
            }

            if (value.EndSample - value.StartSample != segment.SampleCount)
            {
                FailActiveLocked(new InvalidOperationException("The speech endpoint does not match the buffered audio."));
            }
            else
            {
                CancelPartialLocked();
                DisarmTimerLocked();
                segment.End = value;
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
        ReleaseActiveLocked();
        while (pendingFinals.Count > 0)
        {
            ReleaseAudioLocked(DequeueFinalLocked());
        }

        DisarmTimerLocked();

        if (inFlight is { } decode)
        {
            decode.Discarded = true;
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
        if (segment.SampleCount > options.MaxQueuedFinalSamples)
        {
            DropFinalLocked(segment);
            return;
        }

        while (pendingFinals.Count == options.MaxQueuedFinalSegments ||
               segment.SampleCount > options.MaxQueuedFinalSamples - queuedFinalSamples)
        {
            DropFinalLocked(DequeueFinalLocked());
        }

        pendingFinals.Enqueue(segment);
        queuedFinalSamples += segment.SampleCount;
    }

    private Segment DequeueFinalLocked()
    {
        var segment = pendingFinals.Dequeue();
        queuedFinalSamples -= segment.SampleCount;
        return segment;
    }

    private void DropFinalLocked(Segment segment)
    {
        ReleaseAudioLocked(segment);
        Interlocked.Increment(ref droppedFinalCount);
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

        if (segment.DecodedSamples == 0)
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
                        inFlight = decode = new Decode(ended);
                        ReleaseAudioLocked(ended);
                    }
                    else if (PartialDelayLocked() == TimeSpan.Zero)
                    {
                        inFlight = decode = new Decode(active!);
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
                else
                {
                    await DecodeAsync(decode!).ConfigureAwait(false);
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

    private async Task DecodeAsync(Decode decode)
    {
        var segment = decode.Segment;
        var token = decode.Cancellation.Token;
        long startedAt = 0;
        TimeSpan elapsed = TimeSpan.Zero;
        PartialUpdatedEvent? partial = null;
        FinalizedEvent? final = null;
        Exception? error = null;
        bool publish;

        try
        {
            try
            {
                token.ThrowIfCancellationRequested();
                startedAt = timeProvider.GetTimestamp();
                var result = await transcriber.TranscribeAsync(
                    decode.Buffer.AsMemory(0, decode.SampleCount), options, token).ConfigureAwait(false);
                elapsed = timeProvider.GetElapsedTime(startedAt);
                token.ThrowIfCancellationRequested();

                string? language = string.IsNullOrWhiteSpace(result.Language) ? options.Language : result.Language;
                if (decode.End is { } end)
                {
                    string text = segment.Stabilizer.Finalize(result.Text, language).Committed;
                    final = new(end.SegmentId, text, end.StartTime, end.EndTime, language);
                }
                else
                {
                    var text = segment.Stabilizer.Update(result.Text, language);
                    partial = new(segment.Start.SegmentId, text.Committed, text.Tail, language);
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
                publish = !decode.Discarded && (decode.End.HasValue || stillCurrent);
                // Finals take priority, so the only pending final for an in-flight partial
                // can be at the head of the queue.
                bool ending = error is not null && pendingFinals.TryPeek(out var firstFinal) &&
                    ReferenceEquals(firstFinal, segment);

                if (!decode.Discarded && error is not null && (publish || ending))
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
                        ChangeStateLocked(new(CaptionEngineState.Listening));
                    }
                }
                else if (publish && partial is not null)
                {
                    segment.DecodedSamples = decode.SampleCount;
                    segment.LastDecodeStart = startedAt;
                    segment.Step = CalculatePartialStep(elapsed);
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

    private static TimeSpan CalculatePartialStep(TimeSpan elapsed)
    {
        if (elapsed <= TimeSpan.Zero)
        {
            return MinimumStep;
        }

        var measured = elapsed >= MaximumScalableDecodeTime ? TimeSpan.MaxValue : elapsed * 1.2;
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

    private sealed class Segment(SpeechStartedEvent start, float[] buffer)
    {
        public SpeechStartedEvent Start { get; } = start;
        public SpeechEndedEvent? End { get; set; }
        public float[]? Buffer { get; set; } = buffer;
        public int SampleCount { get; set; }
        public HypothesisStabilizer Stabilizer { get; } = new();
        public int DecodedSamples { get; set; }
        public long LastDecodeStart { get; set; }
        public TimeSpan Step { get; set; }
    }

    private sealed class Decode(Segment segment)
    {
        public Segment Segment { get; } = segment;
        public SpeechEndedEvent? End { get; } = segment.End;
        public float[]? Buffer { get; set; } = segment.Buffer;
        public int SampleCount { get; } = segment.SampleCount;
        public CancellationTokenSource Cancellation { get; } = new();
        public TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task? Cancelling { get; private set; }
        public bool Returned { get; set; }
        public bool Discarded { get; set; }

        public void Cancel()
        {
            if (!Returned)
            {
                Cancelling ??= Cancellation.CancelAsync();
            }
        }
    }
}
