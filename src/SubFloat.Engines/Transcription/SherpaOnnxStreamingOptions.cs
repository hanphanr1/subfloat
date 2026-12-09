using System.Text;
using SubFloat.Core.Asr;

namespace SubFloat.Engines.Transcription;

/// <summary>Decoding algorithm used by <see cref="SherpaOnnxStreamingRecognizer"/>.</summary>
public enum SherpaDecodingMethod
{
    /// <summary>Fast greedy transducer decoding without contextual biasing.</summary>
    Greedy,

    /// <summary>Modified beam search with optional BPE hotword biasing (falls back to Greedy if vocab is unavailable).</summary>
    Beam,
}

/// <summary>Configuration for <see cref="SherpaOnnxStreamingRecognizer"/>.</summary>
public sealed record SherpaOnnxStreamingOptions
{
    /// <summary>Default ONNX Runtime threads when no explicit count or auto topology is supplied.</summary>
    public const int DefaultThreads = 1;

    public const int MaxThreads = 8;

    /// <summary>
    /// Computes the automatic streaming ASR thread count from physical cores:
    /// 1–3 physical cores → 1 thread, ≥ 4 physical cores → 2 threads (capped at 2 to stay CPU-light).
    /// </summary>
    public static int ResolveAutoThreads(int physicalCores) => Math.Clamp(physicalCores / 2, 1, 2);

    /// <summary>Default beam width for modified beam search.</summary>
    public const int DefaultMaxActivePaths = 4;

    /// <summary>Maximum allowed beam width.</summary>
    public const int MaxAllowedActivePaths = 8;

    /// <summary>Default contextual biasing boost score for hotwords (kept in sync with <see cref="HotwordList.DefaultHotwordsScore"/>).</summary>
    public const float DefaultHotwordsScore = HotwordList.DefaultHotwordsScore;

    /// <summary>Maximum allowed hotwords boost score.</summary>
    public const float MaxHotwordsScore = 10.0f;

    /// <summary>The installed pack directory holding <c>encoder*.onnx</c>, <c>decoder*.onnx</c>, <c>joiner*.onnx</c> and <c>tokens.txt</c>.</summary>
    public required string ModelDirectory { get; init; }

    /// <summary>ONNX Runtime intra-op threads.</summary>
    public int Threads { get; init; } = DefaultThreads;

    /// <summary>
    /// When <see langword="true"/> (default), disables ONNX Runtime intra-op and inter-op busy-spinning via
    /// <c>Provider = "cpu:&lt;config&gt;"</c> so multi-thread decoding does not burn idle CPU.
    /// </summary>
    public bool DisableSpinning { get; init; } = true;

    /// <summary>The language the model recognizes.</summary>
    public string Language { get; init; } = "en";

    /// <summary>Decoding method (default: modified beam search with graceful fallback to greedy when vocab is absent).</summary>
    public SherpaDecodingMethod DecodingMethod { get; init; } = SherpaDecodingMethod.Beam;

    /// <summary>Maximum active beam paths when <see cref="DecodingMethod"/> is <see cref="SherpaDecodingMethod.Beam"/> (1–8).</summary>
    public int MaxActivePaths { get; init; } = DefaultMaxActivePaths;

    /// <summary>Optional hotwords passed via in-memory buffer for contextual biasing (at most 200 entries, <= 8 KiB UTF-8).</summary>
    public IReadOnlyList<string>? Hotwords { get; init; }

    /// <summary>Hotwords boost score in [0, 10] (default 1.5).</summary>
    public float HotwordsScore { get; init; } = DefaultHotwordsScore;

    /// <summary>Optional explicit path to <c>bpe.vocab</c>; when omitted, auto-converted from <c>bpe.model</c> inside <see cref="ModelDirectory"/>.</summary>
    public string? BpeVocabPath { get; init; }

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(ModelDirectory))
        {
            throw new StreamingRecognizerException(StreamingRecognizerErrorKind.InvalidConfiguration, "A model directory is required.");
        }

        if (Threads is < 1 or > MaxThreads)
        {
            throw new StreamingRecognizerException(
                StreamingRecognizerErrorKind.InvalidConfiguration, $"Threads must be between 1 and {MaxThreads}.");
        }

        if (string.IsNullOrWhiteSpace(Language))
        {
            throw new StreamingRecognizerException(StreamingRecognizerErrorKind.InvalidConfiguration, "A language is required.");
        }

        if (!Enum.IsDefined(DecodingMethod))
        {
            throw new StreamingRecognizerException(StreamingRecognizerErrorKind.InvalidConfiguration, "DecodingMethod is invalid.");
        }

        if (MaxActivePaths is < 1 or > MaxAllowedActivePaths)
        {
            throw new StreamingRecognizerException(
                StreamingRecognizerErrorKind.InvalidConfiguration,
                $"MaxActivePaths must be between 1 and {MaxAllowedActivePaths}.");
        }

        if (!float.IsFinite(HotwordsScore) || HotwordsScore < 0f || HotwordsScore > MaxHotwordsScore)
        {
            throw new StreamingRecognizerException(
                StreamingRecognizerErrorKind.InvalidConfiguration,
                $"HotwordsScore must be between 0 and {MaxHotwordsScore}.");
        }

        if (Hotwords is not null)
        {
            if (Hotwords.Count > HotwordList.MaxHotwords)
            {
                throw new StreamingRecognizerException(
                    StreamingRecognizerErrorKind.InvalidConfiguration,
                    $"Hotwords count ({Hotwords.Count}) exceeds the limit of {HotwordList.MaxHotwords}.");
            }

            string formatted = HotwordList.FormatBuffer(Hotwords);
            int byteCount = Encoding.UTF8.GetByteCount(formatted);
            if (byteCount > HotwordList.MaxBufferBytes)
            {
                throw new StreamingRecognizerException(
                    StreamingRecognizerErrorKind.InvalidConfiguration,
                    $"Hotwords buffer ({byteCount} bytes) exceeds the limit of {HotwordList.MaxBufferBytes} bytes.");
            }
        }
    }
}

/// <summary>Categorised failure modes for <see cref="SherpaOnnxStreamingRecognizer"/>.</summary>
public enum StreamingRecognizerErrorKind
{
    InvalidConfiguration,
    ModelNotFound,
    ModelLoadFailed,
    NativeLibraryUnavailable,
    ModelNotLoaded,
}

/// <summary>Typed failure raised by <see cref="SherpaOnnxStreamingRecognizer"/>. Messages never include transcript text.</summary>
public sealed class StreamingRecognizerException(
    StreamingRecognizerErrorKind errorKind, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public StreamingRecognizerErrorKind ErrorKind { get; } = errorKind;

    public override string ToString() => $"StreamingRecognizerException(ErrorKind={ErrorKind}): {Message}";
}
