using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class CaptionPipelineStreamingTests
{
    [Fact]
    public async Task English_runs_stream_through_the_recognizer_without_windowed_decodes()
    {
        var recognizer = new FakeStreamingRecognizer("HELLO", "WORLD");
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(recognizer, new PipelineClock(),
            new CaptionPipelineOptions { SourceLanguage = "en-US", Translator = null });
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.SnapshotAsync(snapshot => PipelineProbe.SourceText(snapshot).StartsWith("Hello world", StringComparison.Ordinal));

        // The decoder, not the energy detector, ends the utterance: three model chunks that add nothing (~1 s).
        source.Push(Speech.Silence(1_200));
        var final = await probe.SnapshotAsync(snapshot =>
            PipelineProbe.SourceText(snapshot).StartsWith("Hello world", StringComparison.Ordinal) &&
            PipelineProbe.SourceText(snapshot).EndsWith('.') &&
            snapshot.SourceLines.All(line => line.TailSpan.IsEmpty));
        Assert.NotNull(final);
        Assert.Contains(probe.Snapshots, snapshot => snapshot.SourceLines.Any(line => !line.TailSpan.IsEmpty));

        await pipeline.StopAsync();
        Assert.Equal(0, recognizer.TranscribeCalls);
        Assert.Equal(0, recognizer.Open);
        Assert.True(pipeline.GetMetrics().Decodes.Decodes > 0);
    }

    [Theory]
    [InlineData("vi")]
    [InlineData(null)]
    public async Task Other_languages_and_auto_detect_use_the_windowed_engine(string? language)
    {
        var recognizer = new FakeStreamingRecognizer("HELLO");
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(recognizer, new PipelineClock(),
            new CaptionPipelineOptions { SourceLanguage = language, Translator = null });

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        Wait.Until(() => recognizer.TranscribeCalls > 0, "the windowed engine decodes the segment");

        await pipeline.StopAsync();
        Assert.Equal(0, recognizer.Created);
    }

    [Fact]
    public async Task Pause_and_stop_close_the_native_session_and_resume_opens_a_new_one()
    {
        var recognizer = new FakeStreamingRecognizer("HELLO");
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(recognizer, new PipelineClock(),
            new CaptionPipelineOptions { SourceLanguage = "en", Translator = null });
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.SourceAsync("Hello");
        Assert.Equal(1, recognizer.Open);

        await pipeline.PauseAsync();
        Assert.Equal(0, recognizer.Open);
        Assert.Equal(0, pipeline.RunningLoops);

        await pipeline.ResumeAsync();
        int from = probe.SnapshotCount;
        Speech.Utterance(source);
        await probe.SourceAsync("Hello", from);
        Assert.Equal(2, recognizer.Created);

        await pipeline.StopAsync();
        Assert.Equal(0, recognizer.Open);
        await pipeline.WhenProviderCallsDrained().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task A_language_change_moves_between_engines_on_the_same_model()
    {
        var recognizer = new FakeStreamingRecognizer("HELLO");
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(recognizer, new PipelineClock(),
            new CaptionPipelineOptions { SourceLanguage = "en", Translator = null });
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.SourceAsync("Hello");

        await pipeline.ApplyOptionsAsync(pipeline.Options with { SourceLanguage = "vi" });
        Assert.Equal(0, recognizer.Open);
        Speech.Utterance(source);
        Wait.Until(() => recognizer.TranscribeCalls > 0, "the vi run decodes with the windowed engine");

        await pipeline.StopAsync();
    }

    [Theory]
    [InlineData("en", "en", true)]
    [InlineData("en", "EN-gb", true)]
    [InlineData("en", "en_US", true)]
    [InlineData("en", "vi", false)]
    [InlineData("en", null, false)]
    [InlineData("en", " ", false)]
    [InlineData("", "en", false)]
    public void Matches_languages_by_primary_subtag(string model, string? source, bool expected) =>
        Assert.Equal(expected, CaptionPipeline.SameLanguage(model, source));
}
