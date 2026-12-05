using System.Globalization;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Text;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Transcription;
using Xunit;

namespace SubFloat.Engines.Tests.EndToEnd;

[Collection(WhisperModelCollection.Name)]
public sealed class StreamingPipelineEndToEndTests(WhisperModelFixture models)
{
    private const int DefaultThreads = 2;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Real_time_streaming_with_tiny_emits_first_partial_within_ac4_bound()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        SpeechFixtureManifest manifest = SpeechFixtureLoader.LoadManifest();
        SpeechFixtureEntry entry = Assert.Single(manifest.Fixtures, f => f.Id == "en_weather_forecast");
        string wavPath = Path.Combine(SpeechFixtureLoader.ResolveSpeechDirectory(), entry.File);
        string modelPath = await models.EnsureTinyModelAsync(timeout.Token);

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = DefaultThreads,
            AutoScaleAudioContext = true,
            MinAudioContextSize = 256,
        });
        await transcriber.LoadAsync(timeout.Token);

        StreamingRunResult run = await StreamingPipelineRunner.RunWavAsync(
            wavPath,
            transcriber,
            sourceLanguage: entry.Language,
            speed: 1.0,
            timeout.Token);

        Assert.NotNull(run.FirstPartialElapsedFromStart);
        TimeSpan onset = TimeSpan.FromMilliseconds(entry.SpeechOnsetMs);
        TimeSpan firstPartialAfterOnset = run.FirstPartialElapsedFromStart.Value - onset;

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"AC4 {entry.Id}: firstPartialElapsed={run.FirstPartialElapsedFromStart.Value.TotalMilliseconds:F0} ms, onset={entry.SpeechOnsetMs} ms, afterOnset={firstPartialAfterOnset.TotalMilliseconds:F0} ms, finals={run.Finals.Count}, decodes={run.TranscribeCallCount}"));

        Assert.True(
            firstPartialAfterOnset >= TimeSpan.Zero,
            $"First partial arrived before speech onset ({firstPartialAfterOnset.TotalMilliseconds:F0} ms).");
        Assert.True(
            firstPartialAfterOnset <= TimeSpan.FromSeconds(2.5),
            $"AC4 hard bound exceeded: first partial arrived {firstPartialAfterOnset.TotalMilliseconds:F0} ms after onset (limit 2500 ms).");

        Assert.NotEmpty(run.Finals);
        Assert.Equal(0, run.Metrics.DroppedAudioFrames);
        Assert.Equal(0, run.Metrics.DroppedFinalSegments);
        Assert.DoesNotContain(run.States, static s => s.Status == CaptionPipelineStatus.Error);
        Assert.True(run.Metrics.Latency.OnsetToFirstPartial.HasSamples);

        string combinedText = string.Join(' ', run.Finals.Select(static f => f.SourceText));
        (_, _, double recall, IReadOnlyList<string> missing) = SpeechFixtureLoader.ComputeKeywordRecall(
            entry.ExpectedKeywords,
            combinedText);
        Assert.True(
            recall >= 0.5,
            $"Expected >= 50% keyword recall on '{entry.Id}', got {recall:P0}. Missing: [{string.Join(", ", missing)}]. Output: '{combinedText}'.");
    }

    [Fact]
    public async Task Pause_fixture_yields_expected_segment_count()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        SpeechFixtureManifest manifest = SpeechFixtureLoader.LoadManifest();
        SpeechFixtureEntry entry = Assert.Single(manifest.Fixtures, f => f.Id == "en_pauses_segments");
        string wavPath = Path.Combine(SpeechFixtureLoader.ResolveSpeechDirectory(), entry.File);
        string modelPath = await models.EnsureTinyModelAsync(timeout.Token);

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = DefaultThreads,
            AutoScaleAudioContext = true,
            MinAudioContextSize = 256,
        });
        await transcriber.LoadAsync(timeout.Token);

        StreamingRunResult run = await StreamingPipelineRunner.RunWavAsync(
            wavPath,
            transcriber,
            sourceLanguage: entry.Language,
            speed: 1.0,
            timeout.Token);

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Pause {entry.Id}: expectedSegments={entry.ExpectedSegments}, actualFinals={run.Finals.Count}, texts=[{string.Join(" | ", run.Finals.Select(f => f.SourceText))}]"));

        Assert.Equal(entry.ExpectedSegments, run.Finals.Count);
        Assert.All(run.Finals, static f => Assert.False(string.IsNullOrWhiteSpace(f.SourceText)));
        Assert.Equal(0, run.Metrics.DroppedAudioFrames);
        Assert.Equal(0, run.Metrics.DroppedFinalSegments);
        Assert.DoesNotContain(run.States, static s => s.Status == CaptionPipelineStatus.Error);

        string combinedText = string.Join(' ', run.Finals.Select(static f => f.SourceText));
        (_, _, double recall, IReadOnlyList<string> missing) = SpeechFixtureLoader.ComputeKeywordRecall(
            entry.ExpectedKeywords,
            combinedText);
        Assert.True(
            recall >= 0.5,
            $"Expected >= 50% keyword recall on '{entry.Id}', got {recall:P0}. Missing: [{string.Join(", ", missing)}]. Output: '{combinedText}'.");
    }

    [Fact]
    public async Task Long_speech_fixture_soft_commits_without_boundary_duplicates()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(55));

        using var tempDir = new TempDirectory("subfloat-e2e-long-");
        (string wavPath, TimeSpan duration, _) = LongSpeechFixtureBuilder.WriteLongEnglishSpeechWav(
            tempDir.Combine("en_long_speech.wav"),
            minimumDuration: TimeSpan.FromSeconds(35));
        string modelPath = await models.EnsureTinyModelAsync(timeout.Token);

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = DefaultThreads,
            AutoScaleAudioContext = true,
            MinAudioContextSize = 256,
        });
        await transcriber.LoadAsync(timeout.Token);

        StreamingRunResult run = await StreamingPipelineRunner.RunWavAsync(
            wavPath,
            transcriber,
            sourceLanguage: "en",
            speed: 1.0,
            timeout.Token);

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"LongSpeech ({duration.TotalSeconds:F1} s): finals={run.Finals.Count}, decodes={run.TranscribeCallCount}, droppedFinals={run.Metrics.DroppedFinalSegments}"));

        Assert.True(
            run.Finals.Count >= 2,
            $"Expected continuous {duration.TotalSeconds:F1} s speech to soft-commit into multiple finals, got {run.Finals.Count}.");
        Assert.Equal(0, run.Metrics.DroppedFinalSegments);
        Assert.DoesNotContain(run.States, static s => s.Status == CaptionPipelineStatus.Error);

        for (int i = 1; i < run.Finals.Count; i++)
        {
            string previous = run.Finals[i - 1].SourceText;
            string current = run.Finals[i].SourceText;
            string normalizedCurrent = TextUnits.NormalizeNfc(current);
            string deduped = BoundaryDedup.RemoveOverlap(previous, current, language: "en");

            Assert.True(
                string.Equals(deduped, normalizedCurrent, StringComparison.Ordinal),
                $"Boundary duplicate detected between final #{i} ('{previous}') and final #{i + 1} ('{current}'). After dedup: '{deduped}'.");
        }
    }

    [Fact]
    public async Task Silence_and_stationary_noise_produce_zero_captions()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));

        using var tempDir = new TempDirectory("subfloat-e2e-nonspeech-");
        string silencePath = tempDir.Combine("silence.wav");
        string noisePath = tempDir.Combine("noise.wav");

        using (FileStream fs = File.Create(silencePath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, SpeechFixtureLoader.CreateSilence(TimeSpan.FromSeconds(2)));
        }

        using (FileStream fs = File.Create(noisePath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, SpeechFixtureLoader.CreateWhiteNoise(TimeSpan.FromSeconds(2), amplitude: 0.008f));
        }

        string modelPath = await models.EnsureTinyModelAsync(timeout.Token);
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = DefaultThreads,
            AutoScaleAudioContext = true,
            MinAudioContextSize = 256,
        });
        await transcriber.LoadAsync(timeout.Token);

        StreamingRunResult silenceRun = await StreamingPipelineRunner.RunWavAsync(
            silencePath,
            transcriber,
            sourceLanguage: "en",
            speed: double.PositiveInfinity,
            timeout.Token);

        StreamingRunResult noiseRun = await StreamingPipelineRunner.RunWavAsync(
            noisePath,
            transcriber,
            sourceLanguage: "en",
            speed: double.PositiveInfinity,
            timeout.Token);

        Assert.Empty(silenceRun.Finals);
        Assert.Null(silenceRun.FirstPartialElapsedFromStart);
        Assert.Equal(0, silenceRun.TranscribeCallCount);

        Assert.Empty(noiseRun.Finals);
        Assert.Null(noiseRun.FirstPartialElapsedFromStart);
    }

    [Fact]
    public async Task Unloading_transcriber_after_streaming_run_releases_model_state()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        string modelPath = await models.EnsureTinyModelAsync(timeout.Token);
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = DefaultThreads,
            LazyLoad = false,
        });

        await transcriber.LoadAsync(timeout.Token);
        Assert.True(transcriber.IsLoaded);

        await transcriber.UnloadAsync(timeout.Token);
        Assert.False(transcriber.IsLoaded);
        Assert.Null(transcriber.LoadedModelPath);
    }
}
