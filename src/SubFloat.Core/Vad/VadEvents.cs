namespace SubFloat.Core.Vad;

public readonly record struct SpeechStartedEvent(int SegmentId, long StartSample, TimeSpan StartTime);

public readonly record struct SpeechChunkEvent(
    int SegmentId,
    long StartSample,
    TimeSpan StartTime,
    ReadOnlyMemory<float> Samples);

public readonly record struct SpeechEndedEvent(
    int SegmentId,
    long StartSample,
    long EndSample,
    TimeSpan StartTime,
    TimeSpan EndTime,
    bool MaxLengthReached);

public readonly record struct MaxLengthReachedEvent(
    int SegmentId,
    long StartSample,
    long CurrentSample,
    TimeSpan StartTime,
    TimeSpan CurrentTime);
