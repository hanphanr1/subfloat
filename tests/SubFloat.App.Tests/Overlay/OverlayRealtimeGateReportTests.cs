using System.IO;
using System.Text.Json;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.App.Tests.Overlay;

public sealed class OverlayRealtimeGateReportTests
{
    [Fact]
    public void ComputeWordAlignment_computes_exact_wer_edits_word_recall_and_optional_filler_stripping()
    {
        WordAlignmentResult exact = OverlayRealtimeGateFixture.ComputeWordAlignment(
            "Because the Earth’s atmosphere distorts light, scientists use telescopes.",
            "because the earth's atmosphere distorts light scientists use telescopes");

        Assert.Equal(0.0, exact.Wer);
        Assert.Equal(1.0, exact.WordRecall);
        Assert.Equal(9, exact.ReferenceWords);
        Assert.Equal(9, exact.MatchedWords);
        Assert.Equal(0, exact.Edits);

        WordAlignmentResult withSub = OverlayRealtimeGateFixture.ComputeWordAlignment("one two three four", "one two five four");
        Assert.Equal(0.25, withSub.Wer, precision: 6);
        Assert.Equal(0.75, withSub.WordRecall, precision: 6);
        Assert.Equal(3, withSub.MatchedWords);
        Assert.Equal(1, withSub.Edits);

        WordAlignmentResult withDrop = OverlayRealtimeGateFixture.ComputeWordAlignment("one two three four", "one four");
        Assert.Equal(0.50, withDrop.Wer, precision: 6);
        Assert.Equal(0.50, withDrop.WordRecall, precision: 6);
        Assert.Equal(2, withDrop.Edits);

        // Conversational filler stripping removes uh/um/hmm from both reference and hypothesis for AMI stress scoring.
        WordAlignmentResult amiStripped = OverlayRealtimeGateFixture.ComputeWordAlignment(
            "UM CONTROLLING THE UH TEMPERATURE SYSTEM",
            "controlling the temperature system",
            stripFillers: true);
        Assert.Equal(0.0, amiStripped.Wer);
        Assert.Equal(4, amiStripped.ReferenceWords);
        Assert.Equal(0, amiStripped.Edits);

        // Default (stripFillers: false) preserves fillers for read-speech suites.
        WordAlignmentResult amiUnstripped = OverlayRealtimeGateFixture.ComputeWordAlignment(
            "UM CONTROLLING THE UH TEMPERATURE SYSTEM",
            "controlling the temperature system");
        Assert.Equal(6, amiUnstripped.ReferenceWords);
        Assert.Equal(2, amiUnstripped.Edits);
    }

    [Fact]
    public void Percentile_returns_expected_values_and_rejects_empty_sample_sets()
    {
        double[] values = [100, 200, 300, 400, 500, 600, 700, 800, 900, 1000];
        Assert.Equal(500, OverlayRealtimeGateFixture.Percentile(values, 0.50));
        Assert.Equal(1000, OverlayRealtimeGateFixture.Percentile(values, 0.95));
        Assert.Throws<InvalidOperationException>(() => OverlayRealtimeGateFixture.Percentile([], 0.95));
    }

    [Fact]
    public void FormatMarkdown_includes_all_p0d_sections_and_accurate_pass_fail_labels()
    {
        var report = new OverlayRealtimeGateReport
        {
            FourMinuteMusicBed = new FourMinuteMusicBedReport(
                SpeechDurationSec: 242.0,
                IntroDurationSec: 2.0,
                MusicBedRelativeDb: -16.0,
                MaxSpeechBodySilenceRunMs: 150,
                FirstOverlayTextMs: 780,
                PreOnsetOverlayTextUpdates: 0,
                MaxOverlayUpdateGapMs: 920,
                TranslationLagSamples: 30,
                UntranslatedSegments: 0,
                TranslationLagP50Ms: 1250,
                TranslationLagP95Ms: 1680,
                TranslationLagMaxMs: 1920,
                ChunkDispatchToOverlayTrSamples: 45,
                UnrenderedLiveChunks: 0,
                ChunkDispatchToOverlayTrP50Ms: 680,
                ChunkDispatchToOverlayTrP95Ms: 1120,
                ChunkDispatchToOverlayTrMaxMs: 1290,
                MatchingCommitToOverlayTrSamples: 45,
                MatchingCommitMatchedFromOverlay: 45,
                MatchingCommitToOverlayTrP50Ms: 740,
                MatchingCommitToOverlayTrP95Ms: 1280,
                MatchingCommitToOverlayTrMaxMs: 1410,
                FailedLiveChunks: 0,
                FailedFinalLiveChunks: 0,
                FirstCommitToOverlayTrP50Ms: 1180,
                FirstCommitToOverlayTrP95Ms: 1620,
                FinalToTranslationSamples: 30,
                FinalToTranslationP50Ms: 260,
                FinalToTranslationP95Ms: 480,
                MaxCommittedChunksBehind: 1,
                MaxTranslationUpdateGapMs: 1850,
                CoverageHolesOver3s: 0,
                SpeechCoverageRatio: 0.995,
                LongestCoverageGapMs: 0,
                OverlayWordRecall: 0.93,
                OverlayWer: 0.14,
                HistoryWer: 0.13,
                SourceOverlayUpdates: 720,
                TranslationOverlayUpdates: 160,
                FinalsCount: 34,
                CommittedTextRewrites: 0,
                DroppedAudioFrames: 0,
                ActivePeakWorkingSetMb: 471.3,
                ActivePeakPrivateMb: 440.0,
                PostUnloadWorkingSetMb: 1.2,
                PostUnloadPrivateMb: 70.0,
                Passed: true),
            TranslationModePass = new TranslationModePassReport(31.0, 1320, 0, 0, 3, 18, 1780, true),
            PipelinedStreamingOverlay = new PipelinedStreamingOverlayReport(
                SpeechDurationSec: 52.0,
                ConfiguredTtftMs: 80,
                ConfiguredChunkCompletionMs: 400,
                ConfiguredRefinementCompletionMs: 1100,
                MaxConcurrency: 3,
                FirstOverlayTextMs: 690,
                MaxOverlayUpdateGapMs: 1120,
                TranslationLagSamples: 7,
                UntranslatedSegments: 0,
                SourceToTranslationP50Ms: 980,
                SourceToTranslationP95Ms: 1340,
                ChunkDispatchToOverlayTrSamples: 32,
                UnrenderedLiveChunks: 0,
                ChunkDispatchToOverlayTrP50Ms: 305,
                ChunkDispatchToOverlayTrP95Ms: 380,
                ChunkDispatchToOverlayTrMaxMs: 410,
                MatchingCommitToOverlayTrSamples: 32,
                MatchingCommitMatchedFromOverlay: 32,
                MatchingCommitToOverlayTrP50Ms: 330,
                MatchingCommitToOverlayTrP95Ms: 440,
                MatchingCommitToOverlayTrMaxMs: 520,
                FailedLiveChunks: 0,
                FirstCommitToOverlayTrP50Ms: 1120,
                FirstCommitToOverlayTrP95Ms: 1360,
                FinalToTranslationSamples: 1,
                FinalToTranslationP95Ms: 490,
                MaxCommittedChunksBehind: 1,
                CoverageHolesOver3s: 0,
                CommittedTextRewrites: 0,
                CompletedRefinements: 4,
                OverlayRefinementsApplied: 4,
                RefinementLineJumps: 0,
                MaxConcurrentMockRequests: 2,
                PeakWorkingSetMb: 325.0,
                PeakPrivateMb: 315.0,
                Passed: true),
            RealFleursWer = new RealFleursWerReport(45.9, 0.086, 0.075, 93, 92, 90, 47.1, 0.88f, 49.0, 0.85f, 110, 108, 365.0, 342.0, true),
            RealNarratedTechWer = new RealNarratedTechWerReport(39.6, 0.066, 0.066, 91, 90, 91, 0.076, 0.071, 184, 98, 95, 368.0, 345.0, true),
            AmiStressWer = new AmiStressWerReport(34.9, 0.099, 0.187, 91, 89, 88, 82, 80, 362.0, 338.0, true),
            FreshInstallProof = new FreshInstallProofReport(
                "en",
                "sherpa-zipformer-en-giga-int8",
                true,
                true,
                "ASR engine active: StreamingZipformer (sherpa-zipformer-en-giga-int8); source en.",
                40,
                12,
                "ASR engine active: WindowedWhisper (whisper-base); source auto.",
                "ASR engine active: StreamingZipformer (sherpa-zipformer-en-giga-int8); source en.",
                1,
                9862,
                720,
                864,
                "auto",
                35,
                10,
                true),
        };

        string md = OverlayRealtimeGateFixture.FormatMarkdown(report);
        Assert.Contains("4-Minute Continuous Talk + Continuous Music Bed", md, StringComparison.Ordinal);
        Assert.Contains("Matching-commit-to-overlay Vi lag (end-to-end from dispatched clause commit (includes slot wait; excludes coalesced-prefix wait); n=45, overlayMatched=45/45, unrendered=0, failed=0 [finals=0]; p50/p95/max)", md, StringComparison.Ordinal);
        Assert.Contains("Chunk-dispatch-to-overlay Vi lag (provider + render latency, excludes scheduler queue; n=45, unrendered=0; p50/p95/max)", md, StringComparison.Ordinal);
        Assert.Contains("Matching-commit-to-overlay Vi lag (end-to-end from dispatched clause commit (includes slot wait; excludes coalesced-prefix wait); n=32, overlayMatched=32/32, unrendered=0, failed=0; p50/p95/max)", md, StringComparison.Ordinal);
        Assert.Contains("First-commit-to-overlay Vi lag (n=7, untr=0; p50/p95)", md, StringComparison.Ordinal);
        Assert.Contains("| Max committed chunks behind Vietnamese | 1 | <= 1 | PASS |", md, StringComparison.Ordinal);
        Assert.Contains("peakConcurrent >= 2 | PASS |", md, StringComparison.Ordinal);
        Assert.Contains("Live + Refinement Overlap & In-Place Refinement", md, StringComparison.Ordinal);
        Assert.Contains("max active-speech update gap (excl. silent pauses)", md, StringComparison.Ordinal);
        Assert.Contains("Sentence-end refinements (completed / applied / line jumps)", md, StringComparison.Ordinal);
        Assert.Contains("Google FLEURS", md, StringComparison.Ordinal);
        Assert.Contains("Real Human Narrated Tech/Science Speech", md, StringComparison.Ordinal);
        Assert.Contains("Combined FLEURS + Narrated Tech clean", md, StringComparison.Ordinal);
        Assert.Contains("AMI Conversational Stress Gate", md, StringComparison.Ordinal);
        Assert.Contains("StreamingZipformer (sherpa-zipformer-en-giga-int8)", md, StringComparison.Ordinal);
        Assert.Contains("| Committed-text rewrites | 0 | 0 | PASS |", md, StringComparison.Ordinal);
        Assert.Contains("Source-mode peak RAM", md, StringComparison.Ordinal);
        Assert.Contains("99.50%", md, StringComparison.Ordinal);
        Assert.Contains("93.00% recall", md, StringComparison.Ordinal);
        Assert.Contains("Max Vietnamese update gap during speech", md, StringComparison.Ordinal);
        Assert.DoesNotContain("| FAIL |", md, StringComparison.Ordinal);
        Assert.DoesNotContain("**FAIL**", md, StringComparison.Ordinal);

        // Verify all P0-D gate regressions render as FAIL, never PASS.
        var failing = new OverlayRealtimeGateReport
        {
            FourMinuteMusicBed = report.FourMinuteMusicBed with
            {
                TranslationLagSamples = 0,
                ChunkDispatchToOverlayTrP95Ms = 1_750,
                MatchingCommitToOverlayTrP95Ms = 1_680,
                FailedFinalLiveChunks = 1,
                FinalToTranslationP95Ms = 1_800,
                MaxCommittedChunksBehind = 2,
                CommittedTextRewrites = 2,
                MaxTranslationUpdateGapMs = 3_500,
                ActivePeakWorkingSetMb = 900.0,
                ActivePeakPrivateMb = 620.0,
                PostUnloadWorkingSetMb = 1.2,
                PostUnloadPrivateMb = 165.0,
                Passed = false,
            },
            PipelinedStreamingOverlay = report.PipelinedStreamingOverlay with
            {
                FirstOverlayTextMs = 1_150,
                MaxOverlayUpdateGapMs = 1_750,
                ChunkDispatchToOverlayTrP95Ms = 1_620,
                MatchingCommitToOverlayTrP95Ms = 1_610,
                FailedLiveChunks = 1,
                FirstCommitToOverlayTrP95Ms = 1_650,
                MaxCommittedChunksBehind = 2,
                MaxConcurrentMockRequests = 1,
                OverlayRefinementsApplied = 0,
                RefinementLineJumps = 1,
                PeakPrivateMb = 435.0,
                Passed = false,
            },
            RealFleursWer = report.RealFleursWer with
            {
                CleanWer = 0.14,
                MusicBedWer = 0.21,
                SourceModePeakPrivateMb = 430.0,
                Passed = false,
            },
            RealNarratedTechWer = report.RealNarratedTechWer with
            {
                CleanWer = 0.13,
                MusicBedWer = 0.19,
                CombinedFleursAndTechCleanWer = 0.135,
                CombinedFleursAndTechMusicBedWer = 0.20,
                Passed = false,
            },
            AmiStressWer = report.AmiStressWer with
            {
                CleanWer = 0.22,
                MusicBedWer = 0.26,
                Passed = false,
            },
            FreshInstallProof = report.FreshInstallProof with
            {
                AutoLockLatencyMs = OverlayRealtimeGateFixture.MaxAutoLockLatencyMs + 500,
                Passed = false,
            },
        };
        string failMd = OverlayRealtimeGateFixture.FormatMarkdown(failing);
        Assert.Contains("| Matching-commit-to-overlay Vi lag (end-to-end from dispatched clause commit (includes slot wait; excludes coalesced-prefix wait); n=45, overlayMatched=45/45, unrendered=0, failed=0 [finals=1]; p50/p95/max) | 740 / 1680 / 1410 ms | n>=20, unrendered=0, failedFinal=0, p95 <= 1500 ms | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| Chunk-dispatch-to-overlay Vi lag (provider + render latency, excludes scheduler queue; n=45, unrendered=0; p50/p95/max) | 680 / 1750 / 1290 ms | n>=20, unrendered=0, p95 <= 1500 ms | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| Matching-commit-to-overlay Vi lag (end-to-end from dispatched clause commit (includes slot wait; excludes coalesced-prefix wait); n=32, overlayMatched=32/32, unrendered=0, failed=1; p50/p95/max) | 330 / 1610 / 520 ms | n>=8, unrendered=0, failed=0, p95 <= 1500 ms | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| Final-to-translation lag (VAD-onset finals, n=30; p50/p95) | 260 / 1800 ms | n>0, p95 <= 1500 ms | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("peakConcurrent >= 2 | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| Max committed chunks behind Vietnamese | 2 | <= 1 | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| Sentence-end refinements (completed / applied / line jumps) | 4 / 0 / 1 | >= 1 applied, 0 line jumps | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| Committed-text rewrites | 2 | 0 | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| Max Vietnamese update gap during speech | 3500 ms | <= 3000 ms | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| RAM post-unload (WS / Private) | 1.2 / 165.0 MB (release 455.0 MB) | Private <= 140 MB & release >= 150 MB | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| <= 12% | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| <= 18% | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| <= 20% | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("| <= 24% | FAIL |", failMd, StringComparison.Ordinal);
        Assert.Contains("(gate: Private <= `400 MB`) — **FAIL**", failMd, StringComparison.Ordinal);
        Assert.Contains("- **Result:** **FAIL**", failMd, StringComparison.Ordinal);

        // Verify insufficient private release (even when PostUnloadPrivateMb <= 140 MB) also renders as FAIL.
        var failingSmallRelease = new OverlayRealtimeGateReport
        {
            FourMinuteMusicBed = report.FourMinuteMusicBed with
            {
                ActivePeakPrivateMb = 250.0,
                PostUnloadWorkingSetMb = 1.2,
                PostUnloadPrivateMb = 130.0,
                Passed = false,
            },
        };
        string failReleaseMd = OverlayRealtimeGateFixture.FormatMarkdown(failingSmallRelease);
        Assert.Contains("| RAM post-unload (WS / Private) | 1.2 / 130.0 MB (release 120.0 MB) | Private <= 140 MB & release >= 150 MB | FAIL |", failReleaseMd, StringComparison.Ordinal);

        string json = JsonSerializer.Serialize(report);
        Assert.Contains("FourMinuteMusicBed", json, StringComparison.Ordinal);
        Assert.Contains("PipelinedStreamingOverlay", json, StringComparison.Ordinal);
        Assert.Contains("RealNarratedTechWer", json, StringComparison.Ordinal);
        Assert.Contains("AmiStressWer", json, StringComparison.Ordinal);
        Assert.Contains("FreshInstallProof", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Fixture_writes_report_files_when_absolute_output_env_is_set()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-report-test-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar, tempDir);
            using (var fixture = new OverlayRealtimeGateFixture())
            {
                fixture.RecordTranslationModePass(new TranslationModePassReport(30.0, 1200, 0, 0, 2, 15, 1800, true));
                fixture.RecordAmiStressWer(new AmiStressWerReport(34.9, 0.10, 0.19, 91, 90, 89, 80, 78, 350.0, 330.0, true));
            }

            string jsonPath = Path.Combine(tempDir, "report.json");
            string mdPath = Path.Combine(tempDir, "report.md");
            Assert.True(File.Exists(jsonPath));
            Assert.True(File.Exists(mdPath));
            Assert.Contains("amiStressWer", File.ReadAllText(jsonPath), StringComparison.Ordinal);
            Assert.Contains("AMI Conversational Stress Gate", File.ReadAllText(mdPath), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar, previous);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Fixture_rejects_relative_output_env_path_to_prevent_writing_inside_test_bin()
    {
        string? previous = Environment.GetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar, "artifacts/overlay-realtime-gate");
            var fixture = new OverlayRealtimeGateFixture();
            Assert.Throws<ArgumentException>(() =>
                fixture.RecordTranslationModePass(new TranslationModePassReport(30.0, 1200, 0, 0, 2, 15, 1800, true)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar, previous);
        }
    }

    [Fact]
    public void OverlayRefinementTracker_accepts_in_place_refinement_and_detects_real_line_or_slot_jumps()
    {
        var tracker = new OverlayRealtimeProofGateTests.OverlayRefinementTracker();

        static CaptionLine Line(long lineId, long segId, string text) =>
            new(lineId, text, new CaptionTextSpan(0, text.Length), default, text.Length, segId, IsSourceFallback: false);

        // Segment 1: draft sentence ("nháp.") refined in place on the exact same LineId + Slot => 0 jumps.
        tracker.Observe(Line(10, 1, "hệ thống âm thanh nháp."), slot: 0);
        tracker.Observe(Line(10, 1, "hệ thống âm thanh mượt."), slot: 0);
        Assert.Equal(1, tracker.OverlayRefinementsApplied);
        Assert.Equal(0, tracker.RefinementLineJumps);

        // Segment 2: prefix-covered draft ("nháp" without period) refined in place on the same LineId + Slot => 0 jumps.
        tracker.Observe(Line(11, 2, "phụ đề trực tiếp nháp"), slot: 1);
        tracker.Observe(Line(11, 2, "phụ đề trực tiếp mượt."), slot: 1);
        Assert.Equal(2, tracker.OverlayRefinementsApplied);
        Assert.Equal(0, tracker.RefinementLineJumps);

        // Segment 3: LineId changes on refinement => real line jump detected.
        tracker.Observe(Line(12, 3, "tốc độ cao nháp."), slot: 1);
        tracker.Observe(Line(13, 3, "tốc độ cao mượt."), slot: 1);
        Assert.Equal(3, tracker.OverlayRefinementsApplied);
        Assert.Equal(1, tracker.RefinementLineJumps);
        Assert.Single(tracker.JumpDiagnostics);

        // Segment 4: Slot changes on refinement without draft scrolling there first => slot jump detected.
        tracker.Observe(Line(14, 4, "chính xác ổn định nháp."), slot: 0);
        tracker.Observe(Line(14, 4, "chính xác ổn định mượt."), slot: 1);
        Assert.Equal(4, tracker.OverlayRefinementsApplied);
        Assert.Equal(2, tracker.RefinementLineJumps);
    }

    [Fact]
    public async Task LoopbackSseMockServer_distinguishes_draft_and_refinement_by_endpoint_without_cross_segment_state()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using var server = new OverlayRealtimeProofGateTests.LoopbackSseMockServer(
            ttftMs: 10,
            liveChunkCompletionMs: 25,
            refinementCompletionMs: 25);
        using var draftTranslator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.DraftBaseUrl, model: "MiniMax-M3.1-Flash", maxRetries: 0, maxConcurrency: 3));
        using var refineTranslator = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.RefineBaseUrl, model: "MiniMax-M3.1-Flash", maxRetries: 0, maxConcurrency: 3));

        const string sourceSentence = "Most modern research telescopes are enormous facilities in remote areas.";
        TranslationResult firstDraft = await draftTranslator.TranslateAsync(new TranslationRequest(sourceSentence, "en", "vi"), ct);
        TranslationResult repeatedDraft = await draftTranslator.TranslateAsync(new TranslationRequest(sourceSentence, "en", "vi"), ct);
        TranslationResult refined = await refineTranslator.TranslateAsync(new TranslationRequest(sourceSentence, "en", "vi", isRefinement: true), ct);

        Assert.True(firstDraft.IsSuccess);
        Assert.True(repeatedDraft.IsSuccess);
        Assert.True(refined.IsSuccess);
        Assert.EndsWith(OverlayRealtimeProofGateTests.LoopbackSseMockServer.DraftSentenceSuffix, firstDraft.Text!, StringComparison.Ordinal);
        Assert.EndsWith(OverlayRealtimeProofGateTests.LoopbackSseMockServer.DraftSentenceSuffix, repeatedDraft.Text!, StringComparison.Ordinal);
        Assert.EndsWith(OverlayRealtimeProofGateTests.LoopbackSseMockServer.RefinedSentenceSuffix, refined.Text!, StringComparison.Ordinal);
        Assert.Equal(firstDraft.Text!.Length, refined.Text!.Length);
    }

    [Fact]
    public void ComputeMaxUpdateGapDuringSpeechSpans_catches_intra_speech_freeze_and_ignores_inter_clip_silence()
    {
        // Two active speech spans separated by a 2.5 s silent inter-clip pause (s1: 2..8 s, s2: 10.5..16 s).
        SpeechSpan[] spans =
        [
            new(TimeSpan.FromSeconds(2.0), TimeSpan.FromSeconds(8.0)),
            new(TimeSpan.FromSeconds(10.5), TimeSpan.FromSeconds(16.0)),
        ];

        // Healthy updates every ~0.8 s inside speech; the 2.5 s silent inter-clip gap must NOT inflate maxGapMs.
        TimeSpan[] healthyUpdates =
        [
            TimeSpan.FromSeconds(2.6),
            TimeSpan.FromSeconds(3.4),
            TimeSpan.FromSeconds(4.3),
            TimeSpan.FromSeconds(5.2),
            TimeSpan.FromSeconds(6.1),
            TimeSpan.FromSeconds(7.0),
            TimeSpan.FromSeconds(7.7),
            TimeSpan.FromSeconds(11.1),
            TimeSpan.FromSeconds(12.0),
            TimeSpan.FromSeconds(12.9),
            TimeSpan.FromSeconds(13.8),
            TimeSpan.FromSeconds(14.7),
            TimeSpan.FromSeconds(15.6),
        ];

        double healthyMaxGap = OverlayRealtimeGateFixture.ComputeMaxUpdateGapDuringSpeechSpans(healthyUpdates, spans, out int healthyHoles);
        Assert.InRange(healthyMaxGap, 899, 901);
        Assert.Equal(0, healthyHoles);

        // A 1.9 s freeze INSIDE the second speech span (12.0 s -> 13.9 s) MUST be caught (> 1500 ms).
        TimeSpan[] frozenUpdates =
        [
            TimeSpan.FromSeconds(2.6),
            TimeSpan.FromSeconds(3.5),
            TimeSpan.FromSeconds(4.4),
            TimeSpan.FromSeconds(5.3),
            TimeSpan.FromSeconds(6.2),
            TimeSpan.FromSeconds(7.1),
            TimeSpan.FromSeconds(7.8),
            TimeSpan.FromSeconds(11.1),
            TimeSpan.FromSeconds(12.0),
            TimeSpan.FromSeconds(13.9),
            TimeSpan.FromSeconds(14.8),
            TimeSpan.FromSeconds(15.6),
        ];

        double frozenMaxGap = OverlayRealtimeGateFixture.ComputeMaxUpdateGapDuringSpeechSpans(frozenUpdates, spans, out int frozenHoles);
        Assert.InRange(frozenMaxGap, 1_899, 1_901);
        Assert.Equal(0, frozenHoles);

        // A completely silent/dropped span (> 3 s with 0 updates) must be counted as both a freeze and a > 3 s hole.
        double missingSpanMaxGap = OverlayRealtimeGateFixture.ComputeMaxUpdateGapDuringSpeechSpans(
            healthyUpdates.Take(7).ToArray(),
            spans,
            out int missingSpanHoles);
        Assert.InRange(missingSpanMaxGap, 5_499, 5_501);
        Assert.Equal(1, missingSpanHoles);

        // ComputeActiveSpeechSpan trims leading (600 ms) and trailing (400 ms) dead silence while keeping audible speech.
        var clip = new float[AudioFormat.CaptionSampleRate * 2]; // 2.0 s total
        int activeStartSample = AudioFormat.CaptionSampleRate * 600 / 1_000;
        int activeEndSample = AudioFormat.CaptionSampleRate * 1_600 / 1_000;
        for (int i = activeStartSample; i < activeEndSample; i++)
        {
            clip[i] = 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / AudioFormat.CaptionSampleRate);
        }

        SpeechSpan activeSpan = OverlayRealtimeGateFixture.ComputeActiveSpeechSpan(TimeSpan.FromSeconds(10.0), clip);
        Assert.Equal(TimeSpan.FromSeconds(10.6), activeSpan.Start);
        Assert.Equal(TimeSpan.FromSeconds(11.6), activeSpan.End);
    }

    [Fact]
    public void FindChunkRenderStamp_accepts_changed_word_boundary_rolling_tail_and_rejects_false_matches()
    {
        static CaptionLine TrLine(long lineId, long segId, string text, bool isFallback = false) =>
            new(lineId, text, new CaptionTextSpan(0, text.Length), default, text.Length, segId, IsSourceFallback: isFallback);

        static OverlayRealtimeProofGateTests.OverlayFrameRecord Frame(long stamp, CaptionLine tr0, CaptionLine tr1) =>
            new(stamp, CaptionLine.Empty, CaptionLine.Empty, tr0, tr1, IsBadgeVisible: false);

        const string call149Translation = "Khách hàng có thể mượn 5 cuốn sách bằng thẻ chuẩn...";
        var call149 = new OverlayRealtimeProofGateTests.TimestampingTranslator.CallRecord
        {
            CallId = 149,
            DispatchedStamp = 233_355,
            IsPartial = true,
            SourceText = "customers may borrow up to five books using a standard card... Good evening,. Everyone tomorrow, morning brings clear skies,",
            FirstDeltaStamp = 0,
            CompletedStamp = 233_577,
            Status = TranslationStatus.Success,
            TranslatedText = call149Translation,
        };

        // 1. Exact CALL#149 frame pair from Windows CI 48055052720:
        //    pre-completion frame shows earlier rolling lines for seg=20, completion frame updates tr0(seg=20) to 8-char word-boundary tail "chuẩn...".
        List<OverlayRealtimeProofGateTests.OverlayFrameRecord> exactFrames =
        [
            Frame(
                233_355,
                TrLine(100, 20, "một thẻ chuẩn. xin chào, xin chào tất cả"),
                TrLine(101, 20, "mọi người ngày mai,")),
            Frame(
                233_577,
                TrLine(102, 20, "chuẩn..."),
                CaptionLine.Empty),
        ];
        string[] exactNorm =
        [
            OverlayRealtimeProofGateTests.NormalizeMatchText("một thẻ chuẩn. xin chào, xin chào tất cả mọi người ngày mai,"),
            OverlayRealtimeProofGateTests.NormalizeMatchText("chuẩn..."),
        ];
        bool[] exactChanged = [false, true];

        long? matchedStamp = OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            exactFrames,
            exactNorm,
            exactChanged,
            call149,
            matchedSegmentId: 20);
        Assert.Equal(233_577L, matchedStamp);

        // 2. Streaming preview call: short word-boundary rolling tail arriving just before CompletedStamp (>= FirstDeltaStamp) also matches when changed.
        var streamingCall = new OverlayRealtimeProofGateTests.TimestampingTranslator.CallRecord
        {
            CallId = 150,
            DispatchedStamp = 233_355,
            IsPartial = true,
            SourceText = call149.SourceText,
            FirstDeltaStamp = 233_450,
            FirstValidPreviewText = "Khách hàng có thể mượn",
            CompletedStamp = 233_577,
            Status = TranslationStatus.Success,
            TranslatedText = call149Translation,
        };
        List<OverlayRealtimeProofGateTests.OverlayFrameRecord> streamingFrames =
        [
            Frame(233_300, TrLine(100, 20, "một thẻ chuẩn. xin chào"), CaptionLine.Empty),
            Frame(233_575, TrLine(102, 20, "chuẩn..."), CaptionLine.Empty),
        ];
        string[] streamingNorm =
        [
            OverlayRealtimeProofGateTests.NormalizeMatchText("một thẻ chuẩn. xin chào"),
            OverlayRealtimeProofGateTests.NormalizeMatchText("chuẩn..."),
        ];
        long? streamingMatched = OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            streamingFrames,
            streamingNorm,
            [false, true],
            streamingCall,
            matchedSegmentId: 20);
        Assert.Equal(233_575L, streamingMatched);

        // 3. Negative: mid-word suffix ("uẩn...") MUST be rejected.
        List<OverlayRealtimeProofGateTests.OverlayFrameRecord> midWordFrames =
        [
            exactFrames[0],
            Frame(233_577, TrLine(102, 20, "uẩn..."), CaptionLine.Empty),
        ];
        Assert.Null(OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            midWordFrames,
            [exactNorm[0], OverlayRealtimeProofGateTests.NormalizeMatchText("uẩn...")],
            [false, true],
            call149,
            matchedSegmentId: 20));

        // 4. Negative: unchanged frame (trChanged=False) MUST be rejected.
        Assert.Null(OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            exactFrames,
            exactNorm,
            [false, false],
            call149,
            matchedSegmentId: 20));

        // 5. Negative: identical pre-completion text on seg=20 (trChanged=True caused only by another segment on tr1) MUST be rejected.
        List<OverlayRealtimeProofGateTests.OverlayFrameRecord> stalePreCompFrames =
        [
            Frame(233_355, TrLine(100, 20, "chuẩn..."), CaptionLine.Empty),
            Frame(233_577, TrLine(100, 20, "chuẩn..."), TrLine(103, 21, "câu tiếp theo")),
        ];
        Assert.Null(OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            stalePreCompFrames,
            [
                OverlayRealtimeProofGateTests.NormalizeMatchText("chuẩn..."),
                OverlayRealtimeProofGateTests.NormalizeMatchText("chuẩn... câu tiếp theo"),
            ],
            [false, true],
            call149,
            matchedSegmentId: 20));

        // 6. Negative: wrong SegmentId (seg=21 instead of matchedSegmentId=20) MUST be rejected.
        List<OverlayRealtimeProofGateTests.OverlayFrameRecord> wrongSegFrames =
        [
            exactFrames[0],
            Frame(233_577, TrLine(102, 21, "chuẩn..."), CaptionLine.Empty),
        ];
        Assert.Null(OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            wrongSegFrames,
            exactNorm,
            [false, true],
            call149,
            matchedSegmentId: 20));

        // 7. Negative: source-fallback line on the matched segment MUST be rejected.
        List<OverlayRealtimeProofGateTests.OverlayFrameRecord> fallbackLineFrames =
        [
            exactFrames[0],
            Frame(233_577, TrLine(102, 20, "chuẩn...", isFallback: true), CaptionLine.Empty),
        ];
        Assert.Null(OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            fallbackLineFrames,
            exactNorm,
            [false, true],
            call149,
            matchedSegmentId: 20));

        // 8. Negative: frame timestamp before completion (no streaming preview) MUST be rejected.
        List<OverlayRealtimeProofGateTests.OverlayFrameRecord> beforeCompFrames =
        [
            exactFrames[0],
            Frame(233_576, TrLine(102, 20, "chuẩn..."), CaptionLine.Empty),
        ];
        Assert.Null(OverlayRealtimeProofGateTests.FindChunkRenderStamp(
            beforeCompFrames,
            exactNorm,
            [false, true],
            call149,
            matchedSegmentId: 20));
    }
}
