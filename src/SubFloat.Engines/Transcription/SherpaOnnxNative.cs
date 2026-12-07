using System.Runtime.InteropServices;
using SherpaOnnx;

namespace SubFloat.Engines.Transcription;

/// <summary>The four files of a streaming transducer pack.</summary>
internal sealed record SherpaOnnxModelFiles(string Encoder, string Decoder, string Joiner, string Tokens);

/// <summary>
/// The part of the sherpa-onnx C API the streaming recognizer uses. Handles are opaque native pointers; a zero handle
/// from a create call means the native side rejected the input.
/// </summary>
internal interface ISherpaOnnxNative
{
    IntPtr CreateRecognizer(SherpaOnnxModelFiles files, int threads);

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

    public IntPtr CreateRecognizer(SherpaOnnxModelFiles files, int threads)
    {
        using var config = new RecognizerConfig(files, threads);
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

        public RecognizerConfig(SherpaOnnxModelFiles files, int threads)
        {
            ArgumentNullException.ThrowIfNull(files);
            var config = new OnlineRecognizerConfig();
            config.FeatConfig.SampleRate = 16_000;
            config.FeatConfig.FeatureDim = 80;
            config.ModelConfig.NumThreads = threads;
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.Debug = 0;
            config.DecodingMethod = "greedy_search";

            // Utterances are cut by SubFloat's VAD, not by the model's endpoint rules.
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
        }

        public static int EncoderOffset { get; } = Transducer + Offset<OnlineTransducerModelConfig>(nameof(OnlineTransducerModelConfig.Encoder));

        public static int DecoderOffset { get; } = Transducer + Offset<OnlineTransducerModelConfig>(nameof(OnlineTransducerModelConfig.Decoder));

        public static int JoinerOffset { get; } = Transducer + Offset<OnlineTransducerModelConfig>(nameof(OnlineTransducerModelConfig.Joiner));

        public static int TokensOffset { get; } = ModelConfig + Offset<OnlineModelConfig>(nameof(OnlineModelConfig.Tokens));

        public IntPtr Pointer { get; }

        /// <summary>The UTF-8 string at <paramref name="offset"/> (for tests).</summary>
        public string? ReadUtf8(int offset) => Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(Pointer, offset));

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
