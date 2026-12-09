using SubFloat.Core.Metrics;
using Xunit;

namespace SubFloat.Core.Tests.Metrics;

public sealed class LatencyTrackerCommitTests
{
    [Fact]
    public void Commit_to_translation_measures_from_the_oldest_unanswered_commit_of_the_segment()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 4);
        Assert.True(tracker.RecordCommit(1, Ms(0)));
        Assert.True(tracker.RecordCommitTranslation(1, Ms(200)));

        Assert.True(tracker.RecordCommit(2, Ms(1_000)));
        Assert.False(tracker.RecordCommit(2, Ms(1_100)));
        Assert.True(tracker.RecordCommitTranslation(2, Ms(1_400)));

        Assert.True(tracker.RecordCommit(3, Ms(2_000)));
        Assert.True(tracker.RecordCommitTranslation(3, Ms(2_600)));
        Assert.False(tracker.RecordCommitTranslation(3, Ms(2_700)));

        LatencySnapshot snapshot = tracker.GetSnapshot();
        Assert.Equal(TimeSpan.FromMilliseconds(400), snapshot.CommitToTranslation.P50);
        Assert.Equal(TimeSpan.FromMilliseconds(580), snapshot.CommitToTranslation.P95);
        Assert.Equal(TimeSpan.FromMilliseconds(200), snapshot.CommitToTranslation.Min);
        Assert.Equal(TimeSpan.FromMilliseconds(600), snapshot.CommitToTranslation.Max);
        Assert.Equal(TimeSpan.FromMilliseconds(600), snapshot.CommitToTranslation.Last);
        Assert.Equal(3, snapshot.CommitToTranslation.TotalSampleCount);
        Assert.False(snapshot.FinalToTranslation.HasSamples);
        Assert.Equal(0, snapshot.IgnoredEventCount);
    }

    [Fact]
    public void Sample_ring_wraps_and_keeps_only_the_newest_window()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider(), windowSize: 4);
        for (int i = 1; i <= 6; i++)
        {
            tracker.RecordCommit(i, Ms(i * 1_000));
            tracker.RecordCommitTranslation(i, Ms((i * 1_000) + (i * 100)));
        }

        LatencyStageSnapshot stage = tracker.GetSnapshot().CommitToTranslation;
        Assert.Equal(4, stage.SampleCount);
        Assert.Equal(6, stage.TotalSampleCount);
        Assert.Equal(TimeSpan.FromMilliseconds(300), stage.Min);
        Assert.Equal(TimeSpan.FromMilliseconds(600), stage.Max);
        Assert.Equal(TimeSpan.FromMilliseconds(600), stage.Last);
    }

    [Fact]
    public void A_newer_translation_closes_older_pending_commits()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        tracker.RecordCommit(1, Ms(0));
        tracker.RecordCommit(2, Ms(100));

        Assert.True(tracker.RecordCommitTranslation(2, Ms(300)));
        Assert.False(tracker.RecordCommitTranslation(1, Ms(400)));
        Assert.Equal(1, tracker.GetSnapshot().CommitToTranslation.TotalSampleCount);
    }

    [Fact]
    public void Pending_commits_stay_bounded_and_overwrite_the_oldest()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        for (int segment = 1; segment <= LatencyTracker.MaxPendingCommits + 1; segment++)
        {
            Assert.True(tracker.RecordCommit(segment, Ms(segment * 10)));
        }

        Assert.False(tracker.RecordCommitTranslation(1, Ms(1_000)));
        Assert.True(tracker.RecordCommitTranslation(LatencyTracker.MaxPendingCommits + 1, Ms(1_000)));
        Assert.False(tracker.RecordCommitTranslation(LatencyTracker.MaxPendingCommits, Ms(1_100)));
        Assert.Equal(TimeSpan.FromMilliseconds(1_000 - ((LatencyTracker.MaxPendingCommits + 1) * 10)),
            tracker.GetSnapshot().CommitToTranslation.Last);
    }

    [Fact]
    public void Reset_drops_pending_commits_and_samples()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        tracker.RecordCommit(1, Ms(0));
        tracker.RecordCommitTranslation(1, Ms(50));
        tracker.RecordCommit(2, Ms(100));

        tracker.Reset();

        Assert.False(tracker.RecordCommitTranslation(2, Ms(200)));
        Assert.Equal(LatencyStageSnapshot.Empty, tracker.GetSnapshot().CommitToTranslation);
    }

    [Fact]
    public void Recording_commits_and_translations_allocates_nothing()
    {
        var tracker = new LatencyTracker(new ManualMetricsTimeProvider());
        Record(0, 64);

        long before = GC.GetAllocatedBytesForCurrentThread();
        Record(64, 10_000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Record(int first, int count)
        {
            for (int segment = first; segment < first + count; segment++)
            {
                tracker.RecordCommit(segment, Ms(segment * 10));
                tracker.RecordCommitTranslation(segment, Ms((segment * 10) + 5));
            }
        }
    }

    private static TimeSpan Ms(double milliseconds) => TimeSpan.FromMilliseconds(milliseconds);
}
