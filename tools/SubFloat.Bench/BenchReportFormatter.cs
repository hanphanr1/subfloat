using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SubFloat.Bench;

internal static class BenchReportFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static string ToJson(BenchReport report) =>
        JsonSerializer.Serialize(report, JsonOptions) + Environment.NewLine;

    public static string ToMarkdown(BenchReport report)
    {
        var sb = new StringBuilder(2048);
        BenchEnvironment env = report.Environment;
        BenchConfiguration cfg = report.Configuration;
        BenchSummary sum = report.Summary;
        BenchMemoryReport mem = report.MemoryMb;

        sb.AppendLine("## SubFloat.Bench Report");
        sb.AppendLine();
        sb.AppendLine("### Hardware & Configuration");
        sb.AppendLine();
        sb.AppendLine("| Field | Value |");
        sb.AppendLine("|---|---|");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Timestamp (UTC) | `{env.TimestampUtc}` |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| CPU model | {EscapeCell(env.CpuModel)} |");
        string coresText = env.PhysicalCores is { } phys
            ? string.Create(CultureInfo.InvariantCulture, $"{env.LogicalCores} logical ({phys} physical)")
            : string.Create(CultureInfo.InvariantCulture, $"{env.LogicalCores} logical");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Core count | {coresText} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| OS / Arch | {EscapeCell(env.OsDescription)} ({env.Architecture}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Runtime | {EscapeCell(env.Runtime)} |");
        string audioCtxText = SubFloat.Core.Catalog.AsrModelAdvisor.IsStreaming(cfg.AsrModelId)
            ? "streaming, 320 ms chunks"
            : cfg.AutoScaleAudioContext
                ? string.Create(CultureInfo.InvariantCulture, $"auto audio_ctx: on, min {cfg.MinAudioContextSize}")
                : "auto audio_ctx: off";
        sb.AppendLine(CultureInfo.InvariantCulture, $"| ASR model id | `{cfg.AsrModelId}` ({cfg.AsrThreads} threads, {audioCtxText}) |");
        string transText = cfg.TranslatorThreads is { } tt
            ? string.Create(CultureInfo.InvariantCulture, $"`{cfg.TranslatorId}` ({tt} threads, target `{cfg.TargetLanguage}`)")
            : $"`{cfg.TranslatorId}`";
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Translator id | {transText} |");
        string speedText = double.IsPositiveInfinity(cfg.PlaybackSpeed)
            ? "unpaced (inf)"
            : string.Create(CultureInfo.InvariantCulture, $"{cfg.PlaybackSpeed:F2}x");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Playback speed | {speedText} (VAD end silence: {cfg.VadEndSilenceMs} ms) |");
        if (cfg.AsrRuntime is { } runtime)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| ASR runtime | `{EscapeCell(runtime)}` |");
        }

        string replayText = cfg.Loopback ? "capture-style (10 ms packets on the wall clock)" : "paced file blocks";
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Replay / CPU load | {replayText}; {cfg.CpuLoadThreads} busy background threads |");
        sb.AppendLine();

        sb.AppendLine("### Summary Metrics");
        sb.AppendLine();
        sb.AppendLine("| Metric | Samples | p50 | p95 | Min | Max |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|");
        AppendMsRow(sb, "First partial after script onset (AC4)", sum.FirstPartialAfterScriptOnsetMs);
        AppendMsRow(sb, "First partial after VAD onset", sum.VadOnsetToFirstPartialMs);
        AppendMsRow(sb, "Final latency (VAD end -> final)", sum.EndOfSpeechToFinalMs);
        AppendMsRow(sb, "Final latency (VAD onset -> final)", sum.VadOnsetToFinalMs);
        AppendMsRow(sb, "Translation latency (final -> translation)", sum.FinalToTranslationMs);
        AppendMsRow(sb, "End-to-end translation (VAD onset -> translation)", sum.VadOnsetToTranslationMs);
        AppendMsRow(sb, "Translator call latency", sum.TranslationCallMs);
        AppendRatioRow(sb, "Per-decode real-time factor (decode / window)", sum.PerDecodeRtf);
        sb.AppendLine();

        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- **Streaming real-time factor (total decode / total audio):** `{sum.StreamingRtf:F3}` ({sum.TotalDecodeSeconds:F2} s decode across {sum.TotalDecodeCalls} calls / {sum.TotalAudioSeconds:F2} s audio; wall {sum.TotalWallSeconds:F2} s)");
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"- **Segments:** {sum.TotalFinalSegments} finals, {sum.TotalTranslatedSegments} translated; dropped frames: {sum.TotalDroppedAudioFrames}, dropped finals: {sum.TotalDroppedFinalSegments}, dropped notices: {sum.TotalDroppedNotices}; slow states: {sum.TotalSlowStateCount}, errors: {sum.TotalErrorCount}, drain timeouts: {sum.TotalDrainTimeouts}");
        if (sum.MinSpeechCoverage is { } lowest)
        {
            string gate = sum.CoverageGatePassed switch
            {
                true => string.Create(CultureInfo.InvariantCulture, $" - gate PASSED (>= {cfg.MinCoverage:P0})"),
                false => string.Create(CultureInfo.InvariantCulture, $" - gate FAILED (< {cfg.MinCoverage:P0})"),
                null => string.Empty,
            };
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- **Speech coverage (lowest fixture):** `{lowest:P1}`, longest caption gap {sum.LongestCoverageGapSeconds:F1} s{gate}");
        }

        if (sum.Wer is { } wer)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- **Word error rate (finals vs script):** `{wer:P1}` ({sum.WordErrors} errors / {sum.ReferenceWords} reference words)");
        }

        if (sum.FirstPartialGatePassed is { } latencyPassed)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- **First-partial gate (<= {cfg.MaxFirstPartialMs:F0} ms after onset):** {(latencyPassed ? "PASSED" : "FAILED")} (script onset max {FormatNullable(sum.FirstPartialAfterScriptOnsetMs.Max, "F0")} ms, VAD onset p95 {FormatNullable(sum.VadOnsetToFirstPartialMs.P95, "F0")} ms)");
        }

        if (sum.MemoryGatePassed is { } memoryPassed)
        {
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- **Memory gate (active peak <= {cfg.MaxRssMb:F0} MB):** {(memoryPassed ? "PASSED" : "FAILED")} ({mem.ActivePeakRssMb:F1} MB)");
        }

        sb.AppendLine();

        sb.AppendLine("### Memory (RSS / Managed Heap)");
        sb.AppendLine();
        sb.AppendLine("| Stage | RSS (MB) | Managed Heap (MB) |");
        sb.AppendLine("|---|---:|---:|");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Baseline (before model load) | {mem.BaselineRssMb:F1} | {mem.BaselineManagedHeapMb:F1} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| ASR model loaded (`{cfg.AsrModelId}`) | {mem.AsrLoadedRssMb:F1} | - |");
        if (mem.TranslatorLoadedRssMb is { } trMem)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| Translator loaded (`{cfg.TranslatorId}`) | {trMem:F1} | - |");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"| Active peak (VmHWM / peak WS) | {mem.ActivePeakRssMb:F1} | - |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Active end (before unload) | {mem.ActiveEndRssMb:F1} | {mem.ActiveManagedHeapMb:F1} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Post-unload (after model release + GC) | {mem.PostUnloadRssMb:F1} | {mem.PostUnloadManagedHeapMb:F1} |");
        sb.AppendLine();

        sb.AppendLine("### Per-Fixture Breakdown");
        sb.AppendLine();
        sb.AppendLine("| Fixture | Lang | Audio (s) | Segs | Words | WER | 1st Partial (ms) | VAD->1st (ms) | End->Final (ms) | Trans (ms) | Decodes | Stream RTF | Decode RTF p50 | Dropped | Slow | Errors |");
        sb.AppendLine("|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (FixtureBenchResult f in report.Fixtures)
        {
            string segText = f.ExpectedSegments is { } exp
                ? string.Create(CultureInfo.InvariantCulture, $"{f.FinalSegments}/{exp}")
                : string.Create(CultureInfo.InvariantCulture, $"{f.FinalSegments}");
            string fpScript = f.FirstPartialAfterScriptOnsetMs is { } fp
                ? string.Create(CultureInfo.InvariantCulture, $"{fp:F0}")
                : "-";
            string vadFp = FormatNullable(f.VadOnsetToFirstPartialMs.P50, "F0");
            string endFinal = FormatNullable(f.EndOfSpeechToFinalMs.P50, "F0");
            string trans = FormatNullable(f.FinalToTranslationMs.P50, "F0");
            string rtfP50 = FormatNullable(f.PerDecodeRtf.P50, "F3");
            long dropped = f.DroppedAudioFrames + f.DroppedFinalSegments;
            string errorCell = f.DrainTimedOut
                ? string.Create(CultureInfo.InvariantCulture, $"{f.ErrorCount} (drain-timeout)")
                : string.Create(CultureInfo.InvariantCulture, $"{f.ErrorCount}");

            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| `{f.Id}` | {f.Language} | {f.AudioSeconds:F2} | {segText} | {f.CaptionWords} | {(f.Wer is { } fixtureWer ? fixtureWer.ToString("P1", CultureInfo.InvariantCulture) : "-")} | {fpScript} | {vadFp} | {endFinal} | {trans} | {f.DecodeCalls} | {f.StreamingRtf:F3} | {rtfP50} | {dropped} | {f.SlowStateCount} | {errorCell} |");
        }

        bool anyCoverage = false;
        foreach (FixtureBenchResult f in report.Fixtures)
        {
            if (f.SpeechCoverage is not { } coverage)
            {
                continue;
            }

            if (!anyCoverage)
            {
                anyCoverage = true;
                sb.AppendLine();
                sb.AppendLine("### Continuous Speech Coverage");
                sb.AppendLine();
                sb.AppendLine("| Fixture | Coverage | Longest gap (s) | Gap starts at (s) | Longest capture burst (ms) | Dropped frames | Dropped finals | Slow |");
                sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
            }

            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| `{f.Id}` | {coverage:P1} | {FormatNullable(f.LongestCoverageGapSeconds, "F1")} | {FormatNullable(f.LongestCoverageGapStartSeconds, "F1")} | {FormatNullable(f.LongestCaptureBurstMs, "F0")} | {f.DroppedAudioFrames} | {f.DroppedFinalSegments} | {f.SlowStateCount} |");
        }

        return sb.ToString();
    }

    private static void AppendMsRow(StringBuilder sb, string label, PercentileStats stats)
    {
        if (stats.SampleCount == 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {label} | 0 | - | - | - | - |");
            return;
        }

        sb.AppendLine(CultureInfo.InvariantCulture,
            $"| {label} | {stats.SampleCount} | {stats.P50:F1} ms | {stats.P95:F1} ms | {stats.Min:F1} ms | {stats.Max:F1} ms |");
    }

    private static void AppendRatioRow(StringBuilder sb, string label, PercentileStats stats)
    {
        if (stats.SampleCount == 0)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {label} | 0 | - | - | - | - |");
            return;
        }

        sb.AppendLine(CultureInfo.InvariantCulture,
            $"| {label} | {stats.SampleCount} | {stats.P50:F3} | {stats.P95:F3} | {stats.Min:F3} | {stats.Max:F3} |");
    }

    private static string FormatNullable(double? value, string format) =>
        value is { } v ? v.ToString(format, CultureInfo.InvariantCulture) : "-";

    private static string EscapeCell(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal);
}
