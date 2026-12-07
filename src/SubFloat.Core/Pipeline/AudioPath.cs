using System.Threading.Channels;
using SubFloat.Core.Audio;
using SubFloat.Core.Vad;

namespace SubFloat.Core.Pipeline;

/// <summary>Caption frames (320 samples, 1.25 KiB) shared by the runs of one pipeline.</summary>
/// <remarks>Creates at most <see cref="Capacity"/> frames, lazily; returned frames are reused, never released.</remarks>
internal sealed class AudioFramePool(int capacity)
{
    private readonly Lock gate = new();
    private readonly float[][] free = new float[capacity][];
    private int available;
    private int created;

    public int Capacity => free.Length;

    public int Created
    {
        get
        {
            lock (gate)
            {
                return created;
            }
        }
    }

    public int Available
    {
        get
        {
            lock (gate)
            {
                return available;
            }
        }
    }

    public float[] Rent()
    {
        lock (gate)
        {
            if (available > 0)
            {
                float[] frame = free[--available];
                free[available] = null!;
                return frame;
            }

            // Each stage holds at most one frame outside the queue, so the capacity is never exceeded.
            if (created == free.Length)
            {
                throw new InvalidOperationException("Every caption frame is already in use.");
            }

            created++;
        }

        return new float[AudioFormat.CaptionFrameSize];
    }

    public void Return(float[] frame)
    {
        lock (gate)
        {
            free[available++] = frame;
        }
    }
}

/// <summary>
/// The audio half of one pipeline run: resamples source blocks to 16 kHz mono, cuts them into 20 ms frames,
/// queues them, and feeds every frame to the run's caption engine and its speech segmenter. One writer (the capture
/// loop) calls <see cref="Write"/>, <see cref="Complete"/> and <see cref="ReleasePending"/>; one reader (the processing
/// loop) calls <see cref="WaitToReadAsync"/> and <see cref="ProcessNext"/>. <see cref="Abort"/> is safe from any thread.
/// </summary>
/// <remarks>
/// The engine receives every frame whatever the segmenter decides, so speech over music is never withheld; the
/// segmenter only reports whether someone is speaking. The queue holds at most <see cref="DefaultCapacity"/> frames
/// (2 s). When it is full the oldest frame is dropped and counted, so capture never blocks and stale audio goes first.
/// The reader tells the engine and the segmenter how much audio it lost before the next frame it reads, so captions
/// stay on the source clock and no utterance is spliced across the gap; the speech state survives the gap. The writer
/// and the reader each hold at most one frame outside the queue, so a pool of capacity + 2 frames is never exhausted.
/// Resampling scratch grows to the largest source block once. After warm-up the per-frame path allocates nothing.
/// </remarks>
internal sealed class AudioPath
{
    /// <summary>Two seconds of 20 ms frames.</summary>
    public const int DefaultCapacity = 100;

    private readonly AudioFramePool pool;
    private readonly SpeechSegmenter segmenter;
    private readonly ICaptionRunEngine? engine;
    private readonly Channel<float[]> channel;
    private long clock;
    private AudioResampler? resampler;
    private float[] scratch = [];
    private float[]? pending;
    private int pendingCount;
    private bool lengthLimitReached;
    private long dropped;
    private long droppedUnseen;
    private long processed;

    public AudioPath(AudioFramePool pool, SpeechSegmenter segmenter, int capacity = DefaultCapacity, ICaptionRunEngine? engine = null)
    {
        this.pool = pool;
        this.segmenter = segmenter;
        this.engine = engine;
        channel = Channel.CreateBounded<float[]>(
            new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            },
            OnDropped);

        // Ending the segment at the length limit would cut wherever the limit falls, often inside a word. The caption
        // engine commits long speech at word gaps itself, so the segment stays open and only its buffer is recycled.
        segmenter.MaxLengthReached += _ => lengthLimitReached = true;
    }

    public long Dropped => Interlocked.Read(ref dropped);

    public long Processed => Interlocked.Read(ref processed);

    /// <summary>Frames processed or lost to overflow: how far this path has moved along the source clock.</summary>
    public long Consumed => Processed + Dropped;

    public int Queued => channel.Reader.Count;

    public void Write(AudioFrame frame)
    {
        if (frame.FrameCount == 0)
        {
            return;
        }

        if (resampler is not null && resampler.InputFormat != frame.Format)
        {
            FlushResampler();
            resampler = null;
        }

        if (resampler is null && frame.Format.SampleRate == AudioFormat.CaptionSampleRate && frame.Format.Channels == 1)
        {
            Append(frame.Samples.Span);
            return;
        }

        resampler ??= new AudioResampler(frame.Format);
        EnsureScratch(resampler.GetOutputCount(frame.FrameCount));
        int written = resampler.Process(frame.Samples.Span, scratch);
        Append(scratch.AsSpan(0, written));
    }

    /// <summary>Ends the input: flushes the resampler, pads the last partial frame with silence, completes the queue.</summary>
    public void Complete()
    {
        FlushResampler();
        if (pending is not null)
        {
            pending.AsSpan(pendingCount).Clear();
            Enqueue();
        }

        channel.Writer.TryComplete();
    }

    /// <summary>Completes the queue without flushing; later writes return their frames to the pool.</summary>
    public void Abort() => channel.Writer.TryComplete();

    /// <summary>Returns the writer's partially filled frame. Call once the writer has stopped.</summary>
    public void ReleasePending()
    {
        if (pending is not null)
        {
            pool.Return(pending);
            pending = null;
            pendingCount = 0;
        }
    }

    /// <summary>Waits for a frame or for completion. No token, so the channel reuses one waiter: complete to wake it.</summary>
    public ValueTask<bool> WaitToReadAsync() => channel.Reader.WaitToReadAsync();

    /// <summary>Segments the oldest queued frame. Returns <see langword="false"/> when the queue is empty.</summary>
    public bool ProcessNext()
    {
        if (!channel.Reader.TryRead(out float[]? frame))
        {
            return false;
        }

        try
        {
            // Drops take the oldest queued frames, so frames lost since the last read came before this one. A drop
            // racing this read is attributed one frame early at worst; the total gap is always exact.
            long lost = Interlocked.Exchange(ref droppedUnseen, 0);
            if (lost > 0)
            {
                long samples = lost * frame.Length;
                engine?.SkipAudio(samples);
                segmenter.SkipSamples(samples, keepSpeech: engine is not null);
                clock += samples;
            }

            for (int i = 0; i < frame.Length; i++)
            {
                if (!float.IsFinite(frame[i]))
                {
                    frame[i] = 0f;
                }
            }

            engine?.FeedAudio(frame, TimeSpan.FromTicks(clock * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate));
            clock += frame.Length;
            segmenter.ProcessFrame(frame);
        }
        finally
        {
            pool.Return(frame);
        }

        Interlocked.Increment(ref processed);
        if (lengthLimitReached)
        {
            lengthLimitReached = false;
            segmenter.ContinuePastLengthLimit();
        }

        return true;
    }

    /// <summary>Ends any open utterance and speech segment after the last frame.</summary>
    public void EndOfInput()
    {
        engine?.EndAudio();
        segmenter.Flush();
    }

    /// <summary>Returns every queued frame to the pool without processing it.</summary>
    public void Discard()
    {
        while (channel.Reader.TryRead(out float[]? frame))
        {
            pool.Return(frame);
        }
    }

    private void FlushResampler()
    {
        if (resampler is null)
        {
            return;
        }

        EnsureScratch(resampler.PendingOutputCount);
        int written = resampler.Flush(scratch);
        Append(scratch.AsSpan(0, written));
    }

    private void EnsureScratch(int length)
    {
        if (scratch.Length < length)
        {
            scratch = new float[length];
        }
    }

    private void Append(ReadOnlySpan<float> samples)
    {
        while (!samples.IsEmpty)
        {
            pending ??= pool.Rent();
            int count = Math.Min(samples.Length, pending.Length - pendingCount);
            samples[..count].CopyTo(pending.AsSpan(pendingCount));
            pendingCount += count;
            samples = samples[count..];
            if (pendingCount == pending.Length)
            {
                Enqueue();
            }
        }
    }

    private void Enqueue()
    {
        float[] frame = pending!;
        pending = null;
        pendingCount = 0;
        if (!channel.Writer.TryWrite(frame))
        {
            pool.Return(frame);
        }
    }

    private void OnDropped(float[] frame)
    {
        pool.Return(frame);
        Interlocked.Increment(ref dropped);
        Interlocked.Increment(ref droppedUnseen);
    }
}
