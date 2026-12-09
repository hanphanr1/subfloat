namespace SubFloat.Core.Captions.Engine;

/// <summary>A partial caption: stable words (<paramref name="Committed"/>) and the words that may still change.</summary>
/// <param name="CommittedPrefix">
/// Set when the engine commits a stable prefix of the utterance for translation (a word cadence, a pause or
/// punctuation): the text to translate now. Null on partials that only update the display.
/// </param>
/// <param name="TailAttached">
/// True when <paramref name="Tail"/> begins with a glued suffix continuing the last word of <paramref name="Committed"/>
/// without an intervening space (e.g. <c>"buzz"</c> + <c>"word"</c> -> <c>"buzzword"</c>).
/// </param>
public sealed record PartialUpdatedEvent(
    int SegmentId,
    string Committed,
    string Tail,
    string? Language,
    string? CommittedPrefix = null,
    bool TailAttached = false);

public sealed record FinalizedEvent(int SegmentId, string Text, TimeSpan Start, TimeSpan End, string? Language, bool EndsSentence = false, bool Forced = false);

public enum CaptionEngineState
{
    Stopped,
    Listening,
    Error,
    Slow,
}

public sealed record CaptionEngineStateChange(CaptionEngineState State, int? SegmentId = null, Exception? Error = null);

/// <summary>
/// Cumulative decode statistics: completed live-chunk decodes, their wall time and the audio they covered, plus the last
/// live chunk, separate flush totals, bounded rolling last-64 live chunk latency (<see cref="ChunkMsP95"/>,
/// <see cref="ChunkMsMax"/>) for periodic health logs, and whole-session fixed-histogram live chunk latency
/// (<see cref="SessionChunkMsP50"/>, <see cref="SessionChunkMsP95"/>, <see cref="SessionChunkMsMax"/>) and RTF
/// (<see cref="SessionRtfP50"/>, <see cref="SessionRtfP95"/>) for end-of-session summaries.
/// Real-time factor is decode time / audio duration (below 1 keeps up with live audio) and covers live chunks only.
/// <see cref="RecentRealTimeFactor"/> covers the last <c>RecentDecodes</c> live decodes of the newest run (0 until warmup completes).
/// </summary>
public readonly record struct CaptionDecodeStats(
    long Decodes,
    TimeSpan DecodeTime,
    TimeSpan Audio,
    TimeSpan LastDecodeTime,
    TimeSpan LastAudio,
    double RecentRealTimeFactor = 0,
    long Flushes = 0,
    TimeSpan FlushTime = default,
    double ChunkMsP95 = 0,
    double ChunkMsMax = 0,
    double SessionChunkMsP50 = 0,
    double SessionChunkMsP95 = 0,
    double SessionChunkMsMax = 0,
    double SessionRtfP50 = 0,
    double SessionRtfP95 = 0)
{
    public double AverageRealTimeFactor => Audio > TimeSpan.Zero ? DecodeTime / Audio : 0;

    public double LastRealTimeFactor => LastAudio > TimeSpan.Zero ? LastDecodeTime / LastAudio : 0;

    public static CaptionDecodeStats operator +(CaptionDecodeStats left, CaptionDecodeStats right) => new(
        left.Decodes + right.Decodes,
        left.DecodeTime + right.DecodeTime,
        left.Audio + right.Audio,
        right.Decodes > 0 ? right.LastDecodeTime : left.LastDecodeTime,
        right.Decodes > 0 ? right.LastAudio : left.LastAudio,
        right.Decodes > 0 ? right.RecentRealTimeFactor : left.RecentRealTimeFactor,
        left.Flushes + right.Flushes,
        left.FlushTime + right.FlushTime,
        right.Decodes > 0 ? right.ChunkMsP95 : left.ChunkMsP95,
        right.Decodes > 0 ? right.ChunkMsMax : left.ChunkMsMax,
        right.Decodes > 0 ? right.SessionChunkMsP50 : left.SessionChunkMsP50,
        right.Decodes > 0 ? right.SessionChunkMsP95 : left.SessionChunkMsP95,
        Math.Max(left.SessionChunkMsMax, right.SessionChunkMsMax),
        right.Decodes > 0 ? right.SessionRtfP50 : left.SessionRtfP50,
        right.Decodes > 0 ? right.SessionRtfP95 : left.SessionRtfP95);
}
