using SubFloat.Core.Metrics;
using Xunit;

namespace SubFloat.Core.Tests.Metrics;

public sealed class LatencyTrackerAllocationTests
{
    private const int WarmupSegments = 300;
    private const int MeasuredSegments = 10_000;
    private const int MeasuredSnapshots = 1_000;

    // A single immutable LatencySnapshot object is <= 512 bytes; no scratch arrays, LINQ, or boxing allocations.
    private const long SnapshotBudgetBytes = MeasuredSnapshots * 512L;

    [Fact]
    public void Recording_10k_segments_with_ring_wrap_and_eviction_allocates_zero_bytes()
    {
        var clock = new ManualMetricsTimeProvider();
        var tracker = new LatencyTracker(clock);

        // Warm up JIT and fill both the 256-sample ring buffers and 64-entry segment table past wrap-around.
        for (int i = 1; i <= WarmupSegments; i++)
        {
            TimeSpan onset = TimeSpan.FromSeconds(i);
            tracker.RecordOnset(i, onset);
            tracker.RecordFirstPartial(i, onset + TimeSpan.FromMilliseconds(300 + (i % 50)));
            tracker.RecordFinal(i, onset + TimeSpan.FromMilliseconds(900 + (i % 100)));
            tracker.RecordTranslation(i, onset + TimeSpan.FromMilliseconds(1200 + (i % 120)));
        }

        _ = tracker.GetSnapshot();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = WarmupSegments + 1; i <= WarmupSegments + MeasuredSegments; i++)
        {
            TimeSpan onset = TimeSpan.FromSeconds(i);
            tracker.RecordOnset(i, onset);
            tracker.RecordFirstPartial(i, onset + TimeSpan.FromMilliseconds(300 + (i % 50)));
            tracker.RecordFinal(i, onset + TimeSpan.FromMilliseconds(900 + (i % 100)));
            tracker.RecordTranslation(i, onset + TimeSpan.FromMilliseconds(1200 + (i % 120)));
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
        Assert.Equal(LatencyTracker.DefaultWindowSize, tracker.GetSnapshot().OnsetToFirstPartial.SampleCount);
    }

    [Fact]
    public void Snapshot_computation_reuses_scratch_buffer_and_stays_within_allocation_budget()
    {
        var clock = new ManualMetricsTimeProvider();
        var tracker = new LatencyTracker(clock);

        for (int i = 1; i <= WarmupSegments; i++)
        {
            TimeSpan onset = TimeSpan.FromSeconds(i);
            tracker.RecordOnset(i, onset);
            tracker.RecordFirstPartial(i, onset + TimeSpan.FromMilliseconds(200 + (i % 80)));
            tracker.RecordFinal(i, onset + TimeSpan.FromMilliseconds(700 + (i % 150)));
            tracker.RecordTranslation(i, onset + TimeSpan.FromMilliseconds(950 + (i % 180)));
            _ = tracker.GetSnapshot();
        }

        long totalSamples = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = WarmupSegments + 1; i <= WarmupSegments + MeasuredSnapshots; i++)
        {
            TimeSpan onset = TimeSpan.FromSeconds(i);
            tracker.RecordOnset(i, onset);
            tracker.RecordFirstPartial(i, onset + TimeSpan.FromMilliseconds(200 + (i % 80)));
            tracker.RecordFinal(i, onset + TimeSpan.FromMilliseconds(700 + (i % 150)));
            tracker.RecordTranslation(i, onset + TimeSpan.FromMilliseconds(950 + (i % 180)));
            LatencySnapshot snapshot = tracker.GetSnapshot();
            totalSamples += snapshot.OnsetToFirstPartial.SampleCount;
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal((long)MeasuredSnapshots * LatencyTracker.DefaultWindowSize, totalSamples);
        Assert.True(
            allocated <= SnapshotBudgetBytes,
            $"LatencyTracker allocated {allocated:N0} bytes over {MeasuredSnapshots:N0} snapshots (budget {SnapshotBudgetBytes:N0} bytes).");
    }

    [Fact]
    public void Repeated_GetSnapshot_when_unchanged_allocates_zero_bytes()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        tracker.RecordOnset(1, TimeSpan.Zero);
        tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(250));
        _ = tracker.GetSnapshot();

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            LatencySnapshot snap = tracker.GetSnapshot();
            if (snap.WindowSize == 0)
            {
                throw new InvalidOperationException("Unreachable.");
            }
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }
}
