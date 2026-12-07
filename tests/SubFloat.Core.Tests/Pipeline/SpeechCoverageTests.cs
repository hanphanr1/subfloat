using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class SpeechCoverageTests
{
    private static readonly TimeSpan NoTolerance = TimeSpan.Zero;

    [Fact]
    public void Full_coverage_is_one_and_has_no_gap()
    {
        SpeechCoverageResult result = SpeechCoverage.Measure([S(1, 5), S(6, 9)], [S(0.9, 5.2), S(5.9, 9.1)], NoTolerance);

        Assert.Equal(1.0, result.Ratio, 6);
        Assert.Equal(TimeSpan.FromSeconds(7), result.Speech);
        Assert.Equal(TimeSpan.Zero, result.LongestGap);
    }

    [Fact]
    public void A_hole_spanning_several_utterances_is_one_gap_including_the_pauses_inside_it()
    {
        // Speech 0-10, 10.5-20, 20.5-30 and 30.5-40; captions only cover the first and the last utterance.
        SpeechCoverageResult result = SpeechCoverage.Measure(
            [S(0, 10), S(10.5, 20), S(20.5, 30), S(30.5, 40)],
            [S(0, 10), S(30.5, 40)],
            NoTolerance);

        Assert.Equal(TimeSpan.FromSeconds(38.5), result.Speech);
        Assert.Equal(TimeSpan.FromSeconds(19.5), result.Covered);
        Assert.Equal(19.5 / 38.5, result.Ratio, 6);
        Assert.Equal(TimeSpan.FromSeconds(19.5), result.LongestGap);
        Assert.Equal(TimeSpan.FromSeconds(10.5), result.LongestGapStart);
    }

    [Fact]
    public void Tolerance_absorbs_small_boundary_differences_and_merges_overlapping_captions()
    {
        SpeechCoverageResult strict = SpeechCoverage.Measure([S(1, 4)], [S(1.1, 2), S(1.5, 2.5), S(2.6, 3.9)], NoTolerance);
        Assert.Equal(2.7 / 3.0, strict.Ratio, 6);
        Assert.Equal(TimeSpan.FromMilliseconds(100), strict.LongestGap);

        SpeechCoverageResult tolerant = SpeechCoverage.Measure([S(1, 4)], [S(1.1, 2), S(1.5, 2.5), S(2.6, 3.9)], TimeSpan.FromMilliseconds(150));
        Assert.Equal(1.0, tolerant.Ratio, 6);
    }

    [Fact]
    public void Unsorted_input_and_captions_outside_speech_are_handled()
    {
        SpeechCoverageResult result = SpeechCoverage.Measure([S(6, 8), S(0, 2)], [S(10, 12), S(6, 7), S(-1, 1)], NoTolerance);

        Assert.Equal(0.5, result.Ratio, 6);
        Assert.Equal(TimeSpan.FromSeconds(1), result.LongestGap);
        Assert.Equal(TimeSpan.FromSeconds(1), result.LongestGapStart);
    }

    [Fact]
    public void No_speech_counts_as_covered_and_no_captions_as_one_gap()
    {
        Assert.Equal(1.0, SpeechCoverage.Measure([], [S(0, 1)], NoTolerance).Ratio);

        SpeechCoverageResult none = SpeechCoverage.Measure([S(1, 2), S(3, 5)], [], NoTolerance);
        Assert.Equal(0.0, none.Ratio);
        Assert.Equal(TimeSpan.FromSeconds(4), none.LongestGap);
    }

    [Fact]
    public void Rejects_a_negative_tolerance_or_a_reversed_span()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SpeechCoverage.Measure([S(0, 1)], [], TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentException>(() => SpeechCoverage.Measure([S(2, 1)], [], NoTolerance));
    }

    private static SpeechSpan S(double start, double end) => new(TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end));
}
