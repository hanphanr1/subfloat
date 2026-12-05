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
    /// <summary>Optional audio context size in encoder steps, for decoders that support it.</summary>
    public int? AudioContextSize { get; init; }
}

/// <summary>Decoded text, detected language, and optional decoded audio duration.</summary>
public sealed record TranscriptionResult(string Text, string? Language = null, TimeSpan? Duration = null)
{
    /// <summary>
    /// Optional word ends in ascending text and audio order, valid against this result and its input snapshot.
    /// </summary>
    public IReadOnlyList<TranscriptionWordBoundary>? WordBoundaries { get; init; }
}

/// <summary>Exclusive UTF-16 offset in decoded text and exclusive sample offset within the input snapshot.</summary>
public readonly record struct TranscriptionWordBoundary(int TextEnd, int EndSample);
