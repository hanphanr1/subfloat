using System.Diagnostics;
using SubFloat.Core.Asr;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using SubFloat.Engines.Memory;

namespace SubFloat.Engines.Transcription;

/// <summary>
/// Streaming English speech recognition with a sherpa-onnx Zipformer transducer: each session keeps the encoder state
/// of one audio stream, so every 320 ms chunk is decoded exactly once and partials never re-decode earlier audio.
/// </summary>
/// <remarks>
/// <para>
/// Lifecycle: nothing native is loaded until <see cref="LoadAsync"/>; <see cref="UnloadAsync"/> and
/// <see cref="DisposeAsync"/> free the model. A release requested while a session is still open is completed by the
/// last session's <see cref="IDisposable.Dispose"/>, so native state never outlives its owner and is never freed under
/// a running decode. Loading again before that keeps the model. Load, unload and dispose are serialised by an async
/// gate (never held while calling back out); the handle bookkeeping uses a short lock that is never held across a
/// native call, so disposal cannot deadlock with a decode.
/// </para>
/// <para>
/// Memory: the model (about 72 MB on disk, about 135 MB resident with ONNX Runtime's arenas) plus one native stream
/// per open session. The hot path allocates nothing: samples pass to native code as spans, flush padding is one shared
/// silent buffer, and the text is read (one string) only after a chunk was decoded. CPU: no threads or timers of its
/// own; decoding runs on the caller's thread with <see cref="SherpaOnnxStreamingOptions.Threads"/> ONNX Runtime
/// threads, so an idle recognizer costs nothing.
/// </para>
/// <para>
/// <see cref="ITranscriber"/> decodes a whole snapshot through a fresh session; the caption pipeline uses it only for
/// runs in a language other than <see cref="Language"/>, which the app never routes here.
/// </para>
/// </remarks>
public sealed class SherpaOnnxStreamingRecognizer : IStreamingRecognizer, ITranscriber, IAsyncDisposable
{
    /// <summary>Silence fed on flush so the model's look-ahead completes the last word (0.66 s, as upstream does).</summary>
    public const int TailPaddingSamples = AudioFormat.CaptionSampleRate * 66 / 100;

    private const int SnapshotChunkSamples = AudioFormat.CaptionSampleRate * 320 / 1_000;

    private static readonly float[] TailPadding = new float[TailPaddingSamples];

    private readonly SherpaOnnxStreamingOptions options;
    private readonly ISherpaOnnxNative native;
    private readonly SemaphoreSlim lifecycle = new(1, 1);

    // Handle bookkeeping; never held across a native call.
    private readonly Lock gate = new();
    private IntPtr recognizer;
    private int openSessions;
    private bool releasePending;
    private bool disposed;
    private bool usedVocabFallback;
    private SherpaOnnxDecodingConfig activeDecoding = SherpaOnnxDecodingConfig.Greedy;

    public SherpaOnnxStreamingRecognizer(SherpaOnnxStreamingOptions options)
        : this(options, SherpaOnnxNative.Instance)
    {
    }

    internal SherpaOnnxStreamingRecognizer(SherpaOnnxStreamingOptions options, ISherpaOnnxNative native)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(native);
        options.Validate();
        this.options = options;
        this.native = native;
        Language = options.Language.Trim();
    }

    public string Language { get; }

    /// <summary>True while a model is loaded and no release is pending.</summary>
    public bool IsLoaded
    {
        get
        {
            lock (gate)
            {
                return recognizer != IntPtr.Zero && !releasePending;
            }
        }
    }

    /// <summary>Open sessions (for tests and diagnostics).</summary>
    internal int OpenSessions
    {
        get
        {
            lock (gate)
            {
                return openSessions;
            }
        }
    }

    /// <summary>True when beam/hotwords were requested but degraded gracefully to greedy search because <c>bpe.vocab</c> was missing, corrupt, or had no ASCII-safe native path on Windows.</summary>
    public bool UsedVocabFallback
    {
        get
        {
            lock (gate)
            {
                return usedVocabFallback;
            }
        }
    }

    /// <summary>A short description for the startup log, for example <c>sherpa-onnx cpu threads=2 spin=off decoding=beam(4) hotwords=45</c>.</summary>
    public string Describe()
    {
        SherpaOnnxDecodingConfig decoding;
        bool fallback;
        lock (gate)
        {
            decoding = activeDecoding;
            fallback = usedVocabFallback;
        }

        string spin = SherpaOnnxSessionConfig.IsSpinningDisabled(decoding.Provider) ? "off" : "on";
        if (!decoding.UseBeamSearch)
        {
            return fallback
                ? $"sherpa-onnx cpu threads={options.Threads} spin={spin} decoding=greedy vocab-fallback=true"
                : $"sherpa-onnx cpu threads={options.Threads} spin={spin} decoding=greedy";
        }

        int hotwordCount = string.IsNullOrEmpty(decoding.HotwordsBuffer) ? 0 : (options.Hotwords?.Count ?? 0);
        return $"sherpa-onnx cpu threads={options.Threads} spin={spin} decoding=beam({decoding.MaxActivePaths}) hotwords={hotwordCount}";
    }

    /// <summary>
    /// Loads the model (idempotent). The native load itself cannot be interrupted: a cancellation that arrives during
    /// it frees the model as soon as it returns.
    /// </summary>
    /// <exception cref="StreamingRecognizerException">The files are missing, the model or the native library failed to load.</exception>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (recognizer != IntPtr.Zero)
                {
                    // Reloading before the last session closed keeps the model instead of freeing it.
                    releasePending = false;
                    return;
                }
            }

            SherpaOnnxModelFiles files = ResolveFiles(options.ModelDirectory);
            (SherpaOnnxDecodingConfig decoding, bool vocabFallback) = ResolveDecoding(options);
            NativeHeap.ConfigureForModels();
            IntPtr handle = await Task.Run(() => Create(files, decoding), CancellationToken.None).ConfigureAwait(false);
            bool closed;
            bool keep;
            lock (gate)
            {
                closed = disposed;
                keep = !closed && !cancellationToken.IsCancellationRequested;
                if (keep)
                {
                    recognizer = handle;
                    activeDecoding = decoding;
                    usedVocabFallback = vocabFallback;
                    releasePending = false;
                }
            }

            if (!keep)
            {
                Destroy(handle);
                ObjectDisposedException.ThrowIf(closed, this);
                cancellationToken.ThrowIfCancellationRequested();
            }
        }
        finally
        {
            lifecycle.Release();
        }
    }

    /// <summary>Frees the model now, or when the last open session closes. Idempotent.</summary>
    public async Task UnloadAsync(CancellationToken cancellationToken = default)
    {
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Release();
        }
        finally
        {
            lifecycle.Release();
        }
    }

    public IStreamingRecognizerSession CreateSession()
    {
        IntPtr handle;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (recognizer == IntPtr.Zero || releasePending)
            {
                throw new StreamingRecognizerException(StreamingRecognizerErrorKind.ModelNotLoaded, "The speech model is not loaded.");
            }

            handle = recognizer;
            openSessions++;
        }

        IntPtr stream;
        try
        {
            stream = native.CreateStream(handle);
        }
        catch
        {
            SessionClosed();
            throw;
        }

        if (stream == IntPtr.Zero)
        {
            SessionClosed();
            throw new StreamingRecognizerException(StreamingRecognizerErrorKind.ModelLoadFailed, "The speech model could not open a stream.");
        }

        return new Session(this, handle, stream);
    }

    public Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() => Transcribe(samples, cancellationToken), cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
        }

        // A load in progress sees `disposed` and frees what it created; wait for it so nothing is left behind.
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            Release();
        }
        finally
        {
            lifecycle.Release();
        }
    }

    private TranscriptionResult Transcribe(ReadOnlyMemory<float> samples, CancellationToken cancellationToken)
    {
        using IStreamingRecognizerSession session = CreateSession();
        ReadOnlySpan<float> audio = samples.Span;
        for (int offset = 0; offset < audio.Length; offset += SnapshotChunkSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            session.Accept(audio.Slice(offset, Math.Min(SnapshotChunkSamples, audio.Length - offset)));
        }

        session.Flush();
        string text = StreamingCaptionText.Format(session.ReadText(), sentenceStart: true, endSentence: true);
        var duration = TimeSpan.FromTicks(samples.Length * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
        return new TranscriptionResult(text, Language, duration);
    }

    private IntPtr Create(SherpaOnnxModelFiles files, SherpaOnnxDecodingConfig decoding)
    {
        IntPtr handle;
        try
        {
            handle = native.CreateRecognizer(files, options.Threads, decoding);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
            or FileNotFoundException or TypeLoadException)
        {
            throw new StreamingRecognizerException(
                StreamingRecognizerErrorKind.NativeLibraryUnavailable, "The streaming speech runtime could not be loaded.", ex);
        }

        NativeHeap.Trim();
        return handle != IntPtr.Zero
            ? handle
            : throw new StreamingRecognizerException(StreamingRecognizerErrorKind.ModelLoadFailed, "The streaming speech model could not be loaded.");
    }

    internal static (SherpaOnnxDecodingConfig Decoding, bool UsedVocabFallback) ResolveDecoding(
        SherpaOnnxStreamingOptions options) =>
        ResolveDecoding(options, SherpaOnnxNativePath.ResolveAsciiSafePath);

    internal static (SherpaOnnxDecodingConfig Decoding, bool UsedVocabFallback) ResolveDecoding(
        SherpaOnnxStreamingOptions options,
        Func<string, string?> resolveNativePath)
    {
        string provider = SherpaOnnxSessionConfig.ResolveProvider(options.ModelDirectory, options.DisableSpinning, resolveNativePath);
        if (options.DecodingMethod != SherpaDecodingMethod.Beam)
        {
            return (SherpaOnnxDecodingConfig.Greedy with { Provider = provider }, false);
        }

        string? vocabPath = TryResolveVocabPath(options);
        if (string.IsNullOrEmpty(vocabPath))
        {
            // Missing or corrupt bpe.model / bpe.vocab degrades cleanly to greedy search without hotwords.
            return (SherpaOnnxDecodingConfig.Greedy with { Provider = provider }, true);
        }

        string? safeVocabPath = resolveNativePath(vocabPath);
        if (string.IsNullOrEmpty(safeVocabPath))
        {
            // Windows narrow-char std::ifstream in sherpa-onnx calls exit(-1) on non-ASCII paths without an 8.3 short path.
            Trace.TraceWarning(
                "SubFloat: bpe.vocab path is not ASCII-safe for native narrow open; degrading streaming recognizer to greedy decoding.");
            return (SherpaOnnxDecodingConfig.Greedy with { Provider = provider }, true);
        }

        string hotwordsBuffer = HotwordList.FormatBuffer(options.Hotwords);
        var config = new SherpaOnnxDecodingConfig(
            UseBeamSearch: true,
            MaxActivePaths: options.MaxActivePaths,
            HotwordsScore: options.HotwordsScore,
            BpeVocabPath: safeVocabPath,
            HotwordsBuffer: hotwordsBuffer.Length > 0 ? hotwordsBuffer : null,
            Provider: provider);
        return (config, false);
    }

    private static string? TryResolveVocabPath(SherpaOnnxStreamingOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.BpeVocabPath))
        {
            return File.Exists(options.BpeVocabPath) && new FileInfo(options.BpeVocabPath).Length > 0
                ? Path.GetFullPath(options.BpeVocabPath)
                : null;
        }

        string vocabBesideModel = Path.Combine(options.ModelDirectory, "bpe.vocab");
        if (File.Exists(vocabBesideModel) && new FileInfo(vocabBesideModel).Length > 0)
        {
            return Path.GetFullPath(vocabBesideModel);
        }

        string bpeModelPath = Path.Combine(options.ModelDirectory, "bpe.model");
        if (!File.Exists(bpeModelPath))
        {
            return null;
        }

        try
        {
            return SentencePieceVocab.EnsureVocabFile(bpeModelPath);
        }
        catch (Exception ex) when (ex is SentencePieceVocabException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private void Release()
    {
        IntPtr handle;
        lock (gate)
        {
            if (recognizer == IntPtr.Zero)
            {
                return;
            }

            if (openSessions > 0)
            {
                releasePending = true;
                return;
            }

            handle = recognizer;
            recognizer = IntPtr.Zero;
            releasePending = false;
        }

        Destroy(handle);
    }

    private void SessionClosed()
    {
        IntPtr handle = IntPtr.Zero;
        lock (gate)
        {
            openSessions--;
            if (openSessions == 0 && releasePending)
            {
                handle = recognizer;
                recognizer = IntPtr.Zero;
                releasePending = false;
            }
        }

        if (handle != IntPtr.Zero)
        {
            Destroy(handle);
        }
    }

    /// <summary>Frees the model and hands the freed native pages back to the system.</summary>
    private void Destroy(IntPtr handle)
    {
        native.DestroyRecognizer(handle);
        NativeHeap.Trim();
    }

    /// <summary>Finds the pack's four files; each must match exactly one file.</summary>
    internal static SherpaOnnxModelFiles ResolveFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            throw new StreamingRecognizerException(StreamingRecognizerErrorKind.ModelNotFound, "The streaming speech model is not installed.");
        }

        return new SherpaOnnxModelFiles(
            Single(directory, "encoder*.onnx"),
            Single(directory, "decoder*.onnx"),
            Single(directory, "joiner*.onnx"),
            Single(directory, "tokens.txt"));

        static string Single(string directory, string pattern)
        {
            string? found = null;
            foreach (string path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
            {
                if (found is not null)
                {
                    throw new StreamingRecognizerException(
                        StreamingRecognizerErrorKind.ModelLoadFailed, $"The streaming speech model has more than one '{pattern}' file.");
                }

                found = path;
            }

            return found is not null && new FileInfo(found).Length > 0
                ? found
                : throw new StreamingRecognizerException(
                    StreamingRecognizerErrorKind.ModelNotFound, $"The streaming speech model is missing '{pattern}'.");
        }
    }

    /// <summary>One native stream. Driven by one caller at a time (see <see cref="IStreamingRecognizerSession"/>).</summary>
    private sealed class Session(SherpaOnnxStreamingRecognizer owner, IntPtr recognizer, IntPtr stream) : IStreamingRecognizerSession
    {
        private string text = string.Empty;
        private bool stale;
        private bool disposed;

        public bool Accept(ReadOnlySpan<float> samples)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ISherpaOnnxNative native = owner.native;
            native.AcceptWaveform(stream, AudioFormat.CaptionSampleRate, samples);
            bool decoded = false;
            while (native.IsReady(recognizer, stream))
            {
                native.Decode(recognizer, stream);
                decoded = true;
            }

            stale |= decoded;
            return decoded;
        }

        public void Flush() => Accept(TailPadding);

        public string ReadText()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (stale)
            {
                text = owner.native.GetText(recognizer, stream);
                stale = false;
            }

            return text;
        }

        public void Reset()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            owner.native.Reset(recognizer, stream);
            text = string.Empty;
            stale = false;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;
            try
            {
                owner.native.DestroyStream(stream);
            }
            finally
            {
                owner.SessionClosed();
            }
        }
    }
}
