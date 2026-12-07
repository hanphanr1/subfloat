using SubFloat.Core.Audio;

namespace SubFloat.Core.Vad;

/// <summary>
/// Deterministic sample-counted speech segmenter with pre-roll, hysteresis, and max-length signaling.
/// </summary>
/// <remarks>
/// This class is single-owner, not thread-safe, and not reentrant: event handlers must not
/// synchronously invoke <see cref="ProcessFrame"/>, <see cref="Flush"/>, or <see cref="Reset"/>.
/// </remarks>
public sealed class SpeechSegmenter
{
    private enum State
    {
        Idle,
        PendingStart,
        InSpeech,
    }

    private const int SegmentBufferBaseCapacity = 65_536;

    private readonly VadOptions options;
    private readonly EnergyVad vad;
    private readonly RingBuffer<float> preRollBuffer;
    private readonly float[] frameScratch;
    private readonly int segmentBufferInitialCapacity;
    private float[] segmentBuffer = Array.Empty<float>();
    private int segmentBufferCount;

    private State state = State.Idle;
    private long totalSamples;
    private int nextSegmentId = 1;
    private int currentSegmentId;
    private long segmentStartSample;
    private long speechSamplesSinceOnset;
    private int onsetFrames;
    private int silenceFrames;
    private bool maxLengthSignaled;

    public SpeechSegmenter(VadOptions? options = null)
    {
        this.options = options ?? new VadOptions();
        this.options.Validate();
        vad = new EnergyVad(this.options);

        int preRollCapacity = Math.Max(
            this.options.FrameSize,
            this.options.PreRollSamples + (this.options.SpeechStartFrames * this.options.FrameSize));
        preRollBuffer = new RingBuffer<float>(preRollCapacity);
        frameScratch = new float[this.options.FrameSize];

        // The segment buffer is allocated lazily on the first segment and starts modest; it grows on demand
        // and is released after a segment that outgrew this size.
        long maxSegmentTotal = this.options.PreRollSamples + this.options.MaxSegmentSamples;
        segmentBufferInitialCapacity = Math.Max(preRollCapacity, (int)Math.Min(SegmentBufferBaseCapacity, maxSegmentTotal));
    }

    public event Action<SpeechStartedEvent>? SpeechStarted;

    /// <summary>
    /// Raised for each audio chunk in an active segment.
    /// <see cref="SpeechChunkEvent.Samples"/> is backed by an internal reusable buffer and remains valid
    /// only for the lifetime of the current segment (until <see cref="SpeechEnded"/>, <see cref="Flush"/>,
    /// <see cref="Reset"/> or <see cref="ContinuePastLengthLimit"/>); callers retaining samples must copy them.
    /// </summary>
    public event Action<SpeechChunkEvent>? SpeechChunk;

    /// <summary>
    /// Raised when a speech segment ends. <see cref="SpeechEndedEvent.EndSample"/> includes the trailing end-silence window.
    /// </summary>
    public event Action<SpeechEndedEvent>? SpeechEnded;

    /// <summary>
    /// Raised once per segment when <see cref="VadOptions.MaxSegmentMs"/> of audio has elapsed since the speech
    /// onset (the first frame of the confirmed start window). Pre-roll is not counted, so
    /// <see cref="MaxLengthReachedEvent.CurrentSample"/> is onset + <see cref="VadOptions.MaxSegmentSamples"/>;
    /// <see cref="MaxLengthReachedEvent.StartSample"/> is still the segment start including pre-roll.
    /// </summary>
    public event Action<MaxLengthReachedEvent>? MaxLengthReached;

    public void ProcessFrame(ReadOnlySpan<float> frame)
    {
        if (frame.Length != options.FrameSize)
        {
            throw new ArgumentException($"Expected frame of {options.FrameSize} samples, got {frame.Length}.", nameof(frame));
        }

        for (int i = 0; i < frame.Length; i++)
        {
            float sample = frame[i];
            frameScratch[i] = float.IsFinite(sample) ? sample : 0f;
        }

        long frameStartSample = totalSamples;
        totalSamples += frame.Length;

        bool isSpeech = vad.IsSpeechFrame(frame, currentlyInSpeech: state == State.InSpeech);

        switch (state)
        {
            case State.Idle:
                preRollBuffer.Write(frameScratch);
                if (isSpeech)
                {
                    state = State.PendingStart;
                    onsetFrames = 1;
                    if (onsetFrames >= options.SpeechStartFrames)
                    {
                        StartSegment();
                    }
                }
                break;

            case State.PendingStart:
                preRollBuffer.Write(frameScratch);
                if (isSpeech)
                {
                    onsetFrames++;
                    if (onsetFrames >= options.SpeechStartFrames)
                    {
                        StartSegment();
                    }
                }
                else
                {
                    state = State.Idle;
                    onsetFrames = 0;
                }
                break;

            case State.InSpeech:
                if (SpeechChunk is not null)
                {
                    EmitChunk(frameStartSample, AppendToSegmentBuffer(frameScratch));
                }

                speechSamplesSinceOnset += frame.Length;
                CheckMaxLength();

                if (isSpeech)
                {
                    silenceFrames = 0;
                }
                else
                {
                    silenceFrames++;
                    if (silenceFrames >= options.EndSilenceFrames)
                    {
                        EndSegment();
                    }
                }
                break;
        }
    }

    /// <summary>
    /// Ends any active speech segment and clears buffered pre-roll.
    /// Any unconfirmed <c>PendingStart</c> onset frames (shorter than <see cref="VadOptions.SpeechStartMs"/>)
    /// are discarded without emitting events so subsequent speech starts clean.
    /// </summary>
    public void Flush()
    {
        if (state == State.InSpeech)
        {
            EndSegment();
        }
        else
        {
            state = State.Idle;
            onsetFrames = 0;
        }

        ClearPreRoll();
    }

    /// <summary>
    /// Accounts for <paramref name="sampleCount"/> samples lost before the next frame (the capture queue overflowed).
    /// By default an open segment ends at the last sample heard, because splicing audio across the gap would merge
    /// words that were never adjacent. With <paramref name="keepSpeech"/> (no subscriber consumes the audio, only the
    /// speech state) the segment stays open across the gap. Either way the clock advances so later segments keep their
    /// place on the source timeline.
    /// </summary>
    public void SkipSamples(long sampleCount, bool keepSpeech = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(sampleCount);
        if (sampleCount == 0)
        {
            return;
        }

        if (!keepSpeech || state != State.InSpeech)
        {
            Flush();
        }

        totalSamples += sampleCount;
    }

    public void Reset()
    {
        vad.Reset();
        ClearPreRoll();
        state = State.Idle;
        totalSamples = 0;
        nextSegmentId = 1;
        currentSegmentId = 0;
        segmentStartSample = 0;
        speechSamplesSinceOnset = 0;
        ReleaseSegmentBuffer();
        onsetFrames = 0;
        silenceFrames = 0;
        maxLengthSignaled = false;
    }

    /// <summary>
    /// Keeps the current speech segment open past its length limit: the limit restarts from now and the segment buffer
    /// is reused, so its memory stays bounded by one limit's worth of audio. The segment keeps its id and start, and its
    /// chunks stay contiguous. Chunk memory emitted before this call becomes invalid, so use it only when every
    /// <see cref="SpeechChunk"/> handler copies what it keeps (the caption engine does, and commits long speech at its
    /// own word gaps). Does nothing outside speech.
    /// </summary>
    public void ContinuePastLengthLimit()
    {
        if (state != State.InSpeech)
        {
            return;
        }

        speechSamplesSinceOnset = 0;
        maxLengthSignaled = false;
        segmentBufferCount = 0;
    }

    private void StartSegment()
    {
        long onsetSamples = (long)onsetFrames * options.FrameSize;
        int preRollCount = preRollBuffer.Count;
        var initialSamples = SpeechChunk is null ? ReadOnlyMemory<float>.Empty : DrainPreRollToSegmentBuffer();
        if (SpeechChunk is null)
        {
            // Only the speech state is observed: no chunk memory is kept.
            ClearPreRoll();
        }

        long startOffset = SpeechChunk is null ? preRollCount : initialSamples.Length;
        currentSegmentId = nextSegmentId++;
        segmentStartSample = totalSamples - startOffset;
        speechSamplesSinceOnset = onsetSamples;
        silenceFrames = 0;
        onsetFrames = 0;
        maxLengthSignaled = false;
        state = State.InSpeech;

        SpeechStarted?.Invoke(new SpeechStartedEvent(
            currentSegmentId,
            segmentStartSample,
            SampleToTime(segmentStartSample)));

        if (SpeechChunk is not null)
        {
            EmitChunk(segmentStartSample, initialSamples);
        }

        CheckMaxLength();
    }

    private void CheckMaxLength()
    {
        if (!maxLengthSignaled && speechSamplesSinceOnset >= options.MaxSegmentSamples)
        {
            maxLengthSignaled = true;
            MaxLengthReached?.Invoke(new MaxLengthReachedEvent(
                currentSegmentId,
                segmentStartSample,
                totalSamples,
                SampleToTime(segmentStartSample),
                SampleToTime(totalSamples)));
        }
    }

    private void EmitChunk(long chunkStartSample, ReadOnlyMemory<float> samples)
    {
        SpeechChunk?.Invoke(new SpeechChunkEvent(
            currentSegmentId,
            chunkStartSample,
            SampleToTime(chunkStartSample),
            samples));
    }

    private void EndSegment()
    {
        SpeechEnded?.Invoke(new SpeechEndedEvent(
            currentSegmentId,
            segmentStartSample,
            totalSamples,
            SampleToTime(segmentStartSample),
            SampleToTime(totalSamples),
            maxLengthSignaled));

        state = State.Idle;
        silenceFrames = 0;
        speechSamplesSinceOnset = 0;
        ReleaseSegmentBuffer();
        maxLengthSignaled = false;
    }

    /// <summary>Forgets the segment contents and drops a buffer that grew beyond the initial size.</summary>
    private void ReleaseSegmentBuffer()
    {
        segmentBufferCount = 0;
        if (segmentBuffer.Length > segmentBufferInitialCapacity)
        {
            segmentBuffer = Array.Empty<float>();
        }
    }

    private void ClearPreRoll()
    {
        while (preRollBuffer.Count > 0)
        {
            preRollBuffer.Read(frameScratch);
        }
    }

    private ReadOnlyMemory<float> DrainPreRollToSegmentBuffer()
    {
        segmentBufferCount = 0;
        int count = preRollBuffer.Count;
        if (count == 0)
        {
            return ReadOnlyMemory<float>.Empty;
        }

        EnsureSegmentBufferCapacity(count);
        preRollBuffer.Read(segmentBuffer.AsSpan(0, count));
        segmentBufferCount = count;
        return segmentBuffer.AsMemory(0, count);
    }

    private ReadOnlyMemory<float> AppendToSegmentBuffer(ReadOnlySpan<float> samples)
    {
        EnsureSegmentBufferCapacity(segmentBufferCount + samples.Length);
        samples.CopyTo(segmentBuffer.AsSpan(segmentBufferCount, samples.Length));
        var slice = segmentBuffer.AsMemory(segmentBufferCount, samples.Length);
        segmentBufferCount += samples.Length;
        return slice;
    }

    private void EnsureSegmentBufferCapacity(int requiredCapacity)
    {
        if (requiredCapacity <= segmentBuffer.Length)
        {
            return;
        }

        // A new array is allocated (never reused) so chunk slices emitted earlier in this segment stay valid.
        long doubled = Math.Max((long)segmentBuffer.Length * 2, segmentBufferInitialCapacity);
        int newCapacity = (int)Math.Min(Array.MaxLength, Math.Max(doubled, requiredCapacity));
        Array.Resize(ref segmentBuffer, newCapacity);
    }

    private TimeSpan SampleToTime(long sampleIndex) =>
        TimeSpan.FromTicks(checked((long)((decimal)sampleIndex * TimeSpan.TicksPerSecond / options.SampleRate)));
}
