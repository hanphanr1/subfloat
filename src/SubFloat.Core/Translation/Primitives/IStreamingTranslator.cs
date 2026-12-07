namespace SubFloat.Core.Translation.Primitives;

/// <summary>
/// Incremental visible text chunk delivered by an <see cref="IStreamingTranslator"/>.
/// <see cref="ToString"/> omits translated text so logs never leak spoken content.
/// </summary>
public readonly record struct TranslationStreamChunk(
    string Delta,
    string AccumulatedText,
    bool IsCompleted,
    bool IsRetraction = false)
{
    public override string ToString() =>
        $"TranslationStreamChunk(DeltaChars={Delta?.Length ?? 0}, AccumulatedChars={AccumulatedText?.Length ?? 0}, IsCompleted={IsCompleted}, IsRetraction={IsRetraction})";
}

/// <summary>
/// Additive streaming translation contract extending <see cref="ITranslator"/>.
/// Implementations emit visible (reasoning-stripped) deltas via <paramref name="onDelta"/> as tokens arrive
/// and return the final validated <see cref="TranslationResult"/>. Stale requests must cancel promptly via
/// <paramref name="cancellationToken"/>.
/// </summary>
public interface IStreamingTranslator : ITranslator
{
    /// <summary>
    /// True when this translator genuinely streams incremental deltas via <see cref="TranslateStreamingAsync"/>.
    /// Wrapper implementations (such as <see cref="FallbackTranslator"/> or pipeline gates) return
    /// <see langword="false"/> when wrapping a non-streaming translator so scheduling preserves non-streaming behaviour.
    /// </summary>
    bool SupportsStreaming => true;

    ValueTask<TranslationResult> TranslateStreamingAsync(
        TranslationRequest request,
        Action<TranslationStreamChunk>? onDelta,
        CancellationToken cancellationToken = default);
}
