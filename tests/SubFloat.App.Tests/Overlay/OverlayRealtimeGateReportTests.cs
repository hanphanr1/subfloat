using System.IO;
using System.Text.Json;
using SubFloat.Core.Captions.Presentation;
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
                MaxOverlayUpdateGapMs: 1850,
                TranslationLagSamples: 7,
                UntranslatedSegments: 0,
                SourceToTranslationP50Ms: 980,
                SourceToTranslationP95Ms: 1340,
                ChunkDispatchToOverlayTrSamples: 32,
                UnrenderedLiveChunks: 0,
                ChunkDispatchToOverlayTrP50Ms: 402,
                ChunkDispatchToOverlayTrP95Ms: 520,
                ChunkDispatchToOverlayTrMaxMs: 610,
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
        Assert.Contains("Chunk-dispatch-to-overlay Vi lag (n=45, unrendered=0; p50/p95/max)", md, StringComparison.Ordinal);
        Assert.Contains("First-commit-to-overlay Vi lag (n=7, untr=0; p50/p95)", md, StringComparison.Ordinal);
        Assert.Contains("| Max committed chunks behind Vietnamese | 1 | <= 1 | PASS |", md, StringComparison.Ordinal);
        Assert.Contains("peakConcurrent >= 2 | PASS |", md, StringComparison.Ordinal);
        Assert.Contains("Overlay-Level Pipelined Streaming Remote", md, StringComparison.Ordinal);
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
                ChunkDispatchToOverlayTrP95Ms = 1_620,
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
        Assert.Contains("| Chunk-dispatch-to-overlay Vi lag (n=45, unrendered=0; p50/p95/max) | 680 / 1750 / 1290 ms | n>=20, unrendered=0, p95 <= 1500 ms | FAIL |", failMd, StringComparison.Ordinal);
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
}
