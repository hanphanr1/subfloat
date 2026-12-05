namespace SubFloat.Core.Transcription;

/// <summary>Decodes a mono float32 snapshot sampled at 16 kHz.</summary>
public interface ITranscriber
{
    /// <summary>Reads the snapshot until the returned task completes.</summary>
    Task<TranscriptionResult> TranscribeAsync(
        ReadOnlyMemory<float> samples,
        TranscriptionOptions options,
        CancellationToken cancellationToken);
}

/// <summary>A null language lets the decoder detect it. A prompt is optional decoder input.</summary>
public sealed record TranscriptionOptions(string? Language = null, string? Prompt = null)
{
    /// <summary>Maximum queued caption finals, excluding the in-flight decode. Defaults to eight.</summary>
    public int MaxQueuedFinalSegments { get; init; } = 8;

    /// <summary>Maximum written samples across queued caption finals. Defaults to 960,000 (60 seconds at 16 kHz).</summary>
    public int MaxQueuedFinalSamples { get; init; } = 60 * 16_000;
}

/// <summary>Decoded text, detected language, and optional decoded audio duration.</summary>
public sealed record TranscriptionResult(string Text, string? Language = null, TimeSpan? Duration = null);
