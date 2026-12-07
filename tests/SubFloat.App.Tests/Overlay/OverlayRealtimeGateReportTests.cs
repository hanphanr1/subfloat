using System.IO;
using System.Text.Json;
using Xunit;

namespace SubFloat.App.Tests.Overlay;

public sealed class OverlayRealtimeGateReportTests
{
    [Fact]
    public void ComputeWer_ignores_case_punctuation_and_smart_apostrophes()
    {
        (double wer, int refWords, int hypWords) = OverlayRealtimeGateFixture.ComputeWer(
            "Because the Earth’s atmosphere distorts light, scientists use telescopes.",
            "because the earth's atmosphere distorts light scientists use telescopes");

        Assert.Equal(0.0, wer);
        Assert.Equal(9, refWords);
        Assert.Equal(9, hypWords);

        (double werWithSub, _, _) = OverlayRealtimeGateFixture.ComputeWer("one two three four", "one two five four");
        Assert.Equal(0.25, werWithSub, precision: 6);
    }

    [Fact]
    public void Percentile_returns_expected_p50_and_p95_values()
    {
        double[] values = [100, 200, 300, 400, 500, 600, 700, 800, 900, 1000];
        Assert.Equal(500, OverlayRealtimeGateFixture.Percentile(values, 0.50));
        Assert.Equal(1000, OverlayRealtimeGateFixture.Percentile(values, 0.95));
        Assert.Equal(0, OverlayRealtimeGateFixture.Percentile([], 0.95));
    }

    [Fact]
    public void FormatMarkdown_includes_all_sections_when_populated()
    {
        var report = new OverlayRealtimeGateReport
        {
            FourMinuteMusicBed = new FourMinuteMusicBedReport(
                242.0, 2.0, -16.0, 150, 780, 920, 410, 1120, 1450, 260, 480, 0, 0.995, 0, 0.08, 720, 160, 34, 0, 310.5, 295.0, 140.2, 128.0, true),
            TranslationModePass = new TranslationModePassReport(31.0, 850, 0, 0, 2, 18, 1950, true),
            RealFleursWer = new RealFleursWerReport(45.9, 0.21, 0.27, 93, 91, 90, 47.1, 0.88f, 49.0, 0.85f, 110, 108, true),
            FreshInstallProof = new FreshInstallProofReport(
                "en",
                "sherpa-zipformer-en-int8",
                true,
                true,
                "ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en.",
                40,
                12,
                "ASR engine active: WindowedWhisper (whisper-base); source auto.",
                "ASR engine active: StreamingZipformer (sherpa-zipformer-en-int8); source en.",
                1,
                "auto",
                35,
                10,
                true),
        };

        string md = OverlayRealtimeGateFixture.FormatMarkdown(report);
        Assert.Contains("4-Minute Continuous Talk + Continuous Music Bed", md, StringComparison.Ordinal);
        Assert.Contains("Google FLEURS", md, StringComparison.Ordinal);
        Assert.Contains("StreamingZipformer (sherpa-zipformer-en-int8)", md, StringComparison.Ordinal);
        Assert.Contains("99.50%", md, StringComparison.Ordinal);

        string json = JsonSerializer.Serialize(report);
        Assert.Contains("FourMinuteMusicBed", json, StringComparison.Ordinal);
        Assert.Contains("FreshInstallProof", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Fixture_writes_report_files_when_output_env_is_set()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-report-test-" + Guid.NewGuid().ToString("N"));
        string? previous = Environment.GetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(OverlayRealtimeGateFixture.OutputDirectoryEnvVar, tempDir);
            using (var fixture = new OverlayRealtimeGateFixture())
            {
                fixture.RecordTranslationModePass(new TranslationModePassReport(30.0, 700, 0, 0, 1, 15, 1800, true));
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
}
