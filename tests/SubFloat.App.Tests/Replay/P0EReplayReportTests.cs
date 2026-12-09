using System.Text.Json;
using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.App.Tests.Replay;

public sealed class P0EReplayReportTests
{
    [Fact]
    public void Session_summary_affinity_and_memory_log_parsers_extract_exact_fields()
    {
        const string sampleLog =
            "2026-12-09 03:00:01.000 +00:00 INF Captions starting: source System, mode Dual, en to vi, translator Local, 54 cells per line, cpuAffinity=0xF, processorCount=4.\n" +
            "2026-12-09 03:03:45.000 +00:00 INF Session summary: finals=34 (forced=2), commitToTrMs=240/890/1310 (n=88), finalToTrMs=310/980/1410 (n=34), partialIntervalMs=320/640/1280, firstPartialAfterFinalMs=280/920, chunkDecodeMs=48.5/61.2/115.0, asrRtf=0.152/0.191, flushes=4, committedRewrites=0, maxChunksBehind=1, translations=92 (prefix=54, final=34, refine=4), slowWarnings=0.\n" +
            "2026-12-09 03:03:46.000 +00:00 INF Process memory after release: ws=92.4 MB, private=68.2 MB.\n";

        P0EProcessAffinityInfo? affinity = P0EReplayReportCodec.ParseProcessAffinity(sampleLog);
        Assert.NotNull(affinity);
        Assert.Equal("0xF", affinity!.AffinityMaskHex);
        Assert.Equal(4, affinity.ProcessorCount);

        P0ESessionSummaryMetrics? summary = P0EReplayReportCodec.ParseSessionSummary(sampleLog);
        Assert.NotNull(summary);
        Assert.Equal(34, summary!.Finals);
        Assert.Equal(2, summary.ForcedFinals);
        Assert.Equal(240, summary.CommitToTrP50Ms);
        Assert.Equal(890, summary.CommitToTrP95Ms);
        Assert.Equal(1310, summary.CommitToTrMaxMs);
        Assert.Equal(88, summary.CommitToTrCount);
        Assert.Equal(310, summary.FinalToTrP50Ms);
        Assert.Equal(980, summary.FinalToTrP95Ms);
        Assert.Equal(1410, summary.FinalToTrMaxMs);
        Assert.Equal(34, summary.FinalToTrCount);
        Assert.Equal(320, summary.PartialIntervalP50Ms);
        Assert.Equal(640, summary.PartialIntervalP95Ms);
        Assert.Equal(1280, summary.PartialIntervalMaxMs);
        Assert.Equal(280, summary.FirstPartialAfterFinalP50Ms);
        Assert.Equal(920, summary.FirstPartialAfterFinalMaxMs);
        Assert.Equal(48.5, summary.ChunkDecodeP50Ms, precision: 2);
        Assert.Equal(61.2, summary.ChunkDecodeP95Ms, precision: 2);
        Assert.Equal(115.0, summary.ChunkDecodeMaxMs, precision: 2);
        Assert.Equal(0.152, summary.AsrRtfP50, precision: 3);
        Assert.Equal(0.191, summary.AsrRtfP95, precision: 3);
        Assert.Equal(4, summary.Flushes);
        Assert.Equal(0, summary.CommittedRewrites);
        Assert.Equal(1, summary.MaxChunksBehind);
        Assert.Equal(92, summary.TranslationsTotal);
        Assert.Equal(54, summary.TranslationsPrefix);
        Assert.Equal(34, summary.TranslationsFinal);
        Assert.Equal(4, summary.TranslationsRefine);
        Assert.Equal(0, summary.SlowWarnings);
        Assert.Equal(0, P0EReplayReportCodec.CountSlowWarningsInLog(sampleLog));

        P0EPostReleaseMemoryInfo? mem = P0EReplayReportCodec.ParsePostReleaseMemory(sampleLog);
        Assert.NotNull(mem);
        Assert.Equal(92.4, mem!.WorkingSetMb, precision: 2);
        Assert.Equal(68.2, mem.PrivateMb, precision: 2);
    }

    [Fact]
    public void Filler_stripped_wer_ignores_case_punctuation_curly_apostrophes_and_fillers()
    {
        string reference = "Sure, artificial intelligence isn\u2019t reasoning, um, it\u2019s patterns.";
        string hypothesis = "sure artificial intelligence isn't reasoning uh it's patterns";

        (double wer, int edits, int refWords, int hypWords) = P0EReplayReportCodec.ComputeFillerStrippedWer(reference, hypothesis);
        Assert.Equal(0.0, wer, precision: 6);
        Assert.Equal(0, edits);
        Assert.Equal(8, refWords);
        Assert.Equal(8, hypWords);

        (double wer2, int edits2, _, _) = P0EReplayReportCodec.ComputeFillerStrippedWer("hello world today", "hello earth today");
        Assert.Equal(1, edits2);
        Assert.Equal(1.0 / 3.0, wer2, precision: 6);
    }

    [Fact]
    public void Evaluate_pass_flags_every_threshold_violation_and_passes_clean_run()
    {
        P0ESessionSummaryMetrics cleanSummary = new(
            Finals: 32,
            ForcedFinals: 1,
            CommitToTrP50Ms: 250,
            CommitToTrP95Ms: 880,
            CommitToTrMaxMs: 1200,
            CommitToTrCount: 70,
            FinalToTrP50Ms: 300,
            FinalToTrP95Ms: 950,
            FinalToTrMaxMs: 1300,
            FinalToTrCount: 32,
            PartialIntervalP50Ms: 320,
            PartialIntervalP95Ms: 640,
            PartialIntervalMaxMs: 960,
            FirstPartialAfterFinalP50Ms: 310,
            FirstPartialAfterFinalMaxMs: 850,
            ChunkDecodeP50Ms: 47.0,
            ChunkDecodeP95Ms: 59.0,
            ChunkDecodeMaxMs: 105.0,
            AsrRtfP50: 0.147,
            AsrRtfP95: 0.184,
            Flushes: 3,
            CommittedRewrites: 0,
            MaxChunksBehind: 1,
            TranslationsTotal: 75,
            TranslationsPrefix: 40,
            TranslationsFinal: 32,
            TranslationsRefine: 3,
            SlowWarnings: 0);

        P0EReplayPassReport cleanPass = new(
            PassName: "idle-4core",
            ExitCode: 0,
            WallDurationSec: 226.1,
            RequestedAffinityMaskHex: "0xF",
            ObservedAffinityMaskHex: "0xF",
            ObservedProcessorCount: 4,
            SessionSummary: cleanSummary,
            PeakWorkingSetMb: 580.0,
            PeakPrivateMb: 605.0,
            PostStopWorkingSetMb: 90.0,
            PostStopPrivateMb: 85.0,
            PostStopPrivateReleaseMb: 520.0,
            EnglishWer: 0.052,
            WordEdits: 31,
            RefWords: 598,
            HypWords: 595,
            DumpedFinalsCount: 32,
            TranslatedFinalsCount: 32,
            RefinedFinalsCount: 3,
            SlowerThanRealTimeLogWarnings: 0,
            Passed: true,
            Failures: []);

        (bool cleanOk, IReadOnlyList<string> cleanFailures) = P0EReplayReportCodec.EvaluatePass(cleanPass, P0EReplayReportCodec.MaxDualStandardPrivateRamMb);
        Assert.True(cleanOk, string.Join("; ", cleanFailures));

        P0EReplayPassReport badPass = cleanPass with
        {
            PeakPrivateMb = 680.0,
            SessionSummary = cleanSummary with
            {
                CommitToTrP95Ms = 1_650,
                AsrRtfP95 = 0.62,
                MaxChunksBehind = 2,
                CommittedRewrites = 1,
            },
        };

        (bool badOk, IReadOnlyList<string> badFailures) = P0EReplayReportCodec.EvaluatePass(badPass, P0EReplayReportCodec.MaxDualStandardPrivateRamMb);
        Assert.False(badOk);
        Assert.Contains(badFailures, static f => f.Contains("peakPrivateMb", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("commitToTrMs", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("asrRtf", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("maxChunksBehind", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("committedRewrites", StringComparison.Ordinal));
    }

    [Fact]
    public void Thirty_segments_and_diverse_ten_pair_formatters_render_clean_markdown()
    {
        List<TranscriptDumpRecord> records = [];
        for (int i = 1; i <= 35; i++)
        {
            records.Add(new TranscriptDumpRecord(
                SegmentId: i,
                AudioStartMs: (i - 1) * 6_000,
                AudioEndMs: i * 6_000,
                SourceText: $"Segment {i} discusses artificial intelligence models at NASA.",
                TranslationText: $"Đoạn {i} thảo luận về các mô hình trí tuệ nhân tạo tại NASA.",
                Forced: i % 10 == 0,
                Refined: i % 4 == 0,
                CommitToTranslationMs: 250 + i,
                FinalToTranslationMs: 310 + i));
        }

        string jsonl = string.Join('\n', records.Select(static r => JsonSerializer.Serialize(r)));
        IReadOnlyList<TranscriptDumpRecord> parsed = P0EReplayReportCodec.ParseTranscriptDump(jsonl);
        Assert.Equal(35, parsed.Count);

        IReadOnlyList<TranscriptDumpRecord> sampleTen = P0EReplayReportCodec.SelectDiverseSamplePairs(parsed, 10);
        Assert.Equal(10, sampleTen.Count);
        Assert.Equal(1, sampleTen[0].SegmentId);
        Assert.Equal(35, sampleTen[^1].SegmentId);

        P0EReplayPassReport pass = new("idle-4core", 0, 225.0, "0xF", "0xF", 4, null, 580, 600, 90, 85, 515, 0.05, 30, 598, 598, 35, 35, 8, 0, true, []);
        P0EReplayReport report = new(DateTimeOffset.UtcNow, "Windows", 4, "nasa424_music_48k", 224.3, 650, true, pass, pass with { PassName = "contended-4core" }, true);

        string md = P0EReplayReportCodec.BuildThirtySegmentsMarkdown(parsed, report);
        Assert.Contains("## 10 Diverse Representative EN/VI Pairs", md, StringComparison.Ordinal);
        Assert.Contains("### Sample 10", md, StringComparison.Ordinal);
        Assert.Contains("30 Segments", md, StringComparison.Ordinal);
        Assert.Contains("| 30 |", md, StringComparison.Ordinal);
        Assert.DoesNotContain("| 31 |", md, StringComparison.Ordinal);

        string summaryMd = P0EReplayReportCodec.BuildReportMarkdown(report);
        Assert.Contains("Real-Audio Continuous Replay Proof Gate", summaryMd, StringComparison.Ordinal);
        Assert.Contains("**PASS**", summaryMd, StringComparison.Ordinal);
    }
}
