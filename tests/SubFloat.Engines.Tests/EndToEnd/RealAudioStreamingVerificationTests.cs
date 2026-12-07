using System.Diagnostics;
using System.Globalization;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Fixtures;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Tests.Support;
using SubFloat.Engines.Transcription;
using Xunit;

namespace SubFloat.Engines.Tests.EndToEnd;

/// <summary>
/// Cross-platform (Linux + Windows) real-model verification of the real FLEURS 3-clip human speech WER,
/// WavTapAudioSource dump fidelity, and continuous 4-minute music-bed streaming through the real
/// AudioResampler + SherpaOnnxStreamingRecognizer + CaptionPipeline + CaptionPresenter path.
/// </summary>
[Trait("Category", "ModelBase")]
[Collection(WhisperModelCollection.Name)]
public sealed class RealAudioStreamingVerificationTests(WhisperModelFixture models, ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Real_fleurs_three_clips_clean_and_music_bed_meet_wer_and_wav_tap_checks()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        string modelDir = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = modelDir });
        await recognizer.LoadAsync(cts.Token);

        (float[] rawSpeech16k, string referenceTranscript, TimeSpan rawDuration) = RealSpeechFixtureAudio.LoadConcatenatedClips(interClipGapMs: 200);
        string[] clipIds = RealSpeechFixtureAudio.LoadManifest().Fixtures.Select(static f => f.Id).ToArray();

        ContinuousMusicBedStream cleanStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            rawSpeech16k, referenceTranscript, clipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.2));
        ContinuousMusicBedStream musicStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            rawSpeech16k, referenceTranscript, clipIds, musicBedRelativeDb: -16.0, introDuration: TimeSpan.FromSeconds(2.0), trailingDuration: TimeSpan.FromSeconds(1.2));

        using var tempDir = new TempDirectory("subfloat-fleurs-verify-");
        string cleanDumpPath = tempDir.Combine("fleurs-clean-tap.wav");
        string musicDumpPath = tempDir.Combine("fleurs-music-tap.wav");

        (double cleanWer, string cleanHyp, TimeSpan cleanTapDuration, float cleanTapPeak) =
            await RunFleursPassAsync(cleanStream, recognizer, cleanDumpPath, cts.Token);
        (double musicWer, string musicHyp, TimeSpan musicTapDuration, float musicTapPeak) =
            await RunFleursPassAsync(musicStream, recognizer, musicDumpPath, cts.Token);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS clean: raw={rawDuration.TotalSeconds:F2}s, WER={cleanWer * 100:F2}%, tap={cleanTapDuration.TotalSeconds:F2}s, peak={cleanTapPeak:F4} | {cleanHyp}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS -16dB music: WER={musicWer * 100:F2}%, tap={musicTapDuration.TotalSeconds:F2}s, peak={musicTapPeak:F4} | {musicHyp}"));

        Assert.True(cleanWer < 0.25, $"Real FLEURS clean WER {cleanWer:P2} exceeded 25%. Hypothesis: {cleanHyp}");
        Assert.True(musicWer < 0.35, $"Real FLEURS -16 dB music-bed WER {musicWer:P2} exceeded 35%. Hypothesis: {musicHyp}");
        Assert.InRange(Math.Abs((cleanTapDuration - cleanStream.TotalDuration).TotalSeconds), 0, 0.25);
        Assert.InRange(Math.Abs((musicTapDuration - musicStream.TotalDuration).TotalSeconds), 0, 0.25);
        Assert.True(cleanTapPeak < 0.999f, $"Clean WAV tap clipped: peak={cleanTapPeak:F4}");
        Assert.True(musicTapPeak < 0.999f, $"Music WAV tap clipped: peak={musicTapPeak:F4}");
    }

    [Fact]
    public async Task Continuous_music_bed_real_streaming_updates_presenter_without_holes()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(6));

        string modelDir = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, cts.Token);
        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = modelDir });
        await recognizer.LoadAsync(cts.Token);

        ContinuousMusicBedStream stream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(60));
        float[] resampled16k = stream.RenderDownsampled16kMono();

        using var tempDir = new TempDirectory("subfloat-music-stream-");
        string wavPath = tempDir.Combine("music-bed.wav");
        await using (FileStream fs = File.Create(wavPath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, resampled16k);
        }

        using var historyDir = new TempDirectory("subfloat-music-hist-");
        var history = new HistoryStore(historyDir.Path, TimeProvider.System, enabled: true);
        var translator = new SimulatedLocalTranslator(TimeSpan.FromMilliseconds(180));
        var options = new CaptionPipelineOptions
        {
            Mode = CaptionMode.Dual,
            CellsPerLine = 42,
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Translator = TranslatorKind.Local,
        };

        await using var source = new FileAudioSource(wavPath, TimeProvider.System, speed: 1.0);
        await using var pipeline = new CaptionPipeline(recognizer, TimeProvider.System, options, localTranslator: translator, history: history);

        var gate = new Lock();
        long startStamp = 0;
        TimeSpan? firstTextAt = null;
        string lastSource = string.Empty;
        string lastTranslation = string.Empty;
        var sourceUpdates = new List<(TimeSpan At, string Text, long Seg0, long Seg1)>();
        var translationUpdateTimes = new List<TimeSpan>();
        var ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        pipeline.StateChanged += state =>
        {
            if (state.Status is CaptionPipelineStatus.SourceEnded or CaptionPipelineStatus.Error)
            {
                ended.TrySetResult();
            }
        };

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startStamp);
            string src = JoinLines(snapshot.SourceLines);
            string tr = JoinNonFallbackLines(snapshot.TranslationLines);
            long seg0 = snapshot.SourceLines.Length > 0 ? snapshot.SourceLines[0].SegmentId : 0;
            long seg1 = snapshot.SourceLines.Length > 1 ? snapshot.SourceLines[1].SegmentId : 0;

            lock (gate)
            {
                if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSource, StringComparison.Ordinal))
                {
                    firstTextAt ??= elapsed;
                    lastSource = src;
                    sourceUpdates.Add((elapsed, src, seg0, seg1));
                }

                if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, lastTranslation, StringComparison.Ordinal))
                {
                    lastTranslation = tr;
                    translationUpdateTimes.Add(elapsed);
                }
            }
        };

        startStamp = Stopwatch.GetTimestamp();
        await pipeline.StartAsync(source, title: "music-bed-verify");
        await ended.Task.WaitAsync(TimeSpan.FromMinutes(2), cts.Token);
        await Task.Delay(TimeSpan.FromMilliseconds(600), cts.Token);
        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(10), cts.Token);

        Assert.NotNull(firstTextAt);
        double firstTextAfterSpeechMs = (firstTextAt!.Value - stream.IntroDuration).TotalMilliseconds;

        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;
        double maxGapMs = 0;
        int holesOver3s = 0;
        var prevUpdate = sourceUpdates[0];
        var bigGaps = new List<string>();
        foreach (var item in sourceUpdates.Skip(1))
        {
            if (item.At > speechEnd)
            {
                break;
            }

            double gapMs = (item.At - prevUpdate.At).TotalMilliseconds;
            if (gapMs > 1_200)
            {
                bigGaps.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"gap={gapMs:F0}ms ({prevUpdate.At.TotalSeconds:F2}s seg=[{prevUpdate.Seg0},{prevUpdate.Seg1}] '{prevUpdate.Text}' -> {item.At.TotalSeconds:F2}s seg=[{item.Seg0},{item.Seg1}] '{item.Text}')"));
            }

            if (gapMs > maxGapMs)
            {
                maxGapMs = gapMs;
            }

            if (gapMs > 3_000)
            {
                holesOver3s++;
            }

            prevUpdate = item;
        }

        double tailGapMs = Math.Max(0, (speechEnd - prevUpdate.At).TotalMilliseconds);
        if (tailGapMs > maxGapMs)
        {
            maxGapMs = tailGapMs;
        }

        if (tailGapMs > 3_000)
        {
            holesOver3s++;
        }

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        SpeechSpan[] finalSpans = finals
            .Where(static f => !string.IsNullOrWhiteSpace(f.SourceText) && f.EndOffset > f.StartOffset)
            .Select(static f => new SpeechSpan(f.StartOffset, f.EndOffset))
            .ToArray();
        SpeechCoverageResult coverage = SpeechCoverage.Measure(stream.SpeechSpans, finalSpans, TimeSpan.FromMilliseconds(500));

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"60s music-bed: firstText={firstTextAfterSpeechMs:F0}ms, maxGap={maxGapMs:F0}ms, holes>3s={holesOver3s}, srcUpdates={sourceUpdates.Count}, trUpdates={translationUpdateTimes.Count}, finals={finals.Count}, coverage={coverage.Ratio * 100:F2}%, longestCovGap={coverage.LongestGap.TotalMilliseconds:F0}ms"));
        foreach (string g in bigGaps.Take(10))
        {
            output.WriteLine("  BIG GAP: " + g);
        }

        foreach (HistoryEntry f in finals)
        {
            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"  FINAL [{f.StartOffset.TotalSeconds:F2}..{f.EndOffset.TotalSeconds:F2}s]: {f.SourceText}"));
        }

        Assert.True(firstTextAfterSpeechMs <= 1_000, $"First text {firstTextAfterSpeechMs:F0} ms > 1000 ms.");
        Assert.True(maxGapMs <= 1_500, $"Max source update gap {maxGapMs:F0} ms > 1500 ms.");
        Assert.Equal(0, holesOver3s);
        Assert.True(coverage.Ratio >= 0.95, $"Coverage {coverage.Ratio:P2} < 95%.");
        Assert.True(translationUpdateTimes.Count >= 10, $"Expected continuous translations, got only {translationUpdateTimes.Count}.");
    }

    private static async Task<(double Wer, string Hypothesis, TimeSpan TapDuration, float TapPeak)> RunFleursPassAsync(
        ContinuousMusicBedStream stream,
        SherpaOnnxStreamingRecognizer recognizer,
        string wavTapPath,
        CancellationToken cancellationToken)
    {
        float[] mono16k = stream.RenderDownsampled16kMono();
        using var tempDir = new TempDirectory("subfloat-fleurs-src-");
        string srcPath = tempDir.Combine("input.wav");
        await using (FileStream fs = File.Create(srcPath))
        {
            WavWriter.Write(fs, AudioFormat.Caption, WavEncoding.Pcm16, mono16k);
        }

        using var historyDir = new TempDirectory("subfloat-fleurs-hist-");
        var history = new HistoryStore(historyDir.Path, TimeProvider.System, enabled: true);

        await using var fileSource = new FileAudioSource(srcPath, TimeProvider.System, speed: 4.0);
        await using var tapSource = new WavTapAudioSource(fileSource, wavTapPath);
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

        await pipeline.StartAsync(tapSource, "fleurs");
        await ended.Task.WaitAsync(TimeSpan.FromSeconds(90), cancellationToken);
        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        await tapSource.DisposeAsync();

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        string hypothesis = string.Join(' ', finals.Select(static f => f.SourceText));
        double wer = SpeechFixtureLoader.ComputeWordErrorRate(stream.Transcript, hypothesis);

        Assert.True(File.Exists(tapSource.ActualOutputPath), "WavTapAudioSource did not create output WAV.");
        await using FileStream tapFs = File.OpenRead(tapSource.ActualOutputPath);
        var reader = new WavReader(tapFs);
        Assert.Equal(AudioFormat.Caption, reader.Format);
        Assert.Equal(WavEncoding.Pcm16, reader.Encoding);
        var samples = new float[checked((int)reader.FrameCount)];
        int read = reader.ReadFrames(samples);
        Assert.Equal(samples.Length, read);

        float peak = 0f;
        for (int i = 0; i < samples.Length; i++)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > peak)
            {
                peak = abs;
            }
        }

        return (wer, hypothesis, TimeSpan.FromSeconds((double)samples.Length / AudioFormat.CaptionSampleRate), peak);
    }

    private static string JoinLines(System.Collections.Immutable.ImmutableArray<CaptionLine> lines)
    {
        if (lines.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        return string.Join(" | ", lines.Where(static l => !l.IsEmpty).Select(static l => l.Text));
    }

    private static string JoinNonFallbackLines(System.Collections.Immutable.ImmutableArray<CaptionLine> lines)
    {
        if (lines.IsDefaultOrEmpty)
        {
            return string.Empty;
        }

        return string.Join(" | ", lines.Where(static l => !l.IsEmpty && !l.IsSourceFallback).Select(static l => l.Text));
    }

    private sealed class SimulatedLocalTranslator(TimeSpan delay) : ITranslator
    {
        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Local, canAffordPartials: true, maxConcurrency: 1);

        public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            return TranslationResult.Succeeded($"Bản dịch: {request.SourceText}");
        }
    }
}
