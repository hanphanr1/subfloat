using SubFloat.Core.Audio;

namespace SubFloat.Core.Captions.Engine;

/// <summary>Caption presentation and queue policy for a streaming engine.</summary>
public sealed record CaptionEngineOptions
{
    /// <summary>Width in display cells of each of the two visible lines. Defaults to 42.</summary>
    public int VisibleCellsPerLine { get; init; } = 42;

    /// <summary>
    /// Maximum queued finals, excluding the in-flight decode. Defaults to one: a final that ends while the queue is full
    /// is merged into the newest queued one, so finals never drain as a burst.
    /// </summary>
    public int MaxQueuedFinalSegments { get; init; } = 1;

    /// <summary>
    /// Maximum written samples across queued finals (1 MiB at the default). Defaults to 16 seconds at 16 kHz (two full
    /// windows), which also bounds how far finals can lag behind live audio.
    /// </summary>
    public int MaxQueuedFinalSamples { get; init; } = 16 * AudioFormat.CaptionSampleRate;

    /// <summary>Enables a window-scaled decoder context hint. Disabled by default pending adapter measurement.</summary>
    public bool UseAudioContextHint { get; init; }
}
