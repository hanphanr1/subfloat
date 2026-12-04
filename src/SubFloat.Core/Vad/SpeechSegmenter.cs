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

    private readonly VadOptions options;
    private readonly EnergyVad vad;
    private readonly RingBuffer<float> preRollBuffer;
    private readonly float[] frameScratch;
    private float[] segmentBuffer;
    private int segmentBufferCount;

    private State state = State.Idle;
    private long totalSamples;
    private int nextSegmentId = 1;
    private int currentSegmentId;
    private long segmentStartSample;
    private long segmentSamples;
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
        int initialSegmentCapacity = Math.Max(
            preRollCapacity,
            (int)Math.Min(int.MaxValue, this.options.PreRollSamples + this.options.MaxSegmentSamples));
        segmentBuffer = new float[initialSegmentCapacity];
    }

    public event Action<SpeechStartedEvent>? SpeechStarted;

    /// <summary>
    /// Raised for each audio chunk in an active segment.
    /// <see cref="SpeechChunkEvent.Samples"/> is backed by an internal reusable buffer and remains valid
    /// only for the lifetime of the current segment (until <see cref="SpeechEnded"/>, <see cref="Flush"/>,
    /// or <see cref="Reset"/>); callers retaining samples across segments must copy them.
    /// </summary>
    public event Action<SpeechChunkEvent>? SpeechChunk;

    /// <summary>
    /// Raised when a speech segment ends. <see cref="SpeechEndedEvent.EndSample"/> includes the trailing end-silence window.
    /// </summary>
    public event Action<SpeechEndedEvent>? SpeechEnded;

    /// <summary>
    /// Raised once per segment when <see cref="VadOptions.MaxSegmentMs"/> is reached.
    /// Sample count includes the pre-roll from <see cref="MaxLengthReachedEvent.StartSample"/>.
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

        double inSpeechElapsedMs = state == State.InSpeech
            ? (double)segmentSamples * 1000.0 / options.SampleRate
            : 0.0;
        bool isSpeech = vad.IsSpeechFrame(frameScratch, currentlyInSpeech: state == State.InSpeech, inSpeechElapsedMs);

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
                EmitChunk(frameStartSample, AppendToSegmentBuffer(frameScratch));
                segmentSamples += frame.Length;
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

    public void Reset()
    {
        vad.Reset();
        ClearPreRoll();
        state = State.Idle;
        totalSamples = 0;
        nextSegmentId = 1;
        currentSegmentId = 0;
        segmentStartSample = 0;
        segmentSamples = 0;
        segmentBufferCount = 0;
        onsetFrames = 0;
        silenceFrames = 0;
        maxLengthSignaled = false;
    }

    private void StartSegment()
    {
        var initialSamples = DrainPreRollToSegmentBuffer();
        currentSegmentId = nextSegmentId++;
        segmentStartSample = totalSamples - initialSamples.Length;
        segmentSamples = initialSamples.Length;
        silenceFrames = 0;
        onsetFrames = 0;
        maxLengthSignaled = false;
        state = State.InSpeech;

        SpeechStarted?.Invoke(new SpeechStartedEvent(
            currentSegmentId,
            segmentStartSample,
            SampleToTime(segmentStartSample)));

        EmitChunk(segmentStartSample, initialSamples);
        CheckMaxLength();
    }

    private void CheckMaxLength()
    {
        if (!maxLengthSignaled && segmentSamples >= options.MaxSegmentSamples)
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
        segmentSamples = 0;
        segmentBufferCount = 0;
        maxLengthSignaled = false;
    }

    private void ClearPreRoll()
    {
        int count = preRollBuffer.Count;
        if (count > 0)
        {
            EnsureSegmentBufferCapacity(count);
            preRollBuffer.Read(segmentBuffer.AsSpan(0, count));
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

        int newCapacity = Math.Max(segmentBuffer.Length * 2, requiredCapacity);
        Array.Resize(ref segmentBuffer, newCapacity);
    }

    private TimeSpan SampleToTime(long sampleIndex) =>
        TimeSpan.FromTicks(checked((long)((decimal)sampleIndex * TimeSpan.TicksPerSecond / options.SampleRate)));
}
