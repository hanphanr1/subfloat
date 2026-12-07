using SubFloat.Core.Audio;
using SubFloat.Core.Transcription;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Transcription;
using Xunit;

namespace SubFloat.Engines.Tests.Transcription;

public sealed class WhisperRuntimeTuningTests
{
    [Fact]
    public void Single_segment_decoding_is_the_default()
        => Assert.True(new WhisperTranscriberOptions().SingleSegment);

    [Fact]
    public void Language_guesses_from_filtered_non_speech_segments_are_not_reported()
    {
        var options = new WhisperTranscriberOptions { FilterNoSpeechSegments = true, NoSpeechThreshold = 0.6f };

        // Intro music: Whisper guesses a language, but every segment is filtered, so the caller sees the requested one.
        var music = new WhisperSegmentCollector(options, requestedLanguage: null);
        Assert.False(music.Add("[Music]", "cy", 0.1f));
        Assert.False(music.Add(" some words", "nn", 0.9f));
        Assert.Equal(string.Empty, music.Text);
        Assert.Null(music.Language);

        // Speech after a filtered segment reports the language of the kept segment only.
        var speech = new WhisperSegmentCollector(options, requestedLanguage: null);
        Assert.False(speech.Add("(applause)", "ja", 0.1f));
        Assert.True(speech.Add(" Good evening", "en", 0.1f));
        Assert.Equal("Good evening", speech.Text);
        Assert.Equal("en", speech.Language);

        var pinned = new WhisperSegmentCollector(options, requestedLanguage: "vi");
        Assert.False(pinned.Add("[BLANK_AUDIO]", "en", 0.1f));
        Assert.Equal("vi", pinned.Language);
    }

    [Fact]
    public void Warmup_signal_is_deterministic_quiet_and_one_second_long()
    {
        float[] first = WhisperTranscriber.WarmupSignal();
        float[] second = WhisperTranscriber.WarmupSignal();

        Assert.Equal(AudioFormat.CaptionSampleRate, first.Length);
        Assert.Equal(first, second);
        Assert.All(first, sample => Assert.InRange(sample, -0.0031f, 0.0031f));
        Assert.Contains(first, sample => sample != 0f);
    }

    [Fact]
    public async Task Warmup_without_a_model_path_reports_model_not_loaded()
    {
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions());

        var error = await Assert.ThrowsAsync<WhisperTranscriptionException>(
            () => transcriber.WarmupAsync(TestContext.Current.CancellationToken));

        Assert.Equal(WhisperTranscriptionErrorKind.ModelNotLoaded, error.ErrorKind);
    }

    [Fact]
    public void Diagnostics_line_names_runtime_threads_cores_simd_and_warmup()
    {
        var diagnostics = new WhisperRuntimeDiagnostics("Cpu", 4, 4, 8, "AVX512F,AVX2", false, TimeSpan.FromMilliseconds(181.7));

        Assert.Equal(
            "runtime=Cpu threads=4 cores=4/8 simd=AVX512F,AVX2 model=multilingual warmup=181ms",
            diagnostics.ToString());
        Assert.EndsWith("model=english-only warmup=skipped", (diagnostics with { EnglishOnlyModel = true, Warmup = null }).ToString());
    }

    [Fact]
    public void Validator_reports_the_header_vocabulary_size()
    {
        string folder = Path.Combine(Path.GetTempPath(), "subfloat-vocab-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string english = Path.Combine(folder, "english.bin");
            string multilingual = Path.Combine(folder, "multilingual.bin");
            SyntheticGgmlBuilder.WriteModel(
                english, SyntheticGgmlBuilder.TinyHeader with { NVocab = 51_864 }, tensors: SyntheticGgmlBuilder.DefaultTwoTensors);
            SyntheticGgmlBuilder.WriteModel(
                multilingual, SyntheticGgmlBuilder.TinyHeader, tensors: SyntheticGgmlBuilder.DefaultTwoTensors);

            Assert.True(WhisperGgmlValidator.ValidateFile(english) < WhisperGgmlValidator.MultilingualVocabSize);
            Assert.True(WhisperGgmlValidator.ValidateFile(multilingual) >= WhisperGgmlValidator.MultilingualVocabSize);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}

[Collection(WhisperModelCollection.Name)]
public sealed class WhisperRuntimeTuningIntegrationTests(WhisperModelFixture models, ITestOutputHelper output)
{
    [Fact]
    public async Task Warmup_runs_on_the_cpu_runtime_and_reports_diagnostics()
    {
        string modelPath = await models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions { ModelPath = modelPath, LazyLoad = false });
        await transcriber.LoadAsync(cts.Token);

        TimeSpan warmup = await transcriber.WarmupAsync(cts.Token);
        WhisperRuntimeDiagnostics diagnostics = transcriber.GetRuntimeDiagnostics();
        output.WriteLine($"ASR runtime: {diagnostics}");

        Assert.True(warmup > TimeSpan.Zero);
        Assert.Equal("Cpu", diagnostics.NativeRuntime);
        Assert.False(diagnostics.EnglishOnlyModel);
        Assert.False(transcriber.IsEnglishOnly);
        Assert.Equal(warmup, diagnostics.Warmup);
        Assert.InRange(diagnostics.DecodeThreads, 1, 4);

        float[] samples = SpeechFixtureLoader.ReadSamples(SpeechFixtureLoader.LoadManifest().Fixtures
            .First(static f => f.Language == "en").File);
        TranscriptionResult result = await transcriber.TranscribeAsync(samples, new TranscriptionOptions("en"), cts.Token);
        Assert.False(string.IsNullOrWhiteSpace(result.Text));

        // After unload the diagnostics describe no model: nothing stale from the released one.
        await transcriber.UnloadAsync(cts.Token);
        WhisperRuntimeDiagnostics unloaded = transcriber.GetRuntimeDiagnostics();
        Assert.Null(unloaded.Warmup);
        Assert.False(unloaded.EnglishOnlyModel);
    }
}
