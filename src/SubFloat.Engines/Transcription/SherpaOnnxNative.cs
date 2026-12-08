using System.Runtime.InteropServices;
using System.Text;
using SherpaOnnx;

namespace SubFloat.Engines.Transcription;

/// <summary>The four files of a streaming transducer pack.</summary>
internal sealed record SherpaOnnxModelFiles(string Encoder, string Decoder, string Joiner, string Tokens);

/// <summary>Resolved native decoding settings for a sherpa-onnx online recognizer.</summary>
internal sealed record SherpaOnnxDecodingConfig(
    bool UseBeamSearch,
    int MaxActivePaths = SherpaOnnxStreamingOptions.DefaultMaxActivePaths,
    float HotwordsScore = SherpaOnnxStreamingOptions.DefaultHotwordsScore,
    string? BpeVocabPath = null,
    string? HotwordsBuffer = null,
    string Provider = SherpaOnnxSessionConfig.DefaultCpuProvider)
{
    public static SherpaOnnxDecodingConfig Greedy { get; } = new(UseBeamSearch: false);
}

/// <summary>
/// The part of the sherpa-onnx C API the streaming recognizer uses. Handles are opaque native pointers; a zero handle
/// from a create call means the native side rejected the input.
/// </summary>
internal interface ISherpaOnnxNative
{
    IntPtr CreateRecognizer(SherpaOnnxModelFiles files, int threads, SherpaOnnxDecodingConfig decoding);

    void DestroyRecognizer(IntPtr recognizer);

    IntPtr CreateStream(IntPtr recognizer);

    void DestroyStream(IntPtr stream);

    void AcceptWaveform(IntPtr stream, int sampleRate, ReadOnlySpan<float> samples);

    bool IsReady(IntPtr recognizer, IntPtr stream);

    void Decode(IntPtr recognizer, IntPtr stream);

    /// <summary>The stream's text since its last reset (UTF-8 decoded).</summary>
    string GetText(IntPtr recognizer, IntPtr stream);

    void Reset(IntPtr recognizer, IntPtr stream);
}

/// <summary>
/// Binds <see cref="ISherpaOnnxNative"/> to <c>sherpa-onnx-c-api</c> (with ONNX Runtime beside it) from the
/// <c>org.k2fsa.sherpa.onnx</c> runtime packages. The package's config structs fix the native layout for the pinned
/// version; the calls are bound here so samples pass as spans and results are read without extra copies. The library
/// is loaded on the first call and stays mapped for the process lifetime (DllImport libraries are never unloaded); the
/// model memory is released by <see cref="DestroyRecognizer"/>.
/// </summary>
/// <remarks>
/// The native side reads every path as UTF-8, but the package declares its string fields as ANSI, which on Windows is
/// the legacy code page and cannot hold a profile folder named <c>Nguyễn</c>. <see cref="RecognizerConfig"/> marshals
/// the package struct and then swaps the path fields for UTF-8 copies at the offsets the package layout defines.
/// </remarks>
internal sealed class SherpaOnnxNative : ISherpaOnnxNative
{
    private const string Library = "sherpa-onnx-c-api";

    public static SherpaOnnxNative Instance { get; } = new();

    private SherpaOnnxNative()
    {
    }

    public IntPtr CreateRecognizer(SherpaOnnxModelFiles files, int threads, SherpaOnnxDecodingConfig decoding)
    {
        // Defense in depth: never pass a non-ASCII BpeVocab path to sherpa-onnx's narrow-char std::ifstream on Windows,
        // which calls exit(-1) on open failure and terminates the host process.
        SherpaOnnxDecodingConfig safeDecoding = decoding;
        string safeProvider = SherpaOnnxSessionConfig.SanitizeProviderForNative(decoding.Provider);
        if (!string.Equals(safeProvider, safeDecoding.Provider, StringComparison.Ordinal))
        {
            safeDecoding = safeDecoding with { Provider = safeProvider };
        }

        if (decoding.UseBeamSearch && !string.IsNullOrEmpty(decoding.BpeVocabPath))
        {
            string? safeVocab = SherpaOnnxNativePath.ResolveAsciiSafePath(decoding.BpeVocabPath);
            if (safeVocab is null)
            {
                safeDecoding = SherpaOnnxDecodingConfig.Greedy with { Provider = safeProvider };
            }
            else if (!string.Equals(safeVocab, decoding.BpeVocabPath, StringComparison.Ordinal))
            {
                safeDecoding = safeDecoding with { BpeVocabPath = safeVocab };
            }
        }

        using var config = new RecognizerConfig(files, threads, safeDecoding);
        return SherpaOnnxCreateOnlineRecognizer(config.Pointer);
    }

    public void DestroyRecognizer(IntPtr recognizer) => SherpaOnnxDestroyOnlineRecognizer(recognizer);

    public IntPtr CreateStream(IntPtr recognizer) => SherpaOnnxCreateOnlineStream(recognizer);

    public void DestroyStream(IntPtr stream) => SherpaOnnxDestroyOnlineStream(stream);

    public void AcceptWaveform(IntPtr stream, int sampleRate, ReadOnlySpan<float> samples)
    {
        if (!samples.IsEmpty)
        {
            SherpaOnnxOnlineStreamAcceptWaveform(stream, sampleRate, ref MemoryMarshal.GetReference(samples), samples.Length);
        }
    }

    public bool IsReady(IntPtr recognizer, IntPtr stream) => SherpaOnnxIsOnlineStreamReady(recognizer, stream) != 0;

    public void Decode(IntPtr recognizer, IntPtr stream) => SherpaOnnxDecodeOnlineStream(recognizer, stream);

    public string GetText(IntPtr recognizer, IntPtr stream)
    {
        IntPtr result = SherpaOnnxGetOnlineStreamResult(recognizer, stream);
        if (result == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            // SherpaOnnxOnlineRecognizerResult starts with `const char *text`.
            return Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(result)) ?? string.Empty;
        }
        finally
        {
            SherpaOnnxDestroyOnlineRecognizerResult(result);
        }
    }

    public void Reset(IntPtr recognizer, IntPtr stream) => SherpaOnnxOnlineStreamReset(recognizer, stream);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxCreateOnlineRecognizer(IntPtr config);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOnlineRecognizer(IntPtr recognizer);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxCreateOnlineStream(IntPtr recognizer);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOnlineStream(IntPtr stream);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxOnlineStreamAcceptWaveform(IntPtr stream, int sampleRate, ref float samples, int count);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern int SherpaOnnxIsOnlineStreamReady(IntPtr recognizer, IntPtr stream);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDecodeOnlineStream(IntPtr recognizer, IntPtr stream);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SherpaOnnxGetOnlineStreamResult(IntPtr recognizer, IntPtr stream);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxDestroyOnlineRecognizerResult(IntPtr result);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void SherpaOnnxOnlineStreamReset(IntPtr recognizer, IntPtr stream);

    /// <summary>
    /// An unmanaged <c>SherpaOnnxOnlineRecognizerConfig</c> whose model paths are UTF-8, freed on dispose (the native
    /// recognizer copies what it needs while it is created).
    /// </summary>
    internal sealed class RecognizerConfig : IDisposable
    {
        private static readonly int ModelConfig = Offset<OnlineRecognizerConfig>(nameof(OnlineRecognizerConfig.ModelConfig));
        private static readonly int Transducer = ModelConfig + Offset<OnlineModelConfig>(nameof(OnlineModelConfig.Transducer));

        private bool disposed;

        public RecognizerConfig(SherpaOnnxModelFiles files, int threads, SherpaOnnxDecodingConfig? decoding = null)
        {
            ArgumentNullException.ThrowIfNull(files);
            SherpaOnnxDecodingConfig effective = decoding ?? SherpaOnnxDecodingConfig.Greedy;
            bool hasVocab = !string.IsNullOrEmpty(effective.BpeVocabPath);
            bool useBeam = effective.UseBeamSearch;
            bool hasHotwords = useBeam && hasVocab && !string.IsNullOrEmpty(effective.HotwordsBuffer);
            int hotwordsUtf8Bytes = hasHotwords ? Encoding.UTF8.GetByteCount(effective.HotwordsBuffer!) : 0;

            var config = new OnlineRecognizerConfig();
            config.FeatConfig.SampleRate = 16_000;
            config.FeatConfig.FeatureDim = 80;
            config.ModelConfig.NumThreads = threads;
            config.ModelConfig.Provider = SherpaOnnxSessionConfig.DefaultCpuProvider;
            config.ModelConfig.Debug = 0;

            if (useBeam)
            {
                config.DecodingMethod = "modified_beam_search";
                config.MaxActivePaths = effective.MaxActivePaths;
                config.HotwordsScore = effective.HotwordsScore;
                if (hasVocab)
                {
                    config.ModelConfig.ModelingUnit = "bpe";
                }

                if (hasHotwords)
                {
                    config.HotwordsBufSize = hotwordsUtf8Bytes;
                }
            }
            else
            {
                config.DecodingMethod = "greedy_search";
                config.MaxActivePaths = SherpaOnnxStreamingOptions.DefaultMaxActivePaths;
            }

            // Utterances are cut by SubFloat's streaming engine, not by the model's endpoint rules.
            config.EnableEndpoint = 0;

            Pointer = Marshal.AllocHGlobal(Marshal.SizeOf<OnlineRecognizerConfig>());
            try
            {
                Marshal.StructureToPtr(config, Pointer, fDeleteOld: false);
            }
            catch
            {
                Marshal.FreeHGlobal(Pointer);
                throw;
            }

            SetUtf8(EncoderOffset, files.Encoder);
            SetUtf8(DecoderOffset, files.Decoder);
            SetUtf8(JoinerOffset, files.Joiner);
            SetUtf8(TokensOffset, files.Tokens);
            SetUtf8(ProviderOffset, string.IsNullOrWhiteSpace(effective.Provider) ? SherpaOnnxSessionConfig.DefaultCpuProvider : effective.Provider);

            if (useBeam && hasVocab)
            {
                SetUtf8(BpeVocabOffset, effective.BpeVocabPath!);
            }

            if (hasHotwords)
            {
                SetUtf8(HotwordsBufOffset, effective.HotwordsBuffer!);
            }
        }

        public static int EncoderOffset { get; } = Transducer + Offset<OnlineTransducerModelConfig>(nameof(OnlineTransducerModelConfig.Encoder));

        public static int DecoderOffset { get; } = Transducer + Offset<OnlineTransducerModelConfig>(nameof(OnlineTransducerModelConfig.Decoder));

        public static int JoinerOffset { get; } = Transducer + Offset<OnlineTransducerModelConfig>(nameof(OnlineTransducerModelConfig.Joiner));

        public static int TokensOffset { get; } = ModelConfig + Offset<OnlineModelConfig>(nameof(OnlineModelConfig.Tokens));

        public static int ProviderOffset { get; } = ModelConfig + Offset<OnlineModelConfig>(nameof(OnlineModelConfig.Provider));

        public static int ModelingUnitOffset { get; } = ModelConfig + Offset<OnlineModelConfig>(nameof(OnlineModelConfig.ModelingUnit));

        public static int BpeVocabOffset { get; } = ModelConfig + Offset<OnlineModelConfig>(nameof(OnlineModelConfig.BpeVocab));

        public static int DecodingMethodOffset { get; } = Offset<OnlineRecognizerConfig>(nameof(OnlineRecognizerConfig.DecodingMethod));

        public static int HotwordsBufOffset { get; } = Offset<OnlineRecognizerConfig>(nameof(OnlineRecognizerConfig.HotwordsBuf));

        public static int HotwordsBufSizeOffset { get; } = Offset<OnlineRecognizerConfig>(nameof(OnlineRecognizerConfig.HotwordsBufSize));

        public IntPtr Pointer { get; }

        /// <summary>The UTF-8 string at <paramref name="offset"/> (for tests).</summary>
        public string? ReadUtf8(int offset) => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(Pointer, offset));

        /// <summary>The 32-bit integer at <paramref name="offset"/> (for tests).</summary>
        public int ReadInt32(int offset) => Marshal.ReadInt32(Pointer, offset);

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }

            disposed = true;

            // Frees every string field, the swapped UTF-8 copies included: both come from the CoTaskMem allocator.
            Marshal.DestroyStructure<OnlineRecognizerConfig>(Pointer);
            Marshal.FreeHGlobal(Pointer);
        }

        private static int Offset<T>(string field) => checked((int)Marshal.OffsetOf<T>(field));

        private void SetUtf8(int offset, string value)
        {
            IntPtr previous = Marshal.ReadIntPtr(Pointer, offset);
            Marshal.WriteIntPtr(Pointer, offset, Marshal.StringToCoTaskMemUTF8(value));
            Marshal.FreeCoTaskMem(previous);
        }
    }
}
