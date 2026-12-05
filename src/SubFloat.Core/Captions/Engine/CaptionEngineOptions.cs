using SubFloat.Core.Audio;

namespace SubFloat.Core.Captions.Engine;

/// <summary>Caption presentation and queue policy for a streaming engine.</summary>
public sealed record CaptionEngineOptions
{
    /// <summary>Width in display cells of each of the two visible lines. Defaults to 42.</summary>
    public int VisibleCellsPerLine { get; init; } = 42;

    /// <summary>Maximum queued finals, excluding the in-flight decode. Defaults to eight.</summary>
    public int MaxQueuedFinalSegments { get; init; } = 8;

    /// <summary>Maximum written samples across queued finals. Defaults to 60 seconds at 16 kHz.</summary>
    public int MaxQueuedFinalSamples { get; init; } = 60 * AudioFormat.CaptionSampleRate;

    /// <summary>Enables a window-scaled decoder context hint. Disabled by default pending adapter measurement.</summary>
    public bool UseAudioContextHint { get; init; }
}
