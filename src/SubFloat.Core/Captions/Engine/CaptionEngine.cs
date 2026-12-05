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
/// another partial decode starts.
/// </remarks>
public sealed class CaptionEngine : IAsyncDisposable
{
    private const int FirstPartialSamples = AudioFormat.CaptionSampleRate * 600 / 1_000;
    private static readonly TimeSpan MinimumStep = TimeSpan.FromMilliseconds(500);

    private readonly Lock gate = new();
    private readonly ITranscriber transcriber;
    private readonly TimeProvider timeProvider;
    private readonly TranscriptionOptions options;
    private readonly int maxSegmentSamples;
    private readonly Queue<Segment> pendingFinals = new();
    private readonly Queue<CaptionEngineStateChange> stateChanges = new();
    private CaptionEngineState state;
    private Segment? active;
    private Decode? inFlight;
    private ITimer? timer;
    private bool timerArmed;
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
    }

    public event Action<PartialUpdatedEvent>? PartialUpdated;
    public event Action<FinalizedEvent>? Finalized;
    public event Action<CaptionEngineStateChange>? StateChanged;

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
            active = new Segment(value);
            ChangeStateLocked(new(CaptionEngineState.Listening));
            ScheduleLocked();
        }
    }

    public void Feed(SpeechChunkEvent value)
    {
        lock (gate)
        {
            if (active is not { } segment || segment.Start.SegmentId != value.SegmentId ||
                value.StartSample - segment.Start.StartSample != segment.Audio.WrittenCount || value.Samples.IsEmpty)
            {
                return;
            }

            if (value.Samples.Length > maxSegmentSamples - segment.Audio.WrittenCount)
            {
                FailActiveLocked(new InvalidOperationException("Speech exceeded the caption engine's segment capacity."));
            }
            else
            {
                value.Samples.Span.CopyTo(segment.Audio.GetSpan(value.Samples.Length));
                segment.Audio.Advance(value.Samples.Length);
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

            if (value.EndSample - value.StartSample != segment.Audio.WrittenCount)
            {
                FailActiveLocked(new InvalidOperationException("The speech endpoint does not match the buffered audio."));
            }
            else
            {
                CancelPartialLocked();
                DisarmTimerLocked();
                segment.End = value;
                pendingFinals.Enqueue(segment);
                active = null;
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
        active = null;
        pendingFinals.Clear();
        timer?.Dispose();
        timer = null;
        timerArmed = false;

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
        active = null;
        ChangeStateLocked(new(CaptionEngineState.Error, id, error));
    }

    private void CancelPartialLocked()
    {
        if (inFlight is { End: null } decode && ReferenceEquals(active, decode.Segment))
        {
            decode.Cancel();
        }
    }

    private void ChangeStateLocked(CaptionEngineStateChange change)
    {
        if (state != change.State || change.State == CaptionEngineState.Error)
        {
            state = change.State;
            stateChanges.Enqueue(change);
        }
    }

    // Returns null until there is new audio worth decoding. The step runs from the last
    // decode's start timestamp, so decoder work consumes part of the scheduling interval.
    private TimeSpan? PartialDelayLocked()
    {
        if (active is not { } segment || segment.Audio.WrittenCount < FirstPartialSamples ||
            segment.Audio.WrittenCount == segment.DecodedSamples)
        {
            return null;
        }

        if (segment.DecodedSamples == 0)
        {
            return TimeSpan.Zero;
        }

        var remaining = segment.Step - timeProvider.GetElapsedTime(segment.LastDecodeStart);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    private void ScheduleLocked()
    {
        if (workerRunning)
        {
            return;
        }

        TimeSpan? delay = PartialDelayLocked();
        if (stateChanges.Count > 0 || pendingFinals.Count > 0 || delay == TimeSpan.Zero)
        {
            DisarmTimerLocked();
            workerRunning = true;
            _ = Task.Run(RunWorkerAsync);
        }
        else if (delay is { } wait && !timerArmed)
        {
            // Timer implementations have millisecond granularity; round up to avoid a zero-delay spin.
            double milliseconds = Math.Clamp(Math.Ceiling(wait.TotalMilliseconds), 1, uint.MaxValue - 1d);
            timer ??= timeProvider.CreateTimer(_ => TimerElapsed(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timerArmed = true;
            timer.Change(TimeSpan.FromMilliseconds(milliseconds), Timeout.InfiniteTimeSpan);
        }
    }

    private void TimerElapsed()
    {
        lock (gate)
        {
            timerArmed = false;
            ScheduleLocked();
        }
    }

    private void DisarmTimerLocked()
    {
        if (timerArmed)
        {
            timer!.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            timerArmed = false;
        }
    }

    private async Task RunWorkerAsync()
    {
        while (true)
        {
            CaptionEngineStateChange? change;
            Decode? decode = null;
            lock (gate)
            {
                if (!stateChanges.TryDequeue(out change))
                {
                    if (pendingFinals.TryDequeue(out var ended))
                    {
                        inFlight = decode = new Decode(ended, ended.DetachAudio());
                    }
                    else if (PartialDelayLocked() == TimeSpan.Zero)
                    {
                        var segment = active!;
                        inFlight = decode = new Decode(segment, segment.Audio.WrittenMemory);
                    }
                    else
                    {
                        workerRunning = false;
                        ScheduleLocked();
                        return;
                    }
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

    private async Task DecodeAsync(Decode decode)
    {
        var segment = decode.Segment;
        var token = decode.Cancellation.Token;
        int decodedSamples = decode.Samples.Length;
        long startedAt = timeProvider.GetTimestamp();
        TimeSpan elapsed = TimeSpan.Zero;
        PartialUpdatedEvent? partial = null;
        FinalizedEvent? final = null;
        Exception? error = null;

        try
        {
            token.ThrowIfCancellationRequested();
            var result = await transcriber.TranscribeAsync(decode.Samples, options, token).ConfigureAwait(false);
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
            decode.Samples = default;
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

        bool publish;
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
                    active = null;
                }

                if (ending)
                {
                    pendingFinals.Dequeue();
                }

                ChangeStateLocked(new(CaptionEngineState.Error, segment.Start.SegmentId, error));
                if (active is not null || pendingFinals.Count > 0)
                {
                    ChangeStateLocked(new(CaptionEngineState.Listening));
                }
            }
            else if (publish && partial is not null)
            {
                segment.DecodedSamples = decodedSamples;
                segment.LastDecodeStart = startedAt;
                var measuredStep = elapsed * 1.2;
                segment.Step = measuredStep > MinimumStep ? measuredStep : MinimumStep;
            }

            inFlight = null;
            decode.Cancellation.Dispose();
            decode.Drained.SetResult();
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

    private sealed class Segment(SpeechStartedEvent start)
    {
        public SpeechStartedEvent Start { get; } = start;
        public SpeechEndedEvent? End { get; set; }
        public ArrayBufferWriter<float> Audio { get; private set; } = new();
        public HypothesisStabilizer Stabilizer { get; } = new();
        public int DecodedSamples { get; set; }
        public long LastDecodeStart { get; set; }
        public TimeSpan Step { get; set; }

        public ReadOnlyMemory<float> DetachAudio()
        {
            var samples = Audio.WrittenMemory;
            Audio = new();
            return samples;
        }
    }

    private sealed class Decode(Segment segment, ReadOnlyMemory<float> samples)
    {
        public Segment Segment { get; } = segment;
        public SpeechEndedEvent? End { get; } = segment.End;
        public ReadOnlyMemory<float> Samples { get; set; } = samples;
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
