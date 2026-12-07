using SubFloat.Core.Captions.Engine;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Engine;

/// <summary>
/// LC-P0-3: four minutes of continuous speech with no 500 ms pause (a video or podcast) must be captioned completely,
/// promptly and with clean boundaries, and a decoder near or above real time must degrade without losing minutes.
/// </summary>
[Collection(nameof(CaptionEngineResourceCollection))]
public sealed class CaptionEngineCoverageTests(ITestOutputHelper output)
{
    private static readonly TimeSpan FourMinutes = TimeSpan.FromMinutes(4);

    [Theory]
    [InlineData(7)]
    [InlineData(4_242)]
    public async Task Four_minutes_of_continuous_speech_are_finalised_completely_promptly_and_cleanly(int seed)
    {
        var script = new StreamingSimulation.Script(seed, FourMinutes);
        await using var run = new StreamingSimulation(script, realTimeFactor: 0.08, decodeOverhead: TimeSpan.FromMilliseconds(40));

        await run.PlayAsync();

        var finals = run.Captions.Where(c => c.IsFinal).ToList();
        // Words in the last three seconds are shown by the end-of-input drain, not by live streaming.
        double[] latencies = [.. run.DisplayLatencies().Where((_, word) => script.EndTime(word) < FourMinutes - TimeSpan.FromSeconds(3))];
        Array.Sort(latencies);
        var gaps = finals.Zip(finals.Skip(1), (a, b) => (b.At - a.At).TotalSeconds).DefaultIfEmpty(0).Max();
        output.WriteLine($"{script.Count} words, {finals.Count} finals, {run.VadSegments} VAD segments, " +
            $"{run.Decoder.Calls} decodes ({run.Decoder.CancelledCalls} cancelled), longest window " +
            $"{run.Decoder.LongestWindow / (double)StreamingSimulation.Rate:0.0} s, display latency p50 " +
            $"{latencies[latencies.Length / 2]:0.00} s p95 {latencies[latencies.Length * 95 / 100]:0.00} s max " +
            $"{latencies[^1]:0.00} s, longest gap between finals {gaps:0.0} s.");

        // Coverage: every word is finalised exactly once, in order, never as a fragment of a cut word.
        Describe(run);
        Assert.Equal(script.Names(), run.FinalWords());
        Assert.Equal(0, run.Engine.DroppedFinalCount);
        Assert.Equal(0, run.SlowReports);
        Assert.False(run.Decoder.Overlapped);

        // Cadence: finals arrive at bounded intervals instead of waiting for a pause that never comes.
        Assert.True(finals.Count >= script.Count / 40, $"Only {finals.Count} finals for {script.Count} words.");
        Assert.True(gaps <= 12, $"Finals stalled for {gaps:0.0} s.");
        Assert.True(run.Decoder.LongestWindow <= 9 * StreamingSimulation.Rate,
            $"A decode covered {run.Decoder.LongestWindow} samples.");

        // Latency: each word is on screen within 2 s of being spoken (a partial step is at least one second).
        Assert.True(latencies[^1] <= 2.0, $"A word took {latencies[^1]:0.00} s to appear.");
    }

    [Theory]
    [InlineData(0.9)]
    [InlineData(0.8)]
    [InlineData(0.75)]
    [InlineData(0.6)]
    public async Task Decoder_just_under_real_time_still_finalises_every_word(double realTimeFactor)
    {
        var script = new StreamingSimulation.Script(11, FourMinutes);
        await using var run = new StreamingSimulation(script, realTimeFactor, TimeSpan.FromMilliseconds(40));

        await run.PlayAsync();

        var finals = run.Captions.Where(c => c.IsFinal).ToList();
        var gaps = finals.Zip(finals.Skip(1), (a, b) => (b.At - a.At).TotalSeconds).DefaultIfEmpty(0).Max();
        // Steady state: skip the first 20 s (factor not measured yet) and the last commit window (8 s), which only the
        // end-of-input flush finalises.
        double lag = run.DisplayLatencies()
            .Where((_, word) => script.EndTime(word) > TimeSpan.FromSeconds(20) && script.EndTime(word) < FourMinutes - TimeSpan.FromSeconds(8))
            .Max();
        double busy = run.BusyWhilePlaying.TotalSeconds / FourMinutes.TotalSeconds;
        output.WriteLine($"RTF {realTimeFactor}: {finals.Count} finals, {run.Decoder.Calls} decodes " +
            $"({run.Decoder.CancelledCalls} cancelled), decoder busy {busy:P0} while streaming, longest gap between finals {gaps:0.0} s, " +
            $"steady-state lag max {lag:0.0} s, slow reports {run.SlowReports}, recent RTF {run.Engine.RecentRealTimeFactor:0.00}.");

        Describe(run);
        Assert.Equal(script.Names(), run.FinalWords());
        Assert.Equal(0, run.Engine.DroppedFinalCount);
        Assert.False(run.Decoder.Overlapped);
        // No redundant re-decoding: the decoder keeps up with live audio instead of running over it.
        Assert.True(busy <= 1.0, $"Decoder busy {busy:P0} of the time.");
        Assert.True(gaps <= 15, $"Finals stalled for {gaps:0.0} s.");
        if (lag > 11)
        {
            // Nobody is left more than one commit window plus its decode behind without the Slow warning (and the
            // faster-model switch); the engine itself reports two finals in a row over ten seconds behind.
            Assert.True(run.SlowReports > 0, $"Captions lagged {lag:0.0} s with no Slow report.");
        }

        if (realTimeFactor > 0.8)
        {
            // Sustained decoding above 0.8 of real time is reported so the app can pick a faster model.
            Assert.True(run.SlowReports > 0, "Sustained overrun was not reported.");
        }
        else if (realTimeFactor <= 0.6)
        {
            Assert.Equal(0, run.SlowReports);
        }
    }

    /// <summary>On a coverage or latency failure, shows where words went missing, repeated or arrived late.</summary>
    private void Describe(StreamingSimulation run)
    {
        var expected = run.Words.Names().ToList();
        var actual = run.FinalWords();
        int mismatch = expected.Zip(actual).TakeWhile(pair => pair.First == pair.Second).Count();
        if (mismatch < Math.Max(expected.Count, actual.Count))
        {
            output.WriteLine($"Finals diverge at word {mismatch}: expected {string.Join(' ', expected.Skip(mismatch).Take(6))}" +
                $" but got {string.Join(' ', actual.Skip(mismatch).Take(6))}.");
        }

        double[] latencies = run.DisplayLatencies();
        foreach (int word in Enumerable.Range(0, latencies.Length).OrderByDescending(i => latencies[i]).Take(3))
        {
            output.WriteLine($"Word {word} ended at {run.Words.EndTime(word).TotalSeconds:0.00} s, shown after {latencies[word]:0.00} s.");
        }
    }

    [Fact]
    public async Task Decoder_slower_than_real_time_sheds_bounded_old_audio_and_reports_slow()
    {
        var script = new StreamingSimulation.Script(23, FourMinutes);
        await using var run = new StreamingSimulation(script, realTimeFactor: 1.2, TimeSpan.FromMilliseconds(40));

        await run.PlayAsync();

        var heard = run.FinalWords();
        Assert.DoesNotContain(heard, word => word.Contains('~'));
        int[] indices = [.. heard.Select(word => int.Parse(word.AsSpan(1)))];
        var spoken = script.Names().ToList();
        double longestLoss = 0;
        int previous = -1;
        foreach (int index in indices.Append(script.Count))
        {
            if (index > previous + 1)
            {
                double from = previous < 0 ? 0 : script.EndTime(previous).TotalSeconds;
                double to = script.EndTime(index - 1).TotalSeconds;
                longestLoss = Math.Max(longestLoss, to - from);
            }

            previous = index;
        }

        output.WriteLine($"RTF 1.2: {heard.Count} of {spoken.Count} words finalised, {run.Engine.DroppedFinalCount} finals shed, " +
            $"longest lost span {longestLoss:0.0} s, slow reports {run.SlowReports}.");

        Assert.True(indices.SequenceEqual(indices.Order()), "Finals came out of order.");
        Assert.Equal(indices.Length, indices.Distinct().Count());
        Assert.True(run.SlowReports > 0, "Sustained overrun was not reported.");
        Assert.True(run.Engine.DroppedFinalCount > 0, "A decoder slower than real time cannot keep every word.");
        // What is shed is counted, comes in window-sized pieces and never spans a minute.
        Assert.True(longestLoss < 30, $"Lost {longestLoss:0.0} s of speech in one span.");
        Assert.True(heard.Count >= spoken.Count / 2, $"Only {heard.Count} of {spoken.Count} words survived.");
        Assert.False(run.Decoder.Overlapped);
        // Bounded memory and lag: the backlog never holds more than its 30 s audio budget.
        Assert.InRange(run.MaxQueuedFinalSamples, 1, new CaptionEngineOptions().MaxQueuedFinalSamples);
    }
}
