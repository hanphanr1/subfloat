using System.Diagnostics;
using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Engine;

/// <summary>
/// Plays scripted continuous speech through the real audio path (frames, VAD segmenter, caption engine) on a manual
/// clock, against a decoder that "hears" the words whose start and end markers lie inside its window and takes a
/// scripted time per decode. Each 20 ms frame is written after the clock reaches its end, and the engine is allowed to
/// settle before time moves on, so a run is deterministic for its seed.
/// </summary>
internal sealed class StreamingSimulation : IAsyncDisposable
{
    public const int Rate = AudioFormat.CaptionSampleRate;
    public const int FrameSize = AudioFormat.CaptionFrameSize;
    private const float MarkerBase = 0.25f;
    private const float MarkerScale = 8_192f;

    private readonly Lock gate = new();
    private readonly AudioPath path;
    private readonly SpeechSegmenter segmenter;
    private readonly float[] frame = new float[FrameSize];
    private long written;

    public StreamingSimulation(
        Script script, double realTimeFactor, TimeSpan decodeOverhead, CaptionEngineOptions? options = null, bool record = true)
    {
        this.record = record;
        Words = script;
        Decoder = new SimulatedDecoder(Clock, realTimeFactor, decodeOverhead);
        var vad = new VadOptions();
        segmenter = new SpeechSegmenter(vad);
        Engine = new CaptionEngine(Decoder, Clock, new TranscriptionOptions("en"), vad, options);
        path = new AudioPath(new AudioFramePool(AudioPath.DefaultCapacity + 2), segmenter);
        segmenter.SpeechStarted += Engine.Feed;
        segmenter.SpeechChunk += Engine.Feed;
        segmenter.SpeechEnded += value =>
        {
            Interlocked.Increment(ref vadSegments);
            Engine.Feed(value);
        };
        Engine.PartialUpdated += value => Record(value.SegmentId, value.Committed + " " + value.Tail, isFinal: false);
        Engine.Finalized += value => Record(value.SegmentId, value.Text, isFinal: true, value.Start, value.End);
        Engine.StateChanged += value =>
        {
            if (value.State == CaptionEngineState.Slow)
            {
                Interlocked.Increment(ref slowReports);
            }
        };
        Engine.Start();
    }

    private readonly bool record;
    private int position;
    private int vadSegments;
    private int slowReports;
    private int finalCount;

    public EngineTimeProvider Clock { get; } = new();
    public SimulatedDecoder Decoder { get; }
    public CaptionEngine Engine { get; }
    public Script Words { get; }
    public List<Caption> Captions { get; } = [];
    public int VadSegments => Volatile.Read(ref vadSegments);
    public int FinalCount => Volatile.Read(ref finalCount);
    public int SlowReports => Volatile.Read(ref slowReports);
    public TimeSpan Now => TimeSpan.FromTicks(Clock.GetTimestamp());

    /// <summary>Plays the next <paramref name="frames"/> of the script in real time.</summary>
    public async Task PlayFramesAsync(int frames)
    {
        int end = Math.Min(Words.Frames, position + frames);
        for (; position < end; position++)
        {
            Clock.Advance(20);
            // A timer that fired above starts its decode before this frame arrives, never during the write.
            await SettleAsync();
            Words.Render(position, frame);
            path.Write(new AudioFrame(AudioFormat.Caption, frame, written));
            written += FrameSize;
            while (path.ProcessNext())
            {
            }

            await SettleAsync();
            MaxQueuedFinalSamples = Math.Max(MaxQueuedFinalSamples, Engine.QueuedFinalSamples);
        }
    }

    /// <summary>Decode time completed before the input ended (excludes the end-of-input drain).</summary>
    public TimeSpan BusyWhilePlaying { get; private set; }

    /// <summary>The most audio waiting in the final queue at any frame of the run.</summary>
    public int MaxQueuedFinalSamples { get; private set; }

    /// <summary>Plays the rest of the script in real time, then ends the input and drains every decode.</summary>
    public async Task PlayAsync()
    {
        await PlayFramesAsync(Words.Frames);
        BusyWhilePlaying = Decoder.Busy;
        path.EndOfInput();
        await SettleAsync();
        for (int guard = 0; guard < 10_000 && (Engine.WorkerRunning || Decoder.HasPending); guard++)
        {
            Clock.Advance(20);
            await SettleAsync();
        }

        Assert.False(Engine.WorkerRunning || Decoder.HasPending, "The engine never drained.");
    }

    /// <summary>Final text in emission order, as one word list.</summary>
    public List<string> FinalWords()
    {
        lock (gate)
        {
            return [.. Captions.Where(c => c.IsFinal).SelectMany(c => c.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))];
        }
    }

    /// <summary>Seconds between the end of each word and the first caption (partial or final) that shows it whole.</summary>
    public double[] DisplayLatencies()
    {
        var shown = new TimeSpan?[Words.Count];
        lock (gate)
        {
            foreach (var caption in Captions)
            {
                foreach (string token in caption.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (Script.TryParse(token, out int word) && shown[word] is null)
                    {
                        shown[word] = caption.At;
                    }
                }
            }
        }

        var latencies = new double[Words.Count];
        for (int word = 0; word < Words.Count; word++)
        {
            latencies[word] = shown[word] is { } at ? (at - Words.EndTime(word)).TotalSeconds : double.PositiveInfinity;
        }

        return latencies;
    }

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Decoder.Dispose();
    }

    private void Record(int segment, string text, bool isFinal, TimeSpan start = default, TimeSpan end = default)
    {
        if (isFinal)
        {
            Interlocked.Increment(ref finalCount);
        }

        if (!record)
        {
            return;
        }

        lock (gate)
        {
            Captions.Add(new Caption(Now, segment, text, isFinal, start, end));
        }
    }

    /// <summary>
    /// Waits (bounded) until the engine is idle or blocked on a decode that is not due, completing decodes that are due.
    /// Both states only change when the test acts, so the run does not depend on thread timing.
    /// </summary>
    private Task SettleAsync()
    {
        var watch = Stopwatch.StartNew();
        var spinner = new SpinWait();
        while (true)
        {
            if (Decoder.CompleteDue())
            {
                continue;
            }

            if (!Engine.WorkerRunning || Decoder.HasPending)
            {
                return Task.CompletedTask;
            }

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "The engine did not settle.");
            spinner.SpinOnce();
        }
    }

    internal sealed record Caption(TimeSpan At, int Segment, string Text, bool IsFinal, TimeSpan Start, TimeSpan End);

    /// <summary>
    /// Continuous speech: words of 200–450 ms separated by 40–120 ms gaps, with a 240–400 ms breath every 8–15 words.
    /// No pause reaches the VAD's 500 ms endpoint. Each word carries a start and an end marker sample.
    /// </summary>
    internal sealed class Script
    {
        private readonly List<(int Start, int End, float Amplitude)> words = [];
        private readonly float[] gapLevel;

        public Script(int seed, TimeSpan duration)
        {
            var random = new Random(seed);
            Frames = (int)(duration.Ticks / TimeSpan.FromMilliseconds(20).Ticks);
            gapLevel = new float[Frames];
            int frame = 5;
            int untilBreath = random.Next(8, 16);
            while (true)
            {
                int length = random.Next(10, 23);
                if (frame + length >= Frames - 30)
                {
                    break;
                }

                words.Add((frame, frame + length, 0.08f + 0.12f * random.NextSingle()));
                frame += length;
                int gap = --untilBreath == 0 ? random.Next(12, 21) : random.Next(2, 7);
                untilBreath = untilBreath == 0 ? random.Next(8, 16) : untilBreath;
                for (int index = frame; index < frame + gap; index++)
                {
                    gapLevel[index] = 0.004f + 0.008f * random.NextSingle();
                }

                frame += gap;
            }

            for (int index = 0; index < 5; index++)
            {
                gapLevel[index] = 0.004f;
            }
        }

        public int Frames { get; }
        public int Count => words.Count;

        public static string Name(int word) => $"w{word}";

        public static bool TryParse(string token, out int word)
        {
            word = -1;
            return token.Length > 1 && token[0] == 'w' && !token.Contains('~') && int.TryParse(token.AsSpan(1), out word);
        }

        public TimeSpan EndTime(int word) => TimeSpan.FromMilliseconds(words[word].End * 20);

        public IEnumerable<string> Names() => Enumerable.Range(0, words.Count).Select(Name);

        public void Render(int index, Span<float> output)
        {
            float level = gapLevel[index];
            int word = FindWord(index);
            if (word >= 0)
            {
                level = words[word].Amplitude;
            }

            for (int i = 0; i < output.Length; i++)
            {
                output[i] = i % 2 == 0 ? level : -level;
            }

            if (word >= 0 && words[word].Start == index)
            {
                output[0] = -(MarkerBase + (word + 1) / MarkerScale);
            }

            if (word >= 0 && words[word].End - 1 == index)
            {
                output[^1] = MarkerBase + (word + 1) / MarkerScale;
            }
        }

        /// <summary>What the decoder hears: whole words, and a "~" fragment for a word the window cuts through.</summary>
        public static string Transcribe(ReadOnlySpan<float> window)
        {
            var text = new StringBuilder();
            int open = -1;
            foreach (float sample in window)
            {
                if (sample <= -MarkerBase)
                {
                    open = (int)Math.Round((-sample - MarkerBase) * MarkerScale) - 1;
                }
                else if (sample >= MarkerBase)
                {
                    int word = (int)Math.Round((sample - MarkerBase) * MarkerScale) - 1;
                    Append(word == open ? Name(word) : "~" + Name(word));
                    open = -1;
                }
            }

            if (open >= 0)
            {
                Append(Name(open) + "~");
            }

            return text.ToString();

            void Append(string token)
            {
                if (text.Length > 0)
                {
                    text.Append(' ');
                }

                text.Append(token);
            }
        }

        private int FindWord(int frame)
        {
            int low = 0;
            int high = words.Count - 1;
            while (low <= high)
            {
                int middle = (low + high) / 2;
                if (frame < words[middle].Start)
                {
                    high = middle - 1;
                }
                else if (frame >= words[middle].End)
                {
                    low = middle + 1;
                }
                else
                {
                    return middle;
                }
            }

            return -1;
        }
    }

    /// <summary>One decode at a time; each takes overhead + factor × window on the manual clock and honours cancellation.</summary>
    internal sealed class SimulatedDecoder(TimeProvider clock, double realTimeFactor, TimeSpan overhead) : ITranscriber, IDisposable
    {
        private readonly Lock gate = new();
        private Pending? pending;
        private int overlap;
        private int active;

        public long Calls { get; private set; }
        public long CancelledCalls { get; private set; }
        public TimeSpan Busy { get; private set; }
        public int LongestWindow { get; private set; }
        public bool Overlapped => Volatile.Read(ref overlap) != 0;

        /// <summary>A decode is waiting for its time and has not been asked to cancel.</summary>
        public bool HasPending
        {
            get
            {
                lock (gate)
                {
                    return pending is { Token.IsCancellationRequested: false };
                }
            }
        }

        public async Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref active) > 1)
            {
                Volatile.Write(ref overlap, 1);
            }

            try
            {
                var duration = overhead + TimeSpan.FromTicks((long)(samples.Length * realTimeFactor * TimeSpan.TicksPerSecond / Rate));
                var next = new Pending(
                    Script.Transcribe(samples.Span), clock.GetTimestamp() + duration.Ticks, duration, cancellationToken);
                lock (gate)
                {
                    Calls++;
                    LongestWindow = Math.Max(LongestWindow, samples.Length);
                    pending = next;
                }

                using var registration = cancellationToken.Register(() =>
                {
                    lock (gate)
                    {
                        if (ReferenceEquals(pending, next))
                        {
                            pending = null;
                            CancelledCalls++;
                        }
                    }

                    next.Result.TrySetCanceled(cancellationToken);
                });
                return await next.Result.Task;
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        /// <summary>Completes the pending decode when the clock has reached its end. Returns whether it did.</summary>
        public bool CompleteDue()
        {
            Pending? due;
            lock (gate)
            {
                due = pending;
                if (due is null || due.Token.IsCancellationRequested || clock.GetTimestamp() < due.Due)
                {
                    return false;
                }

                pending = null;
                Busy += due.Duration;
            }

            return due.Result.TrySetResult(new TranscriptionResult(due.Text, "en"));
        }

        public void Dispose()
        {
            Pending? left;
            lock (gate)
            {
                left = pending;
                pending = null;
            }

            left?.Result.TrySetCanceled();
        }

        private sealed class Pending(string text, long due, TimeSpan duration, CancellationToken token)
        {
            public string Text { get; } = text;
            public long Due { get; } = due;
            public TimeSpan Duration { get; } = duration;
            public CancellationToken Token { get; } = token;
            public TaskCompletionSource<TranscriptionResult> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}
