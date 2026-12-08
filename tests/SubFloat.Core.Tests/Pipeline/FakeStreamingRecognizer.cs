using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;

namespace SubFloat.Core.Tests.Pipeline;

/// <summary>
/// A deterministic streaming model: every <see cref="ChunkSamples"/> accepted samples complete one model chunk, which
/// emits the next scripted word (upper case, like the shipped English transducer). A chunk of near-silence (peak below
/// <see cref="QuietPeak"/>) emits nothing, like a real model hearing a pause. Optionally advances a manual clock by a
/// fraction of the decoded audio to simulate decode cost.
/// </summary>
internal sealed class FakeStreamingRecognizer : IStreamingRecognizer, ITranscriber
{
    /// <summary>320 ms, the shipped model's chunk.</summary>
    public const int ChunkSamples = AudioFormat.CaptionSampleRate * 320 / 1_000;

    /// <summary>A chunk whose peak stays below this is heard as silence.</summary>
    public const float QuietPeak = 1e-3f;

    private readonly Lock gate = new();
    private readonly string[] words;
    private int created;
    private int open;
    private long accepted;
    private int flushes;
    private int resets;
    private int acceptCalls;
    private int transcribeCalls;
    private int maxTextLength;
    private long maxSessionSamples;

    public FakeStreamingRecognizer(params string[] words) => this.words = words.Length == 0 ? ["WORD"] : words;

    public string Language { get; init; } = "en";

    /// <summary>Clock advanced by <see cref="DecodeCost"/> × the chunk's audio on every decode.</summary>
    public PipelineClock? Clock { get; set; }

    public double DecodeCost { get; set; }

    /// <summary>Optional per-chunk decode duration hook (argument is 0-based decode index); overrides <see cref="DecodeCost"/>.</summary>
    public Func<int, TimeSpan>? ChunkDecodeDuration { get; set; }

    /// <summary>Optional clock advance on every <see cref="IStreamingRecognizerSession.Flush"/> call.</summary>
    public TimeSpan FlushCost { get; set; }

    /// <summary>Clock advance on every accept, decoded or not (feature extraction).</summary>
    public TimeSpan AcceptCost { get; init; }

    /// <summary>Emits words back to back without spaces (a model text with no word boundary).</summary>
    public bool NoSpaces { get; init; }

    /// <summary>The longest text a session held before a reset.</summary>
    public int MaxTextLength => Volatile.Read(ref maxTextLength);

    /// <summary>The most audio a session held between resets, in samples.</summary>
    public long MaxSessionSamples => Interlocked.Read(ref maxSessionSamples);

    /// <summary>Accept calls so far (a call with an empty span counts too).</summary>
    public int AcceptCalls => Volatile.Read(ref acceptCalls);

    /// <summary>Thrown by <see cref="CreateSession"/> while set.</summary>
    public Exception? CreateFailure { get; set; }

    /// <summary>Thrown by the next <see cref="IStreamingRecognizerSession.Accept"/> while set, once.</summary>
    public Exception? AcceptFailure { get; set; }

    public int Created => Volatile.Read(ref created);

    public int Open => Volatile.Read(ref open);

    public long Accepted => Interlocked.Read(ref accepted);

    public int Flushes => Volatile.Read(ref flushes);

    public int Resets => Volatile.Read(ref resets);

    public int TranscribeCalls => Volatile.Read(ref transcribeCalls);

    public IStreamingRecognizerSession CreateSession()
    {
        if (CreateFailure is { } failure)
        {
            throw failure;
        }

        Interlocked.Increment(ref created);
        Interlocked.Increment(ref open);
        return new Session(this);
    }

    public Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref transcribeCalls);
        return Task.FromResult(new TranscriptionResult("windowed", options.Language));
    }

    private sealed class Session(FakeStreamingRecognizer owner) : IStreamingRecognizerSession
    {
        // Word boundaries are kept as offsets into one preallocated buffer so Accept never allocates.
        private readonly char[] text = new char[16_384];
        private int length;
        private int buffered;
        private int nextWord;
        private int decodeIndex;
        private long sessionSamples;
        private float chunkPeak;
        private bool disposed;

        public bool Accept(ReadOnlySpan<float> samples)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (owner.AcceptFailure is { } failure)
            {
                owner.AcceptFailure = null;
                throw failure;
            }

            Interlocked.Increment(ref owner.acceptCalls);
            Interlocked.Add(ref owner.accepted, samples.Length);
            sessionSamples += samples.Length;
            if (sessionSamples > owner.maxSessionSamples)
            {
                Interlocked.Exchange(ref owner.maxSessionSamples, sessionSamples);
            }

            if (owner.AcceptCost > TimeSpan.Zero)
            {
                owner.Clock?.Advance(owner.AcceptCost);
            }

            bool decoded = false;
            foreach (float sample in samples)
            {
                chunkPeak = Math.Max(chunkPeak, Math.Abs(sample));
                if (++buffered < ChunkSamples)
                {
                    continue;
                }

                buffered = 0;
                decoded = true;
                if (chunkPeak >= QuietPeak)
                {
                    Emit();
                }

                chunkPeak = 0;
                TimeSpan cost = owner.ChunkDecodeDuration is { } hook
                    ? hook(decodeIndex++)
                    : TimeSpan.FromTicks((long)(owner.DecodeCost * TimeSpan.TicksPerSecond * ChunkSamples / AudioFormat.CaptionSampleRate));
                owner.Clock?.Advance(cost);
            }

            return decoded;
        }

        public void Flush()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Interlocked.Increment(ref owner.flushes);
            if (owner.FlushCost > TimeSpan.Zero)
            {
                owner.Clock?.Advance(owner.FlushCost);
            }

            if (buffered > 0 && chunkPeak >= QuietPeak)
            {
                Emit();
            }

            buffered = 0;
            chunkPeak = 0;
        }

        public string ReadText() => new(text, 0, length);

        public void Reset()
        {
            Interlocked.Increment(ref owner.resets);
            length = 0;
            buffered = 0;
            chunkPeak = 0;
            sessionSamples = 0;
        }

        public void Dispose()
        {
            if (!disposed)
            {
                disposed = true;
                Interlocked.Decrement(ref owner.open);
            }
        }

        private void Emit()
        {
            string word = owner.words[nextWord++ % owner.words.Length];
            if (word.Length == 0)
            {
                // A chunk the model hears as nothing new.
                return;
            }

            if (length + word.Length + 1 > text.Length)
            {
                return;
            }

            if (length > 0 && !owner.NoSpaces)
            {
                text[length++] = ' ';
            }

            word.CopyTo(text.AsSpan(length));
            length += word.Length;
            if (length > owner.maxTextLength)
            {
                Volatile.Write(ref owner.maxTextLength, length);
            }
        }
    }
}
