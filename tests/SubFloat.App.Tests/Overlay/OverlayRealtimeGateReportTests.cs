using System.IO;
using System.Text.Json;
using Xunit;

namespace SubFloat.App.Tests.Overlay;

public sealed class OverlayRealtimeGateReportTests
{
    [Fact]
    public void ComputeWordAlignment_computes_exact_wer_and_word_recall()
    {
        WordAlignmentResult exact = OverlayRealtimeGateFixture.ComputeWordAlignment(
            "Because the Earth’s atmosphere distorts light, scientists use telescopes.",
            "because the earth's atmosphere distorts light scientists use telescopes");

        Assert.Equal(0.0, exact.Wer);
        Assert.Equal(1.0, exact.WordRecall);
        Assert.Equal(9, exact.ReferenceWords);
        Assert.Equal(9, exact.MatchedWords);

        WordAlignmentResult withSub = OverlayRealtimeGateFixture.ComputeWordAlignment("one two three four", "one two five four");
        Assert.Equal(0.25, withSub.Wer, precision: 6);
        Assert.Equal(0.75, withSub.WordRecall, precision: 6);
        Assert.Equal(3, withSub.MatchedWords);

        WordAlignmentResult withDrop = OverlayRealtimeGateFixture.ComputeWordAlignment("one two three four", "one four");
        Assert.Equal(0.50, withDrop.Wer, precision: 6);
        Assert.Equal(0.50, withDrop.WordRecall, precision: 6);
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
    public void FormatMarkdown_includes_all_sections_and_accurate_pass_fail_labels()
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
                CommitToTranslationP50Ms: 410,
                CommitToTranslationP95Ms: 950,
                FinalToTranslationSamples: 30,
                FinalToTranslationP50Ms: 260,
                FinalToTranslationP95Ms: 480,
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
            RealFleursWer = new RealFleursWerReport(45.9, 0.04, 0.11, 93, 92, 90, 47.1, 0.88f, 49.0, 0.85f, 110, 108, 365.0, 342.0, true),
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
        Assert.Contains("Google FLEURS", md, StringComparison.Ordinal);
        Assert.Contains("StreamingZipformer (sherpa-zipformer-en-giga-int8)", md, StringComparison.Ordinal);
        Assert.Contains("| Committed-text rewrites | 0 | 0 | PASS |", md, StringComparison.Ordinal);
        Assert.Contains("Source-mode peak RAM", md, StringComparison.Ordinal);
        Assert.Contains("99.50%", md, StringComparison.Ordinal);
        Assert.Contains("93.00% recall", md, StringComparison.Ordinal);
        Assert.Contains("Max Vietnamese update gap during speech", md, StringComparison.Ordinal);
        Assert.DoesNotContain("| FAIL |", md, StringComparison.Ordinal);
        Assert.DoesNotContain("**FAIL**", md, StringComparison.Ordinal);

        // Verify empty translation samples, committed rewrites, Vietnamese stall, FLEURS WER/RAM regressions, and leaked private RAM render as FAIL, never PASS.
        var failingLeak = new OverlayRealtimeGateReport
        {
            FourMinuteMusicBed = report.FourMinuteMusicBed with
            {
                TranslationLagSamples = 0,
                CommittedTextRewrites = 2,
                MaxTranslationUpdateGapMs = 3_500,
                ActivePeakWorkingSetMb = 900.0,
                ActivePeakPrivateMb = 620.0,
                PostUnloadWorkingSetMb = 1.2,
                PostUnloadPrivateMb = 250.0,
                Passed = false,
            },
            RealFleursWer = report.RealFleursWer with
            {
                CleanWer = 0.14,
                MusicBedWer = 0.21,
                SourceModePeakPrivateMb = 430.0,
                Passed = false,
            },
            FreshInstallProof = report.FreshInstallProof with
            {
                AutoLockLatencyMs = OverlayRealtimeGateFixture.MaxAutoLockLatencyMs + 500,
                Passed = false,
            },
        };
        string failLeakMd = OverlayRealtimeGateFixture.FormatMarkdown(failingLeak);
        Assert.Contains("| Committed-text rewrites | 2 | 0 | FAIL |", failLeakMd, StringComparison.Ordinal);
        Assert.Contains("| Max Vietnamese update gap during speech | 3500 ms | <= 3000 ms | FAIL |", failLeakMd, StringComparison.Ordinal);
        Assert.Contains("| RAM post-unload (WS / Private) | 1.2 / 250.0 MB (release 370.0 MB) | Private <= 200 MB & release >= 150 MB | FAIL |", failLeakMd, StringComparison.Ordinal);
        Assert.Contains("| < 12% | FAIL |", failLeakMd, StringComparison.Ordinal);
        Assert.Contains("| < 18% | FAIL |", failLeakMd, StringComparison.Ordinal);
        Assert.Contains("(gate: Private <= `400 MB`) — **FAIL**", failLeakMd, StringComparison.Ordinal);
        Assert.Contains("- **Result:** **FAIL**", failLeakMd, StringComparison.Ordinal);

        // Verify insufficient private release (even when PostUnloadPrivateMb <= 200 MB) also renders as FAIL.
        var failingSmallRelease = new OverlayRealtimeGateReport
        {
            FourMinuteMusicBed = report.FourMinuteMusicBed with
            {
                ActivePeakPrivateMb = 280.0,
                PostUnloadWorkingSetMb = 1.2,
                PostUnloadPrivateMb = 180.0,
                Passed = false,
            },
        };
        string failReleaseMd = OverlayRealtimeGateFixture.FormatMarkdown(failingSmallRelease);
        Assert.Contains("| RAM post-unload (WS / Private) | 1.2 / 180.0 MB (release 100.0 MB) | Private <= 200 MB & release >= 150 MB | FAIL |", failReleaseMd, StringComparison.Ordinal);

        string json = JsonSerializer.Serialize(report);
        Assert.Contains("FourMinuteMusicBed", json, StringComparison.Ordinal);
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
            }

            Assert.True(File.Exists(Path.Combine(tempDir, "report.json")));
            Assert.True(File.Exists(Path.Combine(tempDir, "report.md")));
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
}
