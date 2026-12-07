using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Pipeline;

/// <summary>
/// What a pipeline run needs from its recognition engine: every audio frame of the run, caption events and counters.
/// Implemented by the growing-window <see cref="CaptionEngine"/> (through <see cref="WindowedCaptionEngine"/>) and by
/// <see cref="StreamingCaptionEngine"/>.
/// </summary>
/// <remarks>
/// The pipeline feeds every 20 ms frame from one processing loop, in source order, whatever the speech detector
/// thinks of it: engines decide utterance boundaries themselves, so speech over music is never withheld. The pipeline
/// disposes the engine only after that loop has ended. Events may be raised on the feeding thread or on an engine
/// worker; subscribers must not block.
/// </remarks>
internal interface ICaptionRunEngine : IAsyncDisposable
{
    event Action<PartialUpdatedEvent>? PartialUpdated;

    event Action<FinalizedEvent>? Finalized;

    event Action<CaptionEngineStateChange>? StateChanged;

    long DroppedFinalCount { get; }

    CaptionDecodeStats DecodeStats { get; }

    void Start();

    /// <summary>One frame of 16 kHz mono audio starting at <paramref name="start"/> on the run's clock.</summary>
    void FeedAudio(ReadOnlySpan<float> frame, TimeSpan start);

    /// <summary>
    /// <paramref name="samples"/> were lost before the next frame (the capture queue overflowed): commit what was heard
    /// and continue after the gap without splicing audio across it.
    /// </summary>
    void SkipAudio(long samples);

    /// <summary>A finite source delivered all of its audio: publish what is left.</summary>
    void EndAudio();
}

/// <summary>
/// Drives the growing-window <see cref="CaptionEngine"/> from continuous audio. A window opens on the first audible
/// frame and stays open through music and continuous speech (the engine commits and bounds it at word gaps); only
/// digital silence (below about -50 dBFS for the run's end-silence time, a paused player) or a capture gap ends it.
/// </summary>
/// <remarks>
/// Each frame is copied once into a reusable 20 ms buffer that the engine copies again under its lock, so feeding
/// allocates nothing. Windows are numbered 1, 2, … per run. A window starts with up to 320 ms of the quiet audio
/// before it.
/// </remarks>
internal sealed class WindowedCaptionEngine : ICaptionRunEngine
{
    /// <summary>About -50 dBFS: quieter windows are not decoded.</summary>
    public const float SilenceRms = 3.16e-3f;

    private readonly CaptionEngine inner;
    private readonly DigitalSilenceDetector silence;
    private readonly float[] scratch;
    private int window;
    private bool open;
    private long windowStart;
    private long sample;

    public WindowedCaptionEngine(CaptionEngine inner, int endSilenceMs = 500)
    {
        this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
        int hold = Math.Max(AudioFormat.CaptionFrameSize, AudioFormat.CaptionSampleRate * endSilenceMs / 1_000);
        silence = new DigitalSilenceDetector(SilenceRms, hold);
        scratch = new float[silence.PreRollSamples];
    }

    public event Action<PartialUpdatedEvent>? PartialUpdated
    {
        add => inner.PartialUpdated += value;
        remove => inner.PartialUpdated -= value;
    }

    public event Action<FinalizedEvent>? Finalized
    {
        add => inner.Finalized += value;
        remove => inner.Finalized -= value;
    }

    public event Action<CaptionEngineStateChange>? StateChanged
    {
        add => inner.StateChanged += value;
        remove => inner.StateChanged -= value;
    }

    public long DroppedFinalCount => inner.DroppedFinalCount;

    public CaptionDecodeStats DecodeStats => inner.DecodeStats;

    public void Start() => inner.Start();

    public void FeedAudio(ReadOnlySpan<float> frame, TimeSpan start)
    {
        if (frame.IsEmpty)
        {
            return;
        }

        sample = SampleAt(start);
        DigitalSilenceTransition transition = silence.Process(frame);
        if (transition == DigitalSilenceTransition.Entered)
        {
            Close(sample);
            sample += frame.Length;
            return;
        }

        if (silence.IsSilent)
        {
            sample += frame.Length;
            return;
        }

        if (!open)
        {
            int preRoll = transition == DigitalSilenceTransition.Resumed ? silence.DrainPreRoll(scratch) : 0;
            Open(sample - preRoll);
            if (preRoll > 0)
            {
                Chunk(scratch.AsSpan(0, preRoll), sample - preRoll);
            }
        }

        Chunk(frame, sample);
        sample += frame.Length;
    }

    public void SkipAudio(long samples)
    {
        if (samples <= 0)
        {
            return;
        }

        Close(sample);
        sample += samples;
        silence.Reset();
    }

    public void EndAudio() => Close(sample);

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private void Open(long at)
    {
        open = true;
        windowStart = at;
        inner.Feed(new SpeechStartedEvent(++window, at, Time(at)));
    }

    private void Close(long end)
    {
        if (!open)
        {
            return;
        }

        open = false;
        inner.Feed(new SpeechEndedEvent(window, windowStart, end, Time(windowStart), Time(end), MaxLengthReached: false));
    }

    private void Chunk(ReadOnlySpan<float> samples, long at)
    {
        while (!samples.IsEmpty)
        {
            int count = Math.Min(samples.Length, scratch.Length);
            if (!samples.Overlaps(scratch))
            {
                samples[..count].CopyTo(scratch);
            }

            inner.Feed(new SpeechChunkEvent(window, at, Time(at), scratch.AsMemory(0, count)));
            samples = samples[count..];
            at += count;
        }
    }

    private static long SampleAt(TimeSpan time) => time.Ticks * AudioFormat.CaptionSampleRate / TimeSpan.TicksPerSecond;

    private static TimeSpan Time(long samples) =>
        TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
}
