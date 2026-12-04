using SubFloat.Core.Audio;

namespace SubFloat.Core.Vad;

/// <summary>Deterministic sample-counted speech segmenter with pre-roll, hysteresis, and max-length signaling.</summary>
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
    }

    public event Action<SpeechStartedEvent>? SpeechStarted;
    public event Action<SpeechChunkEvent>? SpeechChunk;
    public event Action<SpeechEndedEvent>? SpeechEnded;
    public event Action<MaxLengthReachedEvent>? MaxLengthReached;

    public void ProcessFrame(ReadOnlySpan<float> frame)
    {
        if (frame.Length != options.FrameSize)
        {
            throw new ArgumentException($"Expected frame of {options.FrameSize} samples, got {frame.Length}.", nameof(frame));
        }

        long frameStartSample = totalSamples;
        totalSamples += frame.Length;

        bool isSpeech = vad.IsSpeechFrame(frame, currentlyInSpeech: state == State.InSpeech);

        switch (state)
        {
            case State.Idle:
                preRollBuffer.Write(frame);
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
                preRollBuffer.Write(frame);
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
                EmitChunk(frameStartSample, frame.ToArray());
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
    }

    public void Reset()
    {
        vad.Reset();
        DrainPreRoll();
        state = State.Idle;
        totalSamples = 0;
        nextSegmentId = 1;
        currentSegmentId = 0;
        segmentStartSample = 0;
        segmentSamples = 0;
        onsetFrames = 0;
        silenceFrames = 0;
        maxLengthSignaled = false;
    }

    private void StartSegment()
    {
        var initialSamples = DrainPreRoll();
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

    private void EmitChunk(long chunkStartSample, float[] samples)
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
        maxLengthSignaled = false;
    }

    private float[] DrainPreRoll()
    {
        int count = preRollBuffer.Count;
        if (count == 0)
        {
            return Array.Empty<float>();
        }

        var buffer = new float[count];
        preRollBuffer.Read(buffer);
        return buffer;
    }

    private TimeSpan SampleToTime(long sampleIndex) =>
        TimeSpan.FromTicks(checked((long)((decimal)sampleIndex * TimeSpan.TicksPerSecond / options.SampleRate)));
}
