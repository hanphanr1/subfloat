using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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
using SubFloat.Engines.Translation.Remote;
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
            $"4-min music-bed Dual overlay: firstText={bedReport.FirstOverlayTextMs:F0}ms (preOnset={bedReport.PreOnsetOverlayTextUpdates}), maxGap={bedReport.MaxOverlayUpdateGapMs:F0}ms, maxTrGap={bedReport.MaxTranslationUpdateGapMs:F0}ms, srcToTr(n={bedReport.TranslationLagSamples},untr={bedReport.UntranslatedSegments}) p50/p95/max={bedReport.TranslationLagP50Ms:F0}/{bedReport.TranslationLagP95Ms:F0}/{bedReport.TranslationLagMaxMs:F0}ms, chunkDispatchToTr(n={bedReport.ChunkDispatchToOverlayTrSamples},unrendered={bedReport.UnrenderedLiveChunks}) p50/p95/max={bedReport.ChunkDispatchToOverlayTrP50Ms:F0}/{bedReport.ChunkDispatchToOverlayTrP95Ms:F0}/{bedReport.ChunkDispatchToOverlayTrMaxMs:F0}ms, firstCommitToTr p50/p95={bedReport.FirstCommitToOverlayTrP50Ms:F0}/{bedReport.FirstCommitToOverlayTrP95Ms:F0}ms, finalToTr(vadOnset n={bedReport.FinalToTranslationSamples}) p50/p95={bedReport.FinalToTranslationP50Ms:F0}/{bedReport.FinalToTranslationP95Ms:F0}ms, maxChunksBehind={bedReport.MaxCommittedChunksBehind}, holes={bedReport.CoverageHolesOver3s}, cov={bedReport.SpeechCoverageRatio * 100:F2}%, overlayRecall={bedReport.OverlayWordRecall * 100:F2}%, overlayWer={bedReport.OverlayWer * 100:F2}%, committedRewrites={bedReport.CommittedTextRewrites}, updates(src/vi/fin)={bedReport.SourceOverlayUpdates}/{bedReport.TranslationOverlayUpdates}/{bedReport.FinalsCount}, drops={bedReport.DroppedAudioFrames}, RAM peak WS/Priv={bedReport.ActivePeakWorkingSetMb:F1}/{bedReport.ActivePeakPrivateMb:F1}MB -> postUnload WS/Priv={bedReport.PostUnloadWorkingSetMb:F1}/{bedReport.PostUnloadPrivateMb:F1}MB (release={privateReleaseMb:F1}MB)"));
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
        Assert.True(bedReport.ChunkDispatchToOverlayTrSamples >= 20, $"Expected >= 20 dispatched live chunks across 4 minutes, got {bedReport.ChunkDispatchToOverlayTrSamples}.");
        Assert.Equal(0, bedReport.UnrenderedLiveChunks);
        Assert.True(
            !double.IsNaN(bedReport.ChunkDispatchToOverlayTrP95Ms) && bedReport.ChunkDispatchToOverlayTrP95Ms <= OverlayRealtimeGateFixture.MaxChunkDispatchToOverlayTrP95Ms,
            $"chunkDispatchToOverlayTrP95Ms={bedReport.ChunkDispatchToOverlayTrP95Ms:F0} ms exceeded {OverlayRealtimeGateFixture.MaxChunkDispatchToOverlayTrP95Ms:F0} ms.");
        Assert.True(bedReport.FinalToTranslationSamples > 0, "Expected > 0 FinalToTranslation latency samples.");
        Assert.True(
            !double.IsNaN(bedReport.FinalToTranslationP95Ms) && bedReport.FinalToTranslationP95Ms <= OverlayRealtimeGateFixture.MaxFinalToTranslationP95Ms,
            $"finalToTranslationP95Ms={bedReport.FinalToTranslationP95Ms:F0} ms exceeded {OverlayRealtimeGateFixture.MaxFinalToTranslationP95Ms:F0} ms.");
        Assert.True(
            bedReport.MaxCommittedChunksBehind <= OverlayRealtimeGateFixture.MaxAllowedCommittedChunksBehind,
            $"maxCommittedChunksBehind={bedReport.MaxCommittedChunksBehind} exceeded {OverlayRealtimeGateFixture.MaxAllowedCommittedChunksBehind}.");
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
    public async Task Pipelined_streaming_remote_mock_meets_overlay_lag_refinement_and_ram_gates()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.OnlinePunctuationEnglish);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        // Clean native/managed baseline so remote-mode RAM (<= 400 MB Private) is independent of earlier tests.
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

        // Warm up the streaming ONNX graph once so cold-start paging/JIT does not skew first live caption latency.
        using (IStreamingRecognizerSession warmupSession = recognizer.CreateSession())
        {
            warmupSession.Accept(new float[AudioFormat.CaptionSampleRate / 2]);
            warmupSession.Flush();
        }

        const int ttftMs = 80;
        const int chunkCompletionMs = 400;
        const int refinementCompletionMs = 1_100;
        await using var sseServer = new LoopbackSseMockServer(ttftMs, chunkCompletionMs, refinementCompletionMs);
        using var liveTranslator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(
                baseUrl: sseServer.DraftBaseUrl,
                model: "MiniMax-M3.1-Flash",
                maxRetries: 0,
                maxConcurrency: 3));
        using var refinementTranslator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(
                baseUrl: sseServer.RefineBaseUrl,
                model: "MiniMax-M3.1-Flash",
                maxRetries: 0,
                maxConcurrency: 3));
        var timestampingTranslator = new TimestampingTranslator(liveTranslator, refinementTranslator);

        // Build a ~52 s real human speech stream of 5 DISTINCT clips (zero duplicates) over a -16 dB continuous music bed.
        // Live chunks stream fast (80 ms TTFT, 400 ms completion) while sentence refinements take 1100 ms so
        // refinement + next-segment live prefix deterministically overlap across slots (peakConcurrent >= 2) while
        // other sentence pauses let refinements apply in place on CaptionOverlayViewModel (0 line jumps).
        string[] remoteClipFiles =
        [
            "ami_menus_programme.wav",
            "fleurs_tech_telescopes.wav",
            "fleurs_tech_experimentation.wav",
            "fleurs_tech_scaffolding.wav",
            "fleurs_tech_internet.wav",
        ];
        int[] remoteInterClipGapsMs = [1_550, 1_150, 1_550, 1_150];
        RealSpeechFixtureManifest realManifest = RealSpeechFixtureAudio.LoadManifest();
        var realByFile = realManifest.Fixtures.ToDictionary(static f => f.File, StringComparer.Ordinal);
        var remoteClips = new float[remoteClipFiles.Length][];
        var remoteTexts = new string[remoteClipFiles.Length];
        var remoteIds = new string[remoteClipFiles.Length];
        int remoteTotalSamples = 0;
        for (int i = 0; i < remoteClipFiles.Length; i++)
        {
            RealSpeechFixtureEntry entry = realByFile[remoteClipFiles[i]];
            remoteClips[i] = RealSpeechFixtureAudio.ReadSamples(entry.File, out _, out _);
            remoteTexts[i] = entry.Text;
            remoteIds[i] = entry.Id;
            if (i > 0)
            {
                remoteTotalSamples += remoteInterClipGapsMs[i - 1] * AudioFormat.CaptionSampleRate / 1_000;
            }

            remoteTotalSamples += remoteClips[i].Length;
        }

        var remoteSpeech16k = new float[remoteTotalSamples];
        int remoteWritePos = 0;
        for (int i = 0; i < remoteClips.Length; i++)
        {
            if (i > 0)
            {
                remoteWritePos += remoteInterClipGapsMs[i - 1] * AudioFormat.CaptionSampleRate / 1_000;
            }

            remoteClips[i].CopyTo(remoteSpeech16k.AsSpan(remoteWritePos));
            remoteWritePos += remoteClips[i].Length;
        }

        ContinuousMusicBedStream stream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            remoteSpeech16k,
            string.Join(' ', remoteTexts),
            remoteIds,
            musicBedRelativeDb: -16.0,
            introDuration: TimeSpan.FromSeconds(2.0),
            trailingDuration: TimeSpan.FromSeconds(1.5));

        PipelinedStreamingOverlayReport remoteReport = await RunPipelinedStreamingOverlayPassAsync(
            stream,
            recognizer,
            timestampingTranslator,
            sseServer,
            punctuatorFactory,
            ttftMs,
            chunkCompletionMs,
            refinementCompletionMs,
            output,
            cts.Token);
        reportFixture.RecordPipelinedStreamingOverlay(remoteReport);

        await recognizer.UnloadAsync(cts.Token);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        NativeHeap.ReleaseAfterUnload();

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Pipelined streaming remote overlay ({remoteReport.SpeechDurationSec:F1}s): firstText={remoteReport.FirstOverlayTextMs:F0}ms, maxGap={remoteReport.MaxOverlayUpdateGapMs:F0}ms, srcToTr(n={remoteReport.TranslationLagSamples},untr={remoteReport.UntranslatedSegments}) p50/p95={remoteReport.SourceToTranslationP50Ms:F0}/{remoteReport.SourceToTranslationP95Ms:F0}ms, chunkDispatchToTr(n={remoteReport.ChunkDispatchToOverlayTrSamples},unrendered={remoteReport.UnrenderedLiveChunks}) p50/p95/max={remoteReport.ChunkDispatchToOverlayTrP50Ms:F0}/{remoteReport.ChunkDispatchToOverlayTrP95Ms:F0}/{remoteReport.ChunkDispatchToOverlayTrMaxMs:F0}ms, firstCommitToTr p50/p95={remoteReport.FirstCommitToOverlayTrP50Ms:F0}/{remoteReport.FirstCommitToOverlayTrP95Ms:F0}ms, finalToTr(n={remoteReport.FinalToTranslationSamples}) p95={remoteReport.FinalToTranslationP95Ms:F0}ms, maxChunksBehind={remoteReport.MaxCommittedChunksBehind}, holes={remoteReport.CoverageHolesOver3s}, rewrites={remoteReport.CommittedTextRewrites}, refinements(done/applied/jumps)={remoteReport.CompletedRefinements}/{remoteReport.OverlayRefinementsApplied}/{remoteReport.RefinementLineJumps}, maxConcurrentReq={remoteReport.MaxConcurrentMockRequests}, RAM peak WS/Priv={remoteReport.PeakWorkingSetMb:F1}/{remoteReport.PeakPrivateMb:F1}MB"));

        Assert.InRange(remoteReport.FirstOverlayTextMs, 0, 1_000);
        Assert.True(
            remoteReport.MaxOverlayUpdateGapMs <= OverlayRealtimeGateFixture.MaxPipelinedOverlayUpdateGapMs,
            $"Pipelined remote maxOverlayUpdateGapMs={remoteReport.MaxOverlayUpdateGapMs:F0} ms exceeded {OverlayRealtimeGateFixture.MaxPipelinedOverlayUpdateGapMs:F0} ms.");
        Assert.True(remoteReport.TranslationLagSamples >= 4, $"Expected >= 4 translated segments, got {remoteReport.TranslationLagSamples}.");
        Assert.Equal(0, remoteReport.UntranslatedSegments);
        Assert.True(remoteReport.ChunkDispatchToOverlayTrSamples >= 8, $"Expected >= 8 dispatched live chunks, got {remoteReport.ChunkDispatchToOverlayTrSamples}.");
        Assert.Equal(0, remoteReport.UnrenderedLiveChunks);
        Assert.True(
            !double.IsNaN(remoteReport.ChunkDispatchToOverlayTrP95Ms) && remoteReport.ChunkDispatchToOverlayTrP95Ms <= OverlayRealtimeGateFixture.MaxChunkDispatchToOverlayTrP95Ms,
            $"Pipelined remote chunkDispatchToOverlayTrP95Ms={remoteReport.ChunkDispatchToOverlayTrP95Ms:F0} ms exceeded {OverlayRealtimeGateFixture.MaxChunkDispatchToOverlayTrP95Ms:F0} ms.");
        Assert.True(
            !double.IsNaN(remoteReport.FirstCommitToOverlayTrP95Ms) && remoteReport.FirstCommitToOverlayTrP95Ms <= OverlayRealtimeGateFixture.MaxFirstCommitToOverlayTrP95Ms,
            $"Pipelined remote firstCommitToOverlayTrP95Ms={remoteReport.FirstCommitToOverlayTrP95Ms:F0} ms exceeded {OverlayRealtimeGateFixture.MaxFirstCommitToOverlayTrP95Ms:F0} ms.");
        Assert.True(
            remoteReport.MaxCommittedChunksBehind <= OverlayRealtimeGateFixture.MaxAllowedCommittedChunksBehind,
            $"Pipelined remote maxCommittedChunksBehind={remoteReport.MaxCommittedChunksBehind} exceeded {OverlayRealtimeGateFixture.MaxAllowedCommittedChunksBehind}.");
        Assert.True(
            remoteReport.MaxConcurrentMockRequests >= OverlayRealtimeGateFixture.MinPipelinedConcurrentRequests,
            $"Pipelined remote maxConcurrentMockRequests={remoteReport.MaxConcurrentMockRequests} < {OverlayRealtimeGateFixture.MinPipelinedConcurrentRequests}; multi-slot pipelining was not exercised.");
        Assert.Equal(0, remoteReport.CoverageHolesOver3s);
        Assert.Equal(0, remoteReport.CommittedTextRewrites);
        Assert.True(remoteReport.CompletedRefinements >= 1, $"Expected >= 1 completed sentence refinement, got {remoteReport.CompletedRefinements}.");
        Assert.True(remoteReport.OverlayRefinementsApplied >= 1, $"Expected >= 1 in-place sentence refinement applied on overlay VM, got {remoteReport.OverlayRefinementsApplied}.");
        Assert.Equal(0, remoteReport.RefinementLineJumps);
        Assert.True(
            remoteReport.PeakPrivateMb <= OverlayRealtimeGateFixture.MaxSourceModePrivateMb,
            $"Pipelined remote peak Private RAM {remoteReport.PeakPrivateMb:F1} MB exceeded {OverlayRealtimeGateFixture.MaxSourceModePrivateMb:F0} MB.");
    }

    [Fact]
    public async Task Real_fleurs_three_clips_clean_and_music_bed_verify_wer_and_dump_asr_wav()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.OnlinePunctuationEnglish);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(8));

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

        // --- Suite 1: Baseline 3-clip Google FLEURS + --dump-asr-wav fidelity ---
        (float[] fleursRaw16k, string fleursRef, TimeSpan fleursDuration, string[] fleursClipIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.Fleurs, interClipGapMs: 200);

        ContinuousMusicBedStream fleursCleanStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            fleursRaw16k, fleursRef, fleursClipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.2));
        ContinuousMusicBedStream fleursMusicStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            fleursRaw16k, fleursRef, fleursClipIds, musicBedRelativeDb: -16.0, introDuration: TimeSpan.FromSeconds(2.0), trailingDuration: TimeSpan.FromSeconds(1.2));

        using var tempDir = new TempGateDir("subfloat-fleurs-gate-");
        FleursPassMetrics fleursClean = await RunFleursLoopbackPassAsync(fleursCleanStream, recognizer, punctuatorFactory, tempDir.Combine("fleurs-clean.wav"), stripFillers: false, cts.Token);
        FleursPassMetrics fleursMusic = await RunFleursLoopbackPassAsync(fleursMusicStream, recognizer, punctuatorFactory, tempDir.Combine("fleurs-music.wav"), stripFillers: false, cts.Token);

        // --- Suite 2: 4-clip Narrated Tech/Science Speech + Combined FLEURS + Narrated Tech WER ---
        (float[] techRaw16k, string techRef, TimeSpan techDuration, string[] techClipIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.NarratedTech, interClipGapMs: 200);

        ContinuousMusicBedStream techCleanStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            techRaw16k, techRef, techClipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.2));
        ContinuousMusicBedStream techMusicStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            techRaw16k, techRef, techClipIds, musicBedRelativeDb: -16.0, introDuration: TimeSpan.FromSeconds(2.0), trailingDuration: TimeSpan.FromSeconds(1.2));

        FleursPassMetrics techClean = await RunFleursLoopbackPassAsync(techCleanStream, recognizer, punctuatorFactory, tempDir.Combine("tech-clean.wav"), stripFillers: false, cts.Token);
        FleursPassMetrics techMusic = await RunFleursLoopbackPassAsync(techMusicStream, recognizer, punctuatorFactory, tempDir.Combine("tech-music.wav"), stripFillers: false, cts.Token);

        // --- Suite 3: Separate AMI Conversational Stress Gate (4 clips, filler-stripped) ---
        (float[] amiRaw16k, string amiRef, TimeSpan amiDuration, string[] amiClipIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.AmiConversational, interClipGapMs: 200);

        ContinuousMusicBedStream amiCleanStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            amiRaw16k, amiRef, amiClipIds, musicBedRelativeDb: null, introDuration: TimeSpan.FromMilliseconds(200), trailingDuration: TimeSpan.FromSeconds(1.2));
        ContinuousMusicBedStream amiMusicStream = ContinuousMusicBedGenerator.CreateFromRawSpeech16k(
            amiRaw16k, amiRef, amiClipIds, musicBedRelativeDb: -16.0, introDuration: TimeSpan.FromSeconds(2.0), trailingDuration: TimeSpan.FromSeconds(1.2));

        FleursPassMetrics amiClean = await RunFleursLoopbackPassAsync(amiCleanStream, recognizer, punctuatorFactory, tempDir.Combine("ami-clean.wav"), stripFillers: true, cts.Token);
        FleursPassMetrics amiMusic = await RunFleursLoopbackPassAsync(amiMusicStream, recognizer, punctuatorFactory, tempDir.Combine("ami-music.wav"), stripFillers: true, cts.Token);

        double fleursPeakWsMb = Math.Max(fleursClean.PeakWorkingSetMb, fleursMusic.PeakWorkingSetMb);
        double fleursPeakPrivMb = Math.Max(fleursClean.PeakPrivateMb, fleursMusic.PeakPrivateMb);
        double techPeakWsMb = Math.Max(techClean.PeakWorkingSetMb, techMusic.PeakWorkingSetMb);
        double techPeakPrivMb = Math.Max(techClean.PeakPrivateMb, techMusic.PeakPrivateMb);
        double amiPeakWsMb = Math.Max(amiClean.PeakWorkingSetMb, amiMusic.PeakWorkingSetMb);
        double amiPeakPrivMb = Math.Max(amiClean.PeakPrivateMb, amiMusic.PeakPrivateMb);

        await recognizer.UnloadAsync(cts.Token);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        NativeHeap.ReleaseAfterUnload();

        int combinedRefWords = fleursClean.RefWords + techClean.RefWords;
        double combinedCleanWer = (double)(fleursClean.Edits + techClean.Edits) / combinedRefWords;
        double combinedMusicWer = (double)(fleursMusic.Edits + techMusic.Edits) / combinedRefWords;

        bool cleanTapBoundsOk = fleursClean.WavTapDuration >= fleursCleanStream.TotalDuration - TimeSpan.FromSeconds(0.5)
            && fleursClean.WavTapDuration <= fleursClean.ActualCaptureDuration + TimeSpan.FromSeconds(0.5);
        bool musicTapBoundsOk = fleursMusic.WavTapDuration >= fleursMusicStream.TotalDuration - TimeSpan.FromSeconds(0.5)
            && fleursMusic.WavTapDuration <= fleursMusic.ActualCaptureDuration + TimeSpan.FromSeconds(0.5);
        bool fleursRamOk = fleursPeakPrivMb <= OverlayRealtimeGateFixture.MaxSourceModePrivateMb;
        bool techRamOk = techPeakPrivMb <= OverlayRealtimeGateFixture.MaxSourceModePrivateMb;
        bool amiRamOk = amiPeakPrivMb <= OverlayRealtimeGateFixture.MaxSourceModePrivateMb;

        bool fleursPassed = fleursClean.Wer <= OverlayRealtimeGateFixture.MaxFleursCleanWer
            && fleursMusic.Wer <= OverlayRealtimeGateFixture.MaxFleursMusicBedWer
            && fleursRamOk
            && fleursClean.OverlayUpdates >= 20
            && fleursMusic.OverlayUpdates >= 20
            && cleanTapBoundsOk
            && musicTapBoundsOk
            && fleursClean.WavTapPeak < 0.999f
            && fleursMusic.WavTapPeak < 0.999f;

        bool techPassed = techClean.Wer <= OverlayRealtimeGateFixture.MaxNarratedTechCleanWer
            && techMusic.Wer <= OverlayRealtimeGateFixture.MaxNarratedTechMusicBedWer
            && combinedCleanWer <= OverlayRealtimeGateFixture.MaxNarratedTechCleanWer
            && combinedMusicWer <= OverlayRealtimeGateFixture.MaxNarratedTechMusicBedWer
            && techRamOk
            && techClean.OverlayUpdates >= 15
            && techMusic.OverlayUpdates >= 15;

        bool amiPassed = amiClean.Wer <= OverlayRealtimeGateFixture.MaxAmiCleanWer
            && amiMusic.Wer <= OverlayRealtimeGateFixture.MaxAmiMusicBedWer
            && amiRamOk
            && amiClean.OverlayUpdates >= 12
            && amiMusic.OverlayUpdates >= 12;

        reportFixture.RecordRealFleursWer(new RealFleursWerReport(
            TotalAudioSec: fleursDuration.TotalSeconds,
            CleanWer: fleursClean.Wer,
            MusicBedWer: fleursMusic.Wer,
            ReferenceWords: fleursClean.RefWords,
            CleanHypothesisWords: fleursClean.HypWords,
            MusicBedHypothesisWords: fleursMusic.HypWords,
            CleanWavTapDurationSec: fleursClean.WavTapDuration.TotalSeconds,
            CleanWavTapPeak: fleursClean.WavTapPeak,
            MusicWavTapDurationSec: fleursMusic.WavTapDuration.TotalSeconds,
            MusicWavTapPeak: fleursMusic.WavTapPeak,
            CleanOverlayUpdates: fleursClean.OverlayUpdates,
            MusicOverlayUpdates: fleursMusic.OverlayUpdates,
            SourceModePeakWorkingSetMb: fleursPeakWsMb,
            SourceModePeakPrivateMb: fleursPeakPrivMb,
            Passed: fleursPassed));

        reportFixture.RecordRealNarratedTechWer(new RealNarratedTechWerReport(
            TotalAudioSec: techDuration.TotalSeconds,
            CleanWer: techClean.Wer,
            MusicBedWer: techMusic.Wer,
            ReferenceWords: techClean.RefWords,
            CleanHypothesisWords: techClean.HypWords,
            MusicBedHypothesisWords: techMusic.HypWords,
            CombinedFleursAndTechCleanWer: combinedCleanWer,
            CombinedFleursAndTechMusicBedWer: combinedMusicWer,
            CombinedReferenceWords: combinedRefWords,
            CleanOverlayUpdates: techClean.OverlayUpdates,
            MusicOverlayUpdates: techMusic.OverlayUpdates,
            SourceModePeakWorkingSetMb: techPeakWsMb,
            SourceModePeakPrivateMb: techPeakPrivMb,
            Passed: techPassed));

        reportFixture.RecordAmiStressWer(new AmiStressWerReport(
            TotalAudioSec: amiDuration.TotalSeconds,
            CleanWer: amiClean.Wer,
            MusicBedWer: amiMusic.Wer,
            ReferenceWords: amiClean.RefWords,
            CleanHypothesisWords: amiClean.HypWords,
            MusicBedHypothesisWords: amiMusic.HypWords,
            CleanOverlayUpdates: amiClean.OverlayUpdates,
            MusicOverlayUpdates: amiMusic.OverlayUpdates,
            SourceModePeakWorkingSetMb: amiPeakWsMb,
            SourceModePeakPrivateMb: amiPeakPrivMb,
            Passed: amiPassed));

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS clean: WER={fleursClean.Wer * 100:F2}% ({fleursClean.HypWords}/{fleursClean.RefWords}), overlayUpdates={fleursClean.OverlayUpdates}, tap={fleursClean.WavTapDuration.TotalSeconds:F2}s (stream={fleursCleanStream.TotalDuration.TotalSeconds:F2}s, capture={fleursClean.ActualCaptureDuration.TotalSeconds:F2}s) peak={fleursClean.WavTapPeak:F4}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"FLEURS -16dB music: WER={fleursMusic.Wer * 100:F2}% ({fleursMusic.HypWords}/{fleursMusic.RefWords}), overlayUpdates={fleursMusic.OverlayUpdates}, tap={fleursMusic.WavTapDuration.TotalSeconds:F2}s (stream={fleursMusicStream.TotalDuration.TotalSeconds:F2}s, capture={fleursMusic.ActualCaptureDuration.TotalSeconds:F2}s) peak={fleursMusic.WavTapPeak:F4}"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Narrated Tech clean/music: WER={techClean.Wer * 100:F2}%/{techMusic.Wer * 100:F2}% ({techClean.HypWords}/{techClean.RefWords}, {techMusic.HypWords}/{techMusic.RefWords}), Combined FLEURS+Tech={combinedCleanWer * 100:F2}%/{combinedMusicWer * 100:F2}% ({combinedRefWords} ref words)"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"AMI Conversational Stress clean/music (filler-stripped): WER={amiClean.Wer * 100:F2}%/{amiMusic.Wer * 100:F2}% ({amiClean.HypWords}/{amiClean.RefWords}, {amiMusic.HypWords}/{amiMusic.RefWords})"));
        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Source-mode RAM peaks (WS/Priv): FLEURS={fleursPeakWsMb:F1}/{fleursPeakPrivMb:F1}MB, Tech={techPeakWsMb:F1}/{techPeakPrivMb:F1}MB, AMI={amiPeakWsMb:F1}/{amiPeakPrivMb:F1}MB (limit Private <= {OverlayRealtimeGateFixture.MaxSourceModePrivateMb:F0}MB)"));

        Assert.True(
            fleursClean.Wer <= OverlayRealtimeGateFixture.MaxFleursCleanWer,
            $"Real FLEURS clean WER {fleursClean.Wer:P2} > {OverlayRealtimeGateFixture.MaxFleursCleanWer:P0}. Hypothesis: {fleursClean.Hypothesis}");
        Assert.True(
            fleursMusic.Wer <= OverlayRealtimeGateFixture.MaxFleursMusicBedWer,
            $"Real FLEURS -16 dB music-bed WER {fleursMusic.Wer:P2} > {OverlayRealtimeGateFixture.MaxFleursMusicBedWer:P0}. Hypothesis: {fleursMusic.Hypothesis}");
        Assert.True(
            techClean.Wer <= OverlayRealtimeGateFixture.MaxNarratedTechCleanWer,
            $"Narrated Tech clean WER {techClean.Wer:P2} > {OverlayRealtimeGateFixture.MaxNarratedTechCleanWer:P0}. Hypothesis: {techClean.Hypothesis}");
        Assert.True(
            techMusic.Wer <= OverlayRealtimeGateFixture.MaxNarratedTechMusicBedWer,
            $"Narrated Tech -16 dB music-bed WER {techMusic.Wer:P2} > {OverlayRealtimeGateFixture.MaxNarratedTechMusicBedWer:P0}. Hypothesis: {techMusic.Hypothesis}");
        Assert.True(
            combinedCleanWer <= OverlayRealtimeGateFixture.MaxNarratedTechCleanWer,
            $"Combined FLEURS + Narrated Tech clean WER {combinedCleanWer:P2} > {OverlayRealtimeGateFixture.MaxNarratedTechCleanWer:P0}.");
        Assert.True(
            combinedMusicWer <= OverlayRealtimeGateFixture.MaxNarratedTechMusicBedWer,
            $"Combined FLEURS + Narrated Tech -16 dB music-bed WER {combinedMusicWer:P2} > {OverlayRealtimeGateFixture.MaxNarratedTechMusicBedWer:P0}.");
        Assert.True(
            amiClean.Wer <= OverlayRealtimeGateFixture.MaxAmiCleanWer,
            $"AMI conversational stress clean WER {amiClean.Wer:P2} > {OverlayRealtimeGateFixture.MaxAmiCleanWer:P0}. Hypothesis: {amiClean.Hypothesis}");
        Assert.True(
            amiMusic.Wer <= OverlayRealtimeGateFixture.MaxAmiMusicBedWer,
            $"AMI conversational stress -16 dB music-bed WER {amiMusic.Wer:P2} > {OverlayRealtimeGateFixture.MaxAmiMusicBedWer:P0}. Hypothesis: {amiMusic.Hypothesis}");
        Assert.True(
            fleursRamOk && techRamOk && amiRamOk,
            $"Source-mode peak Private RAM exceeded {OverlayRealtimeGateFixture.MaxSourceModePrivateMb:F0} MB (FLEURS={fleursPeakPrivMb:F1}, Tech={techPeakPrivMb:F1}, AMI={amiPeakPrivMb:F1} MB).");
        Assert.True(fleursClean.OverlayUpdates >= 20, $"Expected >= 20 overlay updates on clean FLEURS, got {fleursClean.OverlayUpdates}.");
        Assert.True(fleursMusic.OverlayUpdates >= 20, $"Expected >= 20 overlay updates on music-bed FLEURS, got {fleursMusic.OverlayUpdates}.");
        Assert.True(techClean.OverlayUpdates >= 15, $"Expected >= 15 overlay updates on clean Narrated Tech, got {techClean.OverlayUpdates}.");
        Assert.True(techMusic.OverlayUpdates >= 15, $"Expected >= 15 overlay updates on music-bed Narrated Tech, got {techMusic.OverlayUpdates}.");
        Assert.True(amiClean.OverlayUpdates >= 12, $"Expected >= 12 overlay updates on clean AMI stress, got {amiClean.OverlayUpdates}.");
        Assert.True(amiMusic.OverlayUpdates >= 12, $"Expected >= 12 overlay updates on music-bed AMI stress, got {amiMusic.OverlayUpdates}.");
        Assert.True(
            cleanTapBoundsOk,
            $"Clean --dump-asr-wav duration {fleursClean.WavTapDuration.TotalSeconds:F2} s outside [{(fleursCleanStream.TotalDuration - TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}, {(fleursClean.ActualCaptureDuration + TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}] s.");
        Assert.True(
            musicTapBoundsOk,
            $"Music --dump-asr-wav duration {fleursMusic.WavTapDuration.TotalSeconds:F2} s outside [{(fleursMusicStream.TotalDuration - TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}, {(fleursMusic.ActualCaptureDuration + TimeSpan.FromSeconds(0.5)).TotalSeconds:F2}] s.");
        Assert.True(fleursClean.WavTapPeak < 0.999f, $"Clean --dump-asr-wav clipped: peak={fleursClean.WavTapPeak:F4}");
        Assert.True(fleursMusic.WavTapPeak < 0.999f, $"Music --dump-asr-wav clipped: peak={fleursMusic.WavTapPeak:F4}");
    }

    [Fact]
    public async Task Fresh_install_setup_defaults_and_auto_detect_both_run_streaming_zipformer_with_live_overlay_translations()
    {
        string modelDir = RequireModelDirectory();
        EnsureRequiredModelsInstalled(modelDir, AsrModelAdvisor.StreamingEnglish, AsrModelAdvisor.OnlinePunctuationEnglish, "opus-mt-en-vi", AsrModelAdvisor.Base);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMinutes(4));

        (float[] fleurs16k, string fleursTranscript, _, string[] clipIds) =
            RealSpeechFixtureAudio.LoadConcatenatedClipsBySuite(RealSpeechSuites.Fleurs, interClipGapMs: 200);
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
        var timestampingTranslator = new TimestampingTranslator(translator);
        await using var pipeline = new CaptionPipeline(
            recognizer,
            TimeProvider.System,
            options,
            localTranslator: timestampingTranslator,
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
        var committedSegments = new HashSet<long>();
        var translatedSegments = new HashSet<long>();
        int maxSegmentsBehind = 0;
        int committedTextRewrites = 0;
        int vietnameseDiacriticHits = 0;
        bool badgeEverActiveDuringSpeech = false;
        var normalizedTrByFrame = new string[recordedFrames.Count];

        for (int fIdx = 0; fIdx < recordedFrames.Count; fIdx++)
        {
            OverlayFrameRecord frame = recordedFrames[fIdx];
            TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, frame.TimestampTicks);
            normalizedTrByFrame[fIdx] = NormalizeMatchText(CombineNonFallbackLinesSpace(frame.Tr0, frame.Tr1));
            if (elapsed >= stream.IntroDuration && elapsed <= speechEnd && frame.IsBadgeVisible)
            {
                badgeEverActiveDuringSpeech = true;
            }

            RecordLineMetrics(
                frame.Src0,
                elapsed,
                stream.IntroDuration,
                renderedSourceLines,
                committedWordsByLineId,
                pendingOneWordRolls,
                ref committedTextRewrites,
                firstSourceAppearBySegment,
                firstCommitAppearBySegment,
                committedSegments);
            RecordLineMetrics(
                frame.Src1,
                elapsed,
                stream.IntroDuration,
                renderedSourceLines,
                committedWordsByLineId,
                pendingOneWordRolls,
                ref committedTextRewrites,
                firstSourceAppearBySegment,
                firstCommitAppearBySegment,
                committedSegments);
            RecordTranslationAppearance(frame.Tr0, elapsed, firstTranslationAppearBySegment, translatedSegments);
            RecordTranslationAppearance(frame.Tr1, elapsed, firstTranslationAppearBySegment, translatedSegments);

            if (elapsed >= stream.IntroDuration && elapsed <= speechEnd)
            {
                int behind = CountUntranslatedCommittedSegments(committedSegments, translatedSegments);
                if (behind > maxSegmentsBehind)
                {
                    maxSegmentsBehind = behind;
                }
            }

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

        // Honest, zero-bias metrics:
        // (1) SourceToTranslation (first unstable English word -> first Vietnamese render for that segment).
        // (2) FirstCommitToOverlayTr (first committed English word on overlay -> first Vietnamese render, ZERO dwell/fallback adjustment).
        // (3) ChunkDispatchToOverlayTr (exact TranslationScheduler dispatch to ITranslator -> Vietnamese render on overlay).
        var sourceToTrLags = new List<double>(firstSourceAppearBySegment.Count);
        var firstCommitToTrLags = new List<double>(firstCommitAppearBySegment.Count);
        int untranslatedSegments = 0;

        foreach ((long segId, TimeSpan appearedAt) in firstSourceAppearBySegment)
        {
            if (firstTranslationAppearBySegment.TryGetValue(segId, out TimeSpan translatedAt))
            {
                sourceToTrLags.Add(Math.Max(0, (translatedAt - appearedAt).TotalMilliseconds));
            }
            else if (appearedAt <= speechEnd - TimeSpan.FromSeconds(2))
            {
                untranslatedSegments++;
                sourceToTrLags.Add(Math.Max(0, (speechEnd - appearedAt).TotalMilliseconds));
            }
        }

        foreach ((long segId, TimeSpan firstCommitAt) in firstCommitAppearBySegment)
        {
            if (firstTranslationAppearBySegment.TryGetValue(segId, out TimeSpan translatedAt))
            {
                firstCommitToTrLags.Add(Math.Max(0, (translatedAt - firstCommitAt).TotalMilliseconds));
            }
            else if (firstCommitAt <= speechEnd - TimeSpan.FromSeconds(2))
            {
                firstCommitToTrLags.Add(Math.Max(0, (speechEnd - firstCommitAt).TotalMilliseconds));
            }
        }

        ChunkDispatchMetrics chunkMetrics = ComputeChunkDispatchMetrics(
            timestampingTranslator.SnapshotCalls(),
            recordedFrames,
            normalizedTrByFrame,
            streamStartStamp,
            stream.IntroDuration,
            speechEnd);
        int maxCommittedChunksBehind = Math.Max(maxSegmentsBehind, chunkMetrics.MaxChunksInFlightUnrendered);

        double trLagP50 = sourceToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(sourceToTrLags, 0.50) : double.NaN;
        double trLagP95 = sourceToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(sourceToTrLags, 0.95) : double.NaN;
        double trLagMax = sourceToTrLags.Count > 0 ? sourceToTrLags.Max() : double.NaN;
        double firstCommitLagP50 = firstCommitToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(firstCommitToTrLags, 0.50) : double.NaN;
        double firstCommitLagP95 = firstCommitToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(firstCommitToTrLags, 0.95) : double.NaN;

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
            && chunkMetrics.Samples >= 20
            && chunkMetrics.UnrenderedChunks == 0
            && !double.IsNaN(chunkMetrics.P95Ms)
            && chunkMetrics.P95Ms <= OverlayRealtimeGateFixture.MaxChunkDispatchToOverlayTrP95Ms
            && finalToTrSamples > 0
            && !double.IsNaN(finalToTrP95)
            && finalToTrP95 <= OverlayRealtimeGateFixture.MaxFinalToTranslationP95Ms
            && maxCommittedChunksBehind <= OverlayRealtimeGateFixture.MaxAllowedCommittedChunksBehind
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
            ChunkDispatchToOverlayTrSamples: chunkMetrics.Samples,
            UnrenderedLiveChunks: chunkMetrics.UnrenderedChunks,
            ChunkDispatchToOverlayTrP50Ms: chunkMetrics.P50Ms,
            ChunkDispatchToOverlayTrP95Ms: chunkMetrics.P95Ms,
            ChunkDispatchToOverlayTrMaxMs: chunkMetrics.MaxMs,
            FirstCommitToOverlayTrP50Ms: firstCommitLagP50,
            FirstCommitToOverlayTrP95Ms: firstCommitLagP95,
            FinalToTranslationSamples: finalToTrSamples,
            FinalToTranslationP50Ms: finalToTrP50,
            FinalToTranslationP95Ms: finalToTrP95,
            MaxCommittedChunksBehind: maxCommittedChunksBehind,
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

    private static async Task<PipelinedStreamingOverlayReport> RunPipelinedStreamingOverlayPassAsync(
        ContinuousMusicBedStream stream,
        SherpaOnnxStreamingRecognizer recognizer,
        TimestampingTranslator remoteTranslator,
        LoopbackSseMockServer sseServer,
        Func<IOnlinePunctuator?> punctuatorFactory,
        int ttftMs,
        int chunkCompletionMs,
        int refinementCompletionMs,
        ITestOutputHelper output,
        CancellationToken ct)
    {
        var backend = new FakeCaptureBackend();
        backend.AddEndpoint("loopback-remote-sse", "CI Virtual Stereo Render", AudioDeviceFlow.Render, Loopback48kStereo, isDefault: true);

        await using var loopback = new LoopbackAudioSource(backend, deviceId: null, TimeProvider.System);
        var options = new CaptionPipelineOptions
        {
            Mode = CaptionMode.Dual,
            CellsPerLine = 42,
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Translator = TranslatorKind.Remote,
        };
        await using var pipeline = new CaptionPipeline(
            recognizer,
            TimeProvider.System,
            options,
            remoteTranslator: remoteTranslator,
            punctuatorFactory: punctuatorFactory);

        var overlayVm = new CaptionOverlayViewModel(new Localizer());
        overlayVm.AttachPresenter();

        var vmGate = new Lock();
        long streamStartStamp = 0;
        var recordedFrames = new List<OverlayFrameRecord>(1_024);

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

        await pipeline.StartAsync(loopback, "overlay-gate-remote-sse").WaitAsync(LifecycleTimeout, ct);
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

        streamStartStamp = Stopwatch.GetTimestamp();
        await InjectStreamRealTimeAsync(stream, () => backend.LatestClient, streamStartStamp, trailingSilentPackets: 150, ct);
        // Allow final (~400 ms) and sentence-end refinement (~1100 ms) to finish and render in place on the overlay.
        await Task.Delay(TimeSpan.FromMilliseconds(2_500), ct);

        await ramCts.CancelAsync();
        await ramSampler;

        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        await pipeline.StopAsync().WaitAsync(LifecycleTimeout, ct);
        await pipeline.WhenProviderCallsDrained().WaitAsync(TimeSpan.FromSeconds(15), ct);

        TimeSpan speechEnd = stream.IntroDuration + stream.SpeechDuration;
        TimeSpan? firstOverlayTextAt = null;
        string lastSource = string.Empty;
        var sourceUpdateTimes = new List<TimeSpan>(512);
        var firstSourceAppearBySegment = new Dictionary<long, TimeSpan>();
        var firstCommitAppearBySegment = new Dictionary<long, TimeSpan>();
        var firstTranslationAppearBySegment = new Dictionary<long, TimeSpan>();
        var renderedSourceLines = new Dictionary<long, string>();
        var committedWordsByLineId = new Dictionary<long, string[]>();
        var pendingOneWordRolls = new List<(long LineId, string DroppedWord)>();
        var committedSegments = new HashSet<long>();
        var translatedSegments = new HashSet<long>();
        int maxSegmentsBehind = 0;
        int committedTextRewrites = 0;

        // Track in-place sentence refinements on CaptionOverlayViewModel: LineId and slot must be preserved (0 line jumps).
        var refinementTracker = new OverlayRefinementTracker();
        var normalizedTrByFrame = new string[recordedFrames.Count];

        for (int fIdx = 0; fIdx < recordedFrames.Count; fIdx++)
        {
            OverlayFrameRecord frame = recordedFrames[fIdx];
            TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, frame.TimestampTicks);
            normalizedTrByFrame[fIdx] = NormalizeMatchText(CombineNonFallbackLinesSpace(frame.Tr0, frame.Tr1));

            RecordLineMetrics(
                frame.Src0,
                elapsed,
                stream.IntroDuration,
                renderedSourceLines,
                committedWordsByLineId,
                pendingOneWordRolls,
                ref committedTextRewrites,
                firstSourceAppearBySegment,
                firstCommitAppearBySegment,
                committedSegments);
            RecordLineMetrics(
                frame.Src1,
                elapsed,
                stream.IntroDuration,
                renderedSourceLines,
                committedWordsByLineId,
                pendingOneWordRolls,
                ref committedTextRewrites,
                firstSourceAppearBySegment,
                firstCommitAppearBySegment,
                committedSegments);
            RecordTranslationAppearance(frame.Tr0, elapsed, firstTranslationAppearBySegment, translatedSegments);
            RecordTranslationAppearance(frame.Tr1, elapsed, firstTranslationAppearBySegment, translatedSegments);

            refinementTracker.Observe(frame.Tr0, slot: 0);
            refinementTracker.Observe(frame.Tr1, slot: 1);

            if (elapsed >= stream.IntroDuration && elapsed <= speechEnd)
            {
                int behind = CountUntranslatedCommittedSegments(committedSegments, translatedSegments);
                if (behind > maxSegmentsBehind)
                {
                    maxSegmentsBehind = behind;
                }
            }

            string src = CombineLines(frame.Src0, frame.Src1);
            if (!string.IsNullOrWhiteSpace(src) && !string.Equals(src, lastSource, StringComparison.Ordinal))
            {
                lastSource = src;
                if (elapsed >= stream.IntroDuration)
                {
                    firstOverlayTextAt ??= elapsed;
                    sourceUpdateTimes.Add(elapsed);
                }
            }
        }

        foreach (string diagnostic in refinementTracker.JumpDiagnostics)
        {
            output.WriteLine($"  refinement-jump: {diagnostic}");
        }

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

        var sourceToTrLags = new List<double>(firstSourceAppearBySegment.Count);
        var firstCommitToTrLags = new List<double>(firstCommitAppearBySegment.Count);
        int untranslatedSegments = 0;

        foreach ((long segId, TimeSpan appearedAt) in firstSourceAppearBySegment)
        {
            if (firstTranslationAppearBySegment.TryGetValue(segId, out TimeSpan translatedAt))
            {
                sourceToTrLags.Add(Math.Max(0, (translatedAt - appearedAt).TotalMilliseconds));
            }
            else if (appearedAt <= speechEnd - TimeSpan.FromSeconds(2))
            {
                untranslatedSegments++;
                sourceToTrLags.Add(Math.Max(0, (speechEnd - appearedAt).TotalMilliseconds));
            }
        }

        foreach ((long segId, TimeSpan firstCommitAt) in firstCommitAppearBySegment.OrderBy(static kv => kv.Key))
        {
            if (firstTranslationAppearBySegment.TryGetValue(segId, out TimeSpan translatedAt))
            {
                double segLagMs = Math.Max(0, (translatedAt - firstCommitAt).TotalMilliseconds);
                firstCommitToTrLags.Add(segLagMs);
                output.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"  pipelined seg {segId}: firstCommit={firstCommitAt.TotalMilliseconds:F0}ms -> firstTr={translatedAt.TotalMilliseconds:F0}ms (lag={segLagMs:F0}ms)"));
            }
            else if (firstCommitAt <= speechEnd - TimeSpan.FromSeconds(2))
            {
                firstCommitToTrLags.Add(Math.Max(0, (speechEnd - firstCommitAt).TotalMilliseconds));
            }
        }

        ChunkDispatchMetrics chunkMetrics = ComputeChunkDispatchMetrics(
            remoteTranslator.SnapshotCalls(),
            recordedFrames,
            normalizedTrByFrame,
            streamStartStamp,
            stream.IntroDuration,
            speechEnd);
        int maxCommittedChunksBehind = Math.Max(maxSegmentsBehind, chunkMetrics.MaxChunksInFlightUnrendered);

        double srcLagP50 = sourceToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(sourceToTrLags, 0.50) : double.NaN;
        double srcLagP95 = sourceToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(sourceToTrLags, 0.95) : double.NaN;
        double firstCommitLagP50 = firstCommitToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(firstCommitToTrLags, 0.50) : double.NaN;
        double firstCommitLagP95 = firstCommitToTrLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(firstCommitToTrLags, 0.95) : double.NaN;

        long finalToTrSamples = metrics.Latency.FinalToTranslation.TotalSampleCount;
        double finalToTrP95 = metrics.Latency.FinalToTranslation.P95?.TotalMilliseconds ?? double.NaN;

        bool passed = firstOverlayTextMs is >= 0 and <= 1_000
            && maxGapMs <= OverlayRealtimeGateFixture.MaxPipelinedOverlayUpdateGapMs
            && sourceToTrLags.Count >= 4
            && untranslatedSegments == 0
            && chunkMetrics.Samples >= 8
            && chunkMetrics.UnrenderedChunks == 0
            && !double.IsNaN(chunkMetrics.P95Ms)
            && chunkMetrics.P95Ms <= OverlayRealtimeGateFixture.MaxChunkDispatchToOverlayTrP95Ms
            && !double.IsNaN(firstCommitLagP95)
            && firstCommitLagP95 <= OverlayRealtimeGateFixture.MaxFirstCommitToOverlayTrP95Ms
            && maxCommittedChunksBehind <= OverlayRealtimeGateFixture.MaxAllowedCommittedChunksBehind
            && sseServer.MaxConcurrentRequests >= OverlayRealtimeGateFixture.MinPipelinedConcurrentRequests
            && holesOver3s == 0
            && committedTextRewrites == 0
            && metrics.CompletedRefinements >= 1
            && refinementTracker.OverlayRefinementsApplied >= 1
            && refinementTracker.RefinementLineJumps == 0
            && peakPrivMb <= OverlayRealtimeGateFixture.MaxSourceModePrivateMb;

        return new PipelinedStreamingOverlayReport(
            SpeechDurationSec: stream.SpeechDuration.TotalSeconds,
            ConfiguredTtftMs: ttftMs,
            ConfiguredChunkCompletionMs: chunkCompletionMs,
            ConfiguredRefinementCompletionMs: refinementCompletionMs,
            MaxConcurrency: remoteTranslator.Capabilities.MaxConcurrency,
            FirstOverlayTextMs: firstOverlayTextMs,
            MaxOverlayUpdateGapMs: maxGapMs,
            TranslationLagSamples: sourceToTrLags.Count,
            UntranslatedSegments: untranslatedSegments,
            SourceToTranslationP50Ms: srcLagP50,
            SourceToTranslationP95Ms: srcLagP95,
            ChunkDispatchToOverlayTrSamples: chunkMetrics.Samples,
            UnrenderedLiveChunks: chunkMetrics.UnrenderedChunks,
            ChunkDispatchToOverlayTrP50Ms: chunkMetrics.P50Ms,
            ChunkDispatchToOverlayTrP95Ms: chunkMetrics.P95Ms,
            ChunkDispatchToOverlayTrMaxMs: chunkMetrics.MaxMs,
            FirstCommitToOverlayTrP50Ms: firstCommitLagP50,
            FirstCommitToOverlayTrP95Ms: firstCommitLagP95,
            FinalToTranslationSamples: finalToTrSamples,
            FinalToTranslationP95Ms: finalToTrP95,
            MaxCommittedChunksBehind: maxCommittedChunksBehind,
            CoverageHolesOver3s: holesOver3s,
            CommittedTextRewrites: committedTextRewrites,
            CompletedRefinements: metrics.CompletedRefinements,
            OverlayRefinementsApplied: refinementTracker.OverlayRefinementsApplied,
            RefinementLineJumps: refinementTracker.RefinementLineJumps,
            MaxConcurrentMockRequests: sseServer.MaxConcurrentRequests,
            PeakWorkingSetMb: peakWsMb,
            PeakPrivateMb: peakPrivMb,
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
        bool stripFillers,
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
        WordAlignmentResult aligned = OverlayRealtimeGateFixture.ComputeWordAlignment(stream.Transcript, hypothesis, stripFillers);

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
        return new FleursPassMetrics(aligned.Wer, aligned.ReferenceWords, aligned.HypothesisWords, aligned.Edits, hypothesis, tapDuration, actualCaptureDuration, peak, overlayUpdates, peakWsMb, peakPrivMb);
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
        Dictionary<long, TimeSpan> firstCommitAppearBySegment,
        HashSet<long> committedSegments)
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
                string committedStr = line.CommittedText.ToString();
                string[] currCommitted = OverlayRealtimeGateFixture.Tokenize(committedStr);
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
                committedSegments.Add(line.SegmentId);
                // Honest, zero-bias timestamp of the very first committed English word rendered for this segment.
                firstCommitAppearBySegment.TryAdd(line.SegmentId, elapsed);
            }
        }
    }

    private static int CountUntranslatedCommittedSegments(HashSet<long> committedSegments, HashSet<long> translatedSegments)
    {
        int behind = 0;
        foreach (long segId in committedSegments)
        {
            if (!translatedSegments.Contains(segId))
            {
                behind++;
            }
        }

        return behind;
    }

    private static void RecordTranslationAppearance(
        CaptionLine line,
        TimeSpan elapsed,
        Dictionary<long, TimeSpan> firstTranslationAppearBySegment,
        HashSet<long> translatedSegments)
    {
        if (!line.IsEmpty && !line.IsSourceFallback && line.SegmentId > 0)
        {
            firstTranslationAppearBySegment.TryAdd(line.SegmentId, elapsed);
            translatedSegments.Add(line.SegmentId);
        }
    }

    private static ChunkDispatchMetrics ComputeChunkDispatchMetrics(
        IReadOnlyList<TimestampingTranslator.CallRecord> allCalls,
        List<OverlayFrameRecord> recordedFrames,
        string[] normalizedTrByFrame,
        long streamStartStamp,
        TimeSpan introDuration,
        TimeSpan speechEnd)
    {
        var liveCalls = allCalls
            .Where(static c => !c.IsRefinement && !c.Cancelled && c.Status == TranslationStatus.Success && !string.IsNullOrWhiteSpace(c.TranslatedText))
            .ToList();
        var chunkLags = new List<double>(liveCalls.Count);
        var chunkWindows = new List<(long DispatchedStamp, long RenderedStamp, string NormSource)>(liveCalls.Count);
        int unrenderedChunks = 0;

        foreach (TimestampingTranslator.CallRecord call in liveCalls)
        {
            string normSrc = NormalizeMatchText(call.SourceText);
            long? renderedStamp = FindChunkRenderStamp(recordedFrames, normalizedTrByFrame, call);
            if (renderedStamp.HasValue)
            {
                double lagMs = Math.Max(0, Stopwatch.GetElapsedTime(call.DispatchedStamp, renderedStamp.Value).TotalMilliseconds);
                chunkLags.Add(lagMs);
                chunkWindows.Add((call.DispatchedStamp, renderedStamp.Value, normSrc));
            }
            else if (call.IsPartial && liveCalls.Any(other => other.CallId > call.CallId && other.DispatchedStamp <= call.CompletedStamp))
            {
                // Superseded partial whose newer sibling already took over the overlay.
                chunkWindows.Add((call.DispatchedStamp, call.CompletedStamp, normSrc));
            }
            else
            {
                unrenderedChunks++;
                TimeSpan dispElapsed = Stopwatch.GetElapsedTime(streamStartStamp, call.DispatchedStamp);
                chunkLags.Add(Math.Max(0, (speechEnd - dispElapsed).TotalMilliseconds));
                chunkWindows.Add((call.DispatchedStamp, long.MaxValue, normSrc));
            }
        }

        int maxChunksInFlightUnrendered = 0;
        for (int i = 0; i < recordedFrames.Count; i++)
        {
            long stamp = recordedFrames[i].TimestampTicks;
            TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, stamp);
            if (elapsed < introDuration || elapsed > speechEnd)
            {
                continue;
            }

            int behind = CountUnrenderedCommittedChunksAt(chunkWindows, stamp);
            if (behind > maxChunksInFlightUnrendered)
            {
                maxChunksInFlightUnrendered = behind;
            }
        }

        for (int i = 0; i < chunkWindows.Count; i++)
        {
            long dispatchedStamp = chunkWindows[i].DispatchedStamp;
            TimeSpan elapsed = Stopwatch.GetElapsedTime(streamStartStamp, dispatchedStamp);
            if (elapsed < introDuration || elapsed > speechEnd)
            {
                continue;
            }

            int behind = CountUnrenderedCommittedChunksAt(chunkWindows, dispatchedStamp);
            if (behind > maxChunksInFlightUnrendered)
            {
                maxChunksInFlightUnrendered = behind;
            }
        }

        double p50 = chunkLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(chunkLags, 0.50) : double.NaN;
        double p95 = chunkLags.Count > 0 ? OverlayRealtimeGateFixture.Percentile(chunkLags, 0.95) : double.NaN;
        double max = chunkLags.Count > 0 ? chunkLags.Max() : double.NaN;
        return new ChunkDispatchMetrics(chunkLags.Count, unrenderedChunks, p50, p95, max, maxChunksInFlightUnrendered);
    }

    private static int CountUnrenderedCommittedChunksAt(
        List<(long DispatchedStamp, long RenderedStamp, string NormSource)> chunkWindows,
        long stamp)
    {
        var active = new List<string>(4);
        for (int i = 0; i < chunkWindows.Count; i++)
        {
            (long disp, long rend, string src) = chunkWindows[i];
            if (disp <= stamp && rend > stamp)
            {
                active.Add(src);
            }
        }

        if (active.Count <= 1)
        {
            return active.Count;
        }

        int distinct = 0;
        for (int i = 0; i < active.Count; i++)
        {
            string curr = active[i];
            bool supersededByLater = false;
            for (int j = i + 1; j < active.Count; j++)
            {
                if (active[j].StartsWith(curr, StringComparison.OrdinalIgnoreCase))
                {
                    supersededByLater = true;
                    break;
                }
            }

            if (!supersededByLater)
            {
                distinct++;
            }
        }

        return distinct;
    }

    private static long? FindChunkRenderStamp(
        List<OverlayFrameRecord> frames,
        string[] normalizedTrByFrame,
        TimestampingTranslator.CallRecord call)
    {
        long firstDelta = Volatile.Read(ref call.FirstDeltaStamp);
        long completed = Volatile.Read(ref call.CompletedStamp);
        string? preview = call.FirstValidPreviewText;
        long earliestStamp = firstDelta > 0 && !string.IsNullOrWhiteSpace(preview) ? firstDelta : completed;

        string? lastTrBeforeCompleted = null;
        for (int i = 0; i < frames.Count; i++)
        {
            long frameStamp = frames[i].TimestampTicks;
            if (frameStamp < completed)
            {
                lastTrBeforeCompleted = normalizedTrByFrame[i];
            }

            if (frameStamp < earliestStamp)
            {
                continue;
            }

            if (firstDelta > 0 && !string.IsNullOrWhiteSpace(preview) && OverlayContainsTranslation(normalizedTrByFrame[i], preview))
            {
                return frameStamp;
            }

            if (frameStamp >= completed && OverlayContainsTranslation(normalizedTrByFrame[i], call.TranslatedText))
            {
                return frameStamp;
            }
        }

        if (lastTrBeforeCompleted is not null && OverlayContainsTranslation(lastTrBeforeCompleted, call.TranslatedText))
        {
            return completed;
        }

        return null;
    }

    private static string CombineNonFallbackLinesSpace(CaptionLine line0, CaptionLine line1)
    {
        bool ok0 = !line0.IsEmpty && !line0.IsSourceFallback;
        bool ok1 = !line1.IsEmpty && !line1.IsSourceFallback;
        if (!ok0)
        {
            return ok1 ? line1.Text : string.Empty;
        }

        return ok1 ? $"{line0.Text} {line1.Text}" : line0.Text;
    }

    private static string NormalizeMatchText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        return string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static bool OverlayContainsTranslation(string normalizedOverlayTr, string? candidateText)
    {
        if (string.IsNullOrWhiteSpace(normalizedOverlayTr) || string.IsNullOrWhiteSpace(candidateText))
        {
            return false;
        }

        string norm = NormalizeMatchText(candidateText);
        if (norm.Length == 0)
        {
            return false;
        }

        if (normalizedOverlayTr.Contains(norm, StringComparison.Ordinal))
        {
            return true;
        }

        if (norm.Length > 24)
        {
            return normalizedOverlayTr.Contains(norm[..24], StringComparison.Ordinal)
                || normalizedOverlayTr.Contains(norm[^24..], StringComparison.Ordinal);
        }

        return false;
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
        int Edits,
        string Hypothesis,
        TimeSpan WavTapDuration,
        TimeSpan ActualCaptureDuration,
        float WavTapPeak,
        int OverlayUpdates,
        double PeakWorkingSetMb,
        double PeakPrivateMb);

    private readonly record struct ChunkDispatchMetrics(
        int Samples,
        int UnrenderedChunks,
        double P50Ms,
        double P95Ms,
        double MaxMs,
        int MaxChunksInFlightUnrendered);

    internal sealed class OverlayRefinementTracker
    {
        private readonly Dictionary<long, (long LineId, int Slot)> _draftLineBySegment = [];
        private readonly HashSet<long> _refinedSegments = [];
        private readonly List<string> _jumpDiagnostics = [];

        public int OverlayRefinementsApplied { get; private set; }

        public int RefinementLineJumps { get; private set; }

        public IReadOnlyList<string> JumpDiagnostics => _jumpDiagnostics;

        public void Observe(CaptionLine line, int slot)
        {
            if (line.IsEmpty || line.IsSourceFallback || line.SegmentId <= 0 || line.LineId <= 0)
            {
                return;
            }

            bool isDraft = line.Text.EndsWith(LoopbackSseMockServer.DraftSentenceSuffix, StringComparison.Ordinal)
                || line.Text.EndsWith(LoopbackSseMockServer.DraftWordSuffix, StringComparison.Ordinal);
            bool isRefined = line.Text.EndsWith(LoopbackSseMockServer.RefinedSentenceSuffix, StringComparison.Ordinal)
                || line.Text.EndsWith(LoopbackSseMockServer.RefinedWordSuffix, StringComparison.Ordinal);

            if (isDraft && !_refinedSegments.Contains(line.SegmentId))
            {
                _draftLineBySegment[line.SegmentId] = (line.LineId, slot);
            }
            else if (isRefined && _refinedSegments.Add(line.SegmentId))
            {
                OverlayRefinementsApplied++;
                bool hasDraft = _draftLineBySegment.TryGetValue(line.SegmentId, out (long LineId, int Slot) draft);
                bool preserved = hasDraft && draft.LineId == line.LineId && draft.Slot == slot;
                if (!preserved)
                {
                    RefinementLineJumps++;
                    string draftDesc = hasDraft ? $"LineId={draft.LineId},Slot={draft.Slot}" : "none";
                    _jumpDiagnostics.Add($"seg={line.SegmentId}: draft=({draftDesc}) -> refined=(LineId={line.LineId},Slot={slot})");
                }
            }
        }
    }

    internal sealed class TimestampingTranslator : IStreamingTranslator
    {
        private readonly ITranslator _liveInner;
        private readonly ITranslator _refinementInner;
        private readonly Lock _gate = new();
        private readonly List<CallRecord> _calls = [];
        private long _nextCallId;

        public TimestampingTranslator(ITranslator inner)
            : this(inner, inner)
        {
        }

        public TimestampingTranslator(ITranslator liveInner, ITranslator refinementInner)
        {
            _liveInner = liveInner;
            _refinementInner = refinementInner;
        }

        public TranslatorCapabilities Capabilities => _liveInner.Capabilities;

        public bool SupportsStreaming => _liveInner is IStreamingTranslator { SupportsStreaming: true };

        public IReadOnlyList<CallRecord> SnapshotCalls()
        {
            lock (_gate)
            {
                return [.. _calls];
            }
        }

        public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            CallRecord record = RecordDispatch(request);
            ITranslator target = request.IsRefinement ? _refinementInner : _liveInner;
            try
            {
                TranslationResult result = await target.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
                record.Status = result.Status;
                record.TranslatedText = result.Text;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                return result;
            }
            catch (OperationCanceledException)
            {
                record.Cancelled = true;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                throw;
            }
        }

        public async ValueTask<TranslationResult> TranslateStreamingAsync(
            TranslationRequest request,
            Action<TranslationStreamChunk>? onDelta,
            CancellationToken cancellationToken = default)
        {
            CallRecord record = RecordDispatch(request);
            ITranslator target = request.IsRefinement ? _refinementInner : _liveInner;
            Action<TranslationStreamChunk>? wrappedDelta = onDelta is null
                ? null
                : chunk =>
                {
                    if (!chunk.IsCompleted && !chunk.IsRetraction
                        && Volatile.Read(ref record.FirstDeltaStamp) == 0
                        && OutputSanitizer.Default.TrySanitizeStreamingPreview(
                            chunk.AccumulatedText,
                            request.SourceText,
                            request.SourceLanguage,
                            request.TargetLanguage,
                            out string cleaned))
                    {
                        record.FirstValidPreviewText = cleaned;
                        Volatile.Write(ref record.FirstDeltaStamp, Stopwatch.GetTimestamp());
                    }

                    onDelta(chunk);
                };

            try
            {
                TranslationResult result = target is IStreamingTranslator { SupportsStreaming: true } streaming
                    ? await streaming.TranslateStreamingAsync(request, wrappedDelta, cancellationToken).ConfigureAwait(false)
                    : await target.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
                record.Status = result.Status;
                record.TranslatedText = result.Text;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                return result;
            }
            catch (OperationCanceledException)
            {
                record.Cancelled = true;
                Volatile.Write(ref record.CompletedStamp, Stopwatch.GetTimestamp());
                throw;
            }
        }

        private CallRecord RecordDispatch(TranslationRequest request)
        {
            var record = new CallRecord
            {
                CallId = Interlocked.Increment(ref _nextCallId),
                DispatchedStamp = Stopwatch.GetTimestamp(),
                IsPartial = request.IsPartial,
                IsRefinement = request.IsRefinement,
                SourceText = request.SourceText,
            };
            lock (_gate)
            {
                _calls.Add(record);
            }

            return record;
        }

        internal sealed class CallRecord
        {
            public long CallId { get; init; }
            public long DispatchedStamp { get; init; }
            public bool IsPartial { get; init; }
            public bool IsRefinement { get; init; }
            public string SourceText { get; init; } = string.Empty;
            public long FirstDeltaStamp;
            public string? FirstValidPreviewText;
            public long CompletedStamp;
            public TranslationStatus Status;
            public string? TranslatedText;
            public bool Cancelled;
        }
    }

    /// <summary>
    /// Minimal 127.0.0.1 loopback SSE server simulating a streaming MiniMax-style remote translator
    /// with configurable TTFT, live/refinement completion delays, concurrent 3-slot pipelining, and equal-width
    /// sentence-end refinement output keyed strictly by request path (<c>/draft/v1</c> vs <c>/refine/v1</c>,
    /// zero global cross-segment state) so <see cref="CaptionPresenter"/> can replace lines in place without jumps.
    /// </summary>
    internal sealed class LoopbackSseMockServer : IAsyncDisposable
    {
        public const string DraftWordSuffix = "nháp";
        public const string DraftSentenceSuffix = "nháp.";
        public const string RefinedWordSuffix = "mượt";
        public const string RefinedSentenceSuffix = "mượt.";

        private const int MaxHeaderBytes = 16 * 1024;
        private const int MaxBodyBytes = 256 * 1024;

        private static readonly string[] ViVocabulary =
        [
            "hệ", "thống", "âm", "thanh", "phụ", "đề", "trực", "tiếp",
            "tốc", "độ", "cao", "chính", "xác", "ổn", "định", "ngữ",
            "cảnh", "câu", "chữ", "từ", "vựng", "kỹ", "thuật", "máy",
            "tính", "dữ", "liệu", "xử", "lý", "luồng", "nhanh", "gọn",
            "rõ", "ràng", "tiếng", "việt", "tự", "nhiên",
        ];

        private readonly int _ttftMs;
        private readonly int _liveTailDelayMs;
        private readonly int _refinementTailDelayMs;
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _shutdown = new();
        private readonly Lock _gate = new();
        private readonly List<Task> _connections = [];
        private readonly Task _acceptLoop;
        private int _activeRequests;
        private int _maxConcurrentRequests;

        public LoopbackSseMockServer(int ttftMs, int liveChunkCompletionMs, int? refinementCompletionMs = null)
        {
            _ttftMs = ttftMs;
            _liveTailDelayMs = Math.Max(10, liveChunkCompletionMs - ttftMs);
            _refinementTailDelayMs = Math.Max(10, (refinementCompletionMs ?? liveChunkCompletionMs) - ttftMs);
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            DraftBaseUrl = $"http://127.0.0.1:{port}/draft/v1";
            RefineBaseUrl = $"http://127.0.0.1:{port}/refine/v1";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public string DraftBaseUrl { get; }

        public string RefineBaseUrl { get; }

        public int MaxConcurrentRequests => Volatile.Read(ref _maxConcurrentRequests);

        public async ValueTask DisposeAsync()
        {
            await _shutdown.CancelAsync().ConfigureAwait(false);
            _listener.Stop();

            try
            {
                await _acceptLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            Task[] pending;
            lock (_gate)
            {
                pending = [.. _connections];
            }

            if (pending.Length > 0)
            {
                try
                {
                    await Task.WhenAll(pending).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }

            _shutdown.Dispose();
        }

        private async Task AcceptLoopAsync()
        {
            while (!_shutdown.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }

                Task conn = HandleClientAsync(client);
                lock (_gate)
                {
                    _connections.Add(conn);
                }
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                client.NoDelay = true;
                using NetworkStream stream = client.GetStream();
                int active = Interlocked.Increment(ref _activeRequests);
                UpdateMax(ref _maxConcurrentRequests, active);
                try
                {
                    (string requestTarget, string? body) = await ReadHttpRequestAsync(stream, _shutdown.Token).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(body))
                    {
                        return;
                    }

                    bool isRefinement = requestTarget.Contains("/refine/", StringComparison.Ordinal);
                    string transcript = ExtractTranscript(body);
                    string vi = BuildVietnameseOutput(transcript, isRefinement);
                    int split = Math.Max(1, vi.Length / 2);

                    await Task.Delay(_ttftMs, _shutdown.Token).ConfigureAwait(false);

                    byte[] headers = Encoding.ASCII.GetBytes(
                        "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream; charset=utf-8\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, _shutdown.Token).ConfigureAwait(false);

                    string firstChunk =
                        "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"ctx\",\"content\":\"<think>ok</think>\"}}]}\n\n"
                        + $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{JsonSerializer.Serialize(vi[..split])}}}}}]}}\n\n";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(firstChunk), _shutdown.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_shutdown.Token).ConfigureAwait(false);

                    await Task.Delay(isRefinement ? _refinementTailDelayMs : _liveTailDelayMs, _shutdown.Token).ConfigureAwait(false);

                    string secondChunk =
                        $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{JsonSerializer.Serialize(vi[split..])}}}}}]}}\n\n"
                        + "data: [DONE]\n\n";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(secondChunk), _shutdown.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_shutdown.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
                finally
                {
                    Interlocked.Decrement(ref _activeRequests);
                }
            }
        }

        private static string BuildVietnameseOutput(string transcript, bool isRefinement)
        {
            string trimmed = transcript.Trim();
            string[] words = OverlayRealtimeGateFixture.Tokenize(trimmed);
            string norm = string.Join(' ', words);

            // Match draft & refinement width identically (5-cell suffix "nháp." vs "mượt.") so in-place refinement never changes line count.
            int targetWords = Math.Clamp((words.Length / 2) + 4, 6, 12);
            var sb = new StringBuilder(targetWords * 6);
            int hash = Math.Abs(StringComparer.OrdinalIgnoreCase.GetHashCode(norm));
            for (int i = 0; i < targetWords - 1; i++)
            {
                if (i > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(ViVocabulary[(hash + (i * 7)) % ViVocabulary.Length]);
            }

            sb.Append(' ');
            sb.Append(isRefinement ? RefinedSentenceSuffix : DraftSentenceSuffix);
            return sb.ToString();
        }

        private static string ExtractTranscript(string requestBody)
        {
            using JsonDocument doc = JsonDocument.Parse(requestBody);
            string userMsg = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString() ?? string.Empty;
            const string openTag = "<src>";
            const string closeTag = "</src>";
            int start = userMsg.IndexOf(openTag, StringComparison.Ordinal);
            if (start < 0)
            {
                return userMsg;
            }

            start += openTag.Length;
            int end = userMsg.IndexOf(closeTag, start, StringComparison.Ordinal);
            string raw = end < 0 ? userMsg[start..] : userMsg[start..end];
            return raw.Replace("&lt;", "<", StringComparison.Ordinal)
                .Replace("&gt;", ">", StringComparison.Ordinal)
                .Replace("&amp;", "&", StringComparison.Ordinal);
        }

        private static async Task<(string Target, string? Body)> ReadHttpRequestAsync(Stream stream, CancellationToken ct)
        {
            using var headerBuf = new MemoryStream();
            byte[] buf = new byte[1024];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int read = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return (string.Empty, null);
                }

                headerBuf.Write(buf, 0, read);
                if (headerBuf.Length > MaxHeaderBytes)
                {
                    throw new IOException($"HTTP headers exceeded {MaxHeaderBytes} bytes.");
                }

                byte[] raw = headerBuf.GetBuffer();
                int len = (int)headerBuf.Length;
                for (int i = 0; i <= len - 4; i++)
                {
                    if (raw[i] == '\r' && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
                    {
                        headerEnd = i + 4;
                        break;
                    }
                }
            }

            byte[] all = headerBuf.GetBuffer();
            int total = (int)headerBuf.Length;
            string headerText = Encoding.ASCII.GetString(all, 0, headerEnd - 4);
            string[] lines = headerText.Split("\r\n");
            string[] requestLineParts = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
            string target = requestLineParts.Length >= 2 ? requestLineParts[1] : string.Empty;

            int contentLength = 0;
            foreach (string line in lines)
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    contentLength = int.Parse(line["Content-Length:".Length..].Trim(), CultureInfo.InvariantCulture);
                    break;
                }
            }

            if (contentLength < 0 || contentLength > MaxBodyBytes)
            {
                throw new IOException($"Invalid HTTP Content-Length {contentLength} (cap {MaxBodyBytes}).");
            }

            byte[] body = new byte[contentLength];
            int copied = Math.Min(contentLength, total - headerEnd);
            if (copied > 0)
            {
                Buffer.BlockCopy(all, headerEnd, body, 0, copied);
            }

            int offset = copied;
            while (offset < contentLength)
            {
                int read = await stream.ReadAsync(body.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                offset += read;
            }

            return (target, Encoding.UTF8.GetString(body, 0, offset));
        }

        private static void UpdateMax(ref int target, int candidate)
        {
            int current = Volatile.Read(ref target);
            while (candidate > current)
            {
                int prev = Interlocked.CompareExchange(ref target, candidate, current);
                if (prev == current)
                {
                    break;
                }

                current = prev;
            }
        }
    }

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
