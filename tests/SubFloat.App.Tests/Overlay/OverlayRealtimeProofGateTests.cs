using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Controller.Runtime;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Setup;
using SubFloat.App.Features.Shell;
using SubFloat.App.Tests.Audio;
using SubFloat.Audio.Windows;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.History;
using SubFloat.Core.Localization;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Fixtures;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Memory;
using SubFloat.Engines.Transcription;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.App.Tests.Overlay;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class OverlayRealtimeGateCollection : ICollectionFixture<OverlayRealtimeGateFixture>
{
    public const string Name = "OverlayRealtimeGate";
}

/// <summary>
/// Mandatory Windows CI proof gate executed at the OVERLAY level (<see cref="CaptionOverlayViewModel"/>) with the
/// real capture resampler (<see cref="LoopbackAudioSource"/>), real streaming recognizer
/// (<see cref="SherpaOnnxStreamingRecognizer"/>), real local translator (<see cref="OpusMtTranslator"/>),
/// real <see cref="CaptionPipeline"/>, real <see cref="CaptionPresenter"/>, and real <see cref="AppController"/>.
/// </summary>
[Trait("Category", "OverlayRealtimeGate")]
[Collection(OverlayRealtimeGateCollection.Name)]
public sealed class OverlayRealtimeProofGateTests(OverlayRealtimeGateFixture reportFixture, ITestOutputHelper output)
{
    private static readonly CaptureWaveFormat Loopback48kStereo =
        new(ContinuousMusicBedStream.OutputSampleRateHz, 2, CaptureSampleEncoding.IeeeFloat32, channelMask: 0x3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Four_minute_continuous_talk_with_music_bed_meets_overlay_thresholds_and_translation_mode_never_blanks()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, "opus-mt-en-vi");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(8));

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var modelStore = new ModelStore(modelDir);
        string zipformerDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.StreamingEnglish)!);

        ContinuousMusicBedStream fourMinStream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed();
        ContinuousMusicBedStream translationModeStream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(30));

        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = zipformerDir });
        await recognizer.LoadAsync(cts.Token);

        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(modelDir));
        await translator.LoadAsync("en", "vi", cts.Token);

        // Warm up translator once so cold-start paging does not skew the first live caption lag.
        TranslationResult warm = await translator.TranslateAsync(new TranslationRequest("Hello everyone.", "en", "vi"), cts.Token);
        Assert.True(warm.IsSuccess, $"Opus-MT warmup failed: {warm}");

        // --- Part 1A: 4-minute continuous talk + -16 dB music bed + 2 s intro in Dual mode ---
        FourMinuteMusicBedReport bedReport = await RunFourMinuteDualPassAsync(
            fourMinStream, recognizer, translator, cts.Token);

        // --- Part 1B: 30 s continuous music-bed pass in Translation mode (zero blank holes) ---
        TranslationModePassReport trModeReport = await RunTranslationModePassAsync(
            translationModeStream, recognizer, translator, cts.Token);
        reportFixture.RecordTranslationModePass(trModeReport);

        // Unload models and measure post-unload working set / private memory.
        await recognizer.UnloadAsync(cts.Token);
        await translator.UnloadAsync(cts.Token);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        NativeHeap.ReleaseAfterUnload();
        (double postWsMb, double postPrivMb) = SampleMemoryMb();

        bedReport = bedReport with
        {
            PostUnloadWorkingSetMb = postWsMb,
            PostUnloadPrivateMb = postPrivMb,
        };
        reportFixture.RecordFourMinuteMusicBed(bedReport);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"4-min music-bed Dual overlay: firstText={bedReport.FirstOverlayTextMs:F0}ms, maxGap={bedReport.MaxOverlayUpdateGapMs:F0}ms, trLag p50/p95/max={bedReport.TranslationLagP50Ms:F0}/{bedReport.TranslationLagP95Ms:F0}/{bedReport.TranslationLagMaxMs:F0}ms, finalToTr p50/p95={bedReport.FinalToTranslationP50Ms:F0}/{bedReport.FinalToTranslationP95Ms:F0}ms, holes={bedReport.CoverageHolesOver3s}, cov={bedReport.SpeechCoverageRatio * 100:F2}%, updates(src/vi/fin)={bedReport.SourceOverlayUpdates}/{bedReport.TranslationOverlayUpdates}/{bedReport.FinalsCount}, drops={bedReport.DroppedAudioFrames}, RAM peak={bedReport.ActivePeakWorkingSetMb:F1}MB -> postUnload={bedReport.PostUnloadWorkingSetMb:F1}MB"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"30s Translation mode: firstText={trModeReport.FirstOverlayTextMs:F0}ms, blankHoles={trModeReport.BlankHolesAfterFirstText} (maxBlank={trModeReport.MaxBlankDurationMs:F0}ms), fallbacks={trModeReport.DimmedFallbackSnapshots}, viUpdates={trModeReport.VietnameseTranslationUpdates}, maxTrGap={trModeReport.MaxTranslationUpdateGapMs:F0}ms"));

        Assert.True(bedReport.FirstOverlayTextMs <= 1_000, $"firstOverlayTextMs={bedReport.FirstOverlayTextMs:F0} ms exceeded 1000 ms.");
        Assert.True(bedReport.MaxOverlayUpdateGapMs <= 1_500, $"maxOverlayUpdateGapMs={bedReport.MaxOverlayUpdateGapMs:F0} ms exceeded 1500 ms.");
        Assert.True(bedReport.TranslationLagP95Ms <= 2_500, $"translationLagP95Ms={bedReport.TranslationLagP95Ms:F0} ms exceeded 2500 ms.");
        Assert.True(bedReport.FinalToTranslationP95Ms <= 2_500, $"finalToTranslationP95Ms={bedReport.FinalToTranslationP95Ms:F0} ms exceeded 2500 ms.");
        Assert.Equal(0, bedReport.CoverageHolesOver3s);
        Assert.True(bedReport.SpeechCoverageRatio >= 0.95, $"speechCoverageRatio={bedReport.SpeechCoverageRatio:P2} < 95%.");
        Assert.True(bedReport.TranslationOverlayUpdates >= 40, $"Expected continuous Vietnamese overlay updates across 4 minutes, got {bedReport.TranslationOverlayUpdates}.");

        Assert.Equal(0, trModeReport.BlankHolesAfterFirstText);
        Assert.True(trModeReport.VietnameseTranslationUpdates >= 6, $"Expected continuous Vietnamese updates in Translation mode, got {trModeReport.VietnameseTranslationUpdates}.");
        Assert.True(trModeReport.MaxTranslationUpdateGapMs <= 3_000, $"Translation mode update gap {trModeReport.MaxTranslationUpdateGapMs:F0} ms exceeded 3000 ms.");
    }

    [Fact]
    public async Task Real_fleurs_three_clips_clean_and_music_bed_verify_wer_and_dump_asr_wav()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var modelStore = new ModelStore(modelDir);
        string zipformerDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.StreamingEnglish)!);

        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions { ModelDirectory = zipformerDir });
        await recognizer.LoadAsync(cts.Token);

        (float[] rawSpeech16k, string referenceTranscript, TimeSpan rawDuration) = RealSpeechFixtureAudio.LoadConcatenatedClips(interClipGapMs: 200);
        string[] clipIds = RealSpeechFixtureAudio.LoadManifest().Fixtures.Select(static f => f.Id).ToArray();

        ContinuousMusicBedStream cleanStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            rawSpeech16k, referenceTranscript, clipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.2));
        ContinuousMusicBedStream musicStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            rawSpeech16k, referenceTranscript, clipIds, musicBedRelativeDb: -16.0, introDuration: TimeSpan.FromSeconds(2.0), trailingDuration: TimeSpan.FromSeconds(1.2));

        using var tempDir = new TempGateDir("subfloat-fleurs-gate-");
        string cleanDump = tempDir.Combine("fleurs-clean.wav");
        string musicDump = tempDir.Combine("fleurs-music.wav");

        FleursPassMetrics clean = await RunFleursLoopbackPassAsync(cleanStream, recognizer, cleanDump, cts.Token);
        FleursPassMetrics music = await RunFleursLoopbackPassAsync(musicStream, recognizer, musicDump, cts.Token);

        bool passed = clean.Wer < 0.25
            && music.Wer < 0.35
            && clean.OverlayUpdates >= 20
            && music.OverlayUpdates >= 20
            && clean.WavTapPeak < 0.999f
            && music.WavTapPeak < 0.999f;

        var report = new RealFleursWerReport(
            TotalAudioSec: rawDuration.TotalSeconds,
            CleanWer: clean.Wer,
            MusicBedWer: music.Wer,
            ReferenceWords: clean.RefWords,
            CleanHypothesisWords: clean.HypWords,
            MusicBedHypothesisWords: music.HypWords,
            CleanWavTapDurationSec: clean.WavTapDuration.TotalSeconds,
            CleanWavTapPeak: clean.WavTapPeak,
            MusicWavTapDurationSec: music.WavTapDuration.TotalSeconds,
            MusicWavTapPeak: music.WavTapPeak,
            CleanOverlayUpdates: clean.OverlayUpdates,
            MusicOverlayUpdates: music.OverlayUpdates,
            Passed: passed);
        reportFixture.RecordRealFleursWer(report);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS clean: WER={clean.Wer * 100:F2}% ({clean.HypWords}/{clean.RefWords}), overlayUpdates={clean.OverlayUpdates}, tap={clean.WavTapDuration.TotalSeconds:F2}s peak={clean.WavTapPeak:F4}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS -16dB music: WER={music.Wer * 100:F2}% ({music.HypWords}/{music.RefWords}), overlayUpdates={music.OverlayUpdates}, tap={music.WavTapDuration.TotalSeconds:F2}s peak={music.WavTapPeak:F4}"));

        Assert.True(clean.Wer < 0.25, $"Real FLEURS clean WER {clean.Wer:P2} >= 25%. Hypothesis: {clean.Hypothesis}");
        Assert.True(music.Wer < 0.35, $"Real FLEURS -16 dB music-bed WER {music.Wer:P2} >= 35%. Hypothesis: {music.Hypothesis}");
        Assert.True(clean.OverlayUpdates >= 20, $"Expected >= 20 overlay updates on clean FLEURS, got {clean.OverlayUpdates}.");
        Assert.True(music.OverlayUpdates >= 20, $"Expected >= 20 overlay updates on music-bed FLEURS, got {music.OverlayUpdates}.");
        Assert.InRange(Math.Abs((clean.WavTapDuration - cleanStream.TotalDuration).TotalSeconds), 0, 1.5);
        Assert.InRange(Math.Abs((music.WavTapDuration - musicStream.TotalDuration).TotalSeconds), 0, 1.5);
        Assert.True(clean.WavTapPeak < 0.999f, $"Clean --dump-asr-wav clipped: peak={clean.WavTapPeak:F4}");
        Assert.True(music.WavTapPeak < 0.999f, $"Music --dump-asr-wav clipped: peak={music.WavTapPeak:F4}");
    }

    [Fact]
    public async Task Fresh_install_setup_defaults_and_auto_detect_both_run_streaming_zipformer_with_live_overlay_translations()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, "opus-mt-en-vi", AsrModelAdvisor.Base);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        (float[] fleurs16k, string fleursTranscript, _) = RealSpeechFixtureAudio.LoadConcatenatedClips(interClipGapMs: 200);
        string[] clipIds = RealSpeechFixtureAudio.LoadManifest().Fixtures.Select(static f => f.Id).ToArray();
        ContinuousMusicBedStream speechStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            fleurs16k, fleursTranscript, clipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.0));

        // --- Part 3(a): Exact fresh-install (Settings Missing) -> Setup defaults ---
        (
            string setupSource,
            string setupSpeechId,
            bool setupHasOpus,
            bool setupExplicit,
            string setupEngineLog,
            int setupSrcUpdates,
            int setupTrUpdates
        ) = await RunFreshInstallSetupDefaultsAsync(modelDir, speechStream, cts.Token);

        // --- Part 3(b): Fresh-install source="auto" -> detects "en" once -> locks to StreamingZipformer ---
        (
            string autoInitialLog,
            string autoLockedLog,
            int autoSwitchCount,
            string autoPersistedSource,
            int autoPostLockSrcUpdates,
            int autoPostLockTrUpdates
        ) = await RunFreshInstallAutoDetectAsync(modelDir, speechStream, cts.Token);

        bool passed = setupSource == "en"
            && setupSpeechId == AsrModelAdvisor.StreamingEnglish
            && setupHasOpus
            && setupExplicit
            && setupEngineLog == "ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en."
            && setupSrcUpdates >= 5
            && setupTrUpdates >= 2
            && autoInitialLog.Contains("WindowedWhisper (whisper-base); source auto", StringComparison.Ordinal)
            && autoLockedLog == "ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en."
            && autoSwitchCount == 1
            && autoPersistedSource == LanguageSettings.AutoDetect
            && autoPostLockSrcUpdates >= 5
            && autoPostLockTrUpdates >= 1;

        reportFixture.RecordFreshInstallProof(new FreshInstallProofReport(
            SetupSelectedSourceLanguage: setupSource,
            SetupSelectedSpeechModelId: setupSpeechId,
            SetupIncludedOpusMtEnVi: setupHasOpus,
            SetupSavedSourceExplicit: setupExplicit,
            SetupActiveEngineLogLine: setupEngineLog,
            SetupOverlaySourceUpdates: setupSrcUpdates,
            SetupOverlayTranslationUpdates: setupTrUpdates,
            AutoInitialEngineLogLine: autoInitialLog,
            AutoLockedEngineLogLine: autoLockedLog,
            AutoStreamingSwitchCount: autoSwitchCount,
            AutoPersistedSourceSetting: autoPersistedSource,
            AutoPostLockOverlaySourceUpdates: autoPostLockSrcUpdates,
            AutoPostLockOverlayTranslationUpdates: autoPostLockTrUpdates,
            Passed: passed));

        output.WriteLine($"Fresh-install Setup: source={setupSource}, model={setupSpeechId}, log='{setupEngineLog}', overlay(src/vi)={setupSrcUpdates}/{setupTrUpdates}");
        output.WriteLine($"Fresh-install Auto: initial='{autoInitialLog}', locked='{autoLockedLog}', switches={autoSwitchCount}, persisted={autoPersistedSource}, postLockOverlay(src/vi)={autoPostLockSrcUpdates}/{autoPostLockTrUpdates}");

        Assert.Equal("en", setupSource);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, setupSpeechId);
        Assert.True(setupHasOpus, "Fresh-install Setup must include opus-mt-en-vi.");
        Assert.True(setupExplicit, "Fresh-install Setup must persist SourceExplicit = true.");
        Assert.Equal("ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en.", setupEngineLog);
        Assert.True(setupSrcUpdates >= 5, $"Expected >= 5 live English overlay updates after Setup, got {setupSrcUpdates}.");
        Assert.True(setupTrUpdates >= 2, $"Expected >= 2 live Vietnamese overlay updates after Setup, got {setupTrUpdates}.");

        Assert.Contains("WindowedWhisper (whisper-base); source auto", autoInitialLog, StringComparison.Ordinal);
        Assert.Equal("ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en.", autoLockedLog);
        Assert.Equal(1, autoSwitchCount);
        Assert.Equal(LanguageSettings.AutoDetect, autoPersistedSource);
        Assert.True(autoPostLockSrcUpdates >= 5, $"Expected >= 5 post-lock English overlay updates, got {autoPostLockSrcUpdates}.");
        Assert.True(autoPostLockTrUpdates >= 1, $"Expected >= 1 post-lock Vietnamese overlay updates, got {autoPostLockTrUpdates}.");
    }

    private static async Task<FourMinuteMusicBedReport> RunFourMinuteDualPassAsync(
        ContinuousMusicBedStream stream,
        SherpaOnnxStreamingRecognizer recognizer,
        OpusMtTranslator translator,
        CancellationToken ct)
    {
        var backend = new FakeCaptureBackend();
        backend.AddEndpoint("loopback-48k", "CI Virtual Stereo Render", AudioDeviceFlow.Render, Loopback48kStereo, isDefault: true);

        using var historyDir = new TempGateDir("subfloat-gate-4m-hist-");
        var history = new HistoryStore(historyDir.Path, TimeProvider.System, enabled: true);

        await using var loopback = new LoopbackAudioSource(backend, deviceId: null, TimeProvider.System);
        var options = new CaptionPipelineOptions
        {
            Mode = CaptionMode.Dual,
            CellsPerLine = 42,
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Translator = TranslatorKind.Local,
        };
        await using var pipeline = new CaptionPipeline(recognizer, TimeProvider.System, options, localTranslator: translator, history: history);

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        overlayVm.AttachPresenter();

        var vmGate = new Lock();
        long streamStartStamp = 0;
        TimeSpan? firstOverlayTextAt = null;
        string lastSource = string.Empty;
        string lastTranslation = string.Empty;
        var sourceUpdateTimes = new List<TimeSpan>(1_024);
        var translationUpdateTimes = new List<TimeSpan>(256);
        var pendingCommitBySegment = new Dictionary<long, (string Committed, TimeSpan FirstSeenAt)>();
        var lastTranslatedBySegment = new Dictionary<long, string>();
        var commitToTranslationLagMs = new List<double>(256);
        int vietnameseDiacriticHits = 0;

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long nowStamp = Stopwatch.GetTimestamp();
            lock (vmGate)
            {
                CaptionChanges changes = overlayVm.ApplySnapshot(snapshot);
                if (changes == CaptionChanges.None)
                {
                    return;
                }

                TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, nowStamp);
                string src = CombineLines(overlayVm.SourceLine(0), overlayVm.SourceLine(1));
                string tr = CombineNonFallbackLines(overlayVm.TranslationLine(0), overlayVm.TranslationLine(1));

                if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSource, StringComparison.Ordinal))
                {
                    firstOverlayTextAt ??= elapsed;
                    lastSource = src;
                    sourceUpdateTimes.Add(elapsed);
                }

                TrackCommittedSegmentsLocked(overlayVm, elapsed, pendingCommitBySegment);

                if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, lastTranslation, StringComparison.Ordinal))
                {
                    lastTranslation = tr;
                    translationUpdateTimes.Add(elapsed);
                    if (HasVietnameseDiacritics(tr))
                    {
                        vietnameseDiacriticHits++;
                    }

                    RecordTranslationLagLocked(overlayVm, elapsed, pendingCommitBySegment, lastTranslatedBySegment, commitToTranslationLagMs);
                }
            }
        };

        await pipeline.StartAsync(loopback, "overlay-gate-4min");
        FakeCaptureClient client = await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(10), ct);

        double peakWsMb = 0;
        double peakPrivMb = 0;
        using var ramCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task ramSampler = Task.Run(async () =>
        {
            while (!ramCts.IsCancellationRequested)
            {
                (double ws, double priv) = SampleMemoryMb();
                if (ws > peakWsMb)
                {
                    peakWsMb = ws;
                }

                if (priv > peakPrivMb)
                {
                    peakPrivMb = priv;
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), ramCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, CancellationToken.None);

        streamStartStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(stream, () => backend.LatestClient, streamStartStamp, trailingSilentPackets: 150, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(800), ct);

        await ramCts.CancelAsync();
        await ramSampler;

        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.NotNull(firstOverlayTextAt);
        Assert.False(overlayVm.IsBadgeVisible, "Translation-unavailable badge should not be active during healthy local translation.");
        Assert.True(vietnameseDiacriticHits >= 10, $"Expected genuine Vietnamese translations with diacritics, saw {vietnameseDiacriticHits}.");

        double firstOverlayTextMs = (firstOverlayTextAt!.Value - stream.IntroDuration).TotalMilliseconds;
        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;

        double maxGapMs = 0;
        int holesOver3s = 0;
        TimeSpan prev = firstOverlayTextAt.Value;
        for (int i = 1; i < sourceUpdateTimes.Count; i++)
        {
            TimeSpan ts = sourceUpdateTimes[i];
            if (ts > speechEnd)
            {
                break;
            }

            double gapMs = (ts - prev).TotalMilliseconds;
            if (gapMs > maxGapMs)
            {
                maxGapMs = gapMs;
            }

            if (gapMs > 3_000)
            {
                holesOver3s++;
            }

            prev = ts;
        }

        double tailGap = Math.Max(0, (speechEnd - prev).TotalMilliseconds);
        if (tailGap > maxGapMs)
        {
            maxGapMs = tailGap;
        }

        if (tailGap > 3_000)
        {
            holesOver3s++;
        }

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        SpeechSpan[] finalSpans = finals
            .Where(static f => !string.IsNullOrWhiteSpace(f.SourceText) && f.EndOffset > f.StartOffset)
            .Select(static f => new SpeechSpan(f.StartOffset, f.EndOffset))
            .ToArray();
        SpeechCoverageResult coverage = SpeechCoverage.Measure(stream.SpeechSpans, finalSpans, TimeSpan.FromMilliseconds(500));

        string hypothesis = string.Join(' ', finals.Select(static f => f.SourceText));
        (double wer, _, _) = OverlayRealtimeGateFixture.ComputeWer(stream.Transcript, hypothesis);

        double trLagP50 = OverlayRealtimeGateFixture.Percentile(commitToTranslationLagMs, 0.50);
        double trLagP95 = OverlayRealtimeGateFixture.Percentile(commitToTranslationLagMs, 0.95);
        double trLagMax = commitToTranslationLagMs.Count > 0 ? commitToTranslationLagMs.Max() : 0;
        double finalToTrP50 = metrics.Latency.FinalToTranslation.P50?.TotalMilliseconds ?? 0;
        double finalToTrP95 = metrics.Latency.FinalToTranslation.P95?.TotalMilliseconds ?? 0;

        bool passed = firstOverlayTextMs <= 1_000
            && maxGapMs <= 1_500
            && trLagP95 <= 2_500
            && finalToTrP95 <= 2_500
            && holesOver3s == 0
            && coverage.Ratio >= 0.95;

        return new FourMinuteMusicBedReport(
            SpeechDurationSec: stream.SpeechDuration.TotalSeconds,
            IntroDurationSec: stream.IntroDuration.TotalSeconds,
            MusicBedRelativeDb: stream.MeasuredBedRelativeDb,
            MaxSpeechBodySilenceRunMs: stream.MaxSpeechBodySilenceRunMs,
            FirstOverlayTextMs: firstOverlayTextMs,
            MaxOverlayUpdateGapMs: maxGapMs,
            TranslationLagP50Ms: trLagP50,
            TranslationLagP95Ms: trLagP95,
            TranslationLagMaxMs: trLagMax,
            FinalToTranslationP50Ms: finalToTrP50,
            FinalToTranslationP95Ms: finalToTrP95,
            CoverageHolesOver3s: holesOver3s,
            SpeechCoverageRatio: coverage.Ratio,
            LongestCoverageGapMs: coverage.LongestGap.TotalMilliseconds,
            WordErrorRate: wer,
            SourceOverlayUpdates: sourceUpdateTimes.Count,
            TranslationOverlayUpdates: translationUpdateTimes.Count,
            FinalsCount: finals.Count,
            DroppedAudioFrames: metrics.DroppedAudioFrames,
            ActivePeakWorkingSetMb: peakWsMb,
            ActivePeakPrivateMb: peakPrivMb,
            PostUnloadWorkingSetMb: 0,
            PostUnloadPrivateMb: 0,
            Passed: passed);
    }

    private static async Task<TranslationModePassReport> RunTranslationModePassAsync(
        ContinuousMusicBedStream stream,
        SherpaOnnxStreamingRecognizer recognizer,
        OpusMtTranslator translator,
        CancellationToken ct)
    {
        var backend = new FakeCaptureBackend();
        backend.AddEndpoint("loopback-48k-tr", "CI Virtual Stereo Render", AudioDeviceFlow.Render, Loopback48kStereo, isDefault: true);

        await using var loopback = new LoopbackAudioSource(backend, deviceId: null, TimeProvider.System);
        var options = new CaptionPipelineOptions
        {
            Mode = CaptionMode.Translation,
            CellsPerLine = 42,
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Translator = TranslatorKind.Local,
        };
        await using var pipeline = new CaptionPipeline(recognizer, TimeProvider.System, options, localTranslator: translator);

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        overlayVm.AttachPresenter();

        var vmGate = new Lock();
        long streamStartStamp = 0;
        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;
        TimeSpan? firstVisibleAt = null;
        bool currentlyBlank = true;
        TimeSpan? blankStartedAt = null;
        int blankHoles = 0;
        double maxBlankMs = 0;
        int dimmedFallbackSnapshots = 0;
        string lastViText = string.Empty;
        var viUpdateTimes = new List<TimeSpan>(64);

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long nowStamp = Stopwatch.GetTimestamp();
            lock (vmGate)
            {
                CaptionChanges changes = overlayVm.ApplySnapshot(snapshot);
                if (changes == CaptionChanges.None)
                {
                    return;
                }

                TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, nowStamp);
                CaptionLine l0 = overlayVm.TranslationLine(0);
                CaptionLine l1 = overlayVm.TranslationLine(1);
                bool hasAny = !l0.IsEmpty || !l1.IsEmpty;
                bool hasFallback = (!l0.IsEmpty && l0.IsSourceFallback) || (!l1.IsEmpty && l1.IsSourceFallback);
                string viOnly = CombineNonFallbackLines(l0, l1);

                if (hasFallback)
                {
                    dimmedFallbackSnapshots++;
                }

                if (hasAny)
                {
                    firstVisibleAt ??= elapsed;
                    if (currentlyBlank && blankStartedAt.HasValue && elapsed <= speechEnd)
                    {
                        double blankMs = (elapsed - blankStartedAt.Value).TotalMilliseconds;
                        if (blankMs > maxBlankMs)
                        {
                            maxBlankMs = blankMs;
                        }
                    }

                    currentlyBlank = false;
                    blankStartedAt = null;
                }
                else if (firstVisibleAt.HasValue && elapsed <= speechEnd && !currentlyBlank)
                {
                    currentlyBlank = true;
                    blankStartedAt = elapsed;
                    blankHoles++;
                }

                if (!string.IsNullOrWhiteSpace(viOnly) && !string.Equals(viOnly, lastViText, StringComparison.Ordinal))
                {
                    lastViText = viOnly;
                    if (HasVietnameseDiacritics(viOnly))
                    {
                        viUpdateTimes.Add(elapsed);
                    }
                }
            }
        };

        await pipeline.StartAsync(loopback, "overlay-gate-translation-mode");
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(10), ct);

        streamStartStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(stream, () => backend.LatestClient, streamStartStamp, trailingSilentPackets: 120, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(800), ct);

        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.Equal(CaptionMode.Translation, overlayVm.Mode);
        Assert.NotNull(firstVisibleAt);

        double maxViGapMs = 0;
        if (viUpdateTimes.Count >= 2)
        {
            for (int i = 1; i < viUpdateTimes.Count; i++)
            {
                if (viUpdateTimes[i] > speechEnd)
                {
                    break;
                }

                double gap = (viUpdateTimes[i] - viUpdateTimes[i - 1]).TotalMilliseconds;
                if (gap > maxViGapMs)
                {
                    maxViGapMs = gap;
                }
            }
        }

        double firstMs = (firstVisibleAt!.Value - stream.IntroDuration).TotalMilliseconds;
        bool passed = blankHoles == 0 && viUpdateTimes.Count >= 6 && maxViGapMs <= 3_000;
        return new TranslationModePassReport(
            SpeechDurationSec: stream.SpeechDuration.TotalSeconds,
            FirstOverlayTextMs: firstMs,
            BlankHolesAfterFirstText: blankHoles,
            MaxBlankDurationMs: maxBlankMs,
            DimmedFallbackSnapshots: dimmedFallbackSnapshots,
            VietnameseTranslationUpdates: viUpdateTimes.Count,
            MaxTranslationUpdateGapMs: maxViGapMs,
            Passed: passed);
    }

    private static async Task<FleursPassMetrics> RunFleursLoopbackPassAsync(
        ContinuousMusicBedStream stream,
        SherpaOnnxStreamingRecognizer recognizer,
        string wavTapPath,
        CancellationToken ct)
    {
        var backend = new FakeCaptureBackend();
        backend.AddEndpoint("loopback-fleurs", "CI Virtual Stereo Render", AudioDeviceFlow.Render, Loopback48kStereo, isDefault: true);

        using var historyDir = new TempGateDir("subfloat-fleurs-hist-");
        var history = new HistoryStore(historyDir.Path, TimeProvider.System, enabled: true);

        await using var loopback = new LoopbackAudioSource(backend, deviceId: null, TimeProvider.System);
        await using var tapSource = new WavTapAudioSource(loopback, wavTapPath);
        await using var pipeline = new CaptionPipeline(
            recognizer,
            TimeProvider.System,
            new CaptionPipelineOptions { Mode = CaptionMode.Source, SourceLanguage = "en", TargetLanguage = "vi" },
            history: history);

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        overlayVm.AttachPresenter();
        var vmGate = new Lock();
        string lastSource = string.Empty;
        int overlayUpdates = 0;

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            lock (vmGate)
            {
                if (overlayVm.ApplySnapshot(snapshot) == CaptionChanges.None)
                {
                    return;
                }

                string src = CombineLines(overlayVm.SourceLine(0), overlayVm.SourceLine(1));
                if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSource, StringComparison.Ordinal))
                {
                    lastSource = src;
                    overlayUpdates++;
                }
            }
        };

        await pipeline.StartAsync(tapSource, "fleurs");
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(10), ct);

        long startStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(stream, () => backend.LatestClient, startStamp, trailingSilentPackets: 150, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(500), ct);

        await pipeline.StopAsync();
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(15), ct);
        await tapSource.DisposeAsync();

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        string hypothesis = string.Join(' ', finals.Select(static f => f.SourceText));
        (double wer, int refWords, int hypWords) = OverlayRealtimeGateFixture.ComputeWer(stream.Transcript, hypothesis);

        Assert.True(File.Exists(tapSource.ActualOutputPath), $"--dump-asr-wav file was not created: {tapSource.ActualOutputPath}");
        await using FileStream fs = File.OpenRead(tapSource.ActualOutputPath);
        var reader = new WavReader(fs);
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

        TimeSpan tapDuration = TimeSpan.FromSeconds((double)samples.Length / AudioFormat.CaptionSampleRate);
        return new FleursPassMetrics(wer, refWords, hypWords, hypothesis, tapDuration, peak, overlayUpdates);
    }

    private static async Task<(string Source, string SpeechId, bool HasOpus, bool Explicit, string EngineLog, int SrcUpdates, int TrUpdates)>
        RunFreshInstallSetupDefaultsAsync(string modelDir, ContinuousMusicBedStream speechStream, CancellationToken ct)
    {
        using var appData = new TempGateDir("subfloat-fresh-setup-");
        AppPaths paths = AppPaths.Resolve(appData.Path, dataDirOverride: appData.Path);
        Assert.False(File.Exists(paths.SettingsFile), "Fresh-install AppDataDir must start with missing settings.json.");

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var modelStore = new ModelStore(modelDir);
        using var settingsStore = new SettingsStore(paths.SettingsFile, timeProvider: TimeProvider.System);
        Assert.Equal(SettingsLoadStatus.Missing, settingsStore.Load().Status);

        using var settingsAdapter = new SettingsStoreAdapter(settingsStore);
        using var inventory = new CatalogModelInventory(modelStore, catalog);
        var transcriberFactory = new WhisperTranscriberFactory(modelStore, catalog, TimeProvider.System);
        var translatorFactory = new EngineTranslatorFactory(modelStore, secrets: null, time: TimeProvider.System);
        var backend = new FakeCaptureBackend();
        backend.AddEndpoint("loopback-setup", "CI Virtual Stereo Render", AudioDeviceFlow.Render, Loopback48kStereo, isDefault: true);
        var sourceFactory = new LoopbackBackendAudioSourceFactory(backend);
        var pipelineFactory = new CaptionPipelineFactory(TimeProvider.System, paths.HistoryDirectory);
        var logger = new CapturingLogger<AppController>();

        await using var controller = new AppController(
            settingsAdapter, inventory, catalog, transcriberFactory, translatorFactory, sourceFactory, pipelineFactory, logger, TimeProvider.System);
        using var shell = new AppControllerAdapter(controller);
        await shell.InitializeAsync();

        var localizer = new Localizer();
        var transfer = new RuntimeModelTransferService(modelStore, inventory);
        using var setupVm = new SetupViewModel(
            catalog,
            transfer,
            shell,
            localizer,
            new NoOpLinkOpener(),
            new InlineDispatcher(),
            TimeProvider.System,
            hardware: HardwareProfile.Detect(shell.CurrentSettings.Compute));

        string selectedSource = setupVm.SelectedSourceLanguage;
        string selectedSpeechId = setupVm.SelectedSpeechModelId;
        bool hasOpus = setupVm.IncludeTranslation
            && setupVm.RequiredTranslationPacks.Any(static p => string.Equals(p.Entry.Id, "opus-mt-en-vi", StringComparison.Ordinal));

        var overlayVm = new CaptionOverlayViewModel(localizer);
        var vmGate = new Lock();
        CaptionPresenter? attachedPresenter = null;
        string lastSrc = string.Empty;
        string lastTr = string.Empty;
        int srcUpdates = 0;
        int trUpdates = 0;

        void OnSnapshot(object? sender, CaptionPresentationSnapshot snapshot)
        {
            lock (vmGate)
            {
                if (overlayVm.ApplySnapshot(snapshot) == CaptionChanges.None)
                {
                    return;
                }

                string src = CombineLines(overlayVm.SourceLine(0), overlayVm.SourceLine(1));
                string tr = CombineNonFallbackLines(overlayVm.TranslationLine(0), overlayVm.TranslationLine(1));
                if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSrc, StringComparison.Ordinal))
                {
                    lastSrc = src;
                    srcUpdates++;
                }

                if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, lastTr, StringComparison.Ordinal) && HasVietnameseDiacritics(tr))
                {
                    lastTr = tr;
                    trUpdates++;
                }
            }
        }

        void AttachPresenter(CaptionPresenter? presenter)
        {
            lock (vmGate)
            {
                if (ReferenceEquals(attachedPresenter, presenter))
                {
                    return;
                }

                if (attachedPresenter is not null)
                {
                    attachedPresenter.SnapshotChanged -= OnSnapshot;
                    overlayVm.DetachPresenter(CaptionMode.Dual);
                }

                attachedPresenter = presenter;
                if (presenter is not null)
                {
                    overlayVm.AttachPresenter();
                    presenter.SnapshotChanged += OnSnapshot;
                }
            }
        }

        controller.PresenterChanged += AttachPresenter;

        setupVm.ContinueFromLanguage();
        await setupVm.ConfirmAndStartDownloadAsync();
        AttachPresenter(controller.Presenter);

        AppSettings saved = await controller.GetSettingsAsync();
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(15), ct);

        // Feed ~18 s of real FLEURS English speech through LoopbackAudioSource -> AppController -> CaptionOverlayViewModel.
        long startStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(speechStream, () => backend.LatestClient, startStamp, trailingSilentPackets: 120, ct: ct, maxPackets: 1_800);
        await Task.Delay(TimeSpan.FromMilliseconds(800), ct);

        await controller.StopAsync();
        controller.PresenterChanged -= AttachPresenter;
        AttachPresenter(null);

        string activeLine = logger.Messages.FirstOrDefault(static m => m.StartsWith("ASR engine active:", StringComparison.Ordinal)) ?? string.Empty;
        return (selectedSource, selectedSpeechId, hasOpus, saved.Languages.SourceExplicit, activeLine, srcUpdates, trUpdates);
    }

    private static async Task<(string InitialLog, string LockedLog, int SwitchCount, string PersistedSource, int PostLockSrc, int PostLockTr)>
        RunFreshInstallAutoDetectAsync(string modelDir, ContinuousMusicBedStream speechStream, CancellationToken ct)
    {
        using var appData = new TempGateDir("subfloat-fresh-auto-");
        AppPaths paths = AppPaths.Resolve(appData.Path, dataDirOverride: appData.Path);
        Assert.False(File.Exists(paths.SettingsFile));

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var modelStore = new ModelStore(modelDir);
        using var settingsStore = new SettingsStore(paths.SettingsFile, timeProvider: TimeProvider.System);
        using var settingsAdapter = new SettingsStoreAdapter(settingsStore);
        using var inventory = new CatalogModelInventory(modelStore, catalog);
        var transcriberFactory = new WhisperTranscriberFactory(modelStore, catalog, TimeProvider.System);
        var translatorFactory = new EngineTranslatorFactory(modelStore, secrets: null, time: TimeProvider.System);
        var backend = new FakeCaptureBackend();
        backend.AddEndpoint("loopback-auto", "CI Virtual Stereo Render", AudioDeviceFlow.Render, Loopback48kStereo, isDefault: true);
        var sourceFactory = new LoopbackBackendAudioSourceFactory(backend);
        var pipelineFactory = new CaptionPipelineFactory(TimeProvider.System, paths.HistoryDirectory);
        var logger = new CapturingLogger<AppController>();

        await using var controller = new AppController(
            settingsAdapter, inventory, catalog, transcriberFactory, translatorFactory, sourceFactory, pipelineFactory, logger, TimeProvider.System);

        // Configure explicit auto-detect with whisper-base and local translation.
        await controller.UpdateSettingsAsync(s =>
        {
            s.Languages.Source = LanguageSettings.AutoDetect;
            s.Languages.SourceExplicit = true;
            s.Languages.Target = "vi";
            s.Asr.ModelId = AsrModelAdvisor.Base;
            s.Translation.Provider = TranslationProvider.Local;
            s.Translation.ModelId = TranslationPacks.FamilyId;
            s.Captions.Mode = CaptionMode.Dual;
        });

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        var vmGate = new Lock();
        CaptionPresenter? attachedPresenter = null;
        int presenterGeneration = 0;
        string lastSrc = string.Empty;
        string lastTr = string.Empty;
        int postLockSrcUpdates = 0;
        int postLockTrUpdates = 0;
        var lockedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnSnapshot(object? sender, CaptionPresentationSnapshot snapshot)
        {
            lock (vmGate)
            {
                if (overlayVm.ApplySnapshot(snapshot) == CaptionChanges.None)
                {
                    return;
                }

                if (presenterGeneration < 2)
                {
                    return;
                }

                string src = CombineLines(overlayVm.SourceLine(0), overlayVm.SourceLine(1));
                string tr = CombineNonFallbackLines(overlayVm.TranslationLine(0), overlayVm.TranslationLine(1));
                if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSrc, StringComparison.Ordinal))
                {
                    lastSrc = src;
                    postLockSrcUpdates++;
                }

                if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, lastTr, StringComparison.Ordinal) && HasVietnameseDiacritics(tr))
                {
                    lastTr = tr;
                    postLockTrUpdates++;
                }
            }
        }

        void AttachPresenter(CaptionPresenter? presenter)
        {
            lock (vmGate)
            {
                if (ReferenceEquals(attachedPresenter, presenter))
                {
                    return;
                }

                if (attachedPresenter is not null)
                {
                    attachedPresenter.SnapshotChanged -= OnSnapshot;
                    overlayVm.DetachPresenter(CaptionMode.Dual);
                }

                attachedPresenter = presenter;
                if (presenter is not null)
                {
                    presenterGeneration++;
                    lastSrc = string.Empty;
                    lastTr = string.Empty;
                    overlayVm.AttachPresenter();
                    presenter.SnapshotChanged += OnSnapshot;
                    if (presenterGeneration >= 2)
                    {
                        lockedTcs.TrySetResult();
                    }
                }
            }
        }

        controller.PresenterChanged += AttachPresenter;
        await controller.StartAsync();
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(20), ct);

        // Stream full ~45 s real FLEURS English audio; Whisper identifies "en", controller switches to StreamingZipformer,
        // and the remaining English speech flows live through StreamingZipformer + Opus-MT into CaptionOverlayViewModel.
        long startStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(speechStream, () => backend.LatestClient, startStamp, trailingSilentPackets: 150, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1_000), ct);

        AppSettings after = await controller.GetSettingsAsync();
        await controller.StopAsync();
        controller.PresenterChanged -= AttachPresenter;
        AttachPresenter(null);

        List<string> engineLines = logger.Messages
            .Where(static m => m.StartsWith("ASR engine active:", StringComparison.Ordinal))
            .ToList();
        string initialLog = engineLines.FirstOrDefault() ?? string.Empty;
        List<string> streamingLines = engineLines
            .Where(static m => m.Contains("StreamingZipformer (sherpa-zipformer-en-int8)", StringComparison.Ordinal))
            .ToList();
        string lockedLog = streamingLines.FirstOrDefault() ?? string.Empty;

        return (initialLog, lockedLog, streamingLines.Count, after.Languages.Source, postLockSrcUpdates, postLockTrUpdates);
    }

    private static async Task InjectStreamRealTimeAsync(
        ContinuousMusicBedStream stream,
        Func<FakeCaptureClient?> getActiveClient,
        long startStamp,
        int trailingSilentPackets = 150,
        CancellationToken ct = default,
        int? maxPackets = null)
    {
        int totalPackets = maxPackets.HasValue ? Math.Min(maxPackets.Value, stream.TotalPackets) : stream.TotalPackets;
        long qpcOrigin = (long)((Int128)startStamp * TimeSpan.TicksPerSecond / Stopwatch.Frequency);
        byte[] silentBytes = new byte[ContinuousMusicBedStream.PacketFrames * 2 * sizeof(float)];
        var synth = new MusicBedSynthesizer(stream.Seed);
        float[] packetFloats = new float[ContinuousMusicBedStream.PacketFrames * 2];
        byte[] packetBytes = new byte[packetFloats.Length * sizeof(float)];

        for (int packetIndex = 0; packetIndex < totalPackets; packetIndex++)
        {
            ct.ThrowIfCancellationRequested();
            TimeSpan targetElapsed = TimeSpan.FromMilliseconds(packetIndex * ContinuousMusicBedStream.PacketDurationMs);
            await WaitUntilAsync(startStamp, targetElapsed, ct).ConfigureAwait(false);

            stream.FillPacket((long)packetIndex * ContinuousMusicBedStream.PacketFrames, channels: 2, synth, packetFloats);
            Buffer.BlockCopy(packetFloats, 0, packetBytes, 0, packetBytes.Length);

            FakeCaptureClient? client = getActiveClient();
            if (client is { IsStarted: true })
            {
                long qpcTicks = qpcOrigin + (packetIndex * 100_000L);
                client.Push(packetBytes, AudioPacketFlags.None, qpcTicks);
            }
        }

        for (int s = 0; s < trailingSilentPackets; s++)
        {
            ct.ThrowIfCancellationRequested();
            int packetIndex = totalPackets + s;
            TimeSpan targetElapsed = TimeSpan.FromMilliseconds(packetIndex * ContinuousMusicBedStream.PacketDurationMs);
            await WaitUntilAsync(startStamp, targetElapsed, ct).ConfigureAwait(false);

            FakeCaptureClient? client = getActiveClient();
            if (client is { IsStarted: true })
            {
                long qpcTicks = qpcOrigin + (packetIndex * 100_000L);
                client.Push(silentBytes, AudioPacketFlags.Silent, qpcTicks);
            }
        }
    }

    private static async Task WaitUntilAsync(long startStamp, TimeSpan targetElapsed, CancellationToken ct)
    {
        while (true)
        {
            TimeSpan remaining = targetElapsed - Stopwatch.GetElapsedTime(startStamp);
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            if (remaining > TimeSpan.FromMilliseconds(15))
            {
                await Task.Delay(remaining - TimeSpan.FromMilliseconds(5), ct).ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(1, ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<FakeCaptureClient> WaitForLatestStartedClientAsync(
        FakeCaptureBackend backend,
        TimeSpan timeout,
        CancellationToken ct)
    {
        long started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < timeout)
        {
            if (backend.LatestClient is { IsStarted: true } client)
            {
                return client;
            }

            await Task.Delay(20, ct).ConfigureAwait(false);
        }

        throw new TimeoutException("Timed out waiting for LoopbackAudioSource to start its capture client.");
    }

    private static void TrackCommittedSegmentsLocked(
        CaptionOverlayViewModel vm,
        TimeSpan elapsed,
        Dictionary<long, (string Committed, TimeSpan FirstSeenAt)> pendingCommitBySegment)
    {
        for (int slot = 0; slot < CaptionMetrics.LinesPerTrack; slot++)
        {
            CaptionLine line = vm.SourceLine(slot);
            if (line.IsEmpty || line.SegmentId <= 0 || line.CommittedSpan.IsEmpty)
            {
                continue;
            }

            string committed = line.CommittedText.ToString().Trim();
            if (committed.Length == 0)
            {
                continue;
            }

            if (!pendingCommitBySegment.TryGetValue(line.SegmentId, out var existing))
            {
                pendingCommitBySegment[line.SegmentId] = (committed, elapsed);
            }
            else if (!string.Equals(existing.Committed, committed, StringComparison.Ordinal))
            {
                // Keep the earliest unmatched commit timestamp so lag is never under-reported while waiting for a translation.
                pendingCommitBySegment[line.SegmentId] = (committed, existing.FirstSeenAt);
            }
        }
    }

    private static void RecordTranslationLagLocked(
        CaptionOverlayViewModel vm,
        TimeSpan elapsed,
        Dictionary<long, (string Committed, TimeSpan FirstSeenAt)> pendingCommitBySegment,
        Dictionary<long, string> lastTranslatedBySegment,
        List<double> lagMs)
    {
        for (int slot = 0; slot < CaptionMetrics.LinesPerTrack; slot++)
        {
            CaptionLine line = vm.TranslationLine(slot);
            if (line.IsEmpty || line.IsSourceFallback || line.SegmentId <= 0)
            {
                continue;
            }

            if (lastTranslatedBySegment.TryGetValue(line.SegmentId, out string? prev)
                && string.Equals(prev, line.Text, StringComparison.Ordinal))
            {
                continue;
            }

            lastTranslatedBySegment[line.SegmentId] = line.Text;
            if (pendingCommitBySegment.Remove(line.SegmentId, out var commit))
            {
                double deltaMs = Math.Max(0, (elapsed - commit.FirstSeenAt).TotalMilliseconds);
                lagMs.Add(deltaMs);
            }
        }
    }

    private static string RequireModelDirectory()
    {
        string? modelDir = Environment.GetEnvironmentVariable(ModelStore.ModelDirEnvironmentVariable);
        Assert.False(
            string.IsNullOrWhiteSpace(modelDir) || !Directory.Exists(modelDir),
            $"OverlayRealtimeGate requires {ModelStore.ModelDirEnvironmentVariable} pointing to cached verified models.");
        return modelDir!;
    }

    private static void EnsureRequiredModelsInstalled(string modelDir, params string[] modelIds)
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var store = new ModelStore(modelDir);
        foreach (string id in modelIds)
        {
            ModelCatalogEntry? entry = catalog.FindById(id);
            Assert.NotNull(entry);
            ModelInstallInfo info = store.GetInstallInfo(entry!);
            Assert.True(
                info.IsInstalled,
                $"Required model '{id}' is not installed in '{modelDir}' (state={info.State}, path='{info.ModelPath}').");
        }
    }

    private static (double WorkingSetMb, double PrivateMb) SampleMemoryMb()
    {
        using Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        return (proc.WorkingSet64 / (1024.0 * 1024.0), proc.PrivateMemorySize64 / (1024.0 * 1024.0));
    }

    private static string CombineLines(CaptionLine line0, CaptionLine line1)
    {
        if (line0.IsEmpty)
        {
            return line1.IsEmpty ? string.Empty : line1.Text;
        }

        return line1.IsEmpty ? line0.Text : $"{line0.Text} | {line1.Text}";
    }

    private static string CombineNonFallbackLines(CaptionLine line0, CaptionLine line1)
    {
        bool ok0 = !line0.IsEmpty && !line0.IsSourceFallback;
        bool ok1 = !line1.IsEmpty && !line1.IsSourceFallback;
        if (!ok0)
        {
            return ok1 ? line1.Text : string.Empty;
        }

        return ok1 ? $"{line0.Text} | {line1.Text}" : line0.Text;
    }

    private static bool HasVietnameseDiacritics(string text) =>
        text.Contains('đ', StringComparison.OrdinalIgnoreCase)
        || text.Normalize(NormalizationForm.FormD).Any(static c => CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark);

    private sealed record FleursPassMetrics(
        double Wer,
        int RefWords,
        int HypWords,
        string Hypothesis,
        TimeSpan WavTapDuration,
        float WavTapPeak,
        int OverlayUpdates);

    private sealed class LoopbackBackendAudioSourceFactory(FakeCaptureBackend backend) : IAudioSourceFactory
    {
        public IAudioSource Create(AudioSettings audio) =>
            new LoopbackAudioSource(backend, deviceId: null, TimeProvider.System);

        public AppIssueCode Classify(Exception failure) => AudioFailures.Classify(failure);
    }

    private sealed class InlineDispatcher : IUiDispatcher
    {
        public bool CheckAccess() => true;

        public void InvokeAsync(Action action) => action();
    }

    private sealed class NoOpLinkOpener : IModelLinkOpener
    {
        public bool TryOpenLicenceUrl(string? url) => !string.IsNullOrWhiteSpace(url);
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly Lock _gate = new();
        private readonly List<string> _messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (_gate)
                {
                    return [.. _messages];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_gate)
            {
                _messages.Add(formatter(state, exception));
            }
        }
    }

    private sealed class TempGateDir : IDisposable
    {
        public TempGateDir(string prefix)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public string Combine(string name) => System.IO.Path.Combine(Path, name);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
