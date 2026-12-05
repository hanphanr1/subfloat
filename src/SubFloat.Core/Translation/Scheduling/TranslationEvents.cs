namespace SubFloat.Core.Translation.Scheduling;

/// <summary>A translation for the corresponding live caption or final history entry.</summary>
public readonly record struct TranslationUpdatedEvent(int SegmentId, string Text, bool IsFinal);

/// <summary>A source-only outcome. Reasons exclude provider exception messages and transcript text.</summary>
public readonly record struct TranslationUnavailableEvent(int SegmentId, TranslationUnavailableReason Reason);

public enum TranslationUnavailableReason
{
    ProviderError,
    InvalidOutput,
}
