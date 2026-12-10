using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

/// <summary>
/// End to end through the real pipeline: speech over a music bed with no pause is captioned and translated
/// continuously, never waiting for silence.
/// </summary>
public sealed class CaptionPipelineRealtimeTests
{
    [Fact]
    public async Task Speech_over_music_with_no_pause_is_translated_from_committed_prefixes_before_any_final()
    {
        var clock = new PipelineClock();
        var recognizer = new FakeStreamingRecognizer([.. Enumerable.Range(0, 400).Select(static i => "W" + i)]);
        var translator = new FakeTranslator(timeProvider: clock);
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(recognizer, clock,
            new CaptionPipelineOptions { SourceLanguage = "en", Mode = CaptionMode.Translation }, localTranslator: translator);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        for (int second = 0; second < 6; second++)
        {
            source.Push(Bed(1_000));
            long expected = (second + 1) * 50L;
            Wait.Until(() => pipeline.GetMetrics().ProcessedAudioFrames >= expected, "the second of audio was processed");
            await pipeline.WhenNoticesAppliedAsync();

            // A stable prefix commits once >= 3 clean trailing-held words accumulate per 1.5 s interval.
            int started = StartedBySecond[second];
            Wait.Until(() => translator.Calls.Count >= started, $"{started} prefix translations after {second + 1} s");
            clock.AdvanceMs(1_000);
        }

        // Six seconds of talk without a pause: no final yet, and >= 3 stable prefix translations reached the overlay.
        Assert.Equal(0, pipeline.EmittedFinals);
        Wait.Until(() => translator.Calls.Count >= 3, "the third prefix translation started once its interval passed");
        Assert.All(translator.Calls, static call => Assert.True(call.Request.IsPartial));
        await probe.SnapshotAsync(static snapshot =>
            snapshot.TranslationLines.Any(static line => !line.IsSourceFallback && line.Text.StartsWith("[vi] W0", StringComparison.Ordinal)));
        Assert.Equal(0, pipeline.EmittedFinals);
        Assert.Equal(0, pipeline.GetMetrics().DroppedAudioFrames);
        await pipeline.StopAsync();
    }

    [Fact]
    public async Task A_failed_translation_of_a_superseded_segment_raises_no_badge()
    {
        var clock = new PipelineClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new FakeTranslator(new TranslatorCapabilities(TranslatorKind.Remote, canAffordPartials: true, maxConcurrency: 2), clock)
            .WhenSource(ScriptedTranscriber.QuietText, new InvalidOperationException("provider failed late"))
            .SetDelayGate((request, token) =>
            {
                if (request.SourceText != ScriptedTranscriber.QuietText || request.IsPartial)
                {
                    return Task.CompletedTask;
                }

                entered.TrySetResult();
                return release.Task.WaitAsync(PipelineProbe.Timeout, token);
            });
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, localTranslator: translator);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source, Speech.Quiet);
        await entered.Task.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        Speech.Utterance(source, Speech.Loud);
        await probe.TranslationAsync("[vi] " + ScriptedTranscriber.LoudText);

        release.SetResult();
        Wait.Until(() => pipeline.GetMetrics().TranslationFailures == 1, "the late failure was reported");
        await pipeline.WhenNoticesAppliedAsync();

        Assert.All(probe.States, static state => Assert.Null(state.TranslationIssue));
        Assert.DoesNotContain(probe.Snapshots, static snapshot => snapshot.Pill.Kind == CaptionPillKind.TranslationUnavailable);
    }

    [Fact]
    public async Task An_auto_detect_run_reports_the_language_it_identified()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            new CaptionPipelineOptions { SourceLanguage = null, Translator = null });
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Assert.Null(pipeline.State.DetectedLanguage);
        // Two utterances that agree pin the language (one short window alone is only a candidate).
        Speech.Utterance(source);
        Wait.Until(() => pipeline.EmittedFinals == 1, "the first utterance was decoded on its own");
        Speech.Utterance(source);

        CaptionPipelineState detected = await probe.StateAsync(static state => state.DetectedLanguage is not null);
        Assert.Equal("en", detected.DetectedLanguage);

        // A fixed source language never reports one.
        await pipeline.ApplyOptionsAsync(pipeline.Options with { SourceLanguage = "en" });
        Assert.Null(pipeline.State.DetectedLanguage);
    }

    private static readonly int[] StartedBySecond = [0, 1, 1, 2, 2, 3];

    private static float[] Bed(int milliseconds)
    {
        var random = new Random(milliseconds);
        float[] samples = new float[16 * milliseconds];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (float)((random.NextDouble() * 2) - 1) * 0.08f;
        }

        return samples;
    }
}
