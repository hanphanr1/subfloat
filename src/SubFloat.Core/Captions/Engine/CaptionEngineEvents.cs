namespace SubFloat.Core.Captions.Engine;

/// <summary>A partial caption: stable words (<paramref name="Committed"/>) and the words that may still change.</summary>
/// <param name="CommittedPrefix">
/// Set when the engine commits a stable prefix of the utterance for translation (a word cadence, a pause or
/// punctuation): the text to translate now. Null on partials that only update the display.
/// </param>
public sealed record PartialUpdatedEvent(int SegmentId, string Committed, string Tail, string? Language, string? CommittedPrefix = null);

public sealed record FinalizedEvent(int SegmentId, string Text, TimeSpan Start, TimeSpan End, string? Language);

public enum CaptionEngineState
{
    Stopped,
    Listening,
    Error,
    Slow,
}

public sealed record CaptionEngineStateChange(CaptionEngineState State, int? SegmentId = null, Exception? Error = null);

/// <summary>
/// Cumulative decode statistics: completed decodes, their wall time and the audio they covered, plus the last one.
/// Real-time factor is decode time / audio duration (below 1 keeps up with live audio).
/// <see cref="RecentRealTimeFactor"/> covers the last four decodes of the newest run (0 until they complete).
/// </summary>
public readonly record struct CaptionDecodeStats(
    long Decodes, TimeSpan DecodeTime, TimeSpan Audio, TimeSpan LastDecodeTime, TimeSpan LastAudio, double RecentRealTimeFactor = 0)
{
    public double AverageRealTimeFactor => Audio > TimeSpan.Zero ? DecodeTime / Audio : 0;

    public double LastRealTimeFactor => LastAudio > TimeSpan.Zero ? LastDecodeTime / LastAudio : 0;

    public static CaptionDecodeStats operator +(CaptionDecodeStats left, CaptionDecodeStats right) => new(
        left.Decodes + right.Decodes,
        left.DecodeTime + right.DecodeTime,
        left.Audio + right.Audio,
        right.Decodes > 0 ? right.LastDecodeTime : left.LastDecodeTime,
        right.Decodes > 0 ? right.LastAudio : left.LastAudio,
        right.Decodes > 0 ? right.RecentRealTimeFactor : left.RecentRealTimeFactor);
}
