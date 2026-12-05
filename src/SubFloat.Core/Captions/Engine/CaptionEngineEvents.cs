namespace SubFloat.Core.Captions.Engine;

public sealed record PartialUpdatedEvent(int SegmentId, string Committed, string Tail, string? Language);

public sealed record FinalizedEvent(int SegmentId, string Text, TimeSpan Start, TimeSpan End, string? Language);

public enum CaptionEngineState
{
    Stopped,
    Listening,
    Error,
    Slow,
}

public sealed record CaptionEngineStateChange(CaptionEngineState State, int? SegmentId = null, Exception? Error = null);
