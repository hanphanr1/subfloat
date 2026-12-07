namespace SubFloat.Core.Pipeline;

/// <summary>A half-open span <c>[Start, End)</c> on a session's audio timeline.</summary>
public readonly record struct SpeechSpan(TimeSpan Start, TimeSpan End)
{
    public TimeSpan Length => End - Start;
}

/// <summary>How much of the spoken audio ended up in captions.</summary>
/// <param name="Ratio">Covered speech divided by all speech, 0..1; 1 when there is no speech.</param>
/// <param name="Speech">Total speech time.</param>
/// <param name="Covered">Speech time that falls inside a caption span.</param>
/// <param name="LongestGap">
/// The longest stretch of the timeline from uncovered speech to uncovered speech with no captioned speech in between,
/// pauses included: what a viewer sees as a hole in the captions.
/// </param>
/// <param name="LongestGapStart">Where <paramref name="LongestGap"/> starts.</param>
public readonly record struct SpeechCoverageResult(
    double Ratio,
    TimeSpan Speech,
    TimeSpan Covered,
    TimeSpan LongestGap,
    TimeSpan LongestGapStart);

/// <summary>Measures caption coverage of known speech, for the long-session coverage gate.</summary>
public static class SpeechCoverage
{
    /// <summary>
    /// Measures how much of <paramref name="speech"/> lies inside <paramref name="captions"/>. Each caption span is
    /// widened by <paramref name="tolerance"/> on both sides to absorb VAD pre-roll and end-silence differences.
    /// Inputs may be unsorted and overlapping.
    /// </summary>
    public static SpeechCoverageResult Measure(
        IReadOnlyCollection<SpeechSpan> speech,
        IReadOnlyCollection<SpeechSpan> captions,
        TimeSpan tolerance)
    {
        ArgumentNullException.ThrowIfNull(speech);
        ArgumentNullException.ThrowIfNull(captions);
        ArgumentOutOfRangeException.ThrowIfLessThan(tolerance, TimeSpan.Zero);

        List<SpeechSpan> spoken = Merge(speech, TimeSpan.Zero);
        List<SpeechSpan> shown = Merge(captions, tolerance);

        TimeSpan total = TimeSpan.Zero;
        TimeSpan covered = TimeSpan.Zero;
        TimeSpan longest = TimeSpan.Zero;
        TimeSpan longestStart = TimeSpan.Zero;
        TimeSpan runStart = TimeSpan.Zero;
        TimeSpan runEnd = TimeSpan.Zero;
        bool inRun = false;
        int c = 0;

        foreach (SpeechSpan span in spoken)
        {
            total += span.Length;
            TimeSpan cursor = span.Start;
            while (c < shown.Count && shown[c].End <= cursor)
            {
                c++;
            }

            for (int i = c; i < shown.Count && shown[i].Start < span.End; i++)
            {
                if (shown[i].Start > cursor)
                {
                    Extend(cursor, shown[i].Start);
                }

                TimeSpan from = shown[i].Start > cursor ? shown[i].Start : cursor;
                TimeSpan to = shown[i].End < span.End ? shown[i].End : span.End;
                if (to > from)
                {
                    covered += to - from;
                    Close();
                    cursor = to;
                }
            }

            if (cursor < span.End)
            {
                Extend(cursor, span.End);
            }
        }

        Close();
        double ratio = total > TimeSpan.Zero ? (double)covered.Ticks / total.Ticks : 1.0;
        return new SpeechCoverageResult(ratio, total, covered, longest, longestStart);

        void Extend(TimeSpan from, TimeSpan to)
        {
            if (!inRun)
            {
                inRun = true;
                runStart = from;
            }

            runEnd = to;
        }

        void Close()
        {
            if (inRun && runEnd - runStart > longest)
            {
                longest = runEnd - runStart;
                longestStart = runStart;
            }

            inRun = false;
        }
    }

    private static List<SpeechSpan> Merge(IReadOnlyCollection<SpeechSpan> spans, TimeSpan widen)
    {
        var sorted = new List<SpeechSpan>(spans.Count);
        foreach (SpeechSpan span in spans)
        {
            if (span.End < span.Start)
            {
                throw new ArgumentException($"Span ends before it starts: {span.Start}..{span.End}.", nameof(spans));
            }

            if (span.End > span.Start)
            {
                sorted.Add(new SpeechSpan(span.Start - widen, span.End + widen));
            }
        }

        sorted.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        var merged = new List<SpeechSpan>(sorted.Count);
        foreach (SpeechSpan span in sorted)
        {
            if (merged.Count > 0 && span.Start <= merged[^1].End)
            {
                if (span.End > merged[^1].End)
                {
                    merged[^1] = merged[^1] with { End = span.End };
                }
            }
            else
            {
                merged.Add(span);
            }
        }

        return merged;
    }
}
