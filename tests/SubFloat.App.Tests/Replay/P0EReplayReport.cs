using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SubFloat.Core.Pipeline;

namespace SubFloat.App.Tests.Replay;

/// <summary>Parsed metrics from the privacy-safe <c>Session summary:</c> line in <c>subfloat.log</c>.</summary>
public sealed record P0ESessionSummaryMetrics(
    long Finals,
    long ForcedFinals,
    long CommitToTrP50Ms,
    long CommitToTrP95Ms,
    long CommitToTrMaxMs,
    long CommitToTrCount,
    long FinalToTrP50Ms,
    long FinalToTrP95Ms,
    long FinalToTrMaxMs,
    long FinalToTrCount,
    long PartialIntervalP50Ms,
    long PartialIntervalP95Ms,
    long PartialIntervalMaxMs,
    long FirstPartialAfterFinalP50Ms,
    long FirstPartialAfterFinalMaxMs,
    double ChunkDecodeP50Ms,
    double ChunkDecodeP95Ms,
    double ChunkDecodeMaxMs,
    double AsrRtfP50,
    double AsrRtfP95,
    long Flushes,
    long CommittedRewrites,
    int MaxChunksBehind,
    long TranslationsTotal,
    long TranslationsPrefix,
    long TranslationsFinal,
    long TranslationsRefine,
    long SlowWarnings);

/// <summary>Parsed process CPU affinity line from <c>subfloat.log</c>.</summary>
public sealed record P0EProcessAffinityInfo(string AffinityMaskHex, int ProcessorCount);

/// <summary>Parsed post-stop process memory line from <c>subfloat.log</c>.</summary>
public sealed record P0EPostReleaseMemoryInfo(double WorkingSetMb, double PrivateMb);

/// <summary>Result of one full continuous real-audio replay pass (idle or CPU-contended).</summary>
public sealed record P0EReplayPassReport(
    string PassName,
    int ExitCode,
    double WallDurationSec,
    string RequestedAffinityMaskHex,
    string ObservedAffinityMaskHex,
    int ObservedProcessorCount,
    P0ESessionSummaryMetrics? SessionSummary,
    double PeakWorkingSetMb,
    double PeakPrivateMb,
    double PostStopWorkingSetMb,
    double PostStopPrivateMb,
    double PostStopPrivateReleaseMb,
    double EnglishWer,
    int WordEdits,
    int RefWords,
    int HypWords,
    int DumpedFinalsCount,
    int TranslatedFinalsCount,
    int RefinedFinalsCount,
    int SlowerThanRealTimeLogWarnings,
    bool Passed,
    IReadOnlyList<string> Failures);

/// <summary>Combined report written to <c>p0e-replay-report.json</c> and <c>p0e-replay-report.md</c>.</summary>
public sealed record P0EReplayReport(
    DateTimeOffset GeneratedAtUtc,
    string RuntimeOs,
    int HostProcessorCount,
    string FixtureId,
    double FixtureDurationSec,
    double PrivateRamCeilingMb,
    bool StandardOfflinePack,
    P0EReplayPassReport IdlePass,
    P0EReplayPassReport ContendedPass,
    bool OverallPassed);

/// <summary>
/// Pure parsers, filler-stripped WER scorer, gate evaluator, and report/30-segment Markdown formatters for the
/// real-audio continuous replay proof gate.
/// </summary>
public static partial class P0EReplayReportCodec
{
    public const double MaxCommitToTrP95Ms = 1_500.0;
    public const double MaxFinalToTrP95Ms = 1_500.0;
    public const int MaxAllowedChunksBehind = 1;
    public const double MaxAsrRtfP95 = 0.50;
    public const double MaxFirstPartialAfterFinalP50Ms = 1_000.0;
    public const double MaxDualStandardPrivateRamMb = 650.0;
    public const double MaxDualLightPrivateRamMb = 550.0;
    public const double MinPostStopPrivateReleaseMb = 150.0;
    public const double MaxSanityEnglishWer = 0.12;
    public const double TargetEnglishWer = 0.065;
    public const int MinTranslatedFinals = 15;

    private static readonly HashSet<string> DisfluencyFillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "uh", "um", "mm", "hmm", "er", "ah",
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
    };

    [GeneratedRegex(
        @"Session summary:\s*finals=(?<finals>\d+)\s*\(forced=(?<forced>\d+)\),\s*" +
        @"commitToTrMs=(?<cp50>-?\d+)/(?<cp95>-?\d+)/(?<cmax>-?\d+)\s*\(n=(?<cn>\d+)\),\s*" +
        @"finalToTrMs=(?<fp50>-?\d+)/(?<fp95>-?\d+)/(?<fmax>-?\d+)\s*\(n=(?<fn>\d+)\),\s*" +
        @"partialIntervalMs=(?<pp50>-?\d+)/(?<pp95>-?\d+)/(?<pmax>-?\d+),\s*" +
        @"firstPartialAfterFinalMs=(?<fap50>-?\d+)/(?<famax>-?\d+),\s*" +
        @"chunkDecodeMs=(?<cdp50>\d+(?:\.\d+)?)/(?<cdp95>\d+(?:\.\d+)?)/(?<cdmax>\d+(?:\.\d+)?),\s*" +
        @"asrRtf=(?<rtfp50>\d+(?:\.\d+)?)/(?<rtfp95>\d+(?:\.\d+)?),\s*" +
        @"flushes=(?<flushes>\d+),\s*committedRewrites=(?<rewrites>\d+),\s*maxChunksBehind=(?<behind>\d+),\s*" +
        @"translations=(?<trTotal>\d+)\s*\(prefix=(?<trPrefix>\d+),\s*final=(?<trFinal>\d+),\s*refine=(?<trRefine>\d+)\),\s*" +
        @"slowWarnings=(?<slow>\d+)\.",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex SessionSummaryRegex();

    [GeneratedRegex(
        @"cpuAffinity=(?<mask>0x[0-9A-Fa-f]+|n/a|unknown),\s*processorCount=(?<procs>\d+)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AffinityRegex();

    [GeneratedRegex(
        @"Process memory after release:\s*ws=(?<ws>\d+(?:\.\d+)?)\s*MB,\s*private=(?<priv>\d+(?:\.\d+)?)\s*MB\.",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex PostReleaseMemoryRegex();

    public static P0ESessionSummaryMetrics? ParseSessionSummary(string logText)
    {
        if (string.IsNullOrEmpty(logText))
        {
            return null;
        }

        MatchCollection matches = SessionSummaryRegex().Matches(logText);
        if (matches.Count == 0)
        {
            return null;
        }

        Match m = matches[^1];
        return new P0ESessionSummaryMetrics(
            Finals: ParseLong(m, "finals"),
            ForcedFinals: ParseLong(m, "forced"),
            CommitToTrP50Ms: ParseLong(m, "cp50"),
            CommitToTrP95Ms: ParseLong(m, "cp95"),
            CommitToTrMaxMs: ParseLong(m, "cmax"),
            CommitToTrCount: ParseLong(m, "cn"),
            FinalToTrP50Ms: ParseLong(m, "fp50"),
            FinalToTrP95Ms: ParseLong(m, "fp95"),
            FinalToTrMaxMs: ParseLong(m, "fmax"),
            FinalToTrCount: ParseLong(m, "fn"),
            PartialIntervalP50Ms: ParseLong(m, "pp50"),
            PartialIntervalP95Ms: ParseLong(m, "pp95"),
            PartialIntervalMaxMs: ParseLong(m, "pmax"),
            FirstPartialAfterFinalP50Ms: ParseLong(m, "fap50"),
            FirstPartialAfterFinalMaxMs: ParseLong(m, "famax"),
            ChunkDecodeP50Ms: ParseDouble(m, "cdp50"),
            ChunkDecodeP95Ms: ParseDouble(m, "cdp95"),
            ChunkDecodeMaxMs: ParseDouble(m, "cdmax"),
            AsrRtfP50: ParseDouble(m, "rtfp50"),
            AsrRtfP95: ParseDouble(m, "rtfp95"),
            Flushes: ParseLong(m, "flushes"),
            CommittedRewrites: ParseLong(m, "rewrites"),
            MaxChunksBehind: (int)ParseLong(m, "behind"),
            TranslationsTotal: ParseLong(m, "trTotal"),
            TranslationsPrefix: ParseLong(m, "trPrefix"),
            TranslationsFinal: ParseLong(m, "trFinal"),
            TranslationsRefine: ParseLong(m, "trRefine"),
            SlowWarnings: ParseLong(m, "slow"));
    }

    public static P0EProcessAffinityInfo? ParseProcessAffinity(string logText)
    {
        if (string.IsNullOrEmpty(logText))
        {
            return null;
        }

        MatchCollection matches = AffinityRegex().Matches(logText);
        if (matches.Count == 0)
        {
            return null;
        }

        Match m = matches[^1];
        return new P0EProcessAffinityInfo(
            m.Groups["mask"].Value,
            int.Parse(m.Groups["procs"].Value, CultureInfo.InvariantCulture));
    }

    public static P0EPostReleaseMemoryInfo? ParsePostReleaseMemory(string logText)
    {
        if (string.IsNullOrEmpty(logText))
        {
            return null;
        }

        MatchCollection matches = PostReleaseMemoryRegex().Matches(logText);
        if (matches.Count == 0)
        {
            return null;
        }

        Match m = matches[^1];
        return new P0EPostReleaseMemoryInfo(
            ParseDouble(m, "ws"),
            ParseDouble(m, "priv"));
    }

    public static int CountSlowWarningsInLog(string logText)
    {
        if (string.IsNullOrEmpty(logText))
        {
            return 0;
        }

        int count = 0;
        int index = 0;
        while ((index = logText.IndexOf("slower than real time", index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            index += "slower than real time".Length;
        }

        return count;
    }

    public static IReadOnlyList<TranscriptDumpRecord> ParseTranscriptDump(string jsonlText)
    {
        List<TranscriptDumpRecord> records = [];
        if (string.IsNullOrWhiteSpace(jsonlText))
        {
            return records;
        }

        using var reader = new StringReader(jsonlText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            TranscriptDumpRecord? record = JsonSerializer.Deserialize<TranscriptDumpRecord>(line);
            if (record is not null)
            {
                records.Add(record);
            }
        }

        return records;
    }

    /// <summary>
    /// Computes exact filler-stripped corpus Word Error Rate (WER = editDistance / refWords) matching the project
    /// speech-evaluation normalizer (lowercase, curly apostrophe folded, punctuation stripped, English hesitation
    /// fillers removed from both sides).
    /// </summary>
    public static (double Wer, int Edits, int RefWords, int HypWords) ComputeFillerStrippedWer(
        string referenceText,
        string hypothesisText)
    {
        string[] refTokens = TokenizeForWer(referenceText);
        string[] hypTokens = TokenizeForWer(hypothesisText);
        if (refTokens.Length == 0)
        {
            return (hypTokens.Length == 0 ? 0.0 : 1.0, hypTokens.Length, 0, hypTokens.Length);
        }

        int edits = WordLevenshtein(refTokens, hypTokens);
        return ((double)edits / refTokens.Length, edits, refTokens.Length, hypTokens.Length);
    }

    public static string[] TokenizeForWer(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        List<string> tokens = [];
        var current = new StringBuilder(32);

        void Flush()
        {
            if (current.Length == 0)
            {
                return;
            }

            int start = 0;
            int end = current.Length;
            while (start < end && current[start] == '\'')
            {
                start++;
            }

            while (end > start && current[end - 1] == '\'')
            {
                end--;
            }

            if (end > start)
            {
                string word = current.ToString(start, end - start);
                if (!DisfluencyFillers.Contains(word))
                {
                    tokens.Add(word);
                }
            }

            current.Clear();
        }

        foreach (char raw in text)
        {
            char ch = raw == '\u2019' || raw == '\u2018' ? '\'' : char.ToLowerInvariant(raw);
            if (char.IsLetterOrDigit(ch) || ch == '\'')
            {
                current.Append(ch);
            }
            else
            {
                Flush();
            }
        }

        Flush();
        return [.. tokens];
    }

    public static (bool Passed, IReadOnlyList<string> Failures) EvaluatePass(
        P0EReplayPassReport pass,
        double privateRamCeilingMb)
    {
        List<string> failures = [];
        if (pass.ExitCode != 0)
        {
            failures.Add($"exitCode={pass.ExitCode} (expected 0)");
        }

        if (!string.Equals(pass.ObservedAffinityMaskHex, pass.RequestedAffinityMaskHex, StringComparison.OrdinalIgnoreCase))
        {
            failures.Add($"cpuAffinity={pass.ObservedAffinityMaskHex} (expected {pass.RequestedAffinityMaskHex})");
        }

        if (pass.ObservedProcessorCount <= 0 || pass.ObservedProcessorCount > 4)
        {
            failures.Add($"processorCount={pass.ObservedProcessorCount} (expected 1..4)");
        }

        if (pass.SessionSummary is not { } s)
        {
            failures.Add("Session summary line missing from subfloat.log");
        }
        else
        {
            if (s.Finals < MinTranslatedFinals)
            {
                failures.Add($"finals={s.Finals} (< {MinTranslatedFinals})");
            }

            if (s.CommitToTrCount <= 0 || s.CommitToTrP95Ms < 0 || s.CommitToTrP95Ms > MaxCommitToTrP95Ms)
            {
                failures.Add($"commitToTrMs p95={s.CommitToTrP95Ms} ms (n={s.CommitToTrCount}, ceiling <= {MaxCommitToTrP95Ms:0} ms)");
            }

            if (s.FinalToTrCount <= 0 || s.FinalToTrP95Ms < 0 || s.FinalToTrP95Ms > MaxFinalToTrP95Ms)
            {
                failures.Add($"finalToTrMs p95={s.FinalToTrP95Ms} ms (n={s.FinalToTrCount}, ceiling <= {MaxFinalToTrP95Ms:0} ms)");
            }

            if (s.MaxChunksBehind > MaxAllowedChunksBehind)
            {
                failures.Add($"maxChunksBehind={s.MaxChunksBehind} (ceiling <= {MaxAllowedChunksBehind})");
            }

            if (s.AsrRtfP95 <= 0 || s.AsrRtfP95 > MaxAsrRtfP95)
            {
                failures.Add($"asrRtf p95={s.AsrRtfP95:0.000} (ceiling <= {MaxAsrRtfP95:0.00})");
            }

            if (s.CommittedRewrites != 0)
            {
                failures.Add($"committedRewrites={s.CommittedRewrites} (expected 0)");
            }

            if (s.FirstPartialAfterFinalP50Ms < 0 || s.FirstPartialAfterFinalP50Ms > MaxFirstPartialAfterFinalP50Ms)
            {
                failures.Add($"firstPartialAfterFinalMs p50={s.FirstPartialAfterFinalP50Ms} ms (ceiling <= {MaxFirstPartialAfterFinalP50Ms:0} ms)");
            }

            if (s.SlowWarnings != 0)
            {
                failures.Add($"slowWarnings={s.SlowWarnings} (expected 0)");
            }
        }

        if (pass.SlowerThanRealTimeLogWarnings != 0)
        {
            failures.Add($"log 'slower than real time' warnings={pass.SlowerThanRealTimeLogWarnings} (expected 0)");
        }

        if (pass.PeakPrivateMb <= 0 || pass.PeakPrivateMb > privateRamCeilingMb)
        {
            failures.Add($"peakPrivateMb={pass.PeakPrivateMb:0.1} MB (ceiling <= {privateRamCeilingMb:0} MB)");
        }

        if (pass.PostStopPrivateReleaseMb < MinPostStopPrivateReleaseMb)
        {
            failures.Add($"postStopPrivateReleaseMb={pass.PostStopPrivateReleaseMb:0.1} MB (minimum >= {MinPostStopPrivateReleaseMb:0} MB)");
        }

        if (pass.EnglishWer > MaxSanityEnglishWer)
        {
            failures.Add($"englishWer={pass.EnglishWer * 100:0.2}% (sanity ceiling <= {MaxSanityEnglishWer * 100:0.1}%)");
        }

        if (pass.TranslatedFinalsCount < MinTranslatedFinals)
        {
            failures.Add($"translatedFinals={pass.TranslatedFinalsCount} (< {MinTranslatedFinals})");
        }

        return (failures.Count == 0, failures);
    }

    /// <summary>
    /// Selects up to <paramref name="count"/> evenly spaced, diverse translated finals across the recording
    /// (preferring multi-word segments) so reviewers see representative samples from both speakers and topics.
    /// </summary>
    public static IReadOnlyList<TranscriptDumpRecord> SelectDiverseSamplePairs(
        IReadOnlyList<TranscriptDumpRecord> records,
        int count = 10)
    {
        List<TranscriptDumpRecord> translated = records
            .Where(static r => !string.IsNullOrWhiteSpace(r.SourceText) && !string.IsNullOrWhiteSpace(r.TranslationText))
            .ToList();
        if (translated.Count <= count)
        {
            return translated;
        }

        List<TranscriptDumpRecord> substantial = translated
            .Where(static r => TokenizeForWer(r.SourceText).Length >= 4)
            .ToList();
        List<TranscriptDumpRecord> pool = substantial.Count >= count ? substantial : translated;

        List<TranscriptDumpRecord> selected = new(count);
        for (int i = 0; i < count; i++)
        {
            int idx = (int)Math.Round(i * (pool.Count - 1) / (double)(count - 1), MidpointRounding.AwayFromZero);
            idx = Math.Clamp(idx, 0, pool.Count - 1);
            selected.Add(pool[idx]);
        }

        return selected;
    }

    public static string SerializeJson(P0EReplayReport report) =>
        JsonSerializer.Serialize(report, PrettyJson) + "\n";

    public static string BuildReportMarkdown(P0EReplayReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Real-Audio Continuous Replay Proof Gate");
        sb.AppendLine();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Fixture:** `{report.FixtureId}` ({report.FixtureDurationSec:0.2} s continuous multi-speaker talk + -15 dB music bed)"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Host:** `{report.RuntimeOs}` ({report.HostProcessorCount} logical CPUs; child app clamped to 4-core Job Object affinity)"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Offline Tier:** `{(report.StandardOfflinePack ? "Offline (Standard)" : "Offline (Light)")}` (Private RAM ceiling `<= {report.PrivateRamCeilingMb:0} MB`)"));
        sb.AppendLine($"- **Overall Verdict:** **{(report.OverallPassed ? "PASS" : "FAIL")}**");
        sb.AppendLine();
        sb.AppendLine("| Metric | Idle 4-Core | Contended 4-Core | Gate / Target |");
        sb.AppendLine("|---|---:|---:|---|");

        P0EReplayPassReport idle = report.IdlePass;
        P0EReplayPassReport cont = report.ContendedPass;
        P0ESessionSummaryMetrics? sIdle = idle.SessionSummary;
        P0ESessionSummaryMetrics? sCont = cont.SessionSummary;

        sb.AppendLine($"| Exit code / CPU affinity | `{idle.ExitCode}` / `{idle.ObservedAffinityMaskHex}` (`{idle.ObservedProcessorCount}` CPUs) | `{cont.ExitCode}` / `{cont.ObservedAffinityMaskHex}` (`{cont.ObservedProcessorCount}` CPUs) | `0` / `{idle.RequestedAffinityMaskHex}` |");
        sb.AppendLine($"| Finals (forced) | `{sIdle?.Finals ?? -1}` (`{sIdle?.ForcedFinals ?? -1}`) | `{sCont?.Finals ?? -1}` (`{sCont?.ForcedFinals ?? -1}`) | `>= {MinTranslatedFinals}` |");
        sb.AppendLine($"| `commitToTrMs` p50 / p95 / max (n) | `{FormatTriple(sIdle?.CommitToTrP50Ms, sIdle?.CommitToTrP95Ms, sIdle?.CommitToTrMaxMs)}` (`{sIdle?.CommitToTrCount ?? 0}`) | `{FormatTriple(sCont?.CommitToTrP50Ms, sCont?.CommitToTrP95Ms, sCont?.CommitToTrMaxMs)}` (`{sCont?.CommitToTrCount ?? 0}`) | `p95 <= 1,500 ms` |");
        sb.AppendLine($"| `finalToTrMs` p50 / p95 / max (n) | `{FormatTriple(sIdle?.FinalToTrP50Ms, sIdle?.FinalToTrP95Ms, sIdle?.FinalToTrMaxMs)}` (`{sIdle?.FinalToTrCount ?? 0}`) | `{FormatTriple(sCont?.FinalToTrP50Ms, sCont?.FinalToTrP95Ms, sCont?.FinalToTrMaxMs)}` (`{sCont?.FinalToTrCount ?? 0}`) | `p95 <= 1,500 ms` |");
        sb.AppendLine($"| `maxChunksBehind` | `{sIdle?.MaxChunksBehind ?? -1}` | `{sCont?.MaxChunksBehind ?? -1}` | `<= {MaxAllowedChunksBehind}` |");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| `asrRtf` p50 / p95 | `{sIdle?.AsrRtfP50 ?? -1:0.000} / {sIdle?.AsrRtfP95 ?? -1:0.000}` | `{sCont?.AsrRtfP50 ?? -1:0.000} / {sCont?.AsrRtfP95 ?? -1:0.000}` | `p95 <= {MaxAsrRtfP95:0.00}` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| `chunkDecodeMs` p50 / p95 / max | `{sIdle?.ChunkDecodeP50Ms ?? -1:0.1} / {sIdle?.ChunkDecodeP95Ms ?? -1:0.1} / {sIdle?.ChunkDecodeMaxMs ?? -1:0.1}` | `{sCont?.ChunkDecodeP50Ms ?? -1:0.1} / {sCont?.ChunkDecodeP95Ms ?? -1:0.1} / {sCont?.ChunkDecodeMaxMs ?? -1:0.1}` | Reported |"));
        sb.AppendLine($"| `partialIntervalMs` p50 / p95 / max | `{FormatTriple(sIdle?.PartialIntervalP50Ms, sIdle?.PartialIntervalP95Ms, sIdle?.PartialIntervalMaxMs)}` | `{FormatTriple(sCont?.PartialIntervalP50Ms, sCont?.PartialIntervalP95Ms, sCont?.PartialIntervalMaxMs)}` | Reported |");
        sb.AppendLine($"| `firstPartialAfterFinalMs` p50 / max | `{FormatPair(sIdle?.FirstPartialAfterFinalP50Ms, sIdle?.FirstPartialAfterFinalMaxMs)}` | `{FormatPair(sCont?.FirstPartialAfterFinalP50Ms, sCont?.FirstPartialAfterFinalMaxMs)}` | `p50 <= 1,000 ms` |");
        sb.AppendLine($"| `committedRewrites` / `slowWarnings` | `{sIdle?.CommittedRewrites ?? -1}` / `{sIdle?.SlowWarnings ?? -1}` (`log={idle.SlowerThanRealTimeLogWarnings}`) | `{sCont?.CommittedRewrites ?? -1}` / `{sCont?.SlowWarnings ?? -1}` (`log={cont.SlowerThanRealTimeLogWarnings}`) | `0` / `0` |");
        sb.AppendLine($"| Translations total (prefix / final / refine) | `{sIdle?.TranslationsTotal ?? 0}` (`{sIdle?.TranslationsPrefix ?? 0}/{sIdle?.TranslationsFinal ?? 0}/{sIdle?.TranslationsRefine ?? 0}`) | `{sCont?.TranslationsTotal ?? 0}` (`{sCont?.TranslationsPrefix ?? 0}/{sCont?.TranslationsFinal ?? 0}/{sCont?.TranslationsRefine ?? 0}`) | Reported |");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Peak RAM WS / Private | `{idle.PeakWorkingSetMb:0.1} / {idle.PeakPrivateMb:0.1} MB` | `{cont.PeakWorkingSetMb:0.1} / {cont.PeakPrivateMb:0.1} MB` | `Private <= {report.PrivateRamCeilingMb:0} MB` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Post-stop RAM Private (release) | `{idle.PostStopPrivateMb:0.1} MB` (`-{idle.PostStopPrivateReleaseMb:0.1} MB`) | `{cont.PostStopPrivateMb:0.1} MB` (`-{cont.PostStopPrivateReleaseMb:0.1} MB`) | `release >= {MinPostStopPrivateReleaseMb:0} MB` |"));
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"| Continuous EN WER (filler-stripped) | `{idle.EnglishWer * 100:0.2}%` (`{idle.WordEdits}/{idle.RefWords}`) | `{cont.EnglishWer * 100:0.2}%` (`{cont.WordEdits}/{cont.RefWords}`) | Reported (target `<= {TargetEnglishWer * 100:0.1}%`, sanity `<= {MaxSanityEnglishWer * 100:0.0}%`) |"));
        sb.AppendLine($"| Translated / refined dumped finals | `{idle.TranslatedFinalsCount}/{idle.DumpedFinalsCount}` (`refined={idle.RefinedFinalsCount}`) | `{cont.TranslatedFinalsCount}/{cont.DumpedFinalsCount}` (`refined={cont.RefinedFinalsCount}`) | `>= {MinTranslatedFinals}` |");
        sb.AppendLine($"| Pass verdict | **{(idle.Passed ? "PASS" : "FAIL")}** | **{(cont.Passed ? "PASS" : "FAIL")}** | Both PASS |");

        if (idle.Failures.Count > 0 || cont.Failures.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Failures");
            foreach (string f in idle.Failures)
            {
                sb.AppendLine($"- `idle-4core`: {f}");
            }

            foreach (string f in cont.Failures)
            {
                sb.AppendLine($"- `contended-4core`: {f}");
            }
        }

        return sb.ToString();
    }

    public static string BuildThirtySegmentsMarkdown(
        IReadOnlyList<TranscriptDumpRecord> idleRecords,
        P0EReplayReport report)
    {
        List<TranscriptDumpRecord> translated = idleRecords
            .Where(static r => !string.IsNullOrWhiteSpace(r.SourceText) && !string.IsNullOrWhiteSpace(r.TranslationText))
            .ToList();
        IReadOnlyList<TranscriptDumpRecord> sampleTen = SelectDiverseSamplePairs(translated, 10);
        List<TranscriptDumpRecord> judgeSet = translated.Take(30).ToList();

        var sb = new StringBuilder();
        sb.AppendLine("# Real-Audio Continuous Replay — EN/VI Translation Outputs");
        sb.AppendLine();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Fixture:** `{report.FixtureId}` ({report.FixtureDurationSec:0.2} s NASA Ep. 424 + -15 dB music bed, idle 4-core pass)"));
        sb.AppendLine($"- **Offline Translator:** `{(report.StandardOfflinePack ? "Offline (Standard)" : "Offline (Light)")}`");
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Continuous EN WER:** `{report.IdlePass.EnglishWer * 100:0.2}%` (`{report.IdlePass.WordEdits}/{report.IdlePass.RefWords}` words)"));
        sb.AppendLine($"- **Translated Finals Available:** `{translated.Count}` (showing `{sampleTen.Count}` diverse sample pairs + `{judgeSet.Count}` continuous segments for quality judging)");
        sb.AppendLine();

        sb.AppendLine("## 10 Diverse Representative EN/VI Pairs (For Human Review)");
        sb.AppendLine();
        for (int i = 0; i < sampleTen.Count; i++)
        {
            TranscriptDumpRecord r = sampleTen[i];
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"### Sample {i + 1} (`{FormatTimestamp(r.AudioStartMs)}–{FormatTimestamp(r.AudioEndMs)}`, seg `{r.SegmentId}`, refined=`{r.Refined}`, forced=`{r.Forced}`)"));
            sb.AppendLine($"- **EN:** {r.SourceText}");
            sb.AppendLine($"- **VI:** {r.TranslationText}");
            sb.AppendLine();
        }

        sb.AppendLine($"## Continuous Real-Audio Segments for Cross-Family Quality Judge ({judgeSet.Count} Segments)");
        sb.AppendLine();
        sb.AppendLine("| # | Time | Seg | Forced | Refined | Commit->Tr (ms) | Final->Tr (ms) | English (ASR) | Vietnamese (Offline) |");
        sb.AppendLine("|---:|---|---:|:---:|:---:|---:|---:|---|---|");
        for (int i = 0; i < judgeSet.Count; i++)
        {
            TranscriptDumpRecord r = judgeSet[i];
            string cMs = r.CommitToTranslationMs is { } c ? c.ToString("0.0", CultureInfo.InvariantCulture) : "-";
            string fMs = r.FinalToTranslationMs is { } f ? f.ToString("0.0", CultureInfo.InvariantCulture) : "-";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {i + 1} | `{FormatTimestamp(r.AudioStartMs)}–{FormatTimestamp(r.AudioEndMs)}` | {r.SegmentId} | {(r.Forced ? "yes" : "no")} | {(r.Refined ? "yes" : "no")} | {cMs} | {fMs} | {EscapeTable(r.SourceText)} | {EscapeTable(r.TranslationText ?? string.Empty)} |"));
        }

        return sb.ToString();
    }

    private static string FormatTimestamp(long ms)
    {
        TimeSpan ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalMinutes:00}:{ts.Seconds:00}.{ts.Milliseconds / 100:0}");
    }

    private static string EscapeTable(string text) =>
        text.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal);

    private static string FormatTriple(long? a, long? b, long? c) =>
        a is null || b is null || c is null ? "-" : $"{a}/{b}/{c}";

    private static string FormatPair(long? a, long? b) =>
        a is null || b is null ? "-" : $"{a}/{b}";

    private static long ParseLong(Match m, string group) =>
        long.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    private static double ParseDouble(Match m, string group) =>
        double.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    private static int WordLevenshtein(string[] a, string[] b)
    {
        int n = a.Length;
        int m = b.Length;
        int[] prev = new int[m + 1];
        int[] curr = new int[m + 1];
        for (int j = 0; j <= m; j++)
        {
            prev[j] = j;
        }

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= m; j++)
            {
                int cost = string.Equals(a[i - 1], b[j - 1], StringComparison.Ordinal) ? 0 : 1;
                curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
            }

            (prev, curr) = (curr, prev);
        }

        return prev[m];
    }
}
