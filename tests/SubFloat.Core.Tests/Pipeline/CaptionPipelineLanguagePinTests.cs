using System.Collections.Concurrent;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class CaptionPipelineLanguagePinTests
{
    [Fact]
    public async Task Auto_detect_run_pins_the_detected_language_after_a_confident_decode()
    {
        var clock = new PipelineClock();
        var transcriber = new LanguageRecordingTranscriber("en");
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(transcriber, clock, new CaptionPipelineOptions { Translator = null });

        await pipeline.StartAsync(source);
        source.Push(Speech.Tone(1_300));
        Wait.Until(() => pipeline.GetMetrics().ProcessedAudioFrames >= 60, "the first half is read");
        source.Push(Speech.Tone(1_300));
        source.Push(Speech.Silence(600));
        Wait.Until(() => transcriber.Requests.Any(request => request.Samples >= AutoLanguageTranscriber.ConfidentSamples),
            "the first segment is decoded as a final with detection");
        source.Push(Speech.Tone(1_000));
        source.Push(Speech.Silence(600));
        Wait.Until(() => transcriber.Requests.Any(request => request.Language == "en"),
            "later decodes run with the pinned language");

        await pipeline.StopAsync();
        Assert.Null(transcriber.Requests.First().Language);
    }

    [Fact]
    public async Task Explicit_source_language_is_never_replaced()
    {
        var clock = new PipelineClock();
        var transcriber = new LanguageRecordingTranscriber("en");
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(transcriber, clock,
            new CaptionPipelineOptions { SourceLanguage = "vi", Translator = null });

        await pipeline.StartAsync(source);
        // The 2 s audio queue drops the oldest frames, so each segment is pushed after the last one was decoded.
        Speech.Utterance(source);
        Wait.Until(() => !transcriber.Requests.IsEmpty, "the first segment is decoded");
        Speech.Utterance(source);
        Wait.Until(() => transcriber.Requests.Count >= 2, "both segments are decoded");

        await pipeline.StopAsync();
        Assert.All(transcriber.Requests, request => Assert.Equal("vi", request.Language));
    }

    private sealed class LanguageRecordingTranscriber(string detected) : ITranscriber
    {
        public ConcurrentQueue<(string? Language, int Samples)> Requests { get; } = new();

        public Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
        {
            Requests.Enqueue((options.Language, samples.Length));
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new TranscriptionResult("alpha one two three", options.Language ?? detected));
        }
    }
}
