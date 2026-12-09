using SubFloat.Core.Metrics;
using Xunit;

namespace SubFloat.Core.Tests.Metrics;

public sealed class LatencyTrackerAllocationTests
{
    private const int WarmupSegments = 1_000;
    private const int MeasuredSegments = 10_000;
    private const int MeasuredSnapshots = 1_000;
    private const int MeasurementRounds = 5;

    // A single immutable LatencySnapshot object (five 96-byte stage snapshots plus counters, ~520 bytes) is <= 640 bytes;
    // no scratch arrays, LINQ, or boxing allocations.
    private const long SnapshotBudgetBytes = MeasuredSnapshots * 640L;

    [Fact]
    public void Recording_10k_segments_with_ring_wrap_and_eviction_allocates_zero_bytes()
    {
        var clock = new ManualMetricsTimeProvider();
        var tracker = new LatencyTracker(clock);

        // Warm up well past tiered JIT promotion and fill both ring buffers and segment table past wrap-around.
        long nextId = 1;
        RecordBatch(tracker, ref nextId, WarmupSegments);
        _ = tracker.GetSnapshot();

        long minAllocated = long.MaxValue;
        for (int round = 0; round < MeasurementRounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            RecordBatch(tracker, ref nextId, MeasuredSegments);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated < minAllocated)
            {
                minAllocated = allocated;
            }
        }

        Assert.Equal(0, minAllocated);
        Assert.Equal(LatencyTracker.DefaultWindowSize, tracker.GetSnapshot().OnsetToFirstPartial.SampleCount);

        static void RecordBatch(LatencyTracker target, ref long segmentId, int count)
        {
            for (int i = 0; i < count; i++)
            {
                long id = segmentId++;
                TimeSpan onset = TimeSpan.FromSeconds(id);
                target.RecordOnset(id, onset);
                target.RecordFirstPartial(id, onset + TimeSpan.FromMilliseconds(300 + (id % 50)));
                target.RecordFinal(id, onset + TimeSpan.FromMilliseconds(900 + (id % 100)));
                target.RecordTranslation(id, onset + TimeSpan.FromMilliseconds(1200 + (id % 120)));
            }
        }
    }

    [Fact]
    public void Snapshot_computation_uses_pooled_buffers_and_stays_within_allocation_budget()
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

        // Warm up well past tiered JIT promotion before measuring.
        for (int i = 0; i < 1_000; i++)
        {
            _ = tracker.GetSnapshot();
        }

        long minAllocated = long.MaxValue;
        for (int round = 0; round < MeasurementRounds; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 2_000; i++)
            {
                LatencySnapshot snap = tracker.GetSnapshot();
                if (snap.WindowSize == 0)
                {
                    throw new InvalidOperationException("Unreachable.");
                }
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated < minAllocated)
            {
                minAllocated = allocated;
            }
        }

        Assert.Equal(0, minAllocated);
    }
}
