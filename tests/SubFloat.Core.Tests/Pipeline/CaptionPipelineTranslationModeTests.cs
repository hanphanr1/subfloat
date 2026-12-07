using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

/// <summary>
/// LC-P0-1 end to end through the real pipeline: in Translation mode a final's translation that returns after the next
/// utterance already pushed the (hidden) source line away must still reach the overlay snapshot.
/// </summary>
public sealed class CaptionPipelineTranslationModeTests
{
    private const string QuietTranslation = "[vi] " + ScriptedTranscriber.QuietText;
    private const string LoudTranslation = "[vi] " + ScriptedTranscriber.LoudText;

    [Fact]
    public async Task Translation_mode_shows_a_slow_translation_after_the_next_utterance_scrolled_the_hidden_source()
    {
        var clock = new PipelineClock();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new FakeTranslator(
                new TranslatorCapabilities(TranslatorKind.Local, canAffordPartials: false, maxConcurrency: 1), clock)
            .WhenSource(ScriptedTranscriber.QuietText, QuietTranslation)
            .WhenSource(ScriptedTranscriber.LoudText, LoudTranslation)
            .SetDelayGate((request, token) => request.SourceText == ScriptedTranscriber.QuietText
                ? release.Task.WaitAsync(PipelineProbe.Timeout, token)
                : Task.CompletedTask);
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            new CaptionPipelineOptions { Mode = CaptionMode.Translation, CellsPerLine = 12 }, localTranslator: translator);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source, Speech.Quiet);
        Wait.Until(() => translator.CallCount >= 1, "the first final reached the (slow) translator");

        // The next utterance streams and finalises while the first translation is still running; at 12 cells per line
        // its two lines push the first utterance's lines off the hidden source track once the 1.2 s hold has passed.
        clock.AdvanceMs(1_300);
        Speech.Utterance(source, Speech.Loud);
        Wait.Until(() => pipeline.GetMetrics().Latency.OnsetToFinal.TotalSampleCount >= 2, "the second final was applied");
        await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        clock.AdvanceMs(1_300);
        await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);

        // Nothing translated yet: the overlay is not blank, it shows the live source dimmed on the translation track.
        Assert.All(pipeline.Presenter.CurrentSnapshot.TranslationLines, line => Assert.True(line.IsEmpty || line.IsSourceFallback));
        Assert.True(pipeline.Presenter.CurrentSnapshot.HasVisibleText);

        int before = probe.SnapshotCount;
        release.TrySetResult();
        CaptionPresentationSnapshot shown = await probe.SnapshotAsync(
            snapshot => PipelineProbe.TranslationText(snapshot).Contains("alpha", StringComparison.Ordinal), before);

        Assert.Equal(CaptionMode.Translation, shown.Mode);
        Assert.Empty(shown.SourceLines);
        Assert.StartsWith("[vi] alpha", PipelineProbe.TranslationText(shown), StringComparison.Ordinal);
        Assert.All(shown.TranslationLines, line => Assert.False(line.IsSourceFallback));
        Assert.DoesNotContain(probe.Snapshots, snapshot => snapshot.TranslationLines.Any(line => !line.IsSourceFallback &&
            (line.Text.StartsWith("alpha", StringComparison.Ordinal) || line.Text.StartsWith("bravo", StringComparison.Ordinal))));

        // The next translation follows on the same track once the first line had its minimum display.
        Wait.Until(() => translator.CallCount >= 2, "the second final was translated");
        await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        for (int step = 0; step < 3 && !PipelineProbe.TranslationText(pipeline.Presenter.CurrentSnapshot).Contains("bravo", StringComparison.Ordinal); step++)
        {
            clock.AdvanceMs(1_250);
            await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        }

        Assert.Contains("bravo", PipelineProbe.TranslationText(pipeline.Presenter.CurrentSnapshot), StringComparison.Ordinal);
        await pipeline.StopAsync();
    }
}
