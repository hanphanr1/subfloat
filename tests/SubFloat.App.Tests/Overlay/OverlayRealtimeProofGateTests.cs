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
using SubFloat.Core.Asr;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.History;
using SubFloat.Core.Localization;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Fixtures;
using SubFloat.Core.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Memory;
using SubFloat.Engines.Text;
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
    private static readonly TimeSpan LifecycleTimeout = TimeSpan.FromSeconds(30);

    private static readonly CaptureWaveFormat Loopback48kStereo =
        new(ContinuousMusicBedStream.OutputSampleRateHz, 2, CaptureSampleEncoding.IeeeFloat32, channelMask: 0x3);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Four_minute_continuous_talk_with_music_bed_meets_overlay_thresholds_and_translation_mode_never_blanks()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.OnlinePunctuationEnglish, "opus-mt-en-vi");

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(8));

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var modelStore = new ModelStore(modelDir);
        string zipformerDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.StreamingEnglish)!);
        string punctDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.OnlinePunctuationEnglish)!);
        Func<IOnlinePunctuator?> punctuatorFactory = () => new SherpaOnnxPunctuator(punctDir);

        ContinuousMusicBedStream fourMinStream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed();
        ContinuousMusicBedStream translationModeStream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(30));

        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
        {
            ModelDirectory = zipformerDir,
            Hotwords = HotwordList.BuiltInTerms,
        });
        await recognizer.LoadAsync(cts.Token);

        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(modelDir));
        await translator.LoadAsync("en", "vi", cts.Token);

        // Warm up translator once so cold-start paging does not skew the first live caption lag.
        TranslationResult warm = await translator.TranslateAsync(new TranslationRequest("Hello everyone.", "en", "vi"), cts.Token);
        Assert.True(warm.IsSuccess, $"Opus-MT warmup failed: {warm}");

        // --- Part 1A: 4-minute continuous talk + -16 dB music bed + 2 s intro in Dual mode ---
        FourMinuteMusicBedReport bedReport = await RunFourMinuteDualPassAsync(
            fourMinStream, recognizer, translator, punctuatorFactory, cts.Token);

        // --- Part 1B: 30 s continuous music-bed pass in Translation mode (zero blank holes) ---
        TranslationModePassReport trModeReport = await RunTranslationModePassAsync(
            translationModeStream, recognizer, translator, punctuatorFactory, cts.Token);
        reportFixture.RecordTranslationModePass(trModeReport);

        // Unload models and measure post-unload working set / private memory.
        await recognizer.UnloadAsync(cts.Token);
        await translator.UnloadAsync(cts.Token);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        NativeHeap.ReleaseAfterUnload();
        (double postWsMb, double postPrivMb) = SampleMemoryMb();

        bool peakRamOk = bedReport.ActivePeakWorkingSetMb <= OverlayRealtimeGateFixture.MaxActivePeakWorkingSetMb
            && bedReport.ActivePeakPrivateMb <= OverlayRealtimeGateFixture.MaxDualPrivateMb;
        double privateReleaseMb = bedReport.ActivePeakPrivateMb - postPrivMb;
        bool postRamOk = postPrivMb <= OverlayRealtimeGateFixture.MaxPostUnloadPrivateMb
            && privateReleaseMb >= OverlayRealtimeGateFixture.MinUnloadPrivateReleaseMb;

        bedReport = bedReport with
        {
            PostUnloadWorkingSetMb = postWsMb,
            PostUnloadPrivateMb = postPrivMb,
            Passed = bedReport.Passed && peakRamOk && postRamOk,
        };
        reportFixture.RecordFourMinuteMusicBed(bedReport);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"4-min music-bed Dual overlay: firstText={bedReport.FirstOverlayTextMs:F0}ms (preOnset={bedReport.PreOnsetOverlayTextUpdates}), maxGap={bedReport.MaxOverlayUpdateGapMs:F0}ms, maxTrGap={bedReport.MaxTranslationUpdateGapMs:F0}ms, srcToTr(n={bedReport.TranslationLagSamples},untr={bedReport.UntranslatedSegments}) p50/p95/max={bedReport.TranslationLagP50Ms:F0}/{bedReport.TranslationLagP95Ms:F0}/{bedReport.TranslationLagMaxMs:F0}ms, commitToTr p50/p95={bedReport.CommitToTranslationP50Ms:F0}/{bedReport.CommitToTranslationP95Ms:F0}ms, finalToTr(n={bedReport.FinalToTranslationSamples}) p50/p95={bedReport.FinalToTranslationP50Ms:F0}/{bedReport.FinalToTranslationP95Ms:F0}ms, holes={bedReport.CoverageHolesOver3s}, cov={bedReport.SpeechCoverageRatio * 100:F2}%, overlayRecall={bedReport.OverlayWordRecall * 100:F2}%, overlayWer={bedReport.OverlayWer * 100:F2}%, committedRewrites={bedReport.CommittedTextRewrites}, updates(src/vi/fin)={bedReport.SourceOverlayUpdates}/{bedReport.TranslationOverlayUpdates}/{bedReport.FinalsCount}, drops={bedReport.DroppedAudioFrames}, RAM peak WS/Priv={bedReport.ActivePeakWorkingSetMb:F1}/{bedReport.ActivePeakPrivateMb:F1}MB -> postUnload WS/Priv={bedReport.PostUnloadWorkingSetMb:F1}/{bedReport.PostUnloadPrivateMb:F1}MB (release={privateReleaseMb:F1}MB)"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"30s Translation mode: firstText={trModeReport.FirstOverlayTextMs:F0}ms, blankHoles={trModeReport.BlankHolesAfterFirstText} (maxBlank={trModeReport.MaxBlankDurationMs:F0}ms), fallbacks={trModeReport.DimmedFallbackSnapshots}, viUpdates={trModeReport.VietnameseTranslationUpdates}, maxTrGap={trModeReport.MaxTranslationUpdateGapMs:F0}ms"));

        Assert.Equal(0, bedReport.PreOnsetOverlayTextUpdates);
        Assert.InRange(bedReport.FirstOverlayTextMs, 0, 1_000);
        Assert.True(bedReport.MaxOverlayUpdateGapMs <= 1_500, $"maxOverlayUpdateGapMs={bedReport.MaxOverlayUpdateGapMs:F0} ms exceeded 1500 ms.");
        Assert.True(bedReport.TranslationLagSamples >= 10, $"Expected >= 10 translated segments, got {bedReport.TranslationLagSamples}.");
        Assert.Equal(0, bedReport.UntranslatedSegments);
        Assert.True(bedReport.TranslationLagP95Ms <= 2_500, $"sourceToTranslationLagP95Ms={bedReport.TranslationLagP95Ms:F0} ms exceeded 2500 ms.");
        Assert.True(bedReport.TranslationLagMaxMs <= 2_500, $"sourceToTranslationLagMaxMs={bedReport.TranslationLagMaxMs:F0} ms exceeded 2500 ms.");
        Assert.True(bedReport.FinalToTranslationSamples > 0, "Expected > 0 FinalToTranslation latency samples.");
        Assert.True(bedReport.FinalToTranslationP95Ms <= 2_500, $"finalToTranslationP95Ms={bedReport.FinalToTranslationP95Ms:F0} ms exceeded 2500 ms.");
        Assert.True(
            bedReport.MaxTranslationUpdateGapMs <= OverlayRealtimeGateFixture.MaxDualTranslationUpdateGapMs,
            $"maxTranslationUpdateGapMs={bedReport.MaxTranslationUpdateGapMs:F0} ms exceeded {OverlayRealtimeGateFixture.MaxDualTranslationUpdateGapMs:F0} ms.");
        Assert.Equal(0, bedReport.CoverageHolesOver3s);
        Assert.True(bedReport.SpeechCoverageRatio >= 0.95, $"speechCoverageRatio={bedReport.SpeechCoverageRatio:P2} < 95%.");
        Assert.True(bedReport.OverlayWordRecall >= 0.90, $"overlayWordRecall={bedReport.OverlayWordRecall:P2} < 90%.");
        Assert.True(bedReport.OverlayWer <= 0.25, $"overlayWer={bedReport.OverlayWer:P2} > 25%.");
        Assert.Equal(0, bedReport.CommittedTextRewrites);
        Assert.True(bedReport.TranslationOverlayUpdates >= 40, $"Expected continuous Vietnamese overlay updates across 4 minutes, got {bedReport.TranslationOverlayUpdates}.");
        Assert.True(
            peakRamOk,
            $"Dual+Opus-MT RAM peak WS={bedReport.ActivePeakWorkingSetMb:F1} MB (limit {OverlayRealtimeGateFixture.MaxActivePeakWorkingSetMb:F0} MB), Private={bedReport.ActivePeakPrivateMb:F1} MB (limit {OverlayRealtimeGateFixture.MaxDualPrivateMb:F0} MB).");
        Assert.True(
            postRamOk,
            $"PostUnloadPrivateMb={bedReport.PostUnloadPrivateMb:F1} MB (peak={bedReport.ActivePeakPrivateMb:F1} MB, release={privateReleaseMb:F1} MB) failed private memory release gate (<= {OverlayRealtimeGateFixture.MaxPostUnloadPrivateMb:F0} MB and release >= {OverlayRealtimeGateFixture.MinUnloadPrivateReleaseMb:F0} MB).");

        Assert.InRange(trModeReport.FirstOverlayTextMs, 0, 1_500);
        Assert.True(trModeReport.DimmedFallbackSnapshots >= 1, $"Expected >= 1 dimmed source-tail fallback snapshot in Translation mode, got {trModeReport.DimmedFallbackSnapshots}.");
        Assert.Equal(0, trModeReport.BlankHolesAfterFirstText);
        Assert.Equal(0, trModeReport.MaxBlankDurationMs);
        Assert.True(trModeReport.VietnameseTranslationUpdates >= 6, $"Expected continuous Vietnamese updates in Translation mode, got {trModeReport.VietnameseTranslationUpdates}.");
        Assert.True(trModeReport.MaxTranslationUpdateGapMs <= 2_500, $"Translation mode update gap {trModeReport.MaxTranslationUpdateGapMs:F0} ms exceeded 2500 ms.");
    }

    [Fact]
    public async Task Real_fleurs_three_clips_clean_and_music_bed_verify_wer_and_dump_asr_wav()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.OnlinePunctuationEnglish);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        // Start from a clean native/managed baseline so Source-mode RAM measurement is independent of test order.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        NativeHeap.ReleaseAfterUnload();

        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var modelStore = new ModelStore(modelDir);
        string zipformerDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.StreamingEnglish)!);
        string punctDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.OnlinePunctuationEnglish)!);
        Func<IOnlinePunctuator?> punctuatorFactory = () => new SherpaOnnxPunctuator(punctDir);

        await using var recognizer = new SherpaOnnxStreamingRecognizer(new SherpaOnnxStreamingOptions
        {
            ModelDirectory = zipformerDir,
            Hotwords = HotwordList.BuiltInTerms,
        });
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

        FleursPassMetrics clean = await RunFleursLoopbackPassAsync(cleanStream, recognizer, punctuatorFactory, cleanDump, cts.Token);
        FleursPassMetrics music = await RunFleursLoopbackPassAsync(musicStream, recognizer, punctuatorFactory, musicDump, cts.Token);

        double sourcePeakWsMb = Math.Max(clean.PeakWorkingSetMb, music.PeakWorkingSetMb);
        double sourcePeakPrivMb = Math.Max(clean.PeakPrivateMb, music.PeakPrivateMb);

        await recognizer.UnloadAsync(cts.Token);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        NativeHeap.ReleaseAfterUnload();

        bool cleanTapBoundsOk = clean.WavTapDuration >= cleanStream.TotalDuration - TimeSpan.FromSeconds(0.5)
            && clean.WavTapDuration <= clean.ActualCaptureDuration + TimeSpan.FromSeconds(0.5);
        bool musicTapBoundsOk = music.WavTapDuration >= musicStream.TotalDuration - TimeSpan.FromSeconds(0.5)
            && music.WavTapDuration <= music.ActualCaptureDuration + TimeSpan.FromSeconds(0.5);
        bool sourceRamOk = sourcePeakPrivMb <= OverlayRealtimeGateFixture.MaxSourceModePrivateMb;

        bool passed = clean.Wer < OverlayRealtimeGateFixture.MaxFleursCleanWer
            && music.Wer < OverlayRealtimeGateFixture.MaxFleursMusicBedWer
            && sourceRamOk
            && clean.OverlayUpdates >= 20
            && music.OverlayUpdates >= 20
            && cleanTapBoundsOk
            && musicTapBoundsOk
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
            SourceModePeakWorkingSetMb: sourcePeakWsMb,
            SourceModePeakPrivateMb: sourcePeakPrivMb,
            Passed: passed);
        reportFixture.RecordRealFleursWer(report);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS clean: WER={clean.Wer * 100:F2}% ({clean.HypWords}/{clean.RefWords}), overlayUpdates={clean.OverlayUpdates}, tap={clean.WavTapDuration.TotalSeconds:F2}s (stream={cleanStream.TotalDuration.TotalSeconds:F2}s, capture={clean.ActualCaptureDuration.TotalSeconds:F2}s) peak={clean.WavTapPeak:F4}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS -16dB music: WER={music.Wer * 100:F2}% ({music.HypWords}/{music.RefWords}), overlayUpdates={music.OverlayUpdates}, tap={music.WavTapDuration.TotalSeconds:F2}s (stream={musicStream.TotalDuration.TotalSeconds:F2}s, capture={music.ActualCaptureDuration.TotalSeconds:F2}s) peak={music.WavTapPeak:F4}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Source-mode RAM peak WS/Priv={sourcePeakWsMb:F1}/{sourcePeakPrivMb:F1}MB (limit Private <= {OverlayRealtimeGateFixture.MaxSourceModePrivateMb:F0}MB)"));

        Assert.True(
            clean.Wer < OverlayRealtimeGateFixture.MaxFleursCleanWer,
            $"Real FLEURS clean WER {clean.Wer:P2} >= {OverlayRealtimeGateFixture.MaxFleursCleanWer:P0}. Hypothesis: {clean.Hypothesis}");
        Assert.True(
            music.Wer < OverlayRealtimeGateFixture.MaxFleursMusicBedWer,
            $"Real FLEURS -16 dB music-bed WER {music.Wer:P2} >= {OverlayRealtimeGateFixture.MaxFleursMusicBedWer:P0}. Hypothesis: {music.Hypothesis}");
        Assert.True(
            sourceRamOk,
            $"Source-mode peak Private RAM {sourcePeakPrivMb:F1} MB (WS={sourcePeakWsMb:F1} MB) exceeded {OverlayRealtimeGateFixture.MaxSourceModePrivateMb:F0} MB.");
        Assert.True(clean.OverlayUpdates >= 20, $"Expected >= 20 overlay updates on clean FLEURS, got {clean.OverlayUpdates}.");
        Assert.True(music.OverlayUpdates >= 20, $"Expected >= 20 overlay updates on music-bed FLEURS, got {music.OverlayUpdates}.");
        Assert.True(
            cleanTapBoundsOk,
            $"Clean --dump-asr-wav duration {clean.WavTapDuration.TotalSeconds:F2} s outside [{(cleanStream.TotalDuration - TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}, {(clean.ActualCaptureDuration + TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}] s.");
        Assert.True(
            musicTapBoundsOk,
            $"Music --dump-asr-wav duration {music.WavTapDuration.TotalSeconds:F2} s outside [{(musicStream.TotalDuration - TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}, {(music.ActualCaptureDuration + TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}] s.");
        Assert.True(clean.WavTapPeak < 0.999f, $"Clean --dump-asr-wav clipped: peak={clean.WavTapPeak:F4}");
        Assert.True(music.WavTapPeak < 0.999f, $"Music --dump-asr-wav clipped: peak={music.WavTapPeak:F4}");
    }

    [Fact]
    public async Task Fresh_install_setup_defaults_and_auto_detect_both_run_streaming_zipformer_with_live_overlay_translations()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.OnlinePunctuationEnglish, "opus-mt-en-vi", AsrModelAdvisor.Base);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        (float[] fleurs16k, string fleursTranscript, _) = RealSpeechFixtureAudio.LoadConcatenatedClips(interClipGapMs: 200);
        string[] clipIds = RealSpeechFixtureAudio.LoadManifest().Fixtures.Select(static f => f.Id).ToArray();
        ContinuousMusicBedStream fleursStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            fleurs16k, fleursTranscript, clipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.0));

        // Continuous speech without > 300 ms pauses so post-lock overlay update gap is strictly verifiable <= 1500 ms.
        ContinuousMusicBedStream autoContinuousStream = ContinuousMusicBedGenerator.CreateFourMinuteContinuousTalkMusicBed(
            minimumSpeechDuration: TimeSpan.FromSeconds(45),
            musicBedRelativeDb: -16.0,
            introDuration: TimeSpan.FromMilliseconds(200));

        // --- Part 3(a): Exact fresh-install (Settings Missing) -> Setup defaults ---
        (
            string setupSource,
            string setupSpeechId,
            bool setupHasOpus,
            bool setupExplicit,
            string setupEngineLog,
            int setupSrcUpdates,
            int setupTrUpdates
        ) = await RunFreshInstallSetupDefaultsAsync(modelDir, fleursStream, cts.Token);

        // --- Part 3(b): Fresh-install source="auto" -> detects "en" once -> locks to StreamingZipformer ---
        (
            string autoInitialLog,
            string autoLockedLog,
            int autoSwitchCount,
            double autoLockLatencyMs,
            double autoPostLockFirstTextDelayMs,
            double autoPostLockMaxGapMs,
            string autoPersistedSource,
            int autoPostLockSrcUpdates,
            int autoPostLockTrUpdates
        ) = await RunFreshInstallAutoDetectAsync(modelDir, autoContinuousStream, cts.Token);

        string expectedStreamingLog = $"ASR engine active: StreamingZipformer ({AsrModelAdvisor.StreamingEnglish}); source en.";
        bool passed = setupSource == "en"
            && setupSpeechId == AsrModelAdvisor.StreamingEnglish
            && setupHasOpus
            && setupExplicit
            && setupEngineLog == expectedStreamingLog
            && setupSrcUpdates >= 5
            && setupTrUpdates >= 2
            && autoInitialLog.Contains("WindowedWhisper (whisper-base); source auto", StringComparison.Ordinal)
            && autoLockedLog == expectedStreamingLog
            && autoSwitchCount == 1
            && autoLockLatencyMs is > 0 and <= OverlayRealtimeGateFixture.MaxAutoLockLatencyMs
            && autoPostLockFirstTextDelayMs is >= 0 and <= OverlayRealtimeGateFixture.MaxAutoPostLockFirstTextDelayMs
            && autoPostLockMaxGapMs <= 1_500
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
            AutoLockLatencyMs: autoLockLatencyMs,
            AutoPostLockFirstTextDelayMs: autoPostLockFirstTextDelayMs,
            AutoPostLockMaxOverlayUpdateGapMs: autoPostLockMaxGapMs,
            AutoPersistedSourceSetting: autoPersistedSource,
            AutoPostLockOverlaySourceUpdates: autoPostLockSrcUpdates,
            AutoPostLockOverlayTranslationUpdates: autoPostLockTrUpdates,
            Passed: passed));

        output.WriteLine($"Fresh-install Setup: source={setupSource}, model={setupSpeechId}, log='{setupEngineLog}', overlay(src/vi)={setupSrcUpdates}/{setupTrUpdates}");
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Fresh-install Auto: initial='{autoInitialLog}', locked='{autoLockedLog}', switches={autoSwitchCount}, lockLatency={autoLockLatencyMs:F0}ms, postLockFirstText={autoPostLockFirstTextDelayMs:F0}ms, postLockMaxGap={autoPostLockMaxGapMs:F0}ms, persisted={autoPersistedSource}, postLockOverlay(src/vi)={autoPostLockSrcUpdates}/{autoPostLockTrUpdates}"));

        Assert.Equal("en", setupSource);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, setupSpeechId);
        Assert.True(setupHasOpus, "Fresh-install Setup must include opus-mt-en-vi.");
        Assert.True(setupExplicit, "Fresh-install Setup must persist SourceExplicit = true.");
        Assert.Equal(expectedStreamingLog, setupEngineLog);
        Assert.True(setupSrcUpdates >= 5, $"Expected >= 5 live English overlay updates after Setup, got {setupSrcUpdates}.");
        Assert.True(setupTrUpdates >= 2, $"Expected >= 2 live Vietnamese overlay updates after Setup, got {setupTrUpdates}.");

        Assert.Contains("WindowedWhisper (whisper-base); source auto", autoInitialLog, StringComparison.Ordinal);
        Assert.Equal(expectedStreamingLog, autoLockedLog);
        Assert.Equal(1, autoSwitchCount);
        Assert.InRange(autoLockLatencyMs, 1, OverlayRealtimeGateFixture.MaxAutoLockLatencyMs);
        Assert.True(
            autoPostLockFirstTextDelayMs <= OverlayRealtimeGateFixture.MaxAutoPostLockFirstTextDelayMs,
            $"Post-lock first overlay text delay {autoPostLockFirstTextDelayMs:F0} ms exceeded {OverlayRealtimeGateFixture.MaxAutoPostLockFirstTextDelayMs:F0} ms.");
        Assert.True(autoPostLockMaxGapMs <= 1_500, $"Post-lock max overlay update gap {autoPostLockMaxGapMs:F0} ms exceeded 1500 ms.");
        Assert.Equal(LanguageSettings.AutoDetect, autoPersistedSource);
        Assert.True(autoPostLockSrcUpdates >= 5, $"Expected >= 5 post-lock English overlay updates, got {autoPostLockSrcUpdates}.");
        Assert.True(autoPostLockTrUpdates >= 1, $"Expected >= 1 post-lock Vietnamese overlay updates, got {autoPostLockTrUpdates}.");
    }

    private static async Task<FourMinuteMusicBedReport> RunFourMinuteDualPassAsync(
        ContinuousMusicBedStream stream,
        SherpaOnnxStreamingRecognizer recognizer,
        OpusMtTranslator translator,
        Func<IOnlinePunctuator?> punctuatorFactory,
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
        await using var pipeline = new CaptionPipeline(
            recognizer,
            TimeProvider.System,
            options,
            localTranslator: translator,
            history: history,
            punctuatorFactory: punctuatorFactory);

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        overlayVm.AttachPresenter();

        // Record lightweight (timestamp, rendered VM lines) frames on the presenter thread; run heavy analysis offline.
        var vmGate = new Lock();
        long streamStartStamp = 0;
        var recordedFrames = new List<OverlayFrameRecord>(2_048);

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long nowStamp = Stopwatch.GetTimestamp();
            lock (vmGate)
            {
                if (overlayVm.ApplySnapshot(snapshot) == CaptionChanges.None)
                {
                    return;
                }

                recordedFrames.Add(new OverlayFrameRecord(
                    nowStamp,
                    overlayVm.SourceLine(0),
                    overlayVm.SourceLine(1),
                    overlayVm.TranslationLine(0),
                    overlayVm.TranslationLine(1),
                    overlayVm.IsBadgeVisible));
            }
        };

        await pipeline.StartAsync(loopback, "overlay-gate-4min").WaitAsync(LifecycleTimeout, ct);
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(10), ct);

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
        await Task.Delay(TimeSpan.FromMilliseconds(1_000), ct);

        await ramCts.CancelAsync();
        await ramSampler;

        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        await pipeline.StopAsync().WaitAsync(LifecycleTimeout, ct);
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(15), ct);

        // --- Offline analysis of recorded CaptionOverlayViewModel frames ---
        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;
        TimeSpan? firstOverlayTextAt = null;
        int preOnsetUpdates = 0;
        string lastSource = string.Empty;
        string lastTranslation = string.Empty;
        var sourceUpdateTimes = new List<TimeSpan>(1_024);
        var translationUpdateTimes = new List<TimeSpan>(256);
        var firstSourceAppearBySegment = new Dictionary<long, TimeSpan>();
        var firstCommitAppearBySegment = new Dictionary<long, TimeSpan>();
        var firstTranslationAppearBySegment = new Dictionary<long, TimeSpan>();
        var renderedSourceLines = new Dictionary<long, string>();
        var committedWordsByLineId = new Dictionary<long, string[]>();
        var pendingOneWordRolls = new List<(long LineId, string DroppedWord)>();
        int committedTextRewrites = 0;
        int vietnameseDiacriticHits = 0;
        bool badgeEverActiveDuringSpeech = false;

        foreach (OverlayFrameRecord frame in recordedFrames)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, frame.TimestampTicks);
            if (elapsed >= stream.IntroDuration && elapsed <= speechEnd && frame.IsBadgeVisible)
            {
                badgeEverActiveDuringSpeech = true;
            }

            RecordLineMetrics(frame.Src0, elapsed, stream.IntroDuration, renderedSourceLines, committedWordsByLineId, pendingOneWordRolls, ref committedTextRewrites, firstSourceAppearBySegment, firstCommitAppearBySegment);
            RecordLineMetrics(frame.Src1, elapsed, stream.IntroDuration, renderedSourceLines, committedWordsByLineId, pendingOneWordRolls, ref committedTextRewrites, firstSourceAppearBySegment, firstCommitAppearBySegment);
            RecordTranslationAppearance(frame.Tr0, elapsed, firstTranslationAppearBySegment);
            RecordTranslationAppearance(frame.Tr1, elapsed, firstTranslationAppearBySegment);

            string src = CombineLines(frame.Src0, frame.Src1);
            if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSource, StringComparison.Ordinal))
            {
                lastSource = src;
                if (elapsed < stream.IntroDuration)
                {
                    preOnsetUpdates++;
                }
                else
                {
                    firstOverlayTextAt ??= elapsed;
                    sourceUpdateTimes.Add(elapsed);
                }
            }

            string tr = CombineNonFallbackLines(frame.Tr0, frame.Tr1);
            if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, lastTranslation, StringComparison.Ordinal))
            {
                lastTranslation = tr;
                translationUpdateTimes.Add(elapsed);
                if (HasVietnameseDiacritics(tr))
                {
                    vietnameseDiacriticHits++;
                }
            }
        }

        // Any 1-word committed shrink is a rewrite unless that trailing word cleanly rolled to the start of lineId + 1.
        foreach ((long lineId, string droppedWord) in pendingOneWordRolls)
        {
            bool cleanRoll = renderedSourceLines.TryGetValue(lineId + 1, out string? nextText)
                && OverlayRealtimeGateFixture.Tokenize(nextText) is { Length: > 0 } nextWords
                && string.Equals(nextWords[0], droppedWord, StringComparison.Ordinal);
            if (!cleanRoll)
            {
                committedTextRewrites++;
            }
        }

        Assert.NotNull(firstOverlayTextAt);
        Assert.False(badgeEverActiveDuringSpeech, "Translation-unavailable badge became active during healthy local translation.");
        Assert.True(vietnameseDiacriticHits >= 10, $"Expected genuine Vietnamese translations with diacritics, saw {vietnameseDiacriticHits}.");

        double firstOverlayTextMs = (firstOverlayTextAt!.Value - stream.IntroDuration).TotalMilliseconds;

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

        // Honest end-to-end source-appearance (including unstable tail) -> first non-fallback Vietnamese translation lag.
        var sourceToTrLags = new List<double>(firstSourceAppearBySegment.Count);
        var commitToTrLags = new List<double>(firstCommitAppearBySegment.Count);
        int untranslatedSegments = 0;

        foreach ((long segId, TimeSpan appearedAt) in firstSourceAppearBySegment)
        {
            if (firstTranslationAppearBySegment.TryGetValue(segId, out TimeSpan translatedAt))
            {
                sourceToTrLags.Add(Math.Max(0, (translatedAt - appearedAt).TotalMilliseconds));
                if (firstCommitAppearBySegment.TryGetValue(segId, out TimeSpan committedAt))
                {
                    commitToTrLags.Add(Math.Max(0, (translatedAt - committedAt).TotalMilliseconds));
                }
            }
            else if (appearedAt <= speechEnd - TimeSpan.FromSeconds(2))
            {
                untranslatedSegments++;
                sourceToTrLags.Add(Math.Max(0, (speechEnd - appearedAt).TotalMilliseconds));
            }
        }

        double trLagP50 = sourceToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(sourceToTrLags, 0.50) : double.NaN;
        double trLagP95 = sourceToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(sourceToTrLags, 0.95) : double.NaN;
        double trLagMax = sourceToTrLags.Count > 0 ? sourceToTrLags.Max() : double.NaN;
        double commitLagP50 = commitToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(commitToTrLags, 0.50) : double.NaN;
        double commitLagP95 = commitToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(commitToTrLags, 0.95) : double.NaN;

        long finalToTrSamples = metrics.Latency.FinalToTranslation.TotalSampleCount;
        double finalToTrP50 = metrics.Latency.FinalToTranslation.P50?.TotalMilliseconds ?? double.NaN;
        double finalToTrP95 = metrics.Latency.FinalToTranslation.P95?.TotalMilliseconds ?? double.NaN;

        // Dual-pass Vietnamese max update gap across speech body (including tail up to speechEnd).
        List<TimeSpan> postOnsetTrTimes = translationUpdateTimes.Where(t => t >= stream.IntroDuration).ToList();
        double maxTranslationUpdateGapMs = double.PositiveInfinity;
        if (postOnsetTrTimes.Count >= 2 && postOnsetTrTimes[0] <= speechEnd)
        {
            maxTranslationUpdateGapMs = 0;
            TimeSpan prevTr = postOnsetTrTimes[0];
            for (int i = 1; i < postOnsetTrTimes.Count; i++)
            {
                TimeSpan ts = postOnsetTrTimes[i];
                if (ts > speechEnd)
                {
                    break;
                }

                double gapMs = (ts - prevTr).TotalMilliseconds;
                if (gapMs > maxTranslationUpdateGapMs)
                {
                    maxTranslationUpdateGapMs = gapMs;
                }

                prevTr = ts;
            }

            double trTailGap = Math.Max(0, (speechEnd - prevTr).TotalMilliseconds);
            if (trTailGap > maxTranslationUpdateGapMs)
            {
                maxTranslationUpdateGapMs = trTailGap;
            }
        }

        // Real overlay-level word recall & WER over distinct LineIds rendered by CaptionOverlayViewModel.
        string overlayText = string.Join(' ', renderedSourceLines.OrderBy(static kv => kv.Key).Select(static kv => kv.Value));
        WordAlignmentResult overlayAlignment = OverlayRealtimeGateFixture.ComputeWordAlignment(stream.Transcript, overlayText);

        List<HistoryEntry> finals = [.. history.ListSessions().SelectMany(s => history.ReadEntries(s.Id))];
        SpeechSpan[] finalSpans = finals
            .Where(static f => !string.IsNullOrWhiteSpace(f.SourceText) && f.EndOffset > f.StartOffset)
            .Select(static f => new SpeechSpan(f.StartOffset, f.EndOffset))
            .ToArray();
        SpeechCoverageResult coverage = SpeechCoverage.Measure(stream.SpeechSpans, finalSpans, TimeSpan.FromMilliseconds(500));

        string historyHypothesis = string.Join(' ', finals.Select(static f => f.SourceText));
        (double historyWer, _, _) = OverlayRealtimeGateFixture.ComputeWer(stream.Transcript, historyHypothesis);

        bool passed = preOnsetUpdates == 0
            && firstOverlayTextMs is >= 0 and <= 1_000
            && maxGapMs <= 1_500
            && sourceToTrLags.Count >= 10
            && untranslatedSegments == 0
            && trLagP95 <= 2_500
            && trLagMax <= 2_500
            && finalToTrSamples > 0
            && finalToTrP95 <= 2_500
            && maxTranslationUpdateGapMs <= OverlayRealtimeGateFixture.MaxDualTranslationUpdateGapMs
            && holesOver3s == 0
            && coverage.Ratio >= 0.95
            && overlayAlignment.WordRecall >= 0.90
            && overlayAlignment.Wer <= 0.25
            && committedTextRewrites == 0
            && translationUpdateTimes.Count >= 40;

        return new FourMinuteMusicBedReport(
            SpeechDurationSec: stream.SpeechDuration.TotalSeconds,
            IntroDurationSec: stream.IntroDuration.TotalSeconds,
            MusicBedRelativeDb: stream.MeasuredBedRelativeDb,
            MaxSpeechBodySilenceRunMs: stream.MaxSpeechBodySilenceRunMs,
            FirstOverlayTextMs: firstOverlayTextMs,
            PreOnsetOverlayTextUpdates: preOnsetUpdates,
            MaxOverlayUpdateGapMs: maxGapMs,
            TranslationLagSamples: sourceToTrLags.Count,
            UntranslatedSegments: untranslatedSegments,
            TranslationLagP50Ms: trLagP50,
            TranslationLagP95Ms: trLagP95,
            TranslationLagMaxMs: trLagMax,
            CommitToTranslationP50Ms: commitLagP50,
            CommitToTranslationP95Ms: commitLagP95,
            FinalToTranslationSamples: finalToTrSamples,
            FinalToTranslationP50Ms: finalToTrP50,
            FinalToTranslationP95Ms: finalToTrP95,
            MaxTranslationUpdateGapMs: maxTranslationUpdateGapMs,
            CoverageHolesOver3s: holesOver3s,
            SpeechCoverageRatio: coverage.Ratio,
            LongestCoverageGapMs: coverage.LongestGap.TotalMilliseconds,
            OverlayWordRecall: overlayAlignment.WordRecall,
            OverlayWer: overlayAlignment.Wer,
            HistoryWer: historyWer,
            SourceOverlayUpdates: sourceUpdateTimes.Count,
            TranslationOverlayUpdates: translationUpdateTimes.Count,
            FinalsCount: finals.Count,
            CommittedTextRewrites: committedTextRewrites,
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
        Func<IOnlinePunctuator?> punctuatorFactory,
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
        await using var pipeline = new CaptionPipeline(
            recognizer,
            TimeProvider.System,
            options,
            localTranslator: translator,
            punctuatorFactory: punctuatorFactory);

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        overlayVm.AttachPresenter();

        var vmGate = new Lock();
        long streamStartStamp = 0;
        var recordedFrames = new List<OverlayFrameRecord>(512);

        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long nowStamp = Stopwatch.GetTimestamp();
            lock (vmGate)
            {
                if (overlayVm.ApplySnapshot(snapshot) == CaptionChanges.None)
                {
                    return;
                }

                recordedFrames.Add(new OverlayFrameRecord(
                    nowStamp,
                    overlayVm.SourceLine(0),
                    overlayVm.SourceLine(1),
                    overlayVm.TranslationLine(0),
                    overlayVm.TranslationLine(1),
                    overlayVm.IsBadgeVisible));
            }
        };

        await pipeline.StartAsync(loopback, "overlay-gate-translation-mode").WaitAsync(LifecycleTimeout, ct);
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(10), ct);

        streamStartStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(stream, () => backend.LatestClient, streamStartStamp, trailingSilentPackets: 120, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(800), ct);

        await pipeline.StopAsync().WaitAsync(LifecycleTimeout, ct);
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(15), ct);

        Assert.Equal(CaptionMode.Translation, overlayVm.Mode);

        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;
        TimeSpan? firstVisibleAt = null;
        bool currentlyBlank = true;
        TimeSpan? blankStartedAt = null;
        int blankHoles = 0;
        double maxBlankMs = 0;
        int dimmedFallbackSnapshots = 0;
        string lastViText = string.Empty;
        var viUpdateTimes = new List<TimeSpan>(64);

        foreach (OverlayFrameRecord frame in recordedFrames)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, frame.TimestampTicks);
            CaptionLine l0 = frame.Tr0;
            CaptionLine l1 = frame.Tr1;
            bool hasAny = !l0.IsEmpty || !l1.IsEmpty;
            bool hasFallback = (!l0.IsEmpty && l0.IsSourceFallback) || (!l1.IsEmpty && l1.IsSourceFallback);
            string viOnly = CombineNonFallbackLines(l0, l1);

            if (hasFallback)
            {
                dimmedFallbackSnapshots++;
            }

            if (hasAny && elapsed >= stream.IntroDuration)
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
            else if (!hasAny && firstVisibleAt.HasValue && elapsed <= speechEnd && !currentlyBlank)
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

        Assert.NotNull(firstVisibleAt);

        List<TimeSpan> postOnsetViTimes = viUpdateTimes.Where(t => t >= stream.IntroDuration).ToList();
        double maxViGapMs = double.PositiveInfinity;
        if (postOnsetViTimes.Count >= 2 && postOnsetViTimes[0] <= speechEnd)
        {
            maxViGapMs = 0;
            TimeSpan prevVi = postOnsetViTimes[0];
            for (int i = 1; i < postOnsetViTimes.Count; i++)
            {
                if (postOnsetViTimes[i] > speechEnd)
                {
                    break;
                }

                double gap = (postOnsetViTimes[i] - prevVi).TotalMilliseconds;
                if (gap > maxViGapMs)
                {
                    maxViGapMs = gap;
                }

                prevVi = postOnsetViTimes[i];
            }

            double tailViGap = Math.Max(0, (speechEnd - prevVi).TotalMilliseconds);
            if (tailViGap > maxViGapMs)
            {
                maxViGapMs = tailViGap;
            }
        }

        double firstMs = (firstVisibleAt!.Value - stream.IntroDuration).TotalMilliseconds;
        bool passed = firstMs is >= 0 and <= 1_500
            && dimmedFallbackSnapshots >= 1
            && blankHoles == 0
            && maxBlankMs == 0
            && viUpdateTimes.Count >= 6
            && maxViGapMs <= 2_500;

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
        Func<IOnlinePunctuator?> punctuatorFactory,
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
            history: history,
            punctuatorFactory: punctuatorFactory);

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

        long captureStartStamp = Stopwatch.GetTimestamp();
        await pipeline.StartAsync(tapSource, "fleurs").WaitAsync(LifecycleTimeout, ct);
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(10), ct);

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
                    await Task.Delay(TimeSpan.FromSeconds(1), ramCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }, CancellationToken.None);

        long streamStartStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(stream, () => backend.LatestClient, streamStartStamp, trailingSilentPackets: 120, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(500), ct);

        await ramCts.CancelAsync();
        await ramSampler;

        await pipeline.StopAsync().WaitAsync(LifecycleTimeout, ct);
        TimeSpan actualCaptureDuration = Stopwatch.GetElapsedTime(captureStartStamp);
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
        return new FleursPassMetrics(wer, refWords, hypWords, hypothesis, tapDuration, actualCaptureDuration, peak, overlayUpdates, peakWsMb, peakPrivMb);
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
        string punctDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.OnlinePunctuationEnglish)!);
        var pipelineFactory = new CaptionPipelineFactory(
            TimeProvider.System,
            paths.HistoryDirectory,
            punctuatorFactory: () => new SherpaOnnxPunctuator(punctDir));
        var logger = new CapturingLogger<AppController>();

        await using var controller = new AppController(
            settingsAdapter, inventory, catalog, transcriberFactory, translatorFactory, sourceFactory, pipelineFactory, logger, TimeProvider.System);
        using var shell = new AppControllerAdapter(controller);
        await shell.InitializeAsync().WaitAsync(LifecycleTimeout, ct);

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
        var recordedFrames = new List<OverlayFrameRecord>(256);

        void OnSnapshot(object? sender, CaptionPresentationSnapshot snapshot)
        {
            long nowStamp = Stopwatch.GetTimestamp();
            lock (vmGate)
            {
                if (overlayVm.ApplySnapshot(snapshot) == CaptionChanges.None)
                {
                    return;
                }

                recordedFrames.Add(new OverlayFrameRecord(
                    nowStamp,
                    overlayVm.SourceLine(0),
                    overlayVm.SourceLine(1),
                    overlayVm.TranslationLine(0),
                    overlayVm.TranslationLine(1),
                    overlayVm.IsBadgeVisible));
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
        await setupVm.ConfirmAndStartDownloadAsync().WaitAsync(LifecycleTimeout, ct);
        AttachPresenter(controller.Presenter);

        AppSettings saved = await controller.GetSettingsAsync().WaitAsync(LifecycleTimeout, ct);
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(15), ct);

        long startStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(speechStream, () => backend.LatestClient, startStamp, trailingSilentPackets: 120, ct: ct, maxPackets: 1_800);
        await Task.Delay(TimeSpan.FromMilliseconds(800), ct);

        await controller.StopAsync().WaitAsync(LifecycleTimeout, ct);
        controller.PresenterChanged -= AttachPresenter;
        AttachPresenter(null);

        string lastSrc = string.Empty;
        string lastTr = string.Empty;
        int srcUpdates = 0;
        int trUpdates = 0;
        foreach (OverlayFrameRecord frame in recordedFrames)
        {
            string src = CombineLines(frame.Src0, frame.Src1);
            string tr = CombineNonFallbackLines(frame.Tr0, frame.Tr1);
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

        string activeLine = logger.Messages.FirstOrDefault(static m => m.StartsWith("ASR engine active:", StringComparison.Ordinal)) ?? string.Empty;
        return (selectedSource, selectedSpeechId, hasOpus, saved.Languages.SourceExplicit, activeLine, srcUpdates, trUpdates);
    }

    private static async Task<(string InitialLog, string LockedLog, int SwitchCount, double LockLatencyMs, double PostLockFirstTextDelayMs, double PostLockMaxGapMs, string PersistedSource, int PostLockSrc, int PostLockTr)>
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
        string punctDir = modelStore.GetModelPath(catalog.FindById(AsrModelAdvisor.OnlinePunctuationEnglish)!);
        var pipelineFactory = new CaptionPipelineFactory(
            TimeProvider.System,
            paths.HistoryDirectory,
            punctuatorFactory: () => new SherpaOnnxPunctuator(punctDir));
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
        }).WaitAsync(LifecycleTimeout, ct);

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        var vmGate = new Lock();
        CaptionPresenter? attachedPresenter = null;
        int presenterGeneration = 0;
        var postLockFrames = new List<OverlayFrameRecord>(512);
        var lockedTcs = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnSnapshot(object? sender, CaptionPresentationSnapshot snapshot)
        {
            long nowStamp = Stopwatch.GetTimestamp();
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

                postLockFrames.Add(new OverlayFrameRecord(
                    nowStamp,
                    overlayVm.SourceLine(0),
                    overlayVm.SourceLine(1),
                    overlayVm.TranslationLine(0),
                    overlayVm.TranslationLine(1),
                    overlayVm.IsBadgeVisible));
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
                    overlayVm.AttachPresenter();
                    presenter.SnapshotChanged += OnSnapshot;
                    if (presenterGeneration == 2)
                    {
                        lockedTcs.TrySetResult(Stopwatch.GetTimestamp());
                    }
                }
            }
        }

        controller.PresenterChanged += AttachPresenter;
        await controller.StartAsync().WaitAsync(LifecycleTimeout, ct);
        await WaitForLatestStartedClientAsync(backend, TimeSpan.FromSeconds(20), ct);

        long startStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(speechStream, () => backend.LatestClient, startStamp, trailingSilentPackets: 150, ct);
        await Task.Delay(TimeSpan.FromMilliseconds(1_000), ct);

        AppSettings after = await controller.GetSettingsAsync().WaitAsync(LifecycleTimeout, ct);
        await controller.StopAsync().WaitAsync(LifecycleTimeout, ct);
        controller.PresenterChanged -= AttachPresenter;
        AttachPresenter(null);

        long lockedStamp = await lockedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        TimeSpan lockedElapsed = Stopwatch.GetElapsedTime(startStamp, lockedStamp);
        double lockLatencyMs = (lockedElapsed - speechStream.IntroDuration).TotalMilliseconds;

        TimeSpan speechEnd = speechStream.IntroDuration + speechStream.SpeechDuration;
        string lastSrc = string.Empty;
        string lastTr = string.Empty;
        var postLockSrcTimes = new List<TimeSpan>(256);
        int postLockTrUpdates = 0;

        foreach (OverlayFrameRecord frame in postLockFrames)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(startStamp, frame.TimestampTicks);
            string src = CombineLines(frame.Src0, frame.Src1);
            string tr = CombineNonFallbackLines(frame.Tr0, frame.Tr1);
            if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSrc, StringComparison.Ordinal))
            {
                lastSrc = src;
                postLockSrcTimes.Add(elapsed);
            }

            if (!string.IsNullOrWhiteSpace(tr) && !string.Equals(tr, lastTr, StringComparison.Ordinal) && HasVietnameseDiacritics(tr))
            {
                lastTr = tr;
                postLockTrUpdates++;
            }
        }

        double postLockFirstTextDelayMs = postLockSrcTimes.Count > 0
            ? Math.Max(0, (postLockSrcTimes[0] - lockedElapsed).TotalMilliseconds)
            : double.PositiveInfinity;

        double postLockMaxGapMs = postLockSrcTimes.Count >= 2 ? 0 : double.PositiveInfinity;
        if (postLockSrcTimes.Count >= 2)
        {
            TimeSpan prev = postLockSrcTimes[0];
            for (int i = 1; i < postLockSrcTimes.Count; i++)
            {
                if (postLockSrcTimes[i] > speechEnd)
                {
                    break;
                }

                double gap = (postLockSrcTimes[i] - prev).TotalMilliseconds;
                if (gap > postLockMaxGapMs)
                {
                    postLockMaxGapMs = gap;
                }

                prev = postLockSrcTimes[i];
            }

            double tailGap = Math.Max(0, (speechEnd - prev).TotalMilliseconds);
            if (tailGap > postLockMaxGapMs)
            {
                postLockMaxGapMs = tailGap;
            }
        }

        List<string> engineLines = logger.Messages
            .Where(static m => m.StartsWith("ASR engine active:", StringComparison.Ordinal))
            .ToList();
        string initialLog = engineLines.FirstOrDefault() ?? string.Empty;
        string expectedToken = $"StreamingZipformer ({AsrModelAdvisor.StreamingEnglish})";
        List<string> streamingLines = engineLines
            .Where(m => m.Contains(expectedToken, StringComparison.Ordinal))
            .ToList();
        string lockedLog = streamingLines.FirstOrDefault() ?? string.Empty;

        return (initialLog, lockedLog, streamingLines.Count, lockLatencyMs, postLockFirstTextDelayMs, postLockMaxGapMs, after.Languages.Source, postLockSrcTimes.Count, postLockTrUpdates);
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

    private static void RecordLineMetrics(
        CaptionLine line,
        TimeSpan elapsed,
        TimeSpan introDuration,
        Dictionary<long, string> renderedSourceLines,
        Dictionary<long, string[]> committedWordsByLineId,
        List<(long LineId, string DroppedWord)> pendingOneWordRolls,
        ref int committedTextRewrites,
        Dictionary<long, TimeSpan> firstSourceAppearBySegment,
        Dictionary<long, TimeSpan> firstCommitAppearBySegment)
    {
        if (line.IsEmpty)
        {
            return;
        }

        if (line.LineId > 0)
        {
            renderedSourceLines[line.LineId] = line.Text;

            if (!line.CommittedSpan.IsEmpty)
            {
                string[] currCommitted = OverlayRealtimeGateFixture.Tokenize(line.CommittedText.ToString());
                if (currCommitted.Length > 0)
                {
                    if (committedWordsByLineId.TryGetValue(line.LineId, out string[]? prevCommitted))
                    {
                        bool rewritten = false;
                        int overlap = Math.Min(prevCommitted.Length, currCommitted.Length);
                        for (int i = 0; i < overlap; i++)
                        {
                            if (!string.Equals(prevCommitted[i], currCommitted[i], StringComparison.Ordinal))
                            {
                                rewritten = true;
                                break;
                            }
                        }

                        if (!rewritten && currCommitted.Length < prevCommitted.Length)
                        {
                            if (currCommitted.Length == prevCommitted.Length - 1)
                            {
                                pendingOneWordRolls.Add((line.LineId, prevCommitted[^1]));
                            }
                            else
                            {
                                rewritten = true;
                            }
                        }

                        if (rewritten)
                        {
                            committedTextRewrites++;
                        }
                    }

                    committedWordsByLineId[line.LineId] = currCommitted;
                }
            }
        }

        if (line.SegmentId > 0 && elapsed >= introDuration)
        {
            firstSourceAppearBySegment.TryAdd(line.SegmentId, elapsed);
            if (!line.CommittedSpan.IsEmpty)
            {
                firstCommitAppearBySegment.TryAdd(line.SegmentId, elapsed);
            }
        }
    }

    private static void RecordTranslationAppearance(
        CaptionLine line,
        TimeSpan elapsed,
        Dictionary<long, TimeSpan> firstTranslationAppearBySegment)
    {
        if (!line.IsEmpty && !line.IsSourceFallback && line.SegmentId > 0)
        {
            firstTranslationAppearBySegment.TryAdd(line.SegmentId, elapsed);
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

    private readonly record struct OverlayFrameRecord(
        long TimestampTicks,
        CaptionLine Src0,
        CaptionLine Src1,
        CaptionLine Tr0,
        CaptionLine Tr1,
        bool IsBadgeVisible);

    private sealed record FleursPassMetrics(
        double Wer,
        int RefWords,
        int HypWords,
        string Hypothesis,
        TimeSpan WavTapDuration,
        TimeSpan ActualCaptureDuration,
        float WavTapPeak,
        int OverlayUpdates,
        double PeakWorkingSetMb,
        double PeakPrivateMb);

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
