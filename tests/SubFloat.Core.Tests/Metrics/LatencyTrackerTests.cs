using SubFloat.Core.Metrics;
using Xunit;

namespace SubFloat.Core.Tests.Metrics;

public sealed class LatencyTrackerTests
{
    [Fact]
    public void Empty_tracker_returns_empty_snapshot()
    {
        var clock = new ManualMetricsTimeProvider();
        var tracker = new LatencyTracker(clock);

        LatencySnapshot snapshot = tracker.GetSnapshot();

        Assert.Equal(LatencyTracker.DefaultWindowSize, snapshot.WindowSize);
        Assert.Equal(LatencyStageSnapshot.Empty, snapshot.OnsetToFirstPartial);
        Assert.Equal(LatencyStageSnapshot.Empty, snapshot.OnsetToFinal);
        Assert.Equal(LatencyStageSnapshot.Empty, snapshot.FinalToTranslation);
        Assert.Equal(LatencyStageSnapshot.Empty, snapshot.OnsetToTranslation);
        Assert.Equal(0, snapshot.TrackedSegmentCount);
        Assert.Equal(0, snapshot.EvictedSegmentCount);
        Assert.Equal(0, snapshot.IgnoredEventCount);
    }

    [Fact]
    public void Constructor_validates_window_size_and_tracked_segment_bounds()
    {
        var clock = new ManualMetricsTimeProvider();

        Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyTracker(clock, windowSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyTracker(clock, windowSize: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyTracker(clock, windowSize: LatencyTracker.MaxWindowSize + 1));

        Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyTracker(clock, maxTrackedSegments: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyTracker(clock, maxTrackedSegments: -5));
        Assert.Throws<ArgumentOutOfRangeException>(() => new LatencyTracker(clock, maxTrackedSegments: LatencyTracker.MaxTrackedSegmentsLimit + 1));
    }

    [Fact]
    public void Single_sample_yields_exact_p50_and_p95()
    {
        var clock = new ManualMetricsTimeProvider();
        var tracker = new LatencyTracker(clock);

        Assert.True(tracker.RecordOnset(1));
        clock.AdvanceMilliseconds(650);
        Assert.True(tracker.RecordFirstPartial(1));
        clock.AdvanceMilliseconds(750);
        Assert.True(tracker.RecordFinal(1));
        clock.AdvanceMilliseconds(300);
        Assert.True(tracker.RecordTranslation(1));

        LatencySnapshot snapshot = tracker.GetSnapshot();

        AssertStage(snapshot.OnsetToFirstPartial, 1, 1, 650, 650, 650, 650, 650);
        AssertStage(snapshot.OnsetToFinal, 1, 1, 1400, 1400, 1400, 1400, 1400);
        AssertStage(snapshot.FinalToTranslation, 1, 1, 300, 300, 300, 300, 300);
        AssertStage(snapshot.OnsetToTranslation, 1, 1, 1700, 1700, 1700, 1700, 1700);
        Assert.Equal(1, snapshot.TrackedSegmentCount);
        Assert.Equal(0, snapshot.EvictedSegmentCount);
        Assert.Equal(0, snapshot.IgnoredEventCount);
    }

    [Fact]
    public void Percentile_maths_matches_linear_interpolation_on_known_samples()
    {
        // Known unsorted 5-sample set: [500, 100, 400, 200, 300] ms
        // Sorted: [100, 200, 300, 400, 500]
        // p50: pos = 0.50 * 4 = 2.0 -> 300 ms
        // p95: pos = 0.95 * 4 = 3.8 -> 400 + 0.8 * 100 = 480 ms
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        int[] durationsMs = [500, 100, 400, 200, 300];

        for (int i = 0; i < durationsMs.Length; i++)
        {
            long id = i + 1;
            TimeSpan onset = TimeSpan.FromSeconds(i * 10);
            Assert.True(tracker.RecordOnset(id, onset));
            Assert.True(tracker.RecordFirstPartial(id, onset + TimeSpan.FromMilliseconds(durationsMs[i])));
        }

        LatencyStageSnapshot firstPartial = tracker.GetSnapshot().OnsetToFirstPartial;
        AssertStage(firstPartial, 5, 5, p50Ms: 300, p95Ms: 480, minMs: 100, maxMs: 500, lastMs: 300);
    }

    [Fact]
    public void Percentile_maths_on_101_samples_is_exact()
    {
        // Sorted: 0, 1, 2, ..., 100 ms (101 samples)
        // p50: pos = 0.50 * 100 = 50 -> 50 ms
        // p95: pos = 0.95 * 100 = 95 -> 95 ms
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 256);

        for (int i = 0; i <= 100; i++)
        {
            long id = i + 1;
            // Insert in reverse order to verify sorting does not depend on insertion order.
            int latencyMs = 100 - i;
            TimeSpan onset = TimeSpan.FromSeconds(i);
            Assert.True(tracker.RecordOnset(id, onset));
            Assert.True(tracker.RecordFinal(id, onset + TimeSpan.FromMilliseconds(latencyMs)));
        }

        LatencyStageSnapshot finalStage = tracker.GetSnapshot().OnsetToFinal;
        AssertStage(finalStage, 101, 101, p50Ms: 50, p95Ms: 95, minMs: 0, maxMs: 100, lastMs: 0);
    }

    [Fact]
    public void Percentile_maths_on_two_samples_interpolates_midpoint_and_p95()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());

        Assert.True(tracker.RecordOnset(1, TimeSpan.Zero));
        Assert.True(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(100)));
        Assert.True(tracker.RecordOnset(2, TimeSpan.FromSeconds(1)));
        Assert.True(tracker.RecordFirstPartial(2, TimeSpan.FromMilliseconds(1300)));

        // Sorted: [100, 300] -> p50 = 200 ms, p95 = 100 + 0.95 * 200 = 290 ms.
        AssertStage(tracker.GetSnapshot().OnsetToFirstPartial, 2, 2, p50Ms: 200, p95Ms: 290, minMs: 100, maxMs: 300, lastMs: 300);
    }

    [Fact]
    public void Ring_buffer_wrap_around_evicts_oldest_samples_from_rolling_percentiles()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 4);

        int[] initial = [1000, 2000, 3000, 4000];
        for (int i = 0; i < initial.Length; i++)
        {
            Assert.True(tracker.RecordOnset(i + 1, TimeSpan.Zero));
            Assert.True(tracker.RecordFirstPartial(i + 1, TimeSpan.FromMilliseconds(initial[i])));
        }

        // Sorted [1000, 2000, 3000, 4000]: p50 = 2500, p95 = 3850.
        AssertStage(tracker.GetSnapshot().OnsetToFirstPartial, 4, 4, p50Ms: 2500, p95Ms: 3850, minMs: 1000, maxMs: 4000, lastMs: 4000);

        // Overwrite all 4 slots with [10, 20, 30, 40].
        int[] replacement = [10, 20, 30, 40];
        for (int i = 0; i < replacement.Length; i++)
        {
            long id = 100 + i;
            Assert.True(tracker.RecordOnset(id, TimeSpan.Zero));
            Assert.True(tracker.RecordFirstPartial(id, TimeSpan.FromMilliseconds(replacement[i])));
        }

        // Sorted [10, 20, 30, 40]: p50 = 25 ms, p95 = 38.5 ms.
        AssertStage(tracker.GetSnapshot().OnsetToFirstPartial, 4, 8, p50Ms: 25, p95Ms: 38.5, minMs: 10, maxMs: 40, lastMs: 40);
    }

    [Fact]
    public void Window_size_one_keeps_only_the_latest_sample()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 1);

        Assert.True(tracker.RecordOnset(1, TimeSpan.Zero));
        Assert.True(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(500)));
        Assert.True(tracker.RecordOnset(2, TimeSpan.Zero));
        Assert.True(tracker.RecordFirstPartial(2, TimeSpan.FromMilliseconds(120)));

        AssertStage(tracker.GetSnapshot().OnsetToFirstPartial, 1, 2, p50Ms: 120, p95Ms: 120, minMs: 120, maxMs: 120, lastMs: 120);
    }

    [Fact]
    public void Out_of_order_duplicate_and_late_events_are_ignored()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());

        // Unknown segment events are ignored.
        Assert.False(tracker.RecordFirstPartial(99, TimeSpan.FromMilliseconds(100)));
        Assert.False(tracker.RecordFinal(99, TimeSpan.FromMilliseconds(200)));
        Assert.False(tracker.RecordTranslation(99, TimeSpan.FromMilliseconds(300)));

        // Onset at 1000 ms.
        Assert.True(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(1000)));

        // Earlier or equal duplicate onset is ignored (does not reset onset timestamp);
        // a strictly later onset before any partial is treated as a reused ID after an abandoned onset.
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(950)));
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(1000)));

        // Partial earlier than onset is ignored.
        Assert.False(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(900)));

        // Translation before final is ignored.
        Assert.False(tracker.RecordTranslation(1, TimeSpan.FromMilliseconds(1200)));

        // Valid first partial at 1400 ms (400 ms latency).
        Assert.True(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(1400)));

        // Repeated onset at or before the latest recorded timestamp (first partial at 1400 ms) is ignored.
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(1200)));
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(1400)));

        // Duplicate partial is ignored.
        Assert.False(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(1600)));

        // Final earlier than first partial is ignored.
        Assert.False(tracker.RecordFinal(1, TimeSpan.FromMilliseconds(1300)));

        // Valid final at 1800 ms (800 ms latency from onset).
        Assert.True(tracker.RecordFinal(1, TimeSpan.FromMilliseconds(1800)));

        // Repeated onset at or before the latest recorded timestamp (final at 1800 ms) is ignored.
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(1500)));
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(1800)));

        // Duplicate final is ignored.
        Assert.False(tracker.RecordFinal(1, TimeSpan.FromMilliseconds(1900)));

        // Translation earlier than final is ignored.
        Assert.False(tracker.RecordTranslation(1, TimeSpan.FromMilliseconds(1750)));

        // Valid translation at 2100 ms (300 ms from final, 1100 ms from onset).
        Assert.True(tracker.RecordTranslation(1, TimeSpan.FromMilliseconds(2100)));

        // Repeated onset at or before the latest recorded timestamp (translation at 2100 ms) is ignored.
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(2100)));

        // Duplicate translation is ignored.
        Assert.False(tracker.RecordTranslation(1, TimeSpan.FromMilliseconds(2300)));

        // Short segment: onset -> final without partial, then late partial after final is ignored.
        Assert.True(tracker.RecordOnset(2, TimeSpan.FromMilliseconds(3000)));
        Assert.True(tracker.RecordFinal(2, TimeSpan.FromMilliseconds(3350)));
        Assert.False(tracker.RecordFirstPartial(2, TimeSpan.FromMilliseconds(3400)));

        LatencySnapshot snapshot = tracker.GetSnapshot();
        AssertStage(snapshot.OnsetToFirstPartial, 1, 1, 400, 400, 400, 400, 400);
        AssertStage(snapshot.OnsetToFinal, 2, 2, 575, 777.5, 350, 800, 350);
        AssertStage(snapshot.FinalToTranslation, 1, 1, 300, 300, 300, 300, 300);
        AssertStage(snapshot.OnsetToTranslation, 1, 1, 1100, 1100, 1100, 1100, 1100);
        Assert.Equal(18, snapshot.IgnoredEventCount);
    }

    [Fact]
    public void Reused_segment_onset_strictly_after_latest_timestamp_replaces_entry_and_exact_duplicate_is_ignored()
    {
        var clock = new ManualMetricsTimeProvider();
        var tracker = new LatencyTracker(clock);

        // Abandoned segment 1 at 0 s (no partial/final), then SpeechSegmenter.Reset() reuses ID 1 at 600 s.
        Assert.True(tracker.RecordOnset(1));
        clock.Advance(TimeSpan.FromSeconds(600));
        Assert.True(tracker.RecordOnset(1));
        clock.AdvanceMilliseconds(500);
        Assert.True(tracker.RecordFirstPartial(1));

        LatencySnapshot afterReuse = tracker.GetSnapshot();
        AssertStage(afterReuse.OnsetToFirstPartial, 1, 1, 500, 500, 500, 500, 500);
        Assert.Equal(1, afterReuse.TrackedSegmentCount);
        Assert.Equal(0, afterReuse.EvictedSegmentCount);
        Assert.Equal(0, afterReuse.IgnoredEventCount);

        // Exact-timestamp duplicate onset is ignored rather than replacing the entry.
        Assert.True(tracker.RecordOnset(2));
        Assert.False(tracker.RecordOnset(2));
        clock.AdvanceMilliseconds(250);
        Assert.True(tracker.RecordFinal(2));
        Assert.Equal(TimeSpan.FromMilliseconds(250), tracker.GetSnapshot().OnsetToFinal.Last);

        // Reusing segment 1 strictly after its prior first partial replaces the entry with a fresh segment.
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True(tracker.RecordOnset(1));
        clock.AdvanceMilliseconds(400);
        Assert.True(tracker.RecordFirstPartial(1));
        clock.AdvanceMilliseconds(600);
        Assert.True(tracker.RecordFinal(1));

        LatencySnapshot afterSecondReuse = tracker.GetSnapshot();
        Assert.Equal(TimeSpan.FromMilliseconds(400), afterSecondReuse.OnsetToFirstPartial.Last);
        Assert.Equal(TimeSpan.FromMilliseconds(1000), afterSecondReuse.OnsetToFinal.Last);

        // Earlier onset and onset at exact same timestamp as latest recorded stage (final) are ignored.
        Assert.True(tracker.RecordOnset(3, TimeSpan.FromSeconds(10)));
        Assert.False(tracker.RecordOnset(3, TimeSpan.FromSeconds(9)));
        Assert.False(tracker.RecordOnset(1));

        // Completing segment 1 with translation, then reusing ID 1 strictly after translation replaces it.
        clock.AdvanceMilliseconds(200);
        Assert.True(tracker.RecordTranslation(1));
        Assert.False(tracker.RecordOnset(1));
        clock.AdvanceMilliseconds(1);
        Assert.True(tracker.RecordOnset(1));
        clock.AdvanceMilliseconds(150);
        Assert.True(tracker.RecordFinal(1));
        Assert.Equal(TimeSpan.FromMilliseconds(150), tracker.GetSnapshot().OnsetToFinal.Last);
        Assert.Equal(4, tracker.GetSnapshot().IgnoredEventCount);
    }

    [Fact]
    public void Reused_segment_id_after_untranslated_final_replaces_entry_without_stale_latency()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());

        // Segment 1 records onset, first partial, and final, but translation is skipped/failed.
        Assert.True(tracker.RecordOnset(1, TimeSpan.Zero));
        Assert.True(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(300)));
        Assert.True(tracker.RecordFinal(1, TimeSpan.FromMilliseconds(900)));

        // After a segmenter reset 10 minutes later, ID 1 arrives again with all four stages.
        Assert.True(tracker.RecordOnset(1, TimeSpan.FromSeconds(600)));
        Assert.True(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(600_400)));
        Assert.True(tracker.RecordFinal(1, TimeSpan.FromMilliseconds(601_000)));
        Assert.True(tracker.RecordTranslation(1, TimeSpan.FromMilliseconds(601_300)));

        LatencySnapshot snapshot = tracker.GetSnapshot();
        AssertStage(snapshot.OnsetToFirstPartial, 2, 2, p50Ms: 350, p95Ms: 395, minMs: 300, maxMs: 400, lastMs: 400);
        AssertStage(snapshot.OnsetToFinal, 2, 2, p50Ms: 950, p95Ms: 995, minMs: 900, maxMs: 1000, lastMs: 1000);
        AssertStage(snapshot.FinalToTranslation, 1, 1, p50Ms: 300, p95Ms: 300, minMs: 300, maxMs: 300, lastMs: 300);
        AssertStage(snapshot.OnsetToTranslation, 1, 1, p50Ms: 1300, p95Ms: 1300, minMs: 1300, maxMs: 1300, lastMs: 1300);
        Assert.Equal(1, snapshot.TrackedSegmentCount);
        Assert.Equal(0, snapshot.EvictedSegmentCount);
        Assert.Equal(0, snapshot.IgnoredEventCount);
    }

    [Fact]
    public void Reused_64_complete_segment_ids_after_reset_are_all_accepted_and_update_p50()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 64, maxTrackedSegments: 64);

        for (int i = 1; i <= 64; i++)
        {
            TimeSpan onset = TimeSpan.FromSeconds(i * 10);
            Assert.True(tracker.RecordOnset(i, onset));
            Assert.True(tracker.RecordFirstPartial(i, onset + TimeSpan.FromMilliseconds(300)));
            Assert.True(tracker.RecordFinal(i, onset + TimeSpan.FromMilliseconds(900)));
            Assert.True(tracker.RecordTranslation(i, onset + TimeSpan.FromMilliseconds(1200)));
        }

        Assert.Equal(TimeSpan.FromMilliseconds(300), tracker.GetSnapshot().OnsetToFirstPartial.P50);

        // Segmenter resets and restarts IDs 1..64 at strictly later timestamps with 2 s first-partial latency.
        int acceptedAfterReset = 0;
        for (int i = 1; i <= 64; i++)
        {
            TimeSpan onset = TimeSpan.FromSeconds(1_000 + (i * 10));
            if (tracker.RecordOnset(i, onset))
            {
                acceptedAfterReset++;
            }

            if (tracker.RecordFirstPartial(i, onset + TimeSpan.FromMilliseconds(2000)))
            {
                acceptedAfterReset++;
            }

            if (tracker.RecordFinal(i, onset + TimeSpan.FromMilliseconds(3000)))
            {
                acceptedAfterReset++;
            }

            if (tracker.RecordTranslation(i, onset + TimeSpan.FromMilliseconds(3500)))
            {
                acceptedAfterReset++;
            }
        }

        Assert.Equal(256, acceptedAfterReset);

        LatencySnapshot snapshot = tracker.GetSnapshot();
        AssertStage(snapshot.OnsetToFirstPartial, 64, 128, p50Ms: 2000, p95Ms: 2000, minMs: 2000, maxMs: 2000, lastMs: 2000);
        AssertStage(snapshot.OnsetToFinal, 64, 128, p50Ms: 3000, p95Ms: 3000, minMs: 3000, maxMs: 3000, lastMs: 3000);
        AssertStage(snapshot.FinalToTranslation, 64, 128, p50Ms: 500, p95Ms: 500, minMs: 500, maxMs: 500, lastMs: 500);
        AssertStage(snapshot.OnsetToTranslation, 64, 128, p50Ms: 3500, p95Ms: 3500, minMs: 3500, maxMs: 3500, lastMs: 3500);
        Assert.Equal(64, snapshot.TrackedSegmentCount);
        Assert.Equal(0, snapshot.EvictedSegmentCount);
        Assert.Equal(0, snapshot.IgnoredEventCount);
    }

    [Fact]
    public void Repeated_onset_mid_segment_is_ignored_without_double_counting_partial_or_understating_final()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());

        // Mid-segment repeated onset at the first-partial timestamp must not reset the segment.
        Assert.True(tracker.RecordOnset(1, TimeSpan.Zero));
        Assert.True(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(300)));
        Assert.False(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(300)));
        Assert.False(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(600)));
        Assert.True(tracker.RecordFinal(1, TimeSpan.FromMilliseconds(1000)));

        LatencySnapshot afterFirst = tracker.GetSnapshot();
        AssertStage(afterFirst.OnsetToFirstPartial, 1, 1, p50Ms: 300, p95Ms: 300, minMs: 300, maxMs: 300, lastMs: 300);
        AssertStage(afterFirst.OnsetToFinal, 1, 1, p50Ms: 1000, p95Ms: 1000, minMs: 1000, maxMs: 1000, lastMs: 1000);
        Assert.Equal(2, afterFirst.IgnoredEventCount);

        // Repeated onset at 1500 ms made after a partial at 1600 ms is ignored (does not shift onset from 1000 ms).
        Assert.True(tracker.RecordOnset(2, TimeSpan.FromMilliseconds(1000)));
        Assert.True(tracker.RecordFirstPartial(2, TimeSpan.FromMilliseconds(1600)));
        Assert.False(tracker.RecordOnset(2, TimeSpan.FromMilliseconds(1500)));
        Assert.True(tracker.RecordFinal(2, TimeSpan.FromMilliseconds(2000)));

        LatencySnapshot afterSecond = tracker.GetSnapshot();
        AssertStage(afterSecond.OnsetToFirstPartial, 2, 2, p50Ms: 450, p95Ms: 585, minMs: 300, maxMs: 600, lastMs: 600);
        AssertStage(afterSecond.OnsetToFinal, 2, 2, p50Ms: 1000, p95Ms: 1000, minMs: 1000, maxMs: 1000, lastMs: 1000);
        Assert.Equal(3, afterSecond.IgnoredEventCount);
    }

    [Fact]
    public void Negative_continuation_segment_ids_and_zero_duration_events_are_supported()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        long continuationId = int.MinValue;

        Assert.True(tracker.RecordOnset(continuationId, TimeSpan.FromMilliseconds(500)));
        Assert.True(tracker.RecordFirstPartial(continuationId, TimeSpan.FromMilliseconds(500)));
        Assert.True(tracker.RecordFinal(continuationId, TimeSpan.FromMilliseconds(500)));
        Assert.True(tracker.RecordTranslation(continuationId, TimeSpan.FromMilliseconds(500)));

        Assert.True(tracker.RecordOnset(0, TimeSpan.FromMilliseconds(100)));
        Assert.True(tracker.RecordFinal(0, TimeSpan.FromMilliseconds(250)));

        LatencySnapshot snapshot = tracker.GetSnapshot();
        AssertStage(snapshot.OnsetToFirstPartial, 1, 1, 0, 0, 0, 0, 0);
        AssertStage(snapshot.OnsetToFinal, 2, 2, 75, 142.5, 0, 150, 150);
        AssertStage(snapshot.FinalToTranslation, 1, 1, 0, 0, 0, 0, 0);
        AssertStage(snapshot.OnsetToTranslation, 1, 1, 0, 0, 0, 0, 0);
    }

    [Fact]
    public void Extreme_overflowing_timestamp_delta_is_ignored_without_throwing()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());

        Assert.True(tracker.RecordOnset(1, TimeSpan.MinValue));
        Assert.False(tracker.RecordFirstPartial(1, TimeSpan.MaxValue));
        Assert.Equal(0, tracker.GetSnapshot().OnsetToFirstPartial.SampleCount);
        Assert.Equal(1, tracker.GetSnapshot().IgnoredEventCount);
    }

    [Fact]
    public void Bounded_segment_table_evicts_oldest_segment_when_full()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 16, maxTrackedSegments: 3);

        Assert.True(tracker.RecordOnset(1, TimeSpan.FromMilliseconds(0)));
        Assert.True(tracker.RecordOnset(2, TimeSpan.FromMilliseconds(10)));
        Assert.True(tracker.RecordOnset(3, TimeSpan.FromMilliseconds(20)));
        Assert.Equal(3, tracker.GetSnapshot().TrackedSegmentCount);
        Assert.Equal(0, tracker.GetSnapshot().EvictedSegmentCount);

        // 4th segment evicts segment 1 (the oldest).
        Assert.True(tracker.RecordOnset(4, TimeSpan.FromMilliseconds(30)));
        Assert.Equal(3, tracker.GetSnapshot().TrackedSegmentCount);
        Assert.Equal(1, tracker.GetSnapshot().EvictedSegmentCount);

        // Segment 1 is gone -> ignored.
        Assert.False(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(100)));

        // Segments 2, 3, 4 are still tracked.
        Assert.True(tracker.RecordFirstPartial(2, TimeSpan.FromMilliseconds(110)));
        Assert.True(tracker.RecordFirstPartial(3, TimeSpan.FromMilliseconds(220)));
        Assert.True(tracker.RecordFirstPartial(4, TimeSpan.FromMilliseconds(330)));

        AssertStage(tracker.GetSnapshot().OnsetToFirstPartial, 3, 3, p50Ms: 200, p95Ms: 290, minMs: 100, maxMs: 300, lastMs: 300);
    }

    [Fact]
    public void Backwards_clock_jump_from_time_provider_is_ignored_cleanly()
    {
        var clock = new ManualMetricsTimeProvider();
        var tracker = new LatencyTracker(clock);

        clock.AdvanceMilliseconds(500);
        Assert.True(tracker.RecordOnset(1));

        // Simulate a non-monotonic clock regression.
        clock.AdvanceMilliseconds(-100);
        Assert.False(tracker.RecordFirstPartial(1));

        // Recover once clock moves forward past onset.
        clock.AdvanceMilliseconds(350);
        Assert.True(tracker.RecordFirstPartial(1));

        AssertStage(tracker.GetSnapshot().OnsetToFirstPartial, 1, 1, 250, 250, 250, 250, 250);
        Assert.Equal(1, tracker.GetSnapshot().IgnoredEventCount);
    }

    [Fact]
    public void Snapshot_is_immutable_and_cached_when_unchanged_and_Reset_clears_state()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        Assert.True(tracker.RecordOnset(1, TimeSpan.Zero));
        Assert.True(tracker.RecordFirstPartial(1, TimeSpan.FromMilliseconds(400)));

        LatencySnapshot before = tracker.GetSnapshot();
        LatencySnapshot cached = tracker.GetSnapshot();
        Assert.Same(before, cached);

        Assert.True(tracker.RecordOnset(2, TimeSpan.FromSeconds(1)));
        Assert.True(tracker.RecordFirstPartial(2, TimeSpan.FromMilliseconds(1800)));

        LatencySnapshot after = tracker.GetSnapshot();
        Assert.NotSame(before, after);
        Assert.Equal(1, before.OnsetToFirstPartial.SampleCount);
        Assert.Equal(2, after.OnsetToFirstPartial.SampleCount);

        tracker.Reset();
        LatencySnapshot reset = tracker.GetSnapshot();
        Assert.Equal(LatencyStageSnapshot.Empty, reset.OnsetToFirstPartial);
        Assert.Equal(0, reset.TrackedSegmentCount);
        Assert.Equal(0, reset.EvictedSegmentCount);
        Assert.Equal(0, reset.IgnoredEventCount);
    }

    [Fact]
    public async Task Concurrent_recording_and_snapshot_reads_remain_consistent()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 64, maxTrackedSegments: 32);
        const int workers = 4;
        const int segmentsPerWorker = 500;

        Task[] tasks = new Task[workers + 1];
        for (int w = 0; w < workers; w++)
        {
            int workerId = w;
            tasks[w] = Task.Run(() =>
            {
                for (int i = 0; i < segmentsPerWorker; i++)
                {
                    long segmentId = (workerId * 100_000L) + i + 1;
                    TimeSpan t0 = TimeSpan.FromMilliseconds(i * 10);
                    tracker.RecordOnset(segmentId, t0);
                    tracker.RecordFirstPartial(segmentId, t0 + TimeSpan.FromMilliseconds(100));
                    tracker.RecordFinal(segmentId, t0 + TimeSpan.FromMilliseconds(250));
                    tracker.RecordTranslation(segmentId, t0 + TimeSpan.FromMilliseconds(350));
                }
            }, TestContext.Current.CancellationToken);
        }

        tasks[workers] = Task.Run(() =>
        {
            for (int i = 0; i < 500; i++)
            {
                LatencySnapshot snap = tracker.GetSnapshot();
                Assert.InRange(snap.TrackedSegmentCount, 0, tracker.MaxTrackedSegments);
                Assert.InRange(snap.OnsetToFirstPartial.SampleCount, 0, tracker.WindowSize);
            }
        }, TestContext.Current.CancellationToken);

        await Task.WhenAll(tasks);

        LatencySnapshot finalSnapshot = tracker.GetSnapshot();
        Assert.InRange(finalSnapshot.TrackedSegmentCount, 0, tracker.MaxTrackedSegments);
        Assert.Equal(64, finalSnapshot.OnsetToFirstPartial.SampleCount);
        Assert.Equal(TimeSpan.FromMilliseconds(100), finalSnapshot.OnsetToFirstPartial.P50);
        Assert.Equal(TimeSpan.FromMilliseconds(100), finalSnapshot.OnsetToFirstPartial.P95);
    }

    private static void AssertStage(
        LatencyStageSnapshot stage,
        int expectedSampleCount,
        long expectedTotalCount,
        double p50Ms,
        double p95Ms,
        double minMs,
        double maxMs,
        double lastMs)
    {
        Assert.True(stage.HasSamples);
        Assert.Equal(expectedSampleCount, stage.SampleCount);
        Assert.Equal(expectedTotalCount, stage.TotalSampleCount);
        Assert.Equal(TimeSpan.FromMilliseconds(p50Ms), stage.P50);
        Assert.Equal(TimeSpan.FromMilliseconds(p95Ms), stage.P95);
        Assert.Equal(TimeSpan.FromMilliseconds(minMs), stage.Min);
        Assert.Equal(TimeSpan.FromMilliseconds(maxMs), stage.Max);
        Assert.Equal(TimeSpan.FromMilliseconds(lastMs), stage.Last);
    }
}
