using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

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
    int PreOnsetOverlayTextUpdates,
    double MaxOverlayUpdateGapMs,
    int TranslationLagSamples,
    int UntranslatedSegments,
    double TranslationLagP50Ms,
    double TranslationLagP95Ms,
    double TranslationLagMaxMs,
    double CommitToTranslationP50Ms,
    double CommitToTranslationP95Ms,
    long FinalToTranslationSamples,
    double FinalToTranslationP50Ms,
    double FinalToTranslationP95Ms,
    double MaxTranslationUpdateGapMs,
    int CoverageHolesOver3s,
    double SpeechCoverageRatio,
    double LongestCoverageGapMs,
    double OverlayWordRecall,
    double OverlayWer,
    double HistoryWer,
    int SourceOverlayUpdates,
    int TranslationOverlayUpdates,
    int FinalsCount,
    int CommittedTextRewrites,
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
    double SourceModePeakWorkingSetMb,
    double SourceModePeakPrivateMb,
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
    double AutoLockLatencyMs,
    double AutoPostLockFirstTextDelayMs,
    double AutoPostLockMaxOverlayUpdateGapMs,
    string AutoPersistedSourceSetting,
    int AutoPostLockOverlaySourceUpdates,
    int AutoPostLockOverlayTranslationUpdates,
    bool Passed);

public readonly record struct WordAlignmentResult(
    double Wer,
    double WordRecall,
    int ReferenceWords,
    int HypothesisWords,
    int MatchedWords);

/// <summary>Accumulates metrics across all tests in the overlay proof gate and writes JSON + Markdown summaries.</summary>
public sealed class OverlayRealtimeGateFixture : IDisposable
{
    public const string OutputDirectoryEnvVar = "SUBFLOAT_OVERLAY_GATE_OUT";
    public const double MaxActivePeakWorkingSetMb = 550.0;
    public const double MaxDualPrivateMb = 550.0;
    public const double MaxSourceModePrivateMb = 400.0;
    public const double MaxFleursCleanWer = 0.12;
    public const double MaxFleursMusicBedWer = 0.18;
    public const double MaxPostUnloadPrivateMb = 200.0;
    public const double MinUnloadPrivateReleaseMb = 150.0;
    public const double MaxDualTranslationUpdateGapMs = 3_000.0;
    public const double MaxAutoPostLockFirstTextDelayMs = 2_000.0;

    // WindowedWhisper waits ~5-6 s for consecutive confident English windows + decode, then cold-loads Zipformer ONNX (~9.9 s measured on 4-vCPU Windows CI).
    public const double MaxAutoLockLatencyMs = 15_000.0;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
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

        if (!Path.IsPathFullyQualified(outDir))
        {
            throw new ArgumentException(
                $"'{OutputDirectoryEnvVar}' must be an absolute path so reports are never written inside the test output directory; got '{outDir}'.",
                OutputDirectoryEnvVar);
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
            bool speechOk = bed.SpeechDurationSec >= 240 && bed.MaxSpeechBodySilenceRunMs <= 300;
            bool firstOk = bed.FirstOverlayTextMs >= 0 && bed.FirstOverlayTextMs <= 1_000 && bed.PreOnsetOverlayTextUpdates == 0;
            bool gapOk = bed.MaxOverlayUpdateGapMs <= 1_500;
            bool trLagOk = bed.TranslationLagSamples >= 10
                && bed.UntranslatedSegments == 0
                && bed.TranslationLagP95Ms <= 2_500
                && bed.TranslationLagMaxMs <= 2_500;
            bool finalLagOk = bed.FinalToTranslationSamples > 0 && bed.FinalToTranslationP95Ms <= 2_500;
            bool trGapOk = bed.MaxTranslationUpdateGapMs <= MaxDualTranslationUpdateGapMs;
            bool holesOk = bed.CoverageHolesOver3s == 0;
            bool coverageOk = bed.SpeechCoverageRatio >= 0.95 && bed.OverlayWordRecall >= 0.90 && bed.OverlayWer <= 0.25;
            bool rewritesOk = bed.CommittedTextRewrites == 0;
            bool updatesOk = bed.TranslationOverlayUpdates >= 40;
            bool peakRamOk = bed.ActivePeakWorkingSetMb <= MaxActivePeakWorkingSetMb
                && bed.ActivePeakPrivateMb <= MaxDualPrivateMb;
            double privateReleaseMb = bed.ActivePeakPrivateMb - bed.PostUnloadPrivateMb;
            bool postRamOk = bed.PostUnloadPrivateMb <= MaxPostUnloadPrivateMb
                && privateReleaseMb >= MinUnloadPrivateReleaseMb;

            sb.AppendLine("## 1. 4-Minute Continuous Talk + Continuous Music Bed (Overlay ViewModel)");
            sb.AppendLine();
            sb.AppendLine("| Metric | Measured | Gate | Status |");
            sb.AppendLine("|---|---:|---:|:---:|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Speech duration (music intro) | {bed.SpeechDurationSec:F1} s ({bed.IntroDurationSec:F1} s intro, {bed.MusicBedRelativeDb:F1} dB bed) | >= 240 s, <= 300 ms max gap ({bed.MaxSpeechBodySilenceRunMs} ms) | {(speechOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| First overlay text after speech onset | {bed.FirstOverlayTextMs:F0} ms (pre-onset: {bed.PreOnsetOverlayTextUpdates}) | 0..1000 ms, 0 pre-onset | {(firstOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Max overlay update gap during speech | {bed.MaxOverlayUpdateGapMs:F0} ms | <= 1500 ms | {(gapOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Source-to-translation lag (n={bed.TranslationLagSamples}, untr={bed.UntranslatedSegments}; p50/p95/max) | {bed.TranslationLagP50Ms:F0} / {bed.TranslationLagP95Ms:F0} / {bed.TranslationLagMaxMs:F0} ms (commit p50/p95: {bed.CommitToTranslationP50Ms:F0}/{bed.CommitToTranslationP95Ms:F0} ms) | n>=10, untr=0, p95<=2500 ms, max<=2500 ms | {(trLagOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Final-to-translation lag (n={bed.FinalToTranslationSamples}; p50/p95) | {bed.FinalToTranslationP50Ms:F0} / {bed.FinalToTranslationP95Ms:F0} ms | n>0, p95<=2500 ms | {(finalLagOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Max Vietnamese update gap during speech | {bed.MaxTranslationUpdateGapMs:F0} ms | <= {MaxDualTranslationUpdateGapMs:F0} ms | {(trGapOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Coverage holes (> 3.0 s) | {bed.CoverageHolesOver3s} | 0 | {(holesOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Speech coverage & overlay word recall / WER | {bed.SpeechCoverageRatio * 100:F2}% time ({bed.LongestCoverageGapMs:F0} ms gap), {bed.OverlayWordRecall * 100:F2}% recall, {bed.OverlayWer * 100:F2}% overlay WER ({bed.HistoryWer * 100:F2}% history WER) | >=95% time, >=90% recall, <=25% WER | {(coverageOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Committed-text rewrites | {bed.CommittedTextRewrites} | 0 | {(rewritesOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Overlay updates (src / vi / finals / drops) | {bed.SourceOverlayUpdates} / {bed.TranslationOverlayUpdates} / {bed.FinalsCount} / {bed.DroppedAudioFrames} | vi >= 40 | {(updatesOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| RAM active peak (Dual+Opus-MT WS / Private) | {bed.ActivePeakWorkingSetMb:F1} / {bed.ActivePeakPrivateMb:F1} MB | WS <= {MaxActivePeakWorkingSetMb:F0} MB, Private <= {MaxDualPrivateMb:F0} MB | {(peakRamOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| RAM post-unload (WS / Private) | {bed.PostUnloadWorkingSetMb:F1} / {bed.PostUnloadPrivateMb:F1} MB (release {privateReleaseMb:F1} MB) | Private <= {MaxPostUnloadPrivateMb:F0} MB & release >= {MinUnloadPrivateReleaseMb:F0} MB | {(postRamOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine();
        }

        if (report.TranslationModePass is { } trMode)
        {
            sb.AppendLine("## 1b. Translation-Only Mode Continuous Music-Bed Pass (30 s)");
            sb.AppendLine();
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- First overlay text: `{trMode.FirstOverlayTextMs:F0} ms` (<= 1500 ms), blank holes after first text: `{trMode.BlankHolesAfterFirstText}` (max blank `{trMode.MaxBlankDurationMs:F0} ms`), dimmed source fallback snapshots: `{trMode.DimmedFallbackSnapshots}` (>= 1), Vietnamese updates: `{trMode.VietnameseTranslationUpdates}` (>= 6, max gap `{trMode.MaxTranslationUpdateGapMs:F0} ms` <= 2500 ms) — **{(trMode.Passed ? "PASS" : "FAIL")}**"));
            sb.AppendLine();
        }

        if (report.RealFleursWer is { } fleurs)
        {
            bool cleanOk = fleurs.CleanWer < MaxFleursCleanWer;
            bool musicOk = fleurs.MusicBedWer < MaxFleursMusicBedWer;
            bool sourceRamOk = fleurs.SourceModePeakPrivateMb <= MaxSourceModePrivateMb;

            sb.AppendLine("## 2. Real Human Speech (Google FLEURS 3-Clip Tech/Science) WER, Source-Mode RAM & `--dump-asr-wav`");
            sb.AppendLine();
            sb.AppendLine("| Condition | Measured WER | Gate | Status | Overlay updates | `--dump-asr-wav` duration / peak |");
            sb.AppendLine("|---|---:|---:|:---:|---:|---|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Clean (48 kHz loopback) | {fleurs.CleanWer * 100:F2}% ({fleurs.CleanHypothesisWords}/{fleurs.ReferenceWords} words) | < {MaxFleursCleanWer * 100:F0}% | {(cleanOk ? "PASS" : "FAIL")} | {fleurs.CleanOverlayUpdates} | {fleurs.CleanWavTapDurationSec:F2} s / peak {fleurs.CleanWavTapPeak:F4} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| -16 dB continuous music bed | {fleurs.MusicBedWer * 100:F2}% ({fleurs.MusicBedHypothesisWords}/{fleurs.ReferenceWords} words) | < {MaxFleursMusicBedWer * 100:F0}% | {(musicOk ? "PASS" : "FAIL")} | {fleurs.MusicOverlayUpdates} | {fleurs.MusicWavTapDurationSec:F2} s / peak {fleurs.MusicWavTapPeak:F4} |"));
            sb.AppendLine();
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- **Source-mode peak RAM (WS / Private):** `{fleurs.SourceModePeakWorkingSetMb:F1} / {fleurs.SourceModePeakPrivateMb:F1} MB` (gate: Private <= `{MaxSourceModePrivateMb:F0} MB`) — **{(sourceRamOk ? "PASS" : "FAIL")}**"));
            sb.AppendLine();
        }

        if (report.FreshInstallProof is { } fresh)
        {
            bool freshOk = fresh.Passed
                && fresh.AutoLockLatencyMs is > 0 and <= MaxAutoLockLatencyMs
                && fresh.AutoPostLockFirstTextDelayMs is >= 0 and <= MaxAutoPostLockFirstTextDelayMs
                && fresh.AutoPostLockMaxOverlayUpdateGapMs <= 1_500;

            sb.AppendLine("## 3. Fresh-Install Proof (`Settings Missing` -> Setup Defaults & `source=auto`)");
            sb.AppendLine();
            sb.AppendLine($"- **Setup defaults:** source=`{fresh.SetupSelectedSourceLanguage}`, speech=`{fresh.SetupSelectedSpeechModelId}`, opus-mt-en-vi=`{fresh.SetupIncludedOpusMtEnVi}`, SourceExplicit=`{fresh.SetupSavedSourceExplicit}`");
            sb.AppendLine($"- **Setup active engine log:** `{fresh.SetupActiveEngineLogLine}` (overlay updates: src=`{fresh.SetupOverlaySourceUpdates}`, vi=`{fresh.SetupOverlayTranslationUpdates}`)");
            sb.AppendLine($"- **Auto-detect initial log:** `{fresh.AutoInitialEngineLogLine}`");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- **Auto-detect locked log:** `{fresh.AutoLockedEngineLogLine}` (switches=`{fresh.AutoStreamingSwitchCount}`, lockLatency=`{fresh.AutoLockLatencyMs:F0} ms` <= {MaxAutoLockLatencyMs:F0} ms, postLockFirstText=`{fresh.AutoPostLockFirstTextDelayMs:F0} ms` <= {MaxAutoPostLockFirstTextDelayMs:F0} ms, postLockMaxGap=`{fresh.AutoPostLockMaxOverlayUpdateGapMs:F0} ms` <= 1500 ms, persisted source=`{fresh.AutoPersistedSourceSetting}`, post-lock overlay updates: src=`{fresh.AutoPostLockOverlaySourceUpdates}`, vi=`{fresh.AutoPostLockOverlayTranslationUpdates}`)"));
            sb.AppendLine($"- **Result:** **{(freshOk ? "PASS" : "FAIL")}**");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>Word error rate and exact reference word recall over lower-cased words (letters, digits, apostrophes).</summary>
    public static WordAlignmentResult ComputeWordAlignment(string referenceText, string hypothesisText)
    {
        string[] reference = Tokenize(referenceText);
        string[] hypothesis = Tokenize(hypothesisText);
        if (reference.Length == 0)
        {
            return new WordAlignmentResult(hypothesis.Length == 0 ? 0.0 : 1.0, 1.0, 0, hypothesis.Length, 0);
        }

        int n = reference.Length;
        int m = hypothesis.Length;
        int[] prevCost = new int[m + 1];
        int[] currCost = new int[m + 1];
        int[] prevMatches = new int[m + 1];
        int[] currMatches = new int[m + 1];

        for (int j = 0; j <= m; j++)
        {
            prevCost[j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            currCost[0] = i;
            currMatches[0] = 0;
            for (int j = 1; j <= m; j++)
            {
                bool eq = string.Equals(reference[i - 1], hypothesis[j - 1], StringComparison.Ordinal);
                int subCost = prevCost[j - 1] + (eq ? 0 : 1);
                int subMatches = prevMatches[j - 1] + (eq ? 1 : 0);
                int delCost = prevCost[j] + 1;
                int delMatches = prevMatches[j];
                int insCost = currCost[j - 1] + 1;
                int insMatches = currMatches[j - 1];

                int bestCost = subCost;
                int bestMatches = subMatches;
                if (delCost < bestCost || (delCost == bestCost && delMatches > bestMatches))
                {
                    bestCost = delCost;
                    bestMatches = delMatches;
                }

                if (insCost < bestCost || (insCost == bestCost && insMatches > bestMatches))
                {
                    bestCost = insCost;
                    bestMatches = insMatches;
                }

                currCost[j] = bestCost;
                currMatches[j] = bestMatches;
            }

            (prevCost, currCost) = (currCost, prevCost);
            (prevMatches, currMatches) = (currMatches, prevMatches);
        }

        return new WordAlignmentResult(
            Wer: (double)prevCost[m] / n,
            WordRecall: (double)prevMatches[m] / n,
            ReferenceWords: n,
            HypothesisWords: m,
            MatchedWords: prevMatches[m]);
    }

    public static (double Wer, int RefWords, int HypWords) ComputeWer(string referenceText, string hypothesisText)
    {
        WordAlignmentResult aligned = ComputeWordAlignment(referenceText, hypothesisText);
        return (aligned.Wer, aligned.ReferenceWords, aligned.HypothesisWords);
    }

    public static double Percentile(IReadOnlyList<double> values, double percentile)
    {
        if (values.Count == 0)
        {
            throw new InvalidOperationException("Cannot compute percentile of an empty latency sample set.");
        }

        double[] sorted = [.. values];
        Array.Sort(sorted);
        int index = Math.Clamp((int)Math.Ceiling(sorted.Length * percentile) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    internal static string[] Tokenize(string text)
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
