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
internal sealed class SherpaOnnxNative : ISherpaOnnxNative
{
    private const string Library = "sherpa-onnx-c-api";

    public static SherpaOnnxNative Instance { get; } = new();

    private SherpaOnnxNative()
    {
    }

    public IntPtr CreateRecognizer(SherpaOnnxModelFiles files, int threads)
    {
        var config = new OnlineRecognizerConfig();
        config.FeatConfig.SampleRate = 16_000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = files.Encoder;
        config.ModelConfig.Transducer.Decoder = files.Decoder;
        config.ModelConfig.Transducer.Joiner = files.Joiner;
        config.ModelConfig.Tokens = files.Tokens;
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";

        // Utterances are cut by SubFloat's VAD, not by the model's endpoint rules.
        config.EnableEndpoint = 0;
        return SherpaOnnxCreateOnlineRecognizer(ref config);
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

    [DllImport(Library)]
    private static extern IntPtr SherpaOnnxCreateOnlineRecognizer(ref OnlineRecognizerConfig config);

    [DllImport(Library)]
    private static extern void SherpaOnnxDestroyOnlineRecognizer(IntPtr recognizer);

    [DllImport(Library)]
    private static extern IntPtr SherpaOnnxCreateOnlineStream(IntPtr recognizer);

    [DllImport(Library)]
    private static extern void SherpaOnnxDestroyOnlineStream(IntPtr stream);

    [DllImport(Library)]
    private static extern void SherpaOnnxOnlineStreamAcceptWaveform(IntPtr stream, int sampleRate, ref float samples, int count);

    [DllImport(Library)]
    private static extern int SherpaOnnxIsOnlineStreamReady(IntPtr recognizer, IntPtr stream);

    [DllImport(Library)]
    private static extern void SherpaOnnxDecodeOnlineStream(IntPtr recognizer, IntPtr stream);

    [DllImport(Library)]
    private static extern IntPtr SherpaOnnxGetOnlineStreamResult(IntPtr recognizer, IntPtr stream);

    [DllImport(Library)]
    private static extern void SherpaOnnxDestroyOnlineRecognizerResult(IntPtr result);

    [DllImport(Library)]
    private static extern void SherpaOnnxOnlineStreamReset(IntPtr recognizer, IntPtr stream);
}
