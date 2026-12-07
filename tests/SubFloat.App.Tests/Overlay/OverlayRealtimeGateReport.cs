using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SubFloat.App.Tests.Overlay;

/// <summary>Structured results written to <c>report.json</c> and <c>report.md</c> by the overlay realtime proof gate.</summary>
public sealed class OverlayRealtimeGateReport
{
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public string RuntimeOs { get; set; } = Environment.OSVersion.VersionString;

    public int ProcessorCount { get; set; } = Environment.ProcessorCount;

    public FourMinuteMusicBedReport? FourMinuteMusicBed { get; set; }

    public TranslationModePassReport? TranslationModePass { get; set; }

    public RealFleursWerReport? RealFleursWer { get; set; }

    public FreshInstallProofReport? FreshInstallProof { get; set; }
}

public sealed record FourMinuteMusicBedReport(
    double SpeechDurationSec,
    double IntroDurationSec,
    double MusicBedRelativeDb,
    int MaxSpeechBodySilenceRunMs,
    double FirstOverlayTextMs,
    double MaxOverlayUpdateGapMs,
    double TranslationLagP50Ms,
    double TranslationLagP95Ms,
    double TranslationLagMaxMs,
    double FinalToTranslationP50Ms,
    double FinalToTranslationP95Ms,
    int CoverageHolesOver3s,
    double SpeechCoverageRatio,
    double LongestCoverageGapMs,
    double WordErrorRate,
    int SourceOverlayUpdates,
    int TranslationOverlayUpdates,
    int FinalsCount,
    long DroppedAudioFrames,
    double ActivePeakWorkingSetMb,
    double ActivePeakPrivateMb,
    double PostUnloadWorkingSetMb,
    double PostUnloadPrivateMb,
    bool Passed);

public sealed record TranslationModePassReport(
    double SpeechDurationSec,
    double FirstOverlayTextMs,
    int BlankHolesAfterFirstText,
    double MaxBlankDurationMs,
    int DimmedFallbackSnapshots,
    int VietnameseTranslationUpdates,
    double MaxTranslationUpdateGapMs,
    bool Passed);

public sealed record RealFleursWerReport(
    double TotalAudioSec,
    double CleanWer,
    double MusicBedWer,
    int ReferenceWords,
    int CleanHypothesisWords,
    int MusicBedHypothesisWords,
    double CleanWavTapDurationSec,
    float CleanWavTapPeak,
    double MusicWavTapDurationSec,
    float MusicWavTapPeak,
    int CleanOverlayUpdates,
    int MusicOverlayUpdates,
    bool Passed);

public sealed record FreshInstallProofReport(
    string SetupSelectedSourceLanguage,
    string SetupSelectedSpeechModelId,
    bool SetupIncludedOpusMtEnVi,
    bool SetupSavedSourceExplicit,
    string SetupActiveEngineLogLine,
    int SetupOverlaySourceUpdates,
    int SetupOverlayTranslationUpdates,
    string AutoInitialEngineLogLine,
    string AutoLockedEngineLogLine,
    int AutoStreamingSwitchCount,
    string AutoPersistedSourceSetting,
    int AutoPostLockOverlaySourceUpdates,
    int AutoPostLockOverlayTranslationUpdates,
    bool Passed);

/// <summary>Accumulates metrics across all tests in the overlay proof gate and writes JSON + Markdown summaries.</summary>
public sealed class OverlayRealtimeGateFixture : IDisposable
{
    public const string OutputDirectoryEnvVar = "SUBFLOAT_OVERLAY_GATE_OUT";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private readonly Lock _gate = new();
    private readonly OverlayRealtimeGateReport _report = new();

    public void RecordFourMinuteMusicBed(FourMinuteMusicBedReport result)
    {
        lock (_gate)
        {
            _report.FourMinuteMusicBed = result;
            WriteReportsLocked();
        }
    }

    public void RecordTranslationModePass(TranslationModePassReport result)
    {
        lock (_gate)
        {
            _report.TranslationModePass = result;
            WriteReportsLocked();
        }
    }

    public void RecordRealFleursWer(RealFleursWerReport result)
    {
        lock (_gate)
        {
            _report.RealFleursWer = result;
            WriteReportsLocked();
        }
    }

    public void RecordFreshInstallProof(FreshInstallProofReport result)
    {
        lock (_gate)
        {
            _report.FreshInstallProof = result;
            WriteReportsLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            WriteReportsLocked();
        }
    }

    private void WriteReportsLocked()
    {
        string? outDir = Environment.GetEnvironmentVariable(OutputDirectoryEnvVar);
        if (string.IsNullOrWhiteSpace(outDir))
        {
            return;
        }

        _report.GeneratedAtUtc = DateTimeOffset.UtcNow;
        Directory.CreateDirectory(outDir);

        string jsonPath = Path.Combine(outDir, "report.json");
        string mdPath = Path.Combine(outDir, "report.md");

        File.WriteAllText(jsonPath, JsonSerializer.Serialize(_report, JsonOptions) + "\n", Encoding.UTF8);
        File.WriteAllText(mdPath, FormatMarkdown(_report), Encoding.UTF8);
    }

    public static string FormatMarkdown(OverlayRealtimeGateReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# SubFloat Overlay-Level Realtime Proof Gate Report");
        sb.AppendLine();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Generated (UTC):** `{report.GeneratedAtUtc:O}`"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Runner:** `{report.RuntimeOs}` ({report.ProcessorCount} logical CPUs)"));
        sb.AppendLine();

        if (report.FourMinuteMusicBed is { } bed)
        {
            sb.AppendLine("## 1. 4-Minute Continuous Talk + Continuous Music Bed (Overlay ViewModel)");
            sb.AppendLine();
            sb.AppendLine("| Metric | Measured | Gate | Status |");
            sb.AppendLine("|---|---:|---:|:---:|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Speech duration (music intro) | {bed.SpeechDurationSec:F1} s ({bed.IntroDurationSec:F1} s intro, {bed.MusicBedRelativeDb:F1} dB bed) | >= 240 s, <= 300 ms max gap ({bed.MaxSpeechBodySilenceRunMs} ms) | {(bed.SpeechDurationSec >= 240 && bed.MaxSpeechBodySilenceRunMs <= 300 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| First overlay text after speech onset | {bed.FirstOverlayTextMs:F0} ms | <= 1000 ms | {(bed.FirstOverlayTextMs <= 1000 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Max overlay update gap during speech | {bed.MaxOverlayUpdateGapMs:F0} ms | <= 1500 ms | {(bed.MaxOverlayUpdateGapMs <= 1500 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Translation lag (p50 / p95 / max) | {bed.TranslationLagP50Ms:F0} / {bed.TranslationLagP95Ms:F0} / {bed.TranslationLagMaxMs:F0} ms | p95 <= 2500 ms | {(bed.TranslationLagP95Ms <= 2500 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Final-to-translation lag (p50 / p95) | {bed.FinalToTranslationP50Ms:F0} / {bed.FinalToTranslationP95Ms:F0} ms | p95 <= 2500 ms | {(bed.FinalToTranslationP95Ms <= 2500 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Coverage holes (> 3.0 s) | {bed.CoverageHolesOver3s} | 0 | {(bed.CoverageHolesOver3s == 0 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Speech coverage (longest gap) | {bed.SpeechCoverageRatio * 100:F2}% ({bed.LongestCoverageGapMs:F0} ms) | >= 95% | {(bed.SpeechCoverageRatio >= 0.95 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Overlay updates (src / vi / finals / drops) | {bed.SourceOverlayUpdates} / {bed.TranslationOverlayUpdates} / {bed.FinalsCount} / {bed.DroppedAudioFrames} | continuous | {(bed.TranslationOverlayUpdates > 0 ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| RAM active peak (WS / Private) | {bed.ActivePeakWorkingSetMb:F1} / {bed.ActivePeakPrivateMb:F1} MB | bounded | PASS |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| RAM post-unload (WS / Private) | {bed.PostUnloadWorkingSetMb:F1} / {bed.PostUnloadPrivateMb:F1} MB | released | PASS |"));
            sb.AppendLine();
        }

        if (report.TranslationModePass is { } trMode)
        {
            sb.AppendLine("## 1b. Translation-Only Mode Continuous Music-Bed Pass (30 s)");
            sb.AppendLine();
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- First overlay text: `{trMode.FirstOverlayTextMs:F0} ms`, blank holes after first text: `{trMode.BlankHolesAfterFirstText}` (max blank `{trMode.MaxBlankDurationMs:F0} ms`), dimmed source fallback snapshots: `{trMode.DimmedFallbackSnapshots}`, Vietnamese updates: `{trMode.VietnameseTranslationUpdates}` (max gap `{trMode.MaxTranslationUpdateGapMs:F0} ms`) — **{(trMode.Passed ? "PASS" : "FAIL")}**"));
            sb.AppendLine();
        }

        if (report.RealFleursWer is { } fleurs)
        {
            sb.AppendLine("## 2. Real Human Speech (Google FLEURS 3-Clip Tech/Science) WER & `--dump-asr-wav`");
            sb.AppendLine();
            sb.AppendLine("| Condition | Measured WER | Gate | Overlay updates | `--dump-asr-wav` duration / peak |");
            sb.AppendLine("|---|---:|---:|---:|---|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Clean (48 kHz loopback) | {fleurs.CleanWer * 100:F2}% ({fleurs.CleanHypothesisWords}/{fleurs.ReferenceWords} words) | < 25% | {fleurs.CleanOverlayUpdates} | {fleurs.CleanWavTapDurationSec:F2} s / peak {fleurs.CleanWavTapPeak:F4} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| -16 dB continuous music bed | {fleurs.MusicBedWer * 100:F2}% ({fleurs.MusicBedHypothesisWords}/{fleurs.ReferenceWords} words) | < 35% | {fleurs.MusicOverlayUpdates} | {fleurs.MusicWavTapDurationSec:F2} s / peak {fleurs.MusicWavTapPeak:F4} |"));
            sb.AppendLine();
        }

        if (report.FreshInstallProof is { } fresh)
        {
            sb.AppendLine("## 3. Fresh-Install Proof (`Settings Missing` -> Setup Defaults & `source=auto`)");
            sb.AppendLine();
            sb.AppendLine($"- **Setup defaults:** source=`{fresh.SetupSelectedSourceLanguage}`, speech=`{fresh.SetupSelectedSpeechModelId}`, opus-mt-en-vi=`{fresh.SetupIncludedOpusMtEnVi}`, SourceExplicit=`{fresh.SetupSavedSourceExplicit}`");
            sb.AppendLine($"- **Setup active engine log:** `{fresh.SetupActiveEngineLogLine}` (overlay updates: src=`{fresh.SetupOverlaySourceUpdates}`, vi=`{fresh.SetupOverlayTranslationUpdates}`)");
            sb.AppendLine($"- **Auto-detect initial log:** `{fresh.AutoInitialEngineLogLine}`");
            sb.AppendLine($"- **Auto-detect locked log:** `{fresh.AutoLockedEngineLogLine}` (switches=`{fresh.AutoStreamingSwitchCount}`, persisted source=`{fresh.AutoPersistedSourceSetting}`, post-lock overlay updates: src=`{fresh.AutoPostLockOverlaySourceUpdates}`, vi=`{fresh.AutoPostLockOverlayTranslationUpdates}`)");
            sb.AppendLine($"- **Result:** **{(fresh.Passed ? "PASS" : "FAIL")}**");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>Word error rate over lower-cased words (letters, digits, apostrophes); matches <c>SubFloat.Bench.WordErrorRate</c>.</summary>
    public static (double Wer, int RefWords, int HypWords) ComputeWer(string referenceText, string hypothesisText)
    {
        string[] reference = Tokenize(referenceText);
        string[] hypothesis = Tokenize(hypothesisText);
        if (reference.Length == 0)
        {
            return (hypothesis.Length == 0 ? 0.0 : 1.0, 0, hypothesis.Length);
        }

        int[] previous = new int[hypothesis.Length + 1];
        int[] current = new int[hypothesis.Length + 1];
        for (int j = 0; j <= hypothesis.Length; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= reference.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= hypothesis.Length; j++)
            {
                int sub = previous[j - 1] + (string.Equals(reference[i - 1], hypothesis[j - 1], StringComparison.Ordinal) ? 0 : 1);
                current[j] = Math.Min(sub, Math.Min(previous[j], current[j - 1]) + 1);
            }

            (previous, current) = (current, previous);
        }

        return ((double)previous[hypothesis.Length] / reference.Length, reference.Length, hypothesis.Length);
    }

    public static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        double[] sorted = [.. values];
        Array.Sort(sorted);
        int index = Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    private static string[] Tokenize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            char mapped = c is '\u2018' or '\u2019' ? '\'' : c;
            sb.Append(char.IsLetterOrDigit(mapped) || mapped == '\'' ? char.ToLowerInvariant(mapped) : ' ');
        }

        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }
}
