using SubFloat.Engines.Transcription;

namespace SubFloat.Engines.Tests.Transcription;

/// <summary>
/// A deterministic stand-in for the sherpa-onnx C API: every <see cref="ChunkSamples"/> accepted samples make one chunk
/// ready, and decoding a chunk appends the next scripted word. Tracks every handle so tests can prove that each one is
/// destroyed exactly once and never used after it was.
/// </summary>
internal sealed class FakeSherpaOnnxNative : ISherpaOnnxNative
{
    public const int ChunkSamples = 5_120;

    private readonly Lock gate = new();
    private readonly HashSet<IntPtr> liveRecognizers = [];
    private readonly Dictionary<IntPtr, StreamState> liveStreams = [];
    private readonly string[] words;
    private long nextHandle = 0x1000;
    private int createdRecognizers;
    private int destroyedRecognizers;
    private int textReads;
    private int violations;

    public FakeSherpaOnnxNative(params string[] words) => this.words = words.Length == 0 ? ["HELLO", "WORLD"] : words;

    /// <summary>Thrown by the next <see cref="CreateRecognizer"/> while set.</summary>
    public Exception? CreateFailure { get; set; }

    /// <summary>Makes <see cref="CreateRecognizer"/> return a zero handle (the native side rejected the model).</summary>
    public bool RejectModel { get; set; }

    /// <summary>Blocks <see cref="CreateRecognizer"/> until set, to test cancellation and disposal during a load.</summary>
    public ManualResetEventSlim? CreateGate { get; set; }

    public SemaphoreSlim CreateEntered { get; } = new(0);

    public SherpaOnnxModelFiles? LastFiles { get; private set; }

    public int LastThreads { get; private set; }

    public SherpaOnnxDecodingConfig? LastDecoding { get; private set; }

    public long LastAccepted { get; private set; }

    public int CreatedRecognizers => Volatile.Read(ref createdRecognizers);

    public int DestroyedRecognizers => Volatile.Read(ref destroyedRecognizers);

    public int TextReads => Volatile.Read(ref textReads);

    /// <summary>Use of an unknown or destroyed handle, or a recognizer destroyed while its streams were open.</summary>
    public int Violations => Volatile.Read(ref violations);

    public int LiveRecognizers
    {
        get
        {
            lock (gate)
            {
                return liveRecognizers.Count;
            }
        }
    }

    public int LiveStreams
    {
        get
        {
            lock (gate)
            {
                return liveStreams.Count;
            }
        }
    }

    public IntPtr CreateRecognizer(SherpaOnnxModelFiles files, int threads, SherpaOnnxDecodingConfig decoding)
    {
        CreateEntered.Release();
        CreateGate?.Wait(TimeSpan.FromSeconds(30));
        if (CreateFailure is { } failure)
        {
            throw failure;
        }

        LastFiles = files;
        LastThreads = threads;
        LastDecoding = decoding;
        if (RejectModel)
        {
            return IntPtr.Zero;
        }

        lock (gate)
        {
            var handle = new IntPtr(nextHandle++);
            liveRecognizers.Add(handle);
            createdRecognizers++;
            return handle;
        }
    }

    public void DestroyRecognizer(IntPtr recognizer)
    {
        lock (gate)
        {
            if (!liveRecognizers.Remove(recognizer))
            {
                violations++;
                return;
            }

            foreach (StreamState stream in liveStreams.Values)
            {
                if (stream.Recognizer == recognizer)
                {
                    violations++;
                }
            }

            destroyedRecognizers++;
        }
    }

    public IntPtr CreateStream(IntPtr recognizer)
    {
        lock (gate)
        {
            if (!liveRecognizers.Contains(recognizer))
            {
                violations++;
                return IntPtr.Zero;
            }

            var handle = new IntPtr(nextHandle++);
            liveStreams.Add(handle, new StreamState(recognizer));
            return handle;
        }
    }

    public void DestroyStream(IntPtr stream)
    {
        lock (gate)
        {
            if (!liveStreams.Remove(stream))
            {
                violations++;
            }
        }
    }

    public void AcceptWaveform(IntPtr stream, int sampleRate, ReadOnlySpan<float> samples)
    {
        StreamState state = Get(stream);
        state.Buffered += samples.Length;
        LastAccepted = samples.Length;
    }

    public bool IsReady(IntPtr recognizer, IntPtr stream)
    {
        StreamState state = Get(stream, recognizer);
        return state.Buffered >= ChunkSamples;
    }

    public void Decode(IntPtr recognizer, IntPtr stream)
    {
        StreamState state = Get(stream, recognizer);
        state.Buffered -= ChunkSamples;
        state.Words++;
    }

    public string GetText(IntPtr recognizer, IntPtr stream)
    {
        StreamState state = Get(stream, recognizer);
        Interlocked.Increment(ref textReads);
        var text = new System.Text.StringBuilder();
        for (int i = 0; i < state.Words; i++)
        {
            if (i > 0)
            {
                text.Append(' ');
            }

            text.Append(words[i % words.Length]);
        }

        return text.ToString();
    }

    public void Reset(IntPtr recognizer, IntPtr stream)
    {
        StreamState state = Get(stream, recognizer);
        state.Words = 0;
    }

    private StreamState Get(IntPtr stream, IntPtr? recognizer = null)
    {
        lock (gate)
        {
            if (!liveStreams.TryGetValue(stream, out StreamState? state) ||
                !liveRecognizers.Contains(state.Recognizer) ||
                (recognizer is { } owner && owner != state.Recognizer))
            {
                violations++;
                return new StreamState(IntPtr.Zero);
            }

            return state;
        }
    }

    private sealed class StreamState(IntPtr recognizer)
    {
        public IntPtr Recognizer { get; } = recognizer;

        public long Buffered { get; set; }

        public int Words { get; set; }
    }
}
