using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;

namespace SubFloat.App.Tests.Overlay;

/// <summary>Structured results written to <c>report.json</c> and <c>report.md</c> by the overlay realtime proof gate.</summary>
public sealed class OverlayRealtimeGateReport
{
    public DateTimeOffset GeneratedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public string RuntimeOs { get; set; } = Environment.OSVersion.VersionString;

    public int ProcessorCount { get; set; } = Environment.ProcessorCount;

    public FourMinuteMusicBedReport? FourMinuteMusicBed { get; set; }

    public TranslationModePassReport? TranslationModePass { get; set; }

    public PipelinedStreamingOverlayReport? PipelinedStreamingOverlay { get; set; }

    public RealFleursWerReport? RealFleursWer { get; set; }

    public RealNarratedTechWerReport? RealNarratedTechWer { get; set; }

    public AmiStressWerReport? AmiStressWer { get; set; }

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
    int ChunkDispatchToOverlayTrSamples,
    int UnrenderedLiveChunks,
    double ChunkDispatchToOverlayTrP50Ms,
    double ChunkDispatchToOverlayTrP95Ms,
    double ChunkDispatchToOverlayTrMaxMs,
    int MatchingCommitToOverlayTrSamples,
    int MatchingCommitMatchedFromOverlay,
    double MatchingCommitToOverlayTrP50Ms,
    double MatchingCommitToOverlayTrP95Ms,
    double MatchingCommitToOverlayTrMaxMs,
    int FailedLiveChunks,
    int FailedFinalLiveChunks,
    double FirstCommitToOverlayTrP50Ms,
    double FirstCommitToOverlayTrP95Ms,
    long FinalToTranslationSamples,
    double FinalToTranslationP50Ms,
    double FinalToTranslationP95Ms,
    int MaxCommittedChunksBehind,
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
    bool Passed,
    bool StandardOfflinePack = false);

public sealed record TranslationModePassReport(
    double SpeechDurationSec,
    double FirstOverlayTextMs,
    int BlankHolesAfterFirstText,
    double MaxBlankDurationMs,
    int DimmedFallbackSnapshots,
    int VietnameseTranslationUpdates,
    double MaxTranslationUpdateGapMs,
    bool Passed);

public sealed record PipelinedStreamingOverlayReport(
    double SpeechDurationSec,
    double ConfiguredTtftMs,
    double ConfiguredChunkCompletionMs,
    double ConfiguredRefinementCompletionMs,
    int MaxConcurrency,
    double FirstOverlayTextMs,
    double MaxOverlayUpdateGapMs,
    int TranslationLagSamples,
    int UntranslatedSegments,
    double SourceToTranslationP50Ms,
    double SourceToTranslationP95Ms,
    int ChunkDispatchToOverlayTrSamples,
    int UnrenderedLiveChunks,
    double ChunkDispatchToOverlayTrP50Ms,
    double ChunkDispatchToOverlayTrP95Ms,
    double ChunkDispatchToOverlayTrMaxMs,
    int MatchingCommitToOverlayTrSamples,
    int MatchingCommitMatchedFromOverlay,
    double MatchingCommitToOverlayTrP50Ms,
    double MatchingCommitToOverlayTrP95Ms,
    double MatchingCommitToOverlayTrMaxMs,
    int FailedLiveChunks,
    double FirstCommitToOverlayTrP50Ms,
    double FirstCommitToOverlayTrP95Ms,
    long FinalToTranslationSamples,
    double FinalToTranslationP95Ms,
    int MaxCommittedChunksBehind,
    int CoverageHolesOver3s,
    int CommittedTextRewrites,
    long CompletedRefinements,
    int OverlayRefinementsApplied,
    int RefinementLineJumps,
    int MaxConcurrentMockRequests,
    double PeakWorkingSetMb,
    double PeakPrivateMb,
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

public sealed record RealNarratedTechWerReport(
    double TotalAudioSec,
    double CleanWer,
    double MusicBedWer,
    int ReferenceWords,
    int CleanHypothesisWords,
    int MusicBedHypothesisWords,
    double CombinedFleursAndTechCleanWer,
    double CombinedFleursAndTechMusicBedWer,
    int CombinedReferenceWords,
    int CleanOverlayUpdates,
    int MusicOverlayUpdates,
    double SourceModePeakWorkingSetMb,
    double SourceModePeakPrivateMb,
    bool Passed);

public sealed record AmiStressWerReport(
    double TotalAudioSec,
    double CleanWer,
    double MusicBedWer,
    int ReferenceWords,
    int CleanHypothesisWords,
    int MusicBedHypothesisWords,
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
    int MatchedWords,
    int Edits = 0);

/// <summary>Accumulates metrics across all tests in the overlay proof gate and writes JSON + Markdown summaries.</summary>
public sealed class OverlayRealtimeGateFixture : IDisposable
{
    public const string OutputDirectoryEnvVar = "SUBFLOAT_OVERLAY_GATE_OUT";
    public const double MaxActivePeakWorkingSetMb = 550.0;
    public const double MaxDualPrivateMb = 550.0;

    // Dual with the Standard offline pack, the default on 8 GB or more.
    public const double MaxStandardActivePeakWorkingSetMb = 650.0;
    public const double MaxStandardDualPrivateMb = 650.0;
    public const double MaxSourceModePrivateMb = 400.0;
    public const double MaxFleursCleanWer = 0.12;
    public const double MaxFleursMusicBedWer = 0.18;
    public const double MaxNarratedTechCleanWer = 0.12;
    public const double MaxNarratedTechMusicBedWer = 0.18;
    public const double MaxAmiCleanWer = 0.20;
    public const double MaxAmiMusicBedWer = 0.24;
    public const double MaxChunkDispatchToOverlayTrP95Ms = 1_500.0;
    public const double MaxMatchingCommitToOverlayTrP95Ms = 1_500.0;
    public const double MaxFirstCommitToOverlayTrP95Ms = 1_500.0;
    public const double MaxFinalToTranslationP95Ms = 1_500.0;
    public const int MaxAllowedCommittedChunksBehind = 1;
    public const int MinPipelinedConcurrentRequests = 2;
    public const double MaxPipelinedOverlayUpdateGapMs = 1_500.0;
    public const double MaxPostUnloadPrivateMb = 140.0;
    public const double MinUnloadPrivateReleaseMb = 150.0;
    public const double MaxDualTranslationUpdateGapMs = 3_000.0;
    public const double MaxAutoPostLockFirstTextDelayMs = 2_000.0;

    // WindowedWhisper waits ~5-6 s for consecutive confident English windows + decode, then cold-loads Zipformer ONNX (~9.9 s measured on 4-vCPU Windows CI).
    public const double MaxAutoLockLatencyMs = 15_000.0;

    /// <summary>Peak working set and private ceilings for Dual with local translation, by offline pack.</summary>
    public static (double WorkingSetMb, double PrivateMb) DualRamCeilingsMb(bool standardOfflinePack) => standardOfflinePack
        ? (MaxStandardActivePeakWorkingSetMb, MaxStandardDualPrivateMb)
        : (MaxActivePeakWorkingSetMb, MaxDualPrivateMb);

    private static readonly HashSet<string> ConversationalFillers = new(StringComparer.Ordinal)
    {
        "uh", "um", "umm", "uhm", "mm", "hmm", "mhm", "ah", "er", "erm", "eh",
    };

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

    public void RecordPipelinedStreamingOverlay(PipelinedStreamingOverlayReport result)
    {
        lock (_gate)
        {
            _report.PipelinedStreamingOverlay = result;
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

    public void RecordRealNarratedTechWer(RealNarratedTechWerReport result)
    {
        lock (_gate)
        {
            _report.RealNarratedTechWer = result;
            WriteReportsLocked();
        }
    }

    public void RecordAmiStressWer(AmiStressWerReport result)
    {
        lock (_gate)
        {
            _report.AmiStressWer = result;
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

        var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(_report, JsonOptions) + "\n", utf8NoBom);
        File.WriteAllText(mdPath, FormatMarkdown(_report), utf8NoBom);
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
            bool chunkDispatchOk = bed.ChunkDispatchToOverlayTrSamples >= 20
                && bed.UnrenderedLiveChunks == 0
                && !double.IsNaN(bed.ChunkDispatchToOverlayTrP95Ms)
                && bed.ChunkDispatchToOverlayTrP95Ms <= MaxChunkDispatchToOverlayTrP95Ms;
            bool matchingCommitOk = bed.MatchingCommitToOverlayTrSamples >= 20
                && bed.UnrenderedLiveChunks == 0
                && bed.FailedFinalLiveChunks == 0
                && !double.IsNaN(bed.MatchingCommitToOverlayTrP95Ms)
                && bed.MatchingCommitToOverlayTrP95Ms <= MaxMatchingCommitToOverlayTrP95Ms;
            bool finalLagOk = bed.FinalToTranslationSamples > 0
                && !double.IsNaN(bed.FinalToTranslationP95Ms)
                && bed.FinalToTranslationP95Ms <= MaxFinalToTranslationP95Ms;
            bool backlogOk = bed.MaxCommittedChunksBehind <= MaxAllowedCommittedChunksBehind;
            bool trGapOk = bed.MaxTranslationUpdateGapMs <= MaxDualTranslationUpdateGapMs;
            bool holesOk = bed.CoverageHolesOver3s == 0;
            bool coverageOk = bed.SpeechCoverageRatio >= 0.95 && bed.OverlayWordRecall >= 0.90 && bed.OverlayWer <= 0.25;
            bool rewritesOk = bed.CommittedTextRewrites == 0;
            bool updatesOk = bed.TranslationOverlayUpdates >= 40;
            (double wsCeilingMb, double privateCeilingMb) = DualRamCeilingsMb(bed.StandardOfflinePack);
            bool peakRamOk = bed.ActivePeakWorkingSetMb <= wsCeilingMb
                && bed.ActivePeakPrivateMb <= privateCeilingMb;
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
                $"| Source-to-translation lag (n={bed.TranslationLagSamples}, untr={bed.UntranslatedSegments}; p50/p95/max) | {bed.TranslationLagP50Ms:F0} / {bed.TranslationLagP95Ms:F0} / {bed.TranslationLagMaxMs:F0} ms (firstCommitToTr p50/p95: {bed.FirstCommitToOverlayTrP50Ms:F0}/{bed.FirstCommitToOverlayTrP95Ms:F0} ms, incl. 6-word/1.5 s clause accumulation) | n>=10, untr=0, p95<=2500 ms, max<=2500 ms | {(trLagOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Matching-commit-to-overlay Vi lag (end-to-end from dispatched clause commit (includes slot wait; excludes coalesced-prefix wait); n={bed.MatchingCommitToOverlayTrSamples}, overlayMatched={bed.MatchingCommitMatchedFromOverlay}/{bed.MatchingCommitToOverlayTrSamples}, unrendered={bed.UnrenderedLiveChunks}, failed={bed.FailedLiveChunks} [finals={bed.FailedFinalLiveChunks}]; p50/p95/max) | {bed.MatchingCommitToOverlayTrP50Ms:F0} / {bed.MatchingCommitToOverlayTrP95Ms:F0} / {bed.MatchingCommitToOverlayTrMaxMs:F0} ms | n>=20, unrendered=0, failedFinal=0, p95 <= {MaxMatchingCommitToOverlayTrP95Ms:F0} ms | {(matchingCommitOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Chunk-dispatch-to-overlay Vi lag (provider + render latency, excludes scheduler queue; n={bed.ChunkDispatchToOverlayTrSamples}, unrendered={bed.UnrenderedLiveChunks}; p50/p95/max) | {bed.ChunkDispatchToOverlayTrP50Ms:F0} / {bed.ChunkDispatchToOverlayTrP95Ms:F0} / {bed.ChunkDispatchToOverlayTrMaxMs:F0} ms | n>=20, unrendered=0, p95 <= {MaxChunkDispatchToOverlayTrP95Ms:F0} ms | {(chunkDispatchOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Final-to-translation lag (VAD-onset finals, n={bed.FinalToTranslationSamples}; p50/p95) | {bed.FinalToTranslationP50Ms:F0} / {bed.FinalToTranslationP95Ms:F0} ms | n>0, p95 <= {MaxFinalToTranslationP95Ms:F0} ms | {(finalLagOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Max committed chunks behind Vietnamese | {bed.MaxCommittedChunksBehind} | <= {MaxAllowedCommittedChunksBehind} | {(backlogOk ? "PASS" : "FAIL")} |"));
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
                $"| RAM active peak (Dual+Opus-MT WS / Private) | {bed.ActivePeakWorkingSetMb:F1} / {bed.ActivePeakPrivateMb:F1} MB | WS <= {wsCeilingMb:F0} MB, Private <= {privateCeilingMb:F0} MB ({(bed.StandardOfflinePack ? "Standard" : "Light")} offline pack) | {(peakRamOk ? "PASS" : "FAIL")} |"));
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

        if (report.PipelinedStreamingOverlay is { } remote)
        {
            bool firstOk = remote.FirstOverlayTextMs >= 0 && remote.FirstOverlayTextMs <= 1_000;
            bool gapOk = remote.MaxOverlayUpdateGapMs <= MaxPipelinedOverlayUpdateGapMs;
            bool concurrencyOk = remote.MaxConcurrentMockRequests >= MinPipelinedConcurrentRequests;
            bool chunkDispatchOk = remote.ChunkDispatchToOverlayTrSamples >= 8
                && remote.UnrenderedLiveChunks == 0
                && remote.FailedLiveChunks == 0
                && !double.IsNaN(remote.ChunkDispatchToOverlayTrP95Ms)
                && remote.ChunkDispatchToOverlayTrP95Ms <= MaxChunkDispatchToOverlayTrP95Ms;
            bool matchingCommitOk = remote.MatchingCommitToOverlayTrSamples >= 8
                && remote.UnrenderedLiveChunks == 0
                && remote.FailedLiveChunks == 0
                && !double.IsNaN(remote.MatchingCommitToOverlayTrP95Ms)
                && remote.MatchingCommitToOverlayTrP95Ms <= MaxMatchingCommitToOverlayTrP95Ms;
            bool firstCommitOk = remote.TranslationLagSamples >= 4
                && remote.UntranslatedSegments == 0
                && !double.IsNaN(remote.FirstCommitToOverlayTrP95Ms)
                && remote.FirstCommitToOverlayTrP95Ms <= MaxFirstCommitToOverlayTrP95Ms;
            bool backlogOk = remote.MaxCommittedChunksBehind <= MaxAllowedCommittedChunksBehind;
            bool holesOk = remote.CoverageHolesOver3s == 0 && remote.CommittedTextRewrites == 0;
            bool refineOk = remote.CompletedRefinements >= 1
                && remote.OverlayRefinementsApplied >= 1
                && remote.RefinementLineJumps == 0;
            bool ramOk = remote.PeakPrivateMb <= MaxSourceModePrivateMb;

            sb.AppendLine("## 1c. Overlay-Level Pipelined Streaming Remote (Loopback SSE Mock, Live + Refinement Overlap & In-Place Refinement)");
            sb.AppendLine();
            sb.AppendLine("| Metric | Measured | Gate | Status |");
            sb.AppendLine("|---|---:|---:|:---:|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Continuous music-bed speech & multi-slot overlap | {remote.SpeechDurationSec:F1} s (TTFT {remote.ConfiguredTtftMs:F0} ms, live {remote.ConfiguredChunkCompletionMs:F0} ms, refine {remote.ConfiguredRefinementCompletionMs:F0} ms, slots={remote.MaxConcurrency}, peakConcurrent={remote.MaxConcurrentMockRequests}) | peakConcurrent >= {MinPipelinedConcurrentRequests} | {(concurrencyOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| First overlay text / max active-speech update gap (excl. silent pauses) | {remote.FirstOverlayTextMs:F0} ms / {remote.MaxOverlayUpdateGapMs:F0} ms | 0..1000 ms / <= {MaxPipelinedOverlayUpdateGapMs:F0} ms | {(firstOk && gapOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Matching-commit-to-overlay Vi lag (end-to-end from dispatched clause commit (includes slot wait; excludes coalesced-prefix wait); n={remote.MatchingCommitToOverlayTrSamples}, overlayMatched={remote.MatchingCommitMatchedFromOverlay}/{remote.MatchingCommitToOverlayTrSamples}, unrendered={remote.UnrenderedLiveChunks}, failed={remote.FailedLiveChunks}; p50/p95/max) | {remote.MatchingCommitToOverlayTrP50Ms:F0} / {remote.MatchingCommitToOverlayTrP95Ms:F0} / {remote.MatchingCommitToOverlayTrMaxMs:F0} ms | n>=8, unrendered=0, failed=0, p95 <= {MaxMatchingCommitToOverlayTrP95Ms:F0} ms | {(matchingCommitOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Chunk-dispatch-to-overlay Vi lag (provider + render latency, excludes scheduler queue; n={remote.ChunkDispatchToOverlayTrSamples}, unrendered={remote.UnrenderedLiveChunks}; p50/p95/max) | {remote.ChunkDispatchToOverlayTrP50Ms:F0} / {remote.ChunkDispatchToOverlayTrP95Ms:F0} / {remote.ChunkDispatchToOverlayTrMaxMs:F0} ms | n>=8, unrendered=0, failed=0, p95 <= {MaxChunkDispatchToOverlayTrP95Ms:F0} ms | {(chunkDispatchOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| First-commit-to-overlay Vi lag (n={remote.TranslationLagSamples}, untr={remote.UntranslatedSegments}; p50/p95) | {remote.FirstCommitToOverlayTrP50Ms:F0} / {remote.FirstCommitToOverlayTrP95Ms:F0} ms (srcToTr p50/p95: {remote.SourceToTranslationP50Ms:F0}/{remote.SourceToTranslationP95Ms:F0} ms) | untr=0, p95 <= {MaxFirstCommitToOverlayTrP95Ms:F0} ms | {(firstCommitOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Max committed chunks behind Vietnamese | {remote.MaxCommittedChunksBehind} | <= {MaxAllowedCommittedChunksBehind} | {(backlogOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Coverage holes (> 3.0 s) / committed rewrites | {remote.CoverageHolesOver3s} / {remote.CommittedTextRewrites} | 0 / 0 | {(holesOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Sentence-end refinements (completed / applied / line jumps) | {remote.CompletedRefinements} / {remote.OverlayRefinementsApplied} / {remote.RefinementLineJumps} | >= 1 applied, 0 line jumps | {(refineOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Peak RAM (WS / Private) | {remote.PeakWorkingSetMb:F1} / {remote.PeakPrivateMb:F1} MB | Private <= {MaxSourceModePrivateMb:F0} MB | {(ramOk ? "PASS" : "FAIL")} |"));
            sb.AppendLine();
        }

        if (report.RealFleursWer is { } fleurs)
        {
            bool cleanOk = fleurs.CleanWer <= MaxFleursCleanWer;
            bool musicOk = fleurs.MusicBedWer <= MaxFleursMusicBedWer;
            bool sourceRamOk = fleurs.SourceModePeakPrivateMb <= MaxSourceModePrivateMb;

            sb.AppendLine("## 2. Real Human Speech (Google FLEURS 3-Clip Tech/Science) WER, Source-Mode RAM & `--dump-asr-wav`");
            sb.AppendLine();
            sb.AppendLine("| Condition | Measured WER | Gate | Status | Overlay updates | `--dump-asr-wav` duration / peak |");
            sb.AppendLine("|---|---:|---:|:---:|---:|---|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Clean (48 kHz loopback) | {fleurs.CleanWer * 100:F2}% ({fleurs.CleanHypothesisWords}/{fleurs.ReferenceWords} words) | <= {MaxFleursCleanWer * 100:F0}% | {(cleanOk ? "PASS" : "FAIL")} | {fleurs.CleanOverlayUpdates} | {fleurs.CleanWavTapDurationSec:F2} s / peak {fleurs.CleanWavTapPeak:F4} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| -16 dB continuous music bed | {fleurs.MusicBedWer * 100:F2}% ({fleurs.MusicBedHypothesisWords}/{fleurs.ReferenceWords} words) | <= {MaxFleursMusicBedWer * 100:F0}% | {(musicOk ? "PASS" : "FAIL")} | {fleurs.MusicOverlayUpdates} | {fleurs.MusicWavTapDurationSec:F2} s / peak {fleurs.MusicWavTapPeak:F4} |"));
            sb.AppendLine();
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- **Source-mode peak RAM (WS / Private):** `{fleurs.SourceModePeakWorkingSetMb:F1} / {fleurs.SourceModePeakPrivateMb:F1} MB` (gate: Private <= `{MaxSourceModePrivateMb:F0} MB`) — **{(sourceRamOk ? "PASS" : "FAIL")}**"));
            sb.AppendLine();
        }

        if (report.RealNarratedTechWer is { } tech)
        {
            bool cleanOk = tech.CleanWer <= MaxNarratedTechCleanWer;
            bool musicOk = tech.MusicBedWer <= MaxNarratedTechMusicBedWer;
            bool combCleanOk = tech.CombinedFleursAndTechCleanWer <= MaxNarratedTechCleanWer;
            bool combMusicOk = tech.CombinedFleursAndTechMusicBedWer <= MaxNarratedTechMusicBedWer;
            bool sourceRamOk = tech.SourceModePeakPrivateMb <= MaxSourceModePrivateMb;

            sb.AppendLine("## 2b. Real Human Narrated Tech/Science Speech (4-Clip Subset & Combined FLEURS + Narrated Tech WER)");
            sb.AppendLine();
            sb.AppendLine("| Suite / Condition | Measured WER | Gate | Status | Overlay updates |");
            sb.AppendLine("|---|---:|---:|:---:|---:|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Narrated Tech clean ({tech.TotalAudioSec:F1} s) | {tech.CleanWer * 100:F2}% ({tech.CleanHypothesisWords}/{tech.ReferenceWords} words) | <= {MaxNarratedTechCleanWer * 100:F0}% | {(cleanOk ? "PASS" : "FAIL")} | {tech.CleanOverlayUpdates} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Narrated Tech -16 dB music bed | {tech.MusicBedWer * 100:F2}% ({tech.MusicBedHypothesisWords}/{tech.ReferenceWords} words) | <= {MaxNarratedTechMusicBedWer * 100:F0}% | {(musicOk ? "PASS" : "FAIL")} | {tech.MusicOverlayUpdates} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Combined FLEURS + Narrated Tech clean ({tech.CombinedReferenceWords} ref words) | {tech.CombinedFleursAndTechCleanWer * 100:F2}% | <= {MaxNarratedTechCleanWer * 100:F0}% | {(combCleanOk ? "PASS" : "FAIL")} | - |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Combined FLEURS + Narrated Tech -16 dB music bed | {tech.CombinedFleursAndTechMusicBedWer * 100:F2}% | <= {MaxNarratedTechMusicBedWer * 100:F0}% | {(combMusicOk ? "PASS" : "FAIL")} | - |"));
            sb.AppendLine();
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- **Source-mode peak RAM (WS / Private):** `{tech.SourceModePeakWorkingSetMb:F1} / {tech.SourceModePeakPrivateMb:F1} MB` (gate: Private <= `{MaxSourceModePrivateMb:F0} MB`) — **{(sourceRamOk ? "PASS" : "FAIL")}**"));
            sb.AppendLine();
        }

        if (report.AmiStressWer is { } ami)
        {
            bool cleanOk = ami.CleanWer <= MaxAmiCleanWer;
            bool musicOk = ami.MusicBedWer <= MaxAmiMusicBedWer;
            bool sourceRamOk = ami.SourceModePeakPrivateMb <= MaxSourceModePrivateMb;

            sb.AppendLine("## 2c. AMI Conversational Stress Gate (4-Clip Multi-Speaker `ihm/test`, Filler-Stripped)");
            sb.AppendLine();
            sb.AppendLine("| Condition | Measured WER | Gate | Status | Overlay updates |");
            sb.AppendLine("|---|---:|---:|:---:|---:|");
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| Clean ({ami.TotalAudioSec:F1} s, 48 kHz loopback) | {ami.CleanWer * 100:F2}% ({ami.CleanHypothesisWords}/{ami.ReferenceWords} words) | <= {MaxAmiCleanWer * 100:F0}% | {(cleanOk ? "PASS" : "FAIL")} | {ami.CleanOverlayUpdates} |"));
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| -16 dB continuous music bed | {ami.MusicBedWer * 100:F2}% ({ami.MusicBedHypothesisWords}/{ami.ReferenceWords} words) | <= {MaxAmiMusicBedWer * 100:F0}% | {(musicOk ? "PASS" : "FAIL")} | {ami.MusicOverlayUpdates} |"));
            sb.AppendLine();
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- **Source-mode peak RAM (WS / Private):** `{ami.SourceModePeakWorkingSetMb:F1} / {ami.SourceModePeakPrivateMb:F1} MB` (gate: Private <= `{MaxSourceModePrivateMb:F0} MB`) — **{(sourceRamOk ? "PASS" : "FAIL")}**"));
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
            sb.AppendLine($"- **Setup defaults:** source=`{fresh.SetupSelectedSourceLanguage}`, speech=`{fresh.SetupSelectedSpeechModelId}`, offline pack=`{fresh.SetupIncludedOpusMtEnVi}`, SourceExplicit=`{fresh.SetupSavedSourceExplicit}`");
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
    public static WordAlignmentResult ComputeWordAlignment(string referenceText, string hypothesisText, bool stripFillers = false)
    {
        string[] reference = Tokenize(referenceText, stripFillers);
        string[] hypothesis = Tokenize(hypothesisText, stripFillers);
        if (reference.Length == 0)
        {
            return new WordAlignmentResult(hypothesis.Length == 0 ? 0.0 : 1.0, 1.0, 0, hypothesis.Length, 0, hypothesis.Length);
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
            MatchedWords: prevMatches[m],
            Edits: prevCost[m]);
    }

    public static (double Wer, int RefWords, int HypWords) ComputeWer(string referenceText, string hypothesisText, bool stripFillers = false)
    {
        WordAlignmentResult aligned = ComputeWordAlignment(referenceText, hypothesisText, stripFillers);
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

    /// <summary>
    /// Computes the maximum overlay update gap strictly during active <paramref name="speechSpans"/>, catching freezes
    /// at clip onset, inside active speech, or at clip tail while ignoring silent pauses between clips.
    /// </summary>
    public static double ComputeMaxUpdateGapDuringSpeechSpans(
        IReadOnlyList<TimeSpan> updateTimes,
        IReadOnlyList<SpeechSpan> speechSpans,
        out int holesOver3s)
    {
        ArgumentNullException.ThrowIfNull(updateTimes);
        ArgumentNullException.ThrowIfNull(speechSpans);

        double maxGapMs = 0;
        holesOver3s = 0;

        for (int s = 0; s < speechSpans.Count; s++)
        {
            SpeechSpan span = speechSpans[s];
            if (span.End <= span.Start)
            {
                continue;
            }

            TimeSpan? prev = null;
            for (int u = 0; u < updateTimes.Count; u++)
            {
                TimeSpan ts = updateTimes[u];
                if (ts < span.Start)
                {
                    continue;
                }

                if (ts > span.End)
                {
                    break;
                }

                double gapMs = prev.HasValue
                    ? (ts - prev.Value).TotalMilliseconds
                    : (ts - span.Start).TotalMilliseconds;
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

            double tailGapMs = prev.HasValue
                ? Math.Max(0, (span.End - prev.Value).TotalMilliseconds)
                : (span.End - span.Start).TotalMilliseconds;
            if (tailGapMs > maxGapMs)
            {
                maxGapMs = tailGapMs;
            }

            if (tailGapMs > 3_000)
            {
                holesOver3s++;
            }
        }

        return maxGapMs;
    }

    /// <summary>
    /// Computes the active speech span of a 16 kHz clip starting at <paramref name="clipOffset"/> by excluding
    /// leading and trailing dead-silence frames below <paramref name="rmsThreshold"/>.
    /// </summary>
    public static SpeechSpan ComputeActiveSpeechSpan(
        TimeSpan clipOffset,
        ReadOnlySpan<float> samples16k,
        float rmsThreshold = 0.005f)
    {
        int frameSamples = AudioFormat.CaptionSampleRate / 50; // 20 ms = 320 samples
        int frameCount = samples16k.Length / frameSamples;
        int firstActive = -1;
        int lastActive = -1;

        for (int f = 0; f < frameCount; f++)
        {
            ReadOnlySpan<float> frame = samples16k.Slice(f * frameSamples, frameSamples);
            double sumSq = 0;
            for (int i = 0; i < frame.Length; i++)
            {
                sumSq += frame[i] * frame[i];
            }

            float rms = MathF.Sqrt((float)(sumSq / frame.Length));
            if (rms >= rmsThreshold)
            {
                if (firstActive < 0)
                {
                    firstActive = f;
                }

                lastActive = f;
            }
        }

        if (firstActive < 0)
        {
            return new SpeechSpan(clipOffset, clipOffset);
        }

        TimeSpan activeStart = clipOffset + TimeSpan.FromMilliseconds(firstActive * 20.0);
        TimeSpan activeEnd = clipOffset + TimeSpan.FromMilliseconds(Math.Min(samples16k.Length / (AudioFormat.CaptionSampleRate / 1_000.0), (lastActive + 1) * 20.0));
        return new SpeechSpan(activeStart, activeEnd);
    }

    internal static string[] Tokenize(string text, bool stripFillers = false)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            char mapped = c is '\u2018' or '\u2019' ? '\'' : c;
            sb.Append(char.IsLetterOrDigit(mapped) || mapped == '\'' ? char.ToLowerInvariant(mapped) : ' ');
        }

        string[] tokens = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!stripFillers)
        {
            return tokens;
        }

        return tokens.Where(static t => !ConversationalFillers.Contains(t)).ToArray();
    }
}
