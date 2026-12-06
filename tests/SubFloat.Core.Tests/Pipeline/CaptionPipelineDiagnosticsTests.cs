using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

/// <summary>LC-P0-1 (Bug #5): the counters the app's periodic health log reads — decodes with real-time factor, and failed translations.</summary>
public sealed class CaptionPipelineDiagnosticsTests
{
    [Fact]
    public void Decode_stats_add_and_report_real_time_factors()
    {
        var first = new CaptionDecodeStats(2, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(2));
        var second = new CaptionDecodeStats(1, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));

        CaptionDecodeStats sum = first + second;

        Assert.Equal(3, sum.Decodes);
        Assert.Equal(TimeSpan.FromSeconds(4), sum.DecodeTime);
        Assert.Equal(TimeSpan.FromSeconds(6), sum.Audio);
        Assert.Equal(4.0 / 6.0, sum.AverageRealTimeFactor, 6);
        Assert.Equal(1.5, sum.LastRealTimeFactor, 6);
        Assert.Equal(first.LastDecodeTime, (first + default(CaptionDecodeStats)).LastDecodeTime);
        Assert.Equal(0, default(CaptionDecodeStats).AverageRealTimeFactor);
        Assert.Equal(0, default(CaptionDecodeStats).LastRealTimeFactor);
    }

    [Fact]
    public async Task Metrics_count_completed_decodes_and_the_audio_they_covered_across_runs()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, new CaptionPipelineOptions { Translator = null });
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.SnapshotAsync(PipelineProbe.IsFinal(ScriptedTranscriber.QuietText));
        CaptionDecodeStats running = pipeline.GetMetrics().Decodes;
        Assert.True(running.Decodes >= 1, "at least the final decode completed");
        Assert.InRange(running.Audio, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(10));
        Assert.True(running.LastAudio > TimeSpan.Zero);

        // Pausing retires the run; its decodes stay counted.
        await pipeline.PauseAsync();
        Assert.Equal(running.Decodes, pipeline.GetMetrics().Decodes.Decodes);
        await pipeline.StopAsync();
        Assert.Equal(running.Decodes, pipeline.GetMetrics().Decodes.Decodes);
        Assert.Equal(0, pipeline.GetMetrics().TranslationFailures);
    }

    [Fact]
    public async Task Metrics_count_finals_whose_translation_was_unavailable()
    {
        var clock = new PipelineClock();
        var translator = new FakeTranslator(
                new TranslatorCapabilities(TranslatorKind.Local, canAffordPartials: false, maxConcurrency: 1), clock)
            .WhenSource(ScriptedTranscriber.QuietText, TranslationResult.Unavailable("offline"));
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, localTranslator: translator);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.StateAsync(state => state.TranslationIssue is not null);

        Assert.Equal(1, pipeline.GetMetrics().TranslationFailures);
        await pipeline.StopAsync();
    }
}
