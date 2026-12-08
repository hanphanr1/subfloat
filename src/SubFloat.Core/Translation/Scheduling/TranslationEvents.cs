namespace SubFloat.Core.Translation.Scheduling;

/// <summary>A translation for the corresponding live caption or final history entry.</summary>
public readonly record struct TranslationUpdatedEvent(int SegmentId, string Text, bool IsFinal, bool HistoryOnly = false,
    bool IsRefinement = false, int? RefinementStartSegmentId = null);

/// <summary>
/// A source-only outcome for either a live partial (<see cref="IsFinal"/> is <see langword="false"/>)
/// or a final history entry (<see cref="IsFinal"/> is <see langword="true"/>).
/// Reasons exclude provider exception messages and transcript text.
/// </summary>
public readonly record struct TranslationUnavailableEvent(int SegmentId, TranslationUnavailableReason Reason, bool IsFinal);

public enum TranslationUnavailableReason
{
    ProviderError,
    InvalidOutput,
    Timeout,

    /// <summary>
    /// Every provider slot is held by a timed-out call that has not returned, so no call was started.
    /// </summary>
    Stalled,
}


/// <summary>Cumulative scheduler outcome counts for one caption run.</summary>
public readonly record struct TranslationSchedulerMetrics(
    long DroppedStaleChunks, long MergedStaleChunks, long DroppedRefinements, long CompletedRefinements)
{
    public static TranslationSchedulerMetrics operator +(TranslationSchedulerMetrics first, TranslationSchedulerMetrics second) =>
        new(first.DroppedStaleChunks + second.DroppedStaleChunks, first.MergedStaleChunks + second.MergedStaleChunks,
            first.DroppedRefinements + second.DroppedRefinements, first.CompletedRefinements + second.CompletedRefinements);
}
