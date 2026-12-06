using System.Diagnostics;
using SubFloat.Core.Audio;
using SubFloat.Core.Text;
using SubFloat.Core.Transcription;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Transcription;
using Xunit;

namespace SubFloat.Engines.Tests.Transcription;

[Collection(WhisperModelCollection.Name)]
public sealed class WhisperTranscriberIntegrationTests
{
    private readonly WhisperModelFixture _models;
    private readonly ITestOutputHelper _output;

    public WhisperTranscriberIntegrationTests(WhisperModelFixture models, ITestOutputHelper output)
    {
        _models = models;
        _output = output;
    }

    [Fact]
    public async Task English_fixtures_with_tiny_meet_wer_threshold()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(90));

        SpeechFixtureManifest manifest = SpeechFixtureLoader.LoadManifest();
        List<SpeechFixtureEntry> englishFixtures = manifest.Fixtures
            .Where(static f => string.Equals(f.Language, "en", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(englishFixtures);

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
        });

        // Measured on Linux x64 CPU with whisper-tiny (ggml-tiny.bin, Temperature=0, TemperatureInc=0):
        //   en_weather_forecast : WER = 0.0800 (2/25: "afternoon" -> "after noon")
        //   en_kitchen_recipe   : WER = 0.0370 (1/27: "twenty" -> "20")
        //   en_library_schedule : WER = 0.0357 (1/28: "The" -> "A")
        //   en_pauses_segments  : WER = 0.1333 (2/15: "indoors" -> "in doors")
        //   Corpus combined     : WER = 0.0632 (6/95)
        // Thresholds = measured + ~0.04..0.05 margin for cross-CPU/SIMD float rounding stability.
        const double MaxFixtureWerThreshold = 0.18;
        const double MaxCorpusWerThreshold = 0.10;

        int totalErrors = 0;
        int totalRefWords = 0;
        double maxMeasuredWer = 0;
        foreach (SpeechFixtureEntry fixture in englishFixtures)
        {
            float[] samples = SpeechFixtureLoader.ReadSamples(fixture.File);
            var sw = Stopwatch.StartNew();
            TranscriptionResult result = await transcriber.TranscribeAsync(
                samples,
                new TranscriptionOptions(Language: "en"),
                cts.Token);
            sw.Stop();

            (int errors, int refWords) = SpeechFixtureLoader.ComputeWordErrors(fixture.Text, result.Text);
            double wer = refWords > 0 ? (double)errors / refWords : 0.0;
            totalErrors += errors;
            totalRefWords += refWords;
            maxMeasuredWer = Math.Max(maxMeasuredWer, wer);

            _output.WriteLine(
                $"[tiny/en] {fixture.Id}: WER={wer:P2} ({errors}/{refWords}, {wer:F4}), decode={sw.ElapsedMilliseconds} ms, audio={fixture.DurationMs} ms, text=\"{result.Text}\"");

            Assert.Equal("en", result.Language);
            Assert.NotNull(result.Duration);
            Assert.True(
                wer <= MaxFixtureWerThreshold,
                $"Fixture '{fixture.Id}' WER {wer:F4} exceeded threshold {MaxFixtureWerThreshold:F4}. Text: \"{result.Text}\"");
        }

        double corpusWer = (double)totalErrors / totalRefWords;
        _output.WriteLine(
            $"[tiny/en] Corpus WER={corpusWer:P2} ({totalErrors}/{totalRefWords}, {corpusWer:F4}), max fixture WER={maxMeasuredWer:F4}");
        Assert.True(
            corpusWer <= MaxCorpusWerThreshold,
            $"Corpus English WER {corpusWer:F4} exceeded threshold {MaxCorpusWerThreshold:F4}.");
    }

    [Fact]
    public async Task Silence_tone_and_noise_are_empty_after_hallucination_filter()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(90));

        var filter = new HallucinationFilter();

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
        });

        var cases = new (string Name, float[] Samples, bool StationaryNoiseFloor)[]
        {
            ("silence-2s", SpeechFixtureLoader.CreateSilence(TimeSpan.FromSeconds(2)), true),
            ("tone-440hz-2s", SpeechFixtureLoader.CreateSineTone(440.0, TimeSpan.FromSeconds(2), amplitude: 0.2f), true),
            ("white-noise-2s", SpeechFixtureLoader.CreateWhiteNoise(TimeSpan.FromSeconds(2), amplitude: 0.05f, seed: 19042), true),
        };

        foreach ((string name, float[] samples, bool stationaryNoiseFloor) in cases)
        {
            var sw = Stopwatch.StartNew();
            TranscriptionResult result = await transcriber.TranscribeAsync(
                samples,
                new TranscriptionOptions(Language: "en"),
                cts.Token);
            sw.Stop();

            float rms = SpeechFixtureLoader.ComputeRms(samples);
            float noiseFloor = stationaryNoiseFloor ? rms : 0.001f;
            HallucinationFilterResult filtered = filter.Evaluate(result.Text, result.Language ?? "en", rms, noiseFloor);

            _output.WriteLine(
                $"[tiny/non-speech] {name}: decode={sw.ElapsedMilliseconds} ms, raw=\"{result.Text}\", filtered=\"{filtered.CleanedText}\", reason={filtered.Reason}");

            Assert.True(
                filtered.IsHallucination,
                $"Expected '{name}' to be empty after HallucinationFilter, but got raw=\"{result.Text}\" -> cleaned=\"{filtered.CleanedText}\".");
            Assert.Equal(string.Empty, filtered.CleanedText);
        }
    }

    [Fact]
    public async Task Language_auto_detect_distinguishes_english_and_vietnamese()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(90));

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
        });

        float[] enSamples = SpeechFixtureLoader.ReadSamples("en_weather_forecast.wav");
        float[] viSamples = SpeechFixtureLoader.ReadSamples("vi_morning_market.wav");

        TranscriptionResult enResult = await transcriber.TranscribeAsync(
            enSamples,
            new TranscriptionOptions(Language: null),
            cts.Token);

        TranscriptionResult viResult = await transcriber.TranscribeAsync(
            viSamples,
            new TranscriptionOptions(Language: "auto"),
            cts.Token);

        _output.WriteLine($"[tiny/auto] en_weather_forecast -> lang={enResult.Language}, text=\"{enResult.Text}\"");
        _output.WriteLine($"[tiny/auto] vi_morning_market -> lang={viResult.Language}, text=\"{viResult.Text}\"");

        Assert.Equal("en", enResult.Language);
        Assert.Equal("vi", viResult.Language);
    }

    [Fact]
    public async Task Cancel_during_decode_returns_promptly_and_leaves_instance_reusable()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        overallCts.CancelAfter(TimeSpan.FromSeconds(45));

        // Single thread makes a 10.5 s utterance take longer so mid-decode cancellation is reliably exercised.
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = 1,
        });

        await transcriber.LoadAsync(overallCts.Token);

        float[] longSamples = SpeechFixtureLoader.ReadSamples("en_weather_forecast.wav");
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
        cancelCts.CancelAfter(TimeSpan.FromMilliseconds(40));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transcriber.TranscribeAsync(longSamples, new TranscriptionOptions(Language: "en"), cancelCts.Token));
        sw.Stop();

        _output.WriteLine($"[tiny/cancel] cancelled decode returned in {sw.ElapsedMilliseconds} ms");
        Assert.True(
            sw.Elapsed < TimeSpan.FromSeconds(5),
            $"Cancelled decode took too long to unwind: {sw.ElapsedMilliseconds} ms.");

        // Instance must remain healthy for a subsequent decode.
        float[] shortWindow = longSamples[..Math.Min(longSamples.Length, AudioFormat.CaptionSampleRate * 3)];
        TranscriptionResult followUp = await transcriber.TranscribeAsync(
            shortWindow,
            new TranscriptionOptions(Language: "en"),
            overallCts.Token);
        Assert.False(string.IsNullOrWhiteSpace(followUp.Text));
        _output.WriteLine($"[tiny/cancel] follow-up decode succeeded: \"{followUp.Text}\"");

        // Disposing while a decode is in flight cancels cleanly and releases the native handle without deadlock.
        Task<TranscriptionResult> inFlight = transcriber.TranscribeAsync(
            longSamples,
            new TranscriptionOptions(Language: "en"),
            overallCts.Token);
        await Task.Delay(30, overallCts.Token);
        await transcriber.DisposeAsync();
        Exception disposeError = await Assert.ThrowsAnyAsync<Exception>(() => inFlight);
        Assert.True(
            disposeError is ObjectDisposedException or OperationCanceledException,
            $"Expected ObjectDisposedException or OperationCanceledException, got {disposeError.GetType().Name}.");
        Assert.False(transcriber.IsLoaded);
    }

    [Fact]
    public async Task Cancel_mid_encoder_unwinds_safely_and_leaves_instance_reusable()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        overallCts.CancelAfter(TimeSpan.FromSeconds(60));

        // Single thread makes a 10.5 s utterance's encoder pass take ~1.5-3.5 s so cancelling at 250 ms lands mid-encoder.
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = 1,
        });

        await transcriber.LoadAsync(overallCts.Token);

        float[] longSamples = SpeechFixtureLoader.ReadSamples("en_weather_forecast.wav");
        // Warm up once on a short slice so JIT and native caches are warm before timing mid-encoder cancellation.
        _ = await transcriber.TranscribeAsync(
            longSamples.AsMemory(0, AudioFormat.CaptionSampleRate),
            new TranscriptionOptions(Language: "en"),
            overallCts.Token);

        const int CancelOffsetMs = 250;
        using var cancelCts = CancellationTokenSource.CreateLinkedTokenSource(overallCts.Token);
        cancelCts.CancelAfter(TimeSpan.FromMilliseconds(CancelOffsetMs));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => transcriber.TranscribeAsync(longSamples, new TranscriptionOptions(Language: "en"), cancelCts.Token));
        sw.Stop();

        double unwindMs = Math.Max(0, sw.Elapsed.TotalMilliseconds - CancelOffsetMs);
        _output.WriteLine(
            $"[tiny/cancel-mid-encoder] cancelAt={CancelOffsetMs} ms, total={sw.ElapsedMilliseconds} ms, unwind={unwindMs:F0} ms");

        // Whisper.cpp checks abort_callback between decoder tokens and before encoder_begin, so mid-encoder
        // cancel completes after the active encoder pass (~1-4 s on 1 thread, bounded generously for CI load).
        Assert.True(
            sw.Elapsed < TimeSpan.FromSeconds(15),
            $"Mid-encoder cancel took too long to unwind: {sw.ElapsedMilliseconds} ms.");

        float[] shortWindow = longSamples[..Math.Min(longSamples.Length, AudioFormat.CaptionSampleRate * 3)];
        TranscriptionResult followUp = await transcriber.TranscribeAsync(
            shortWindow,
            new TranscriptionOptions(Language: "en"),
            overallCts.Token);
        Assert.False(string.IsNullOrWhiteSpace(followUp.Text));
        _output.WriteLine($"[tiny/cancel-mid-encoder] follow-up decode succeeded: \"{followUp.Text}\"");
    }

    [Fact]
    public async Task UnloadAsync_with_cancel_in_flight_cancels_active_decode_and_releases_model()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var overallCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        overallCts.CancelAfter(TimeSpan.FromSeconds(60));

        float[] longSamples = SpeechFixtureLoader.ReadSamples("en_weather_forecast.wav");

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            Threads = 1,
            LazyLoad = true,
        });

        await transcriber.LoadAsync(overallCts.Token);
        Assert.True(transcriber.IsLoaded);

        Task<TranscriptionResult> inFlight = transcriber.TranscribeAsync(
            longSamples,
            new TranscriptionOptions(Language: "en"),
            overallCts.Token);
        await Task.Delay(30, overallCts.Token);

        var sw = Stopwatch.StartNew();
        await transcriber.UnloadAsync(cancelInFlight: true, overallCts.Token);
        sw.Stop();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => inFlight);
        Assert.False(transcriber.IsLoaded);
        Assert.Null(transcriber.LoadedModelPath);
        _output.WriteLine($"[tiny/unload-cancel] UnloadAsync(cancelInFlight: true) completed in {sw.ElapsedMilliseconds} ms");

        // Lazy reload still works cleanly after an interrupting unload.
        TranscriptionResult reloaded = await transcriber.TranscribeAsync(
            longSamples.AsMemory(0, AudioFormat.CaptionSampleRate * 3),
            new TranscriptionOptions(Language: "en"),
            overallCts.Token);
        Assert.True(transcriber.IsLoaded);
        Assert.False(string.IsNullOrWhiteSpace(reloaded.Text));
    }

    [Fact]
    public async Task ValidateModelFile_passes_on_real_tiny_model_and_LoadAsync_rejects_crafted_crash_headers()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        var sw = Stopwatch.StartNew();
        WhisperTranscriber.ValidateModelFile(modelPath);
        sw.Stop();
        _output.WriteLine($"[tiny/validate] real ggml-tiny.bin validated in {sw.ElapsedMilliseconds} ms");

        string tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-crafted-load-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            (string Name, Action<string> Write)[] craftedCases =
            [
                ("audio-state-intmax", p => SyntheticGgmlBuilder.WriteModel(p, SyntheticGgmlBuilder.TinyHeader with { NAudioState = int.MaxValue })),
                ("ftype-9999", p => SyntheticGgmlBuilder.WriteModel(p, SyntheticGgmlBuilder.TinyHeader with { FType = 9_999 })),
                ("ftype-4", p => SyntheticGgmlBuilder.WriteModel(p, SyntheticGgmlBuilder.TinyHeader with { FType = 4 })),
                ("ftype-1004", p => SyntheticGgmlBuilder.WriteModel(p, SyntheticGgmlBuilder.TinyHeader with { FType = 1_004 })),
                ("vocab-intmax", p => SyntheticGgmlBuilder.WriteModel(p, SyntheticGgmlBuilder.TinyHeader with { NVocab = int.MaxValue })),
                ("vocab-50300", p => SyntheticGgmlBuilder.WriteModel(p, SyntheticGgmlBuilder.TinyHeader with { NVocab = 50_300 })),
                ("audio-layer-100000", p => SyntheticGgmlBuilder.WriteModel(p, SyntheticGgmlBuilder.TinyHeader with { NAudioLayer = 100_000 })),
                ("second-tensor-ndims-intmax", p => SyntheticGgmlBuilder.WriteModel(p, tensors:
                [
                    SyntheticGgmlBuilder.DefaultTwoTensors[0],
                    new("encoder.conv1.weight", TensorType: 1, Dimensions: [4, 2], OverrideNDims: int.MaxValue),
                ])),
                ("second-tensor-namelen-intmax", p => SyntheticGgmlBuilder.WriteModel(p, tensors:
                [
                    SyntheticGgmlBuilder.DefaultTwoTensors[0],
                    new("encoder.conv1.weight", TensorType: 1, Dimensions: [4, 2], OverrideNameLen: int.MaxValue),
                ])),
            ];

            await using var transcriber = new WhisperTranscriber();
            foreach ((string name, Action<string> write) in craftedCases)
            {
                string badPath = Path.Combine(tempDir, $"{name}.bin");
                write(badPath);

                WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
                    () => transcriber.LoadAsync(badPath, cts.Token));
                Assert.Equal(WhisperTranscriptionErrorKind.ModelLoadFailed, ex.ErrorKind);
                Assert.False(transcriber.IsLoaded);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Truncated_real_model_fails_with_typed_error()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(30));

        string tempDir = Path.Combine(Path.GetTempPath(), $"subfloat-trunc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            foreach (int truncateBytes in new[] { 64 * 1024, 4 * 1024 * 1024 })
            {
                string truncatedPath = Path.Combine(tempDir, $"ggml-tiny-truncated-{truncateBytes}.bin");
                byte[] prefix = new byte[truncateBytes];
                await using (FileStream src = File.OpenRead(modelPath))
                {
                    await src.ReadExactlyAsync(prefix, cts.Token);
                }

                await File.WriteAllBytesAsync(truncatedPath, prefix, cts.Token);

                await using var transcriber = new WhisperTranscriber();
                WhisperTranscriptionException ex = await Assert.ThrowsAsync<WhisperTranscriptionException>(
                    () => transcriber.LoadAsync(truncatedPath, cts.Token));

                _output.WriteLine($"[tiny/truncated-{truncateBytes}] error={ex.ErrorKind}: {ex.Message}");
                Assert.Equal(WhisperTranscriptionErrorKind.ModelLoadFailed, ex.ErrorKind);
                Assert.False(transcriber.IsLoaded);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Second_decode_concurrent_serialised_access_prompt_and_unload_reload_are_safe()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(90));

        float[] firstSamples = SpeechFixtureLoader.ReadSamples("en_weather_forecast.wav");
        float[] secondSamples = SpeechFixtureLoader.ReadSamples("en_kitchen_recipe.wav");

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            LazyLoad = true,
        });

        Assert.False(transcriber.IsLoaded);

        // Concurrent calls on the same instance must serialise safely without native crashes or state corruption.
        Task<TranscriptionResult> firstTask = transcriber.TranscribeAsync(
            firstSamples,
            new TranscriptionOptions(Language: "en", Prompt: "Weather forecast:"),
            cts.Token);
        Task<TranscriptionResult> secondTask = transcriber.TranscribeAsync(
            secondSamples,
            new TranscriptionOptions(Language: "en"),
            cts.Token);

        TranscriptionResult[] results = await Task.WhenAll(firstTask, secondTask);

        Assert.True(transcriber.IsLoaded);
        Assert.Contains("valley", results[0].Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("carrots", results[1].Text, StringComparison.OrdinalIgnoreCase);
        // No cross-segment context: prompt / text from the first decode must not leak into the second.
        Assert.DoesNotContain("valley", results[1].Text, StringComparison.OrdinalIgnoreCase);

        // Unload releases native handle; subsequent decode lazy-reloads cleanly.
        await transcriber.UnloadAsync(cts.Token);
        Assert.False(transcriber.IsLoaded);
        Assert.Null(transcriber.LoadedModelPath);

        TranscriptionResult afterReload = await transcriber.TranscribeAsync(
            secondSamples,
            new TranscriptionOptions(Language: "en"),
            cts.Token);
        Assert.True(transcriber.IsLoaded);
        Assert.Contains("carrots", afterReload.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Audio_ctx_scaling_effect_on_one_second_window_is_measured_and_recorded()
    {
        string modelPath = await _models.EnsureTinyModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(120));

        SpeechFixtureManifest manifest = SpeechFixtureLoader.LoadManifest();
        SpeechFixtureEntry entry = manifest.Fixtures.First(static f => f.Id == "en_weather_forecast");
        float[] fullSamples = SpeechFixtureLoader.ReadSamples(entry.File);

        int onsetSample = entry.SpeechOnsetMs * AudioFormat.CaptionSampleRate / 1000;
        int oneSecondSamples = AudioFormat.CaptionSampleRate;
        ReadOnlyMemory<float> oneSecondWindow = fullSamples.AsMemory(onsetSample, oneSecondSamples);

        // Explicitly disable auto-scaling and lower MinAudioContextSize to 64 so this comparison test
        // measures unscaled 1500-step context alongside explicit 64/114/256 overrides without clamping.
        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
            AutoScaleAudioContext = false,
            MinAudioContextSize = 64,
        });

        // Warm up model and native runtime before timing.
        _ = await transcriber.TranscribeAsync(oneSecondWindow, new TranscriptionOptions(Language: "en"), cts.Token);

        const int Iterations = 2;
        var fullTimesMs = new List<double>(Iterations);
        var paddedScaledTimesMs = new List<double>(Iterations);
        var wideScaledTimesMs = new List<double>(Iterations);

        TranscriptionResult? fullResult = null;
        TranscriptionResult? paddedResult = null;
        TranscriptionResult? wideResult = null;

        int tightAudioCtx = WhisperAudioContext.Compute(oneSecondSamples, minSteps: 64, paddingSteps: 0);
        int paddedAudioCtx = WhisperAudioContext.Compute(oneSecondSamples, minSteps: 64, paddingSteps: 64);
        int wideAudioCtx = WhisperAudioContext.Compute(oneSecondSamples, minSteps: 64, paddingSteps: 206);

        var sw = Stopwatch.StartNew();
        TranscriptionResult tightResult = await transcriber.TranscribeAsync(
            oneSecondWindow,
            new TranscriptionOptions(Language: "en") { AudioContextSize = tightAudioCtx },
            cts.Token);
        sw.Stop();
        double tightMs = sw.Elapsed.TotalMilliseconds;

        for (int i = 0; i < Iterations; i++)
        {
            sw.Restart();
            fullResult = await transcriber.TranscribeAsync(
                oneSecondWindow,
                new TranscriptionOptions(Language: "en") { AudioContextSize = null },
                cts.Token);
            sw.Stop();
            fullTimesMs.Add(sw.Elapsed.TotalMilliseconds);

            sw.Restart();
            paddedResult = await transcriber.TranscribeAsync(
                oneSecondWindow,
                new TranscriptionOptions(Language: "en") { AudioContextSize = paddedAudioCtx },
                cts.Token);
            sw.Stop();
            paddedScaledTimesMs.Add(sw.Elapsed.TotalMilliseconds);

            sw.Restart();
            wideResult = await transcriber.TranscribeAsync(
                oneSecondWindow,
                new TranscriptionOptions(Language: "en") { AudioContextSize = wideAudioCtx },
                cts.Token);
            sw.Stop();
            wideScaledTimesMs.Add(sw.Elapsed.TotalMilliseconds);
        }

        double medianFull = Median(fullTimesMs);
        double medianPadded = Median(paddedScaledTimesMs);
        double medianWide = Median(wideScaledTimesMs);

        _output.WriteLine($"[tiny/audio_ctx 1.0s window] full (1500): median={medianFull:F1} ms, text=\"{fullResult!.Text}\"");
        _output.WriteLine($"[tiny/audio_ctx 1.0s window] tight ({tightAudioCtx}): single={tightMs:F1} ms ({medianFull / Math.Max(0.1, tightMs):F2}x), text=\"{tightResult.Text}\"");
        _output.WriteLine($"[tiny/audio_ctx 1.0s window] padded ({paddedAudioCtx}): median={medianPadded:F1} ms ({medianFull / Math.Max(0.1, medianPadded):F2}x), text=\"{paddedResult!.Text}\"");
        _output.WriteLine($"[tiny/audio_ctx 1.0s window] wide ({wideAudioCtx}): median={medianWide:F1} ms ({medianFull / Math.Max(0.1, medianWide):F2}x), text=\"{wideResult!.Text}\"");

        Assert.False(string.IsNullOrWhiteSpace(fullResult.Text));
        Assert.False(string.IsNullOrWhiteSpace(paddedResult.Text));
        Assert.False(string.IsNullOrWhiteSpace(wideResult.Text));
    }

    [Fact]
    [Trait("Category", "ModelBase")]
    public async Task Vietnamese_fixtures_with_base_match_at_least_60_percent_keywords()
    {
        string modelPath = await _models.EnsureBaseModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(120));

        var validateSw = Stopwatch.StartNew();
        WhisperTranscriber.ValidateModelFile(modelPath);
        validateSw.Stop();
        _output.WriteLine($"[base/validate] real ggml-base.bin validated in {validateSw.ElapsedMilliseconds} ms");

        SpeechFixtureManifest manifest = SpeechFixtureLoader.LoadManifest();
        List<SpeechFixtureEntry> viFixtures = manifest.Fixtures
            .Where(static f => string.Equals(f.Language, "vi", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(viFixtures);

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
        });

        const double MinKeywordRecall = 0.60;

        foreach (SpeechFixtureEntry fixture in viFixtures)
        {
            float[] samples = SpeechFixtureLoader.ReadSamples(fixture.File);
            var sw = Stopwatch.StartNew();
            TranscriptionResult result = await transcriber.TranscribeAsync(
                samples,
                new TranscriptionOptions(Language: "vi"),
                cts.Token);
            sw.Stop();

            (int matched, int total, double recall, IReadOnlyList<string> missing) =
                SpeechFixtureLoader.ComputeKeywordRecall(fixture.ExpectedKeywords, result.Text);

            _output.WriteLine(
                $"[base/vi] {fixture.Id}: keywords={matched}/{total} ({recall:P1}), decode={sw.ElapsedMilliseconds} ms, missing=[{string.Join(", ", missing)}], text=\"{result.Text}\"");

            Assert.Equal("vi", result.Language);
            Assert.True(
                recall >= MinKeywordRecall,
                $"Fixture '{fixture.Id}' keyword recall {matched}/{total} ({recall:P1}) was below {MinKeywordRecall:P0}. Missing: [{string.Join(", ", missing)}]. Text: \"{result.Text}\"");
        }
    }

    [Fact]
    [Trait("Category", "ModelBase")]
    public async Task Language_auto_detect_with_base_distinguishes_english_and_vietnamese()
    {
        string modelPath = await _models.EnsureBaseModelAsync(TestContext.Current.CancellationToken);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(120));

        await using var transcriber = new WhisperTranscriber(new WhisperTranscriberOptions
        {
            ModelPath = modelPath,
        });

        float[] enSamples = SpeechFixtureLoader.ReadSamples("en_kitchen_recipe.wav");
        float[] viSamples = SpeechFixtureLoader.ReadSamples("vi_train_station.wav");

        TranscriptionResult enResult = await transcriber.TranscribeAsync(
            enSamples,
            new TranscriptionOptions(Language: null),
            cts.Token);
        TranscriptionResult viResult = await transcriber.TranscribeAsync(
            viSamples,
            new TranscriptionOptions(Language: "auto"),
            cts.Token);

        _output.WriteLine($"[base/auto] en_kitchen_recipe -> lang={enResult.Language}, text=\"{enResult.Text}\"");
        _output.WriteLine($"[base/auto] vi_train_station -> lang={viResult.Language}, text=\"{viResult.Text}\"");

        Assert.Equal("en", enResult.Language);
        Assert.Equal("vi", viResult.Language);
    }

    private static double Median(List<double> values)
    {
        double[] sorted = [.. values];
        Array.Sort(sorted);
        int mid = sorted.Length / 2;
        return sorted.Length % 2 == 1
            ? sorted[mid]
            : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }
}
