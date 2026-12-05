namespace SubFloat.Core.Metrics;

/// <summary>Rolling latency statistics for a single caption pipeline stage.</summary>
public readonly record struct LatencyStageSnapshot(
    int SampleCount,
    long TotalSampleCount,
    TimeSpan? P50,
    TimeSpan? P95,
    TimeSpan? Min,
    TimeSpan? Max,
    TimeSpan? Last)
{
    public static LatencyStageSnapshot Empty => new(0, 0, null, null, null, null, null);

    public bool HasSamples => SampleCount > 0;
}

/// <summary>Immutable snapshot of rolling latency metrics across caption pipeline stages.</summary>
public sealed record LatencySnapshot(
    int WindowSize,
    LatencyStageSnapshot OnsetToFirstPartial,
    LatencyStageSnapshot OnsetToFinal,
    LatencyStageSnapshot FinalToTranslation,
    LatencyStageSnapshot OnsetToTranslation,
    int TrackedSegmentCount,
    long EvictedSegmentCount,
    long IgnoredEventCount);
