using System.Globalization;
using System.Text;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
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

        // Explicitly opt into AutoScaleAudioContext=true (min 256): WhisperTranscriberOptions currently
        // defaults to AutoScaleAudioContext=false (full 1500-step context), which misses AC4 on CPU;
        // flipping the engine default is tracked as follow-up item LC-22b.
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
        (string wavPath, TimeSpan duration, _, string sourceScript) = LongSpeechFixtureBuilder.WriteLongEnglishSpeechWav(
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

        HashSet<string> sourceRepeatedWords = FindConsecutiveRepeatedWords(NormalizeWordsIndependent(sourceScript));

        int softCommitBoundaries = 0;
        for (int i = 1; i < run.Finals.Count; i++)
        {
            // A soft-commit continuation starts right where the prior soft-commit ended (no >= 500 ms VAD silence gap).
            TimeSpan gap = run.Finals[i].StartOffset - run.Finals[i - 1].EndOffset;
            if (gap <= TimeSpan.FromMilliseconds(200))
            {
                softCommitBoundaries++;
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"LongSpeech ({duration.TotalSeconds:F1} s): finals={run.Finals.Count}, softCommitBoundaries={softCommitBoundaries}, decodes={run.TranscribeCallCount}, droppedFinals={run.Metrics.DroppedFinalSegments}"));

        Assert.True(
            run.Finals.Count >= 2,
            $"Expected continuous {duration.TotalSeconds:F1} s speech to soft-commit into multiple finals, got {run.Finals.Count}.");
        Assert.True(
            softCommitBoundaries >= 1,
            $"Expected at least one soft-commit boundary without a VAD silence split, got {softCommitBoundaries}.");
        Assert.Equal(0, run.Metrics.DroppedFinalSegments);
        Assert.DoesNotContain(run.States, static s => s.Status == CaptionPipelineStatus.Error);

        // Independent (non-circular) boundary duplicate check: does not call BoundaryDedup.RemoveOverlap.
        // BoundaryDedup intentionally requires k >= 2 words for word-spaced languages (LC-8), while acoustic
        // fallback cuts without token timestamps can still leave an occasional 1-word overlap; fail hard on
        // any k >= 2 phrase duplicate and record any unrepeated k == 1 overlap in test output for visibility.
        int singleWordOverlaps = 0;
        for (int i = 1; i < run.Finals.Count; i++)
        {
            string previous = run.Finals[i - 1].SourceText;
            string current = run.Finals[i].SourceText;
            string[] prevWords = NormalizeWordsIndependent(previous);
            string[] currWords = NormalizeWordsIndependent(current);

            int overlap = FindLongestTailHeadOverlap(prevWords, currWords);
            if (overlap >= 2)
            {
                string duplicatedPhrase = string.Join(' ', currWords.Take(overlap));
                Assert.Fail(
                    $"Boundary duplicate of {overlap} words ('{duplicatedPhrase}') between final #{i} ('{previous}') and final #{i + 1} ('{current}').");
            }

            if (overlap == 1 && !sourceRepeatedWords.Contains(currWords[0]))
            {
                singleWordOverlaps++;
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"Note: 1-word acoustic-cut overlap ('{currWords[0]}') between final #{i} and #{i + 1} (BoundaryDedup minOverlap=2).");
            }
        }

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"LongSpeech boundary check: multiWordDuplicates=0, singleWordAcousticCutOverlaps={singleWordOverlaps}"));
    }

    [Fact]
    public async Task Silence_tone_and_noise_produce_zero_captions()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        using var tempDir = new TempDirectory("subfloat-e2e-nonspeech-");
        string silencePath = tempDir.Combine("silence.wav");
        string quietNoisePath = tempDir.Combine("quiet_noise.wav");
        string tonePath = tempDir.Combine("tone_440hz.wav");
        string loudNoisePath = tempDir.Combine("loud_noise.wav");

        using (FileStream fs = File.Create(silencePath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, SpeechFixtureLoader.CreateSilence(TimeSpan.FromSeconds(2)));
        }

        using (FileStream fs = File.Create(quietNoisePath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, SpeechFixtureLoader.CreateWhiteNoise(TimeSpan.FromSeconds(2), amplitude: 0.008f));
        }

        // Prepend 300 ms silence before the 440 Hz tone and loud noise burst so VAD's adaptive noise floor stays low,
        // genuinely opening a segment and exercising WhisperTranscriber + HallucinationFilter end-to-end.
        using (FileStream fs = File.Create(tonePath))
        {
            float[] signal = PrependAndAppendSilence(
                SpeechFixtureLoader.CreateSineTone(440.0, TimeSpan.FromSeconds(2), amplitude: 0.2f),
                leadMs: 300,
                trailMs: 600);
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, signal);
        }

        using (FileStream fs = File.Create(loudNoisePath))
        {
            float[] signal = PrependAndAppendSilence(
                SpeechFixtureLoader.CreateWhiteNoise(TimeSpan.FromSeconds(2), amplitude: 0.25f, seed: 22042),
                leadMs: 300,
                trailMs: 600);
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, signal);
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

        StreamingRunResult quietNoiseRun = await StreamingPipelineRunner.RunWavAsync(
            quietNoisePath,
            transcriber,
            sourceLanguage: "en",
            speed: double.PositiveInfinity,
            timeout.Token);

        StreamingRunResult toneRun = await StreamingPipelineRunner.RunWavAsync(
            tonePath,
            transcriber,
            sourceLanguage: "en",
            speed: double.PositiveInfinity,
            timeout.Token);

        StreamingRunResult loudNoiseRun = await StreamingPipelineRunner.RunWavAsync(
            loudNoisePath,
            transcriber,
            sourceLanguage: "en",
            speed: double.PositiveInfinity,
            timeout.Token);

        TestContext.Current.TestOutputHelper?.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"NonSpeech calls: silence={silenceRun.TranscribeCallCount}, quietNoise={quietNoiseRun.TranscribeCallCount}, tone440={toneRun.TranscribeCallCount}, loudNoise={loudNoiseRun.TranscribeCallCount}"));

        Assert.Empty(silenceRun.Finals);
        Assert.Null(silenceRun.FirstPartialElapsedFromStart);
        Assert.Equal(0, silenceRun.TranscribeCallCount);

        Assert.Empty(quietNoiseRun.Finals);
        Assert.Null(quietNoiseRun.FirstPartialElapsedFromStart);

        Assert.True(toneRun.TranscribeCallCount > 0, "Expected 440 Hz tone burst to open VAD and reach the decoder.");
        Assert.Empty(toneRun.Finals);
        Assert.Null(toneRun.FirstPartialElapsedFromStart);

        Assert.True(loudNoiseRun.TranscribeCallCount > 0, "Expected loud white-noise burst to open VAD and reach the decoder.");
        Assert.Empty(loudNoiseRun.Finals);
        Assert.Null(loudNoiseRun.FirstPartialElapsedFromStart);
    }

    [Fact]
    public async Task Unloading_transcriber_after_streaming_run_releases_model_state()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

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
            LazyLoad = false,
        });

        await transcriber.LoadAsync(timeout.Token);
        Assert.True(transcriber.IsLoaded);

        StreamingRunResult run = await StreamingPipelineRunner.RunWavAsync(
            wavPath,
            transcriber,
            sourceLanguage: entry.Language,
            speed: double.PositiveInfinity,
            timeout.Token);
        Assert.NotEmpty(run.Finals);
        Assert.True(transcriber.IsLoaded);

        await transcriber.UnloadAsync(timeout.Token);
        Assert.False(transcriber.IsLoaded);
        Assert.Null(transcriber.LoadedModelPath);
    }

    private static float[] PrependAndAppendSilence(float[] core, int leadMs, int trailMs)
    {
        int leadSamples = leadMs * AudioFormat.CaptionSampleRate / 1000;
        int trailSamples = trailMs * AudioFormat.CaptionSampleRate / 1000;
        var combined = new float[leadSamples + core.Length + trailSamples];
        core.AsSpan().CopyTo(combined.AsSpan(leadSamples));
        return combined;
    }

    private static string[] NormalizeWordsIndependent(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        string decomposed = text.Normalize(NormalizationForm.FormD);
        var words = new List<string>();
        var current = new StringBuilder();

        foreach (char ch in decomposed)
        {
            UnicodeCategory category = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (category == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (char.IsLetterOrDigit(ch))
            {
                char folded = ch is 'đ' or 'Đ' ? 'd' : char.ToLowerInvariant(ch);
                current.Append(folded);
            }
            else if (ch is '\'' or '\u2019')
            {
                // Keep apostrophe inside contractions without splitting words.
            }
            else if (current.Length > 0)
            {
                words.Add(current.ToString());
                current.Clear();
            }
        }

        if (current.Length > 0)
        {
            words.Add(current.ToString());
        }

        return [.. words];
    }

    private static HashSet<string> FindConsecutiveRepeatedWords(string[] words)
    {
        var repeated = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < words.Length; i++)
        {
            if (string.Equals(words[i - 1], words[i], StringComparison.Ordinal))
            {
                repeated.Add(words[i]);
            }
        }

        return repeated;
    }

    private static int FindLongestTailHeadOverlap(string[] prevWords, string[] currWords)
    {
        int maxPossible = Math.Min(prevWords.Length, currWords.Length);
        for (int k = maxPossible; k >= 1; k--)
        {
            bool matches = true;
            int prevOffset = prevWords.Length - k;
            for (int j = 0; j < k; j++)
            {
                if (!string.Equals(prevWords[prevOffset + j], currWords[j], StringComparison.Ordinal))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                return k;
            }
        }

        return 0;
    }
}
