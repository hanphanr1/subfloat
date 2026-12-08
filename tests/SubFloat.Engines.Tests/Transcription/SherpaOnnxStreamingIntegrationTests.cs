using System.Diagnostics;
using SubFloat.Core.Catalog;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Engines.Tests.EndToEnd;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Transcription;
using Xunit;

namespace SubFloat.Engines.Tests.Transcription;

/// <summary>The real sherpa-onnx runtime and the pinned streaming English pack, end to end.</summary>
[Collection(WhisperModelCollection.Name)]
public sealed class SherpaOnnxStreamingIntegrationTests(WhisperModelFixture models, ITestOutputHelper output)
{
    // 20 ms, the pipeline's VAD chunk.
    private const int FrameSamples = 320;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task English_fixtures_stream_incrementally_within_the_wer_bound()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));
        string directory = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);

        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = directory });
        await recognizer.LoadAsync(cts.Token);

        // Measured on Linux x64 (1 thread): weather 0.16, kitchen 0.00, library 0.11, pauses 0.00; corpus 0.074 (7/95),
        // RTF 0.13-0.14, first partial 860-880 ms after the onset. LibriSpeech-trained, so it splits compounds
        // ("every one", "to morrow") and writes no digits. Bounds add a margin for other CPUs.
        const double MaxFixtureWer = 0.25;
        const double MaxCorpusWer = 0.12;
        int errors = 0;
        int words = 0;
        foreach (SpeechFixtureEntry fixture in SpeechFixtureLoader.LoadManifest().Fixtures.Where(static f => f.Language == "en"))
        {
            float[] samples = SpeechFixtureLoader.ReadSamples(fixture.File);
            using IStreamingRecognizerSession session = recognizer.CreateSession();
            int updates = 0;
            string last = string.Empty;
            double? firstPartialMs = null;
            var decode = new Stopwatch();
            for (int offset = 0; offset < samples.Length; offset += FrameSamples)
            {
                decode.Start();
                bool decoded = session.Accept(samples.AsSpan(offset, Math.Min(FrameSamples, samples.Length - offset)));
                string text = decoded ? session.ReadText() : last;
                decode.Stop();
                if (!string.Equals(text, last, StringComparison.Ordinal))
                {
                    updates++;
                    firstPartialMs ??= (offset + FrameSamples) * 1000.0 / 16_000 - fixture.SpeechOnsetMs;
                    last = text;
                }
            }

            session.Flush();
            string final = StreamingCaptionText.Format(session.ReadText(), sentenceStart: true, endSentence: true);
            (int fixtureErrors, int fixtureWords) = SpeechFixtureLoader.ComputeWordErrors(fixture.Text, final);
            double wer = (double)fixtureErrors / fixtureWords;
            double rtf = decode.Elapsed.TotalMilliseconds / fixture.DurationMs;
            errors += fixtureErrors;
            words += fixtureWords;
            output.WriteLine($"{fixture.Id}: WER {wer:F3}, RTF {rtf:F3}, first partial {firstPartialMs:F0} ms after onset, {updates} updates | {final}");

            Assert.True(wer <= MaxFixtureWer, $"{fixture.Id}: WER {wer:F3} > {MaxFixtureWer}. Text: {final}");
            Assert.True(updates >= 5, $"{fixture.Id}: only {updates} partial updates; streaming should update every chunk.");
            Assert.True(firstPartialMs is <= 1_000.0, $"{fixture.Id}: first partial {firstPartialMs} ms after the speech onset.");
            Assert.True(rtf < 1.0, $"{fixture.Id}: decoding slower than real time (RTF {rtf:F3}).");
        }

        double corpus = (double)errors / words;
        output.WriteLine($"corpus WER {corpus:F3} ({errors}/{words})");
        Assert.True(corpus <= MaxCorpusWer, $"Corpus WER {corpus:F3} > {MaxCorpusWer}.");

        await recognizer.UnloadAsync(cts.Token);
        Assert.False(recognizer.IsLoaded);
        Assert.Equal(0, recognizer.OpenSessions);
    }

    [Fact]
    public async Task A_pack_under_a_non_ascii_folder_loads_and_recognizes()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));
        string source = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);

        // A Windows profile folder named Nguyễn: the native side must receive the path as UTF-8.
        using var temp = new TempDirectory("subfloat-utf8-");
        string directory = Directory.CreateDirectory(Path.Combine(temp.Path, "tiếng-việt-Nguyễn")).FullName;
        foreach (string file in Directory.EnumerateFiles(source))
        {
            if (!Path.GetFileName(file).StartsWith('.'))
            {
                File.Copy(file, Path.Combine(directory, Path.GetFileName(file)));
            }
        }

        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = directory });
        await recognizer.LoadAsync(cts.Token);
        Assert.True(File.Exists(Path.Combine(directory, "bpe.vocab")), "Expected Giga pack to generate/contain bpe.vocab under the non-ASCII path.");
        output.WriteLine(recognizer.Describe());
        SpeechFixtureEntry fixture = SpeechFixtureLoader.LoadManifest().Fixtures.Single(static f => f.Id == "en_pauses_segments");
        var result = await recognizer.TranscribeAsync(
            SpeechFixtureLoader.ReadSamples(fixture.File), new SubFloat.Core.Transcription.TranscriptionOptions("en"), cts.Token);

        output.WriteLine(result.Text);
        Assert.True(SpeechFixtureLoader.ComputeWordErrorRate(fixture.Text, result.Text) <= 0.30, result.Text);
    }

    [Fact]
    public async Task The_pipeline_streams_english_runs_and_releases_the_session_on_stop()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));
        string directory = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = directory });
        await recognizer.LoadAsync(cts.Token);
        SpeechFixtureEntry fixture = SpeechFixtureLoader.LoadManifest().Fixtures.Single(static f => f.Id == "en_pauses_segments");

        using var historyDir = new TempDirectory("subfloat-sherpa-hist-");
        var history = new HistoryStore(historyDir.Path, TimeProvider.System, enabled: true);
        string wav = Path.Combine(SpeechFixtureLoader.ResolveSpeechDirectory(), fixture.File);
        await using var source = new SubFloat.Core.Pipeline.FileAudioSource(wav, TimeProvider.System, 2.0);
        await using var pipeline = new CaptionPipeline(
            recognizer,
            TimeProvider.System,
            new CaptionPipelineOptions { Mode = CaptionMode.Source, SourceLanguage = "en", TargetLanguage = "vi" },
            history: history);
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.StateChanged += state =>
        {
            if (state.Status is CaptionPipelineStatus.SourceEnded or CaptionPipelineStatus.Error)
            {
                ended.TrySetResult();
            }
        };

        await pipeline.StartAsync(source, fixture.Id);
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(60), cts.Token);
        Assert.Equal(CaptionPipelineStatus.SourceEnded, pipeline.State.Status);
        Assert.Equal(1, recognizer.OpenSessions);

        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);
        Assert.Equal(0, recognizer.OpenSessions);

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        string text = string.Join(' ', finals.Select(static f => f.SourceText));
        output.WriteLine($"{finals.Count} finals: {text}");
        Assert.InRange(finals.Count, 2, 4);
        Assert.True(SpeechFixtureLoader.ComputeWordErrorRate(fixture.Text, text) <= 0.30, text);
        Assert.Equal(0, pipeline.GetMetrics().DroppedAudioFrames);
    }

    [Fact]
    [Trait("Category", "ModelBase")]
    public async Task Two_threads_with_spinning_off_decodes_fleurs_identically_with_bounded_cpu_time()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromSeconds(60));
        string directory = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);

        (float[] samples, _, _, _) = SubFloat.Core.Tests.Fixtures.RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(
            SubFloat.Core.Tests.Fixtures.RealSpeechSuites.Fleurs, interClipGapMs: 200);

        await using var oneThread = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
        {
            ModelDirectory = directory,
            Threads = 1,
            DisableSpinning = true,
        });
        await oneThread.LoadAsync(cts.Token);

        await using var twoThreads = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
        {
            ModelDirectory = directory,
            Threads = 2,
            DisableSpinning = true,
        });
        await twoThreads.LoadAsync(cts.Token);
        Assert.Contains("threads=2 spin=off", twoThreads.Describe(), StringComparison.Ordinal);

        // Warm up both recognizers briefly so first-touch paging does not skew CPU ratio.
        float[] warmup = samples.Length >= 16_000 ? samples[..16_000] : samples;
        _ = DecodeWhole(oneThread, warmup);
        _ = DecodeWhole(twoThreads, warmup);

        (string text1, TimeSpan cpu1) = MeasureDecode(oneThread, samples);
        (string text2, TimeSpan cpu2) = MeasureDecode(twoThreads, samples);

        double cpuRatio = cpu1.TotalMilliseconds > 0 ? cpu2.TotalMilliseconds / cpu1.TotalMilliseconds : 0;
        output.WriteLine($"1T spin=off CPU={cpu1.TotalMilliseconds:F0} ms | 2T spin=off CPU={cpu2.TotalMilliseconds:F0} ms | ratio={cpuRatio:F2}x");
        output.WriteLine($"1T: {text1}");
        output.WriteLine($"2T: {text2}");

        Assert.Equal(text1, text2);
        Assert.True(cpuRatio <= 1.6, $"2T spin-off CPU ratio {cpuRatio:F2}x exceeded 1.6x (1T={cpu1.TotalMilliseconds:F0}ms, 2T={cpu2.TotalMilliseconds:F0}ms).");
    }

    private static (string Text, TimeSpan CpuTime) MeasureDecode(SherpaOnnxStreamingRecognizer recognizer, float[] samples)
    {
        using Process process = Process.GetCurrentProcess();
        TimeSpan before = process.TotalProcessorTime;
        string text = DecodeWhole(recognizer, samples);
        TimeSpan after = process.TotalProcessorTime;
        return (text, after - before);
    }

    private static string DecodeWhole(SherpaOnnxStreamingRecognizer recognizer, float[] samples)
    {
        using IStreamingRecognizerSession session = recognizer.CreateSession();
        for (int offset = 0; offset < samples.Length; offset += FrameSamples)
        {
            session.Accept(samples.AsSpan(offset, Math.Min(FrameSamples, samples.Length - offset)));
        }

        session.Flush();
        return StreamingCaptionText.Format(session.ReadText(), sentenceStart: true, endSentence: true);
    }
}
