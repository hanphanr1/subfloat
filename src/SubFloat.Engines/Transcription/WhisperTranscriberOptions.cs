using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Transcription;

/// <summary>Configuration for <see cref="WhisperTranscriber"/>.</summary>
public sealed record WhisperTranscriberOptions
{
    /// <summary>Optional path to a ggml Whisper model file used for lazy or default <see cref="WhisperTranscriber.LoadAsync(CancellationToken)"/>.</summary>
    public string? ModelPath { get; init; }

    /// <summary>
    /// CPU thread count for encoding and decoding.
    /// Defaults to one thread per physical core, at most four (<see cref="Compute.CpuTopology.PhysicalCoreCount"/>), to keep
    /// CPU load bounded, avoid two decode threads sharing one core's SMT siblings, and leave cores for translation and
    /// UI rendering (SPEC §4.6).
    /// </summary>
    public int? Threads { get; init; }

    /// <summary>Enables GPU acceleration in Whisper.net. Defaults to <see langword="false"/> (CPU-first).</summary>
    public bool UseGpu { get; init; }

    /// <summary>GPU device ordinal when <see cref="UseGpu"/> is enabled. Defaults to 0.</summary>
    public int GpuDevice { get; init; }

    /// <summary>Optional native runtime search order. Defaults to CPU-first ([Cpu, CpuNoAvx]).</summary>
    public IReadOnlyList<RuntimeLibrary>? RuntimeLibraryOrder { get; init; }

    /// <summary>
    /// When <see langword="true"/>, the model is loaded on demand during the first transcription call
    /// instead of requiring an explicit <see cref="WhisperTranscriber.LoadAsync(CancellationToken)"/>.
    /// </summary>
    public bool LazyLoad { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/> and <see cref="SubFloat.Core.Transcription.TranscriptionOptions.AudioContextSize"/>
    /// is not set, scales <c>audio_ctx</c> to the input window length. Defaults to <see langword="true"/>.
    /// </summary>
    public bool AutoScaleAudioContext { get; init; } = true;

    /// <summary>Lower bound for scaled <c>audio_ctx</c> steps. Defaults to 256.</summary>
    public int MinAudioContextSize { get; init; } = 256;

    /// <summary>Padding steps added when <see cref="AutoScaleAudioContext"/> computes <c>audio_ctx</c>.</summary>
    public int AudioContextPaddingSteps { get; init; } = WhisperAudioContext.DefaultPaddingSteps;

    /// <summary>Decoding sampling temperature. Defaults to 0.0f for deterministic greedy decoding.</summary>
    public float Temperature { get; init; } = 0.0f;

    /// <summary>
    /// Temperature step for fallback retries on low-confidence audio.
    /// Defaults to 0.0f (single-pass decode) to keep CPU latency bounded and prevent multi-pass stalls on noise.
    /// </summary>
    public float TemperatureInc { get; init; } = 0.0f;

    /// <summary>
    /// Maximum decoded tokens per segment (0 disables the limit).
    /// Defaults to 192 to cap runaway hallucination loops on non-speech or tight audio contexts.
    /// </summary>
    public int MaxTokensPerSegment { get; init; } = 192;

    /// <summary>Probability threshold above which Whisper treats a segment as non-speech. Defaults to 0.6f.</summary>
    public float NoSpeechThreshold { get; init; } = 0.6f;

    /// <summary>
    /// When <see langword="true"/>, segments whose native <c>no_speech_prob</c> meets or exceeds
    /// <see cref="NoSpeechThreshold"/> are omitted from the transcription result.
    /// </summary>
    public bool FilterNoSpeechSegments { get; init; } = true;

    /// <summary>
    /// When <see langword="true"/>, drops standalone Whisper SDH non-speech sound-effect segments
    /// wrapped entirely in outer delimiters such as <c>[BLANK_AUDIO]</c>, <c>[Bell]</c>, <c>(water running)</c>, or <c>*sighs*</c>.
    /// Spoken segments containing inline parentheticals are preserved.
    /// </summary>
    public bool SuppressNonSpeechAnnotations { get; init; } = true;

    /// <summary>
    /// Decodes each window as one segment (whisper.cpp <c>single_segment</c>, as its streaming example does). Caption
    /// windows are at most 20 s, so splitting them into timed segments only adds decoder work. Defaults to <see langword="true"/>.
    /// </summary>
    public bool SingleSegment { get; init; } = true;

    /// <summary>Enables token-level timestamps in Whisper.net (disabled by default).</summary>
    public bool EnableTokenTimestamps { get; init; }

    public int ResolveEffectiveThreads()
        => Threads ?? Math.Clamp(Compute.CpuTopology.PhysicalCoreCount, 1, 4);

    public void Validate()
    {
        if (Threads is { } threads && threads < 1)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"Threads must be at least 1, got {threads}.");
        }

        if (GpuDevice < 0)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"GpuDevice must be non-negative, got {GpuDevice}.");
        }

        if (MinAudioContextSize < 1 || MinAudioContextSize > WhisperAudioContext.MaxSteps)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"MinAudioContextSize must be between 1 and {WhisperAudioContext.MaxSteps}, got {MinAudioContextSize}.");
        }

        if (AudioContextPaddingSteps < 0 || AudioContextPaddingSteps > WhisperAudioContext.MaxSteps)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"AudioContextPaddingSteps must be between 0 and {WhisperAudioContext.MaxSteps}, got {AudioContextPaddingSteps}.");
        }

        if (!float.IsFinite(Temperature) || Temperature < 0.0f)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"Temperature must be finite and non-negative, got {Temperature}.");
        }

        if (!float.IsFinite(TemperatureInc) || TemperatureInc < 0.0f)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"TemperatureInc must be finite and non-negative, got {TemperatureInc}.");
        }

        if (MaxTokensPerSegment < 0)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"MaxTokensPerSegment must be non-negative, got {MaxTokensPerSegment}.");
        }

        if (!float.IsFinite(NoSpeechThreshold) || NoSpeechThreshold < 0.0f || NoSpeechThreshold > 1.0f)
        {
            throw new WhisperTranscriptionException(
                WhisperTranscriptionErrorKind.InvalidConfiguration,
                $"NoSpeechThreshold must be between 0.0 and 1.0, got {NoSpeechThreshold}.");
        }
    }
}
