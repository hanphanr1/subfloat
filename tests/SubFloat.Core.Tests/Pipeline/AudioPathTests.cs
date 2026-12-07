using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class AudioPathTests
{
    private const int FrameSize = AudioFormat.CaptionFrameSize;

    [Fact]
    public void Overflow_drops_the_oldest_frames_and_returns_them_to_the_pool()
    {
        var pool = new AudioFramePool(6);
        var segmenter = new SpeechSegmenter();
        var path = new AudioPath(pool, segmenter, capacity: 4);
        int started = 0;
        segmenter.SpeechStarted += _ => started++;

        // Six silent frames, then four speech frames: only the newest four (all speech) may survive.
        for (int i = 0; i < 6; i++)
        {
            path.Write(new AudioFrame(AudioFormat.Caption, Speech.Silence(20), i * FrameSize));
        }

        for (int i = 6; i < 10; i++)
        {
            path.Write(new AudioFrame(AudioFormat.Caption, Speech.Tone(20), i * FrameSize));
        }

        Assert.Equal(6, path.Dropped);
        Assert.Equal(4, path.Queued);
        Assert.InRange(pool.Created, 1, 6);

        while (path.ProcessNext())
        {
        }

        Assert.Equal(4, path.Processed);
        Assert.Equal(1, started);
    }

    [Fact]
    public void Dropped_frames_keep_the_segmenter_on_the_source_clock()
    {
        var pool = new AudioFramePool(6);
        var segmenter = new SpeechSegmenter();
        var path = new AudioPath(pool, segmenter, capacity: 4);
        var starts = new List<long>();
        var ends = new List<long>();
        segmenter.SpeechStarted += e => starts.Add(e.StartSample);
        segmenter.SpeechEnded += e => ends.Add(e.EndSample);

        // Ten speech frames into a four-frame queue: the six oldest are lost before the reader runs.
        for (int i = 0; i < 10; i++)
        {
            path.Write(new AudioFrame(AudioFormat.Caption, Speech.Tone(20), i * FrameSize));
        }

        Drain(path);
        Assert.Equal(6 * FrameSize, Assert.Single(starts));

        // The reader keeps up again, then stalls once more in the middle of speech: the open segment ends where the
        // audio was lost and a new one starts on the source clock after the gap.
        for (int i = 10; i < 20; i++)
        {
            path.Write(new AudioFrame(AudioFormat.Caption, Speech.Tone(20), i * FrameSize));
            Drain(path);
        }

        for (int i = 20; i < 30; i++)
        {
            path.Write(new AudioFrame(AudioFormat.Caption, Speech.Tone(20), i * FrameSize));
        }

        Drain(path);
        Assert.Equal(20 * FrameSize, Assert.Single(ends));
        Assert.Equal([6 * FrameSize, 26 * FrameSize], starts);
        Assert.Equal(12, path.Dropped);

        // The session timeline after this run counts lost audio too, so a resumed run continues on the source clock.
        Assert.Equal(30, path.Consumed);
    }

    [Fact]
    public void Random_overload_keeps_the_queue_and_the_pool_bounded_and_accounts_for_every_frame()
    {
        const int capacity = 16;
        var pool = new AudioFramePool(capacity + 2);
        var path = new AudioPath(pool, new SpeechSegmenter(), capacity);
        var random = new Random(4_242);
        float[] block = Speech.Tone(40 * 20, Speech.Loud);
        long written = 0;

        for (int step = 0; step < 5_000; step++)
        {
            if (random.Next(3) != 0)
            {
                int frames = random.Next(1, 40);
                path.Write(new AudioFrame(AudioFormat.Caption, block.AsMemory(0, frames * FrameSize), 0));
                written += frames;
            }
            else
            {
                for (int frames = random.Next(1, 20); frames > 0 && path.ProcessNext(); frames--)
                {
                }
            }

            Assert.InRange(path.Queued, 0, capacity);
            Assert.InRange(pool.Created, 0, capacity + 2);
            Assert.Equal(written, path.Processed + path.Dropped + path.Queued);
        }

        Assert.True(path.Dropped > 0);
    }

    [Fact]
    public async Task Completing_pads_the_last_partial_frame_and_ends_the_reader()
    {
        var pool = new AudioFramePool(AudioPath.DefaultCapacity + 2);
        var path = new AudioPath(pool, new SpeechSegmenter());

        path.Write(new AudioFrame(AudioFormat.Caption, new float[FrameSize + 100], 0));
        Assert.Equal(1, path.Queued);
        path.Complete();
        Assert.Equal(2, path.Queued);

        Assert.True(await path.WaitToReadAsync());
        while (path.ProcessNext())
        {
        }

        Assert.False(await path.WaitToReadAsync());
        Assert.Equal(2, path.Processed);
    }

    [Fact]
    public void Aborting_returns_every_buffer_and_rejects_later_frames()
    {
        var pool = new AudioFramePool(AudioPath.DefaultCapacity + 2);
        var path = new AudioPath(pool, new SpeechSegmenter());
        path.Write(new AudioFrame(AudioFormat.Caption, new float[FrameSize * 3 + 7], 0));

        path.Abort();
        path.Write(new AudioFrame(AudioFormat.Caption, new float[FrameSize * 2], 0));
        path.ReleasePending();
        path.Discard();

        Assert.Equal(0, path.Queued);
        Assert.Equal(0, path.Processed);
        Assert.Equal(pool.Created, pool.Available);
    }

    [Theory]
    [InlineData(16_000, 1)]
    [InlineData(48_000, 2)]
    [InlineData(44_100, 6)]
    public void The_per_frame_path_allocates_nothing_after_warm_up(int sampleRate, int channels)
    {
        var pool = new AudioFramePool(AudioPath.DefaultCapacity + 2);
        var segmenter = new SpeechSegmenter();
        var path = new AudioPath(pool, segmenter);
        int segments = 0;
        segmenter.SpeechEnded += _ => segments++;
        var format = new AudioFormat(sampleRate, channels);
        var tone = new AudioFrame(format, Speech.Tone(20, Speech.Quiet, sampleRate, channels), 0);
        var silence = new AudioFrame(format, Speech.Silence(20, sampleRate, channels), 0);

        Utterance(path, tone, silence);
        Utterance(path, tone, silence);
        long minimum = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            Utterance(path, tone, silence);
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, minimum);
        Assert.Equal(7, segments);
        Assert.Equal(0, path.Dropped);
    }

    private static void Utterance(AudioPath path, AudioFrame tone, AudioFrame silence)
    {
        for (int i = 0; i < 50; i++)
        {
            path.Write(tone);
            Drain(path);
        }

        for (int i = 0; i < 30; i++)
        {
            path.Write(silence);
            Drain(path);
        }
    }

    private static void Drain(AudioPath path)
    {
        while (path.ProcessNext())
        {
        }
    }

    /// <summary>
    /// Acceptance 4: a capture-queue overflow tells the engine how much audio was lost before the next frame (so it
    /// commits and resets) while the speaking state survives the gap. Every other frame reaches the engine, on the
    /// source clock, whatever the speech detector decides.
    /// </summary>
    [Fact]
    public void Overflow_commits_in_the_engine_and_keeps_the_speech_state()
    {
        var pool = new AudioFramePool(6);
        var segmenter = new SpeechSegmenter();
        var engine = new RecordingEngine();
        var path = new AudioPath(pool, segmenter, capacity: 4, engine: engine);
        var ended = new List<SpeechEndedEvent>();
        segmenter.SpeechEnded += ended.Add;

        for (int i = 0; i < 4; i++)
        {
            path.Write(new AudioFrame(AudioFormat.Caption, Speech.Tone(20), i * FrameSize));
            Drain(path);
        }

        // Ten frames into a four-frame queue: six are lost before the reader runs.
        for (int i = 4; i < 14; i++)
        {
            path.Write(new AudioFrame(AudioFormat.Caption, Speech.Tone(20), i * FrameSize));
        }

        Drain(path);
        path.EndOfInput();

        Assert.Equal([6L * FrameSize], engine.Skips);
        Assert.Equal(8, engine.Starts.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(200), engine.Starts[4]);
        Assert.Equal(1, engine.Ends);
        Assert.Single(ended);
        Assert.Equal(14 * FrameSize, ended[0].EndSample);
    }

    [Fact]
    public void Silence_and_noise_reach_the_engine_too()
    {
        var pool = new AudioFramePool(4);
        var engine = new RecordingEngine();
        var path = new AudioPath(pool, new SpeechSegmenter(), capacity: 2, engine: engine);

        path.Write(new AudioFrame(AudioFormat.Caption, Speech.Silence(20), 0));
        path.Write(new AudioFrame(AudioFormat.Caption, Speech.Tone(20, 0.001f), FrameSize));
        Drain(path);

        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMilliseconds(20)], engine.Starts);
    }

    private sealed class RecordingEngine : ICaptionRunEngine
    {
        public event Action<SubFloat.Core.Captions.Engine.PartialUpdatedEvent>? PartialUpdated { add { } remove { } }

        public event Action<SubFloat.Core.Captions.Engine.FinalizedEvent>? Finalized { add { } remove { } }

        public event Action<SubFloat.Core.Captions.Engine.CaptionEngineStateChange>? StateChanged { add { } remove { } }

        public List<TimeSpan> Starts { get; } = [];

        public List<long> Skips { get; } = [];

        public int Ends { get; private set; }

        public long DroppedFinalCount => 0;

        public SubFloat.Core.Captions.Engine.CaptionDecodeStats DecodeStats => default;

        public void Start()
        {
        }

        public void FeedAudio(ReadOnlySpan<float> frame, TimeSpan start) => Starts.Add(start);

        public void SkipAudio(long samples) => Skips.Add(samples);

        public void EndAudio() => Ends++;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
