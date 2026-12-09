using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Metrics;
using SubFloat.Core.Translation.Scheduling;

namespace SubFloat.Core.Pipeline;

/// <summary>Pipeline lifecycle and activity, mapped to the SPEC §5.3 states.</summary>
public enum CaptionPipelineStatus
{
    Stopped,
    Silence,
    Listening,
    Slow,
    Paused,

    /// <summary>A finite source (a file) delivered all of its audio; remaining captions still finish.</summary>
    SourceEnded,
    Error,
}

/// <summary>Stable error codes; the presenter pill carries the name as its reason code.</summary>
public enum CaptionPipelineError
{
    None,

    /// <summary>The source could not be opened or decoded (missing, denied or malformed file). Sticky until a new source.</summary>
    SourceUnreadable,

    /// <summary>The source failed while delivering audio (device removed, I/O error). Sticky until a new source.</summary>
    SourceFailed,

    /// <summary>A decode failed. Cleared by the next successful caption.</summary>
    TranscriptionFailed,

    /// <summary>A history write failed. Cleared by the next successful write.</summary>
    HistoryFailed,
}

/// <summary>
/// One value of the pipeline state stream. <see cref="TranslationIssue"/> is the "translation unavailable" badge:
/// set by a failed final translation, cleared by the next successful one, and independent of <see cref="Status"/>.
/// <see cref="DetectedLanguage"/> is the spoken language an auto-detect run identified from speech (once per run),
/// or <see langword="null"/> while it is still detecting or when the run has a fixed language.
/// </summary>
public sealed record CaptionPipelineState(
    CaptionPipelineStatus Status,
    CaptionPipelineError Error = CaptionPipelineError.None,
    TranslationUnavailableReason? TranslationIssue = null,
    string? DetectedLanguage = null);

/// <summary>
/// Point-in-time counters. Audio counts are 20 ms caption frames, cumulative for the pipeline's lifetime, as are
/// <see cref="Decodes"/> (completed speech decodes and their real-time factor) and <see cref="TranslationFailures"/>
/// (finals whose translation was unavailable).
/// </summary>
public sealed record CaptionPipelineMetrics(
    LatencySnapshot Latency,
    long ProcessedAudioFrames,
    long DroppedAudioFrames,
    long DroppedFinalSegments,
    long DroppedNotices,
    CaptionDecodeStats Decodes = default,
    long TranslationFailures = 0,
    long DroppedStaleChunks = 0,
    long MergedStaleChunks = 0,
    long DroppedRefinements = 0,
    long CompletedRefinements = 0,
    long CompletedPrefixes = 0,
    long CompletedFinals = 0,
    CaptionSessionSummary? SessionSummary = null)
{
    public long CompletedTranslations => CompletedPrefixes + CompletedFinals + CompletedRefinements;
}
