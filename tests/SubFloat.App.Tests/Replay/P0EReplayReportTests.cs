using System.Text.Json;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Pipeline;
using Xunit;

namespace SubFloat.App.Tests.Replay;

public sealed class P0EReplayReportTests
{
    [Fact]
    public void Post_release_memory_producer_and_parser_round_trip_exact_values()
    {
        // Exercises AppController's actual production formatter so custom numeric format bugs (like :0.1 -> 1061)
        // can never slip past tests again.
        string formatted = AppController.FormatPostReleaseMemoryMessage(workingSetMb: 4.2, privateMb: 106.1);
        Assert.Equal("Process memory after release: ws=4.2 MB, private=106.1 MB.", formatted);
        Assert.DoesNotContain("41 MB", formatted, StringComparison.Ordinal);
        Assert.DoesNotContain("1061 MB", formatted, StringComparison.Ordinal);

        P0EPostReleaseMemoryInfo? parsed = P0EReplayReportCodec.ParsePostReleaseMemory(
            "2026-12-09T04:15:50.437Z INF SubFloat.App.Features.Controller.AppController: " + formatted + "\n");
        Assert.NotNull(parsed);
        Assert.Equal(4.2, parsed!.WorkingSetMb, precision: 2);
        Assert.Equal(106.1, parsed.PrivateMb, precision: 2);
    }

    [Fact]
    public void Session_summary_affinity_and_memory_log_parsers_extract_exact_fields()
    {
        string sampleLog =
            "2026-12-09 03:00:01.000 +00:00 INF Captions starting: source System, mode Dual, en to vi, translator Local, 54 cells per line, cpuAffinity=0xF, processorCount=4.\n" +
            "2026-12-09 03:03:45.000 +00:00 INF Session summary: finals=34 (forced=2), commitToTrMs=240/890/1310 (n=88), finalToTrMs=310/980/1410 (n=33), partialIntervalMs=320/640/1280, firstPartialAfterFinalMs=280/920, chunkDecodeMs=48.5/61.2/115.0, asrRtf=0.152/0.191, flushes=4, committedRewrites=0, maxChunksBehind=1, translations=92 (prefix=54, final=34, refine=4), translationFailures=1, untranslatedFinals=1, slowWarnings=0.\n" +
            "2026-12-09 03:03:46.000 +00:00 INF " + AppController.FormatPostReleaseMemoryMessage(92.4, 68.2) + "\n";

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
        Assert.Equal(33, summary.FinalToTrCount);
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
        Assert.Equal(1, summary.TranslationFailures);
        Assert.Equal(1, summary.UntranslatedFinals);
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
        Assert.Equal(7, refWords);
        Assert.Equal(7, hypWords);

        (double wer2, int edits2, _, _) = P0EReplayReportCodec.ComputeFillerStrippedWer("hello world today", "hello earth today");
        Assert.Equal(1, edits2);
        Assert.Equal(1.0 / 3.0, wer2, precision: 6);
    }

    [Fact]
    public void Evaluate_pass_flags_every_threshold_violation_including_lost_translations_and_contention()
    {
        P0ESessionSummaryMetrics cleanSummary = new(
            Finals: 35,
            ForcedFinals: 1,
            CommitToTrP50Ms: 250,
            CommitToTrP95Ms: 880,
            CommitToTrMaxMs: 1200,
            CommitToTrCount: 70,
            FinalToTrP50Ms: 300,
            FinalToTrP95Ms: 950,
            FinalToTrMaxMs: 1300,
            FinalToTrCount: 34,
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
            TranslationsFinal: 34,
            TranslationsRefine: 3,
            TranslationFailures: 1,
            UntranslatedFinals: 1,
            SlowWarnings: 0);

        P0EReplayPassReport cleanPass = new(
            PassName: "contended-4core",
            ExitCode: 0,
            WallDurationSec: 226.1,
            RequestedAffinityMaskHex: "0xF",
            ObservedAffinityMaskHex: "0xF",
            ObservedProcessorCount: 4,
            SessionSummary: cleanSummary,
            PeakWorkingSetMb: 580.4,
            PeakPrivateMb: 610.6,
            PostStopWorkingSetMb: 4.2,
            PostStopPrivateMb: 106.1,
            PostStopPrivateReleaseMb: 504.5,
            EnglishWer: 0.0619,
            WordEdits: 37,
            RefWords: 598,
            HypWords: 617,
            DumpedFinalsCount: 35,
            TranslatedFinalsCount: 34,
            RefinedFinalsCount: 18,
            UntranslatedFinalSegmentIds: [10],
            SlowerThanRealTimeLogWarnings: 0,
            ContentionHelperCpuSeconds: 205.0,
            ContentionHelperAliveAtEnd: true,
            Passed: true,
            Failures: []);

        (bool cleanOk, IReadOnlyList<string> cleanFailures) = P0EReplayReportCodec.EvaluatePass(cleanPass, P0EReplayReportCodec.MaxDualStandardPrivateRamMb);
        Assert.True(cleanOk, string.Join("; ", cleanFailures));

        P0EReplayPassReport badPass = cleanPass with
        {
            PeakPrivateMb = 680.4,
            PostStopPrivateReleaseMb = 100.5,
            EnglishWer = 0.1525,
            TranslatedFinalsCount = 28,
            UntranslatedFinalSegmentIds = [10, 14],
            ContentionHelperCpuSeconds = 40.0,
            ContentionHelperAliveAtEnd = false,
            SessionSummary = cleanSummary with
            {
                CommitToTrP95Ms = 1_650,
                AsrRtfP95 = 0.62,
                MaxChunksBehind = 2,
                CommittedRewrites = 1,
                TranslationFailures = 2,
                UntranslatedFinals = 2,
            },
        };

        (bool badOk, IReadOnlyList<string> badFailures) = P0EReplayReportCodec.EvaluatePass(badPass, P0EReplayReportCodec.MaxDualStandardPrivateRamMb);
        Assert.False(badOk);
        Assert.Contains(badFailures, static f => f.Contains("peakPrivateMb=680.4 MB", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("postStopPrivateReleaseMb=100.5 MB", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("englishWer=15.25% (sanity ceiling <= 12.0%)", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("commitToTrMs", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("asrRtf", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("maxChunksBehind", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("committedRewrites", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("translationFailures=2", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("untranslatedFinals=2", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("dumpedUntranslatedFinals=2 [segs 10,14]", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("translatedFinals=28 (< 30)", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("contentionHelper exited prematurely", StringComparison.Ordinal));
        Assert.Contains(badFailures, static f => f.Contains("contentionHelperCpuSeconds=40.0 s", StringComparison.Ordinal));
    }

    [Fact]
    public void Multi_segment_refinement_pairs_combined_english_span_with_single_vietnamese_without_duplication()
    {
        List<TranscriptDumpRecord> records =
        [
            new(1, 0, 4_000, "We start with artificial intelligence.", "Chúng ta bắt đầu với trí tuệ nhân tạo.", false, false, 180, 220),
            new(2, 4_000, 8_000, "It learns patterns from", "Nó học các mẫu từ", true, false, 190, 240),
            new(3, 8_000, 12_000, "large amounts of data.", "Nó học các mẫu từ lượng dữ liệu khổng lồ.", false, true, 210, 260, RefinementStartSegmentId: 2),
            new(4, 12_000, 16_000, "This segment missed translation.", null, false, false, null, null),
        ];

        IReadOnlyList<P0EDisplaySegmentPair> pairs = P0EReplayReportCodec.BuildDisplayPairs(records);
        Assert.Equal(3, pairs.Count);

        Assert.Equal("1", pairs[0].SegmentLabel);
        Assert.Equal("Chúng ta bắt đầu với trí tuệ nhân tạo.", pairs[0].TranslationText);

        Assert.Equal("2-3", pairs[1].SegmentLabel);
        Assert.Equal(4_000, pairs[1].AudioStartMs);
        Assert.Equal(12_000, pairs[1].AudioEndMs);
        Assert.Equal("It learns patterns from large amounts of data.", pairs[1].SourceText);
        Assert.Equal("Nó học các mẫu từ lượng dữ liệu khổng lồ.", pairs[1].TranslationText);
        Assert.True(pairs[1].Refined);
        Assert.True(pairs[1].Forced);

        // Untranslated segment is preserved honestly, never silently omitted.
        Assert.Equal("4", pairs[2].SegmentLabel);
        Assert.Null(pairs[2].TranslationText);

        P0EReplayPassReport pass = new("idle-4core", 0, 229.3, "0xF", "0xF", 4, null, 679.9, 610.6, 4.2, 106.1, 504.5, 0.0619, 37, 598, 617, 4, 3, 1, [4], 0, null, null, true, []);
        P0EReplayReport report = new(DateTimeOffset.UtcNow, "Windows", 4, "nasa424_music_48k", 224.30, 650, true, pass, pass with { PassName = "contended-4core" }, true);
        string thirtyMd = P0EReplayReportCodec.BuildThirtySegmentsMarkdown(records, report);
        Assert.Contains("| 2-3 |", thirtyMd, StringComparison.Ordinal);
        Assert.Contains("It learns patterns from large amounts of data.", thirtyMd, StringComparison.Ordinal);
        Assert.Contains("[untranslated]", thirtyMd, StringComparison.Ordinal);
        // Zero duplicated Vietnamese from the pre-refinement fragment of seg 2.
        Assert.DoesNotContain("| Nó học các mẫu từ |", thirtyMd, StringComparison.Ordinal);
    }

    [Fact]
    public void Prefix_only_dump_rows_count_and_render_as_untranslated()
    {
        TranscriptDumpRecord prefixOnly = new(10, 54_000, 65_000, "But if you go back to the eighties", "Nhưng nếu bạn quay lại",
            Forced: true, Refined: false, CommitToTranslationMs: 900, FinalToTranslationMs: null, TranslationIsPrefix: true);
        TranscriptDumpRecord final = new(11, 65_000, 70_000, "we had expert systems.", "chúng ta có hệ chuyên gia.",
            Forced: false, Refined: false, CommitToTranslationMs: 400, FinalToTranslationMs: 300);

        IReadOnlyList<TranscriptDumpRecord> parsed = P0EReplayReportCodec.ParseTranscriptDump(
            JsonSerializer.Serialize(prefixOnly) + "\n" + JsonSerializer.Serialize(final));

        Assert.False(parsed[0].HasFinalTranslation);
        Assert.True(parsed[1].HasFinalTranslation);
        IReadOnlyList<P0EDisplaySegmentPair> pairs = P0EReplayReportCodec.BuildDisplayPairs(parsed);
        Assert.Null(pairs[0].TranslationText);
        Assert.Equal("chúng ta có hệ chuyên gia.", pairs[1].TranslationText);
    }

    [Fact]
    public void Report_and_thirty_segment_markdown_render_accurate_decimal_numbers()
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
                CommitToTranslationMs: 250.5 + i,
                FinalToTranslationMs: 310.2 + i,
                RefinementStartSegmentId: i % 4 == 0 ? i : null));
        }

        string jsonl = string.Join('\n', records.Select(static r => JsonSerializer.Serialize(r)));
        IReadOnlyList<TranscriptDumpRecord> parsed = P0EReplayReportCodec.ParseTranscriptDump(jsonl);
        Assert.Equal(35, parsed.Count);

        IReadOnlyList<P0EDisplaySegmentPair> displayPairs = P0EReplayReportCodec.BuildDisplayPairs(parsed);
        IReadOnlyList<P0EDisplaySegmentPair> sampleTen = P0EReplayReportCodec.SelectDiverseSamplePairs(displayPairs, 10);
        Assert.Equal(10, sampleTen.Count);
        Assert.Equal(1, sampleTen[0].StartSegmentId);
        Assert.Equal(35, sampleTen[^1].EndSegmentId);

        P0ESessionSummaryMetrics summary = new(
            35, 12, 230, 522, 767, 148, 305, 625, 686, 34, 305, 894, 2593, 5, 1845,
            24.1, 27.9, 52.4, 0.075, 0.090, 11, 0, 1, 167, 115, 34, 18, 0, 0, 0);
        P0EReplayPassReport idle = new("idle-4core", 0, 229.3, "0xF", "0xF", 4, summary, 679.9, 610.6, 4.2, 106.1, 504.5, 0.0619, 37, 598, 617, 35, 35, 8, [], 0, null, null, true, []);
        P0EReplayPassReport cont = idle with { PassName = "contended-4core", ContentionHelperCpuSeconds = 212.4, ContentionHelperAliveAtEnd = true };
        P0EReplayReport report = new(DateTimeOffset.UtcNow, "Windows", 4, "nasa424_music_48k", 224.30, 650, true, idle, cont, true);

        string md = P0EReplayReportCodec.BuildThirtySegmentsMarkdown(parsed, report);
        Assert.Contains("224.30 s", md, StringComparison.Ordinal);
        Assert.Contains("6.19%", md, StringComparison.Ordinal);
        Assert.DoesNotContain("2242 s", md, StringComparison.Ordinal);
        Assert.DoesNotContain("62%", md, StringComparison.Ordinal);
        Assert.Contains("## 10 Diverse Representative EN/VI Pairs", md, StringComparison.Ordinal);
        Assert.Contains("### Sample 10", md, StringComparison.Ordinal);
        Assert.Contains("30 Span-Paired Segments", md, StringComparison.Ordinal);
        Assert.Contains("| 30 |", md, StringComparison.Ordinal);
        Assert.DoesNotContain("| 31 |", md, StringComparison.Ordinal);

        string summaryMd = P0EReplayReportCodec.BuildReportMarkdown(report);
        Assert.Contains("Real-Audio Continuous Replay Proof Gate", summaryMd, StringComparison.Ordinal);
        Assert.Contains("SIMD=`", summaryMd, StringComparison.Ordinal);
        Assert.Contains("| Metric | CI fast VM | Dell-class constrained | Gate / Target (enforced on Dell-class constrained) |", summaryMd, StringComparison.Ordinal);
        Assert.Contains("p95 <= 520 ms` (target ~500 ms, `Dell-class`)", summaryMd, StringComparison.Ordinal);
        Assert.Contains("p95 <= 550 ms", summaryMd, StringComparison.Ordinal);
        Assert.Contains("224.30 s", summaryMd, StringComparison.Ordinal);
        Assert.Contains("679.9 / 610.6 MB", summaryMd, StringComparison.Ordinal);
        Assert.Contains("106.1 MB` (`-504.5 MB`)", summaryMd, StringComparison.Ordinal);
        Assert.Contains("24.1 / 27.9 / 52.4", summaryMd, StringComparison.Ordinal);
        Assert.Contains("6.19%", summaryMd, StringComparison.Ordinal);
        Assert.Contains("212.4 s", summaryMd, StringComparison.Ordinal);
        Assert.DoesNotContain("6111", summaryMd, StringComparison.Ordinal);
        Assert.DoesNotContain("2242", summaryMd, StringComparison.Ordinal);
        Assert.DoesNotContain("62%", summaryMd, StringComparison.Ordinal);
        Assert.Contains("**PASS**", summaryMd, StringComparison.Ordinal);
    }

    [Fact]
    public void Privacy_leak_scanner_catches_both_english_and_vietnamese_4grams()
    {
        TranscriptDumpRecord[] records =
        [
            new(1, 0, 5_000,
                "NASA scientists evaluate spacecraft telemetry carefully.",
                "Các nhà khoa học đánh giá dữ liệu tàu vũ trụ cẩn thận.",
                false, false, 150, 200),
        ];

        string cleanLog = "INF Session summary: finals=1 (forced=0), translations=1 (prefix=0, final=1, refine=0).";
        Assert.Null(P0EReplayReportCodec.FindTranscriptLeak(cleanLog, records));

        string enLeakLog = cleanLog + "\nINF debug: NASA scientists evaluate spacecraft!";
        Assert.NotNull(P0EReplayReportCodec.FindTranscriptLeak(enLeakLog, records));

        string viLeakLog = cleanLog + "\nINF debug: đánh giá dữ liệu tàu vũ trụ";
        Assert.NotNull(P0EReplayReportCodec.FindTranscriptLeak(viLeakLog, records));
    }

    [Fact]
    public void Evaluate_pass_enforces_dell_class_constrained_latency_and_affinity_gates()
    {
        P0ESessionSummaryMetrics fastSummary = new(
            Finals: 35,
            ForcedFinals: 1,
            CommitToTrP50Ms: 240,
            CommitToTrP95Ms: 420,
            CommitToTrMaxMs: 680,
            CommitToTrCount: 64,
            FinalToTrP50Ms: 290,
            FinalToTrP95Ms: 510,
            FinalToTrMaxMs: 720,
            FinalToTrCount: 35,
            PartialIntervalP50Ms: 320,
            PartialIntervalP95Ms: 640,
            PartialIntervalMaxMs: 960,
            FirstPartialAfterFinalP50Ms: 310,
            FirstPartialAfterFinalMaxMs: 850,
            ChunkDecodeP50Ms: 44.0,
            ChunkDecodeP95Ms: 62.0,
            ChunkDecodeMaxMs: 110.0,
            AsrRtfP50: 0.140,
            AsrRtfP95: 0.210,
            Flushes: 3,
            CommittedRewrites: 0,
            MaxChunksBehind: 1,
            TranslationsTotal: 72,
            TranslationsPrefix: 35,
            TranslationsFinal: 35,
            TranslationsRefine: 2,
            TranslationFailures: 0,
            UntranslatedFinals: 0,
            SlowWarnings: 0);

        P0EReplayPassReport dellPass = new(
            PassName: P0EReplayReportCodec.DellConstrainedPassName,
            ExitCode: 0,
            WallDurationSec: 226.0,
            RequestedAffinityMaskHex: "0x7",
            ObservedAffinityMaskHex: "0x7",
            ObservedProcessorCount: 3,
            SessionSummary: fastSummary,
            PeakWorkingSetMb: 580.4,
            PeakPrivateMb: 610.6,
            PostStopWorkingSetMb: 4.2,
            PostStopPrivateMb: 106.1,
            PostStopPrivateReleaseMb: 504.5,
            EnglishWer: 0.031,
            WordEdits: 19,
            RefWords: 598,
            HypWords: 598,
            DumpedFinalsCount: 35,
            TranslatedFinalsCount: 35,
            RefinedFinalsCount: 2,
            UntranslatedFinalSegmentIds: [],
            SlowerThanRealTimeLogWarnings: 0,
            ContentionHelperCpuSeconds: 205.0,
            ContentionHelperAliveAtEnd: true,
            Passed: true,
            Failures: []);

        (bool ok, IReadOnlyList<string> okFailures) = P0EReplayReportCodec.EvaluatePass(dellPass, P0EReplayReportCodec.MaxDualStandardPrivateRamMb);
        Assert.True(ok, string.Join("; ", okFailures));

        // Exact Dell-class constrained ceilings (520 ms commit->tr p95 / 550 ms final->tr p95) must PASS.
        P0EReplayPassReport boundaryDellPass = dellPass with
        {
            SessionSummary = fastSummary with
            {
                CommitToTrP95Ms = 520,
                FinalToTrP95Ms = 550,
            },
        };

        (bool boundaryOk, IReadOnlyList<string> boundaryFailures) = P0EReplayReportCodec.EvaluatePass(boundaryDellPass, P0EReplayReportCodec.MaxDualStandardPrivateRamMb);
        Assert.True(boundaryOk, string.Join("; ", boundaryFailures));

        // Exceeding Dell-class constrained ceilings (521 ms > 520 ms commit->tr p95 / 551 ms > 550 ms final->tr p95 / > 3 CPUs) must FAIL.
        P0EReplayPassReport slowDellPass = dellPass with
        {
            ObservedProcessorCount = 4,
            SessionSummary = fastSummary with
            {
                CommitToTrP95Ms = 521,
                FinalToTrP95Ms = 551,
            },
        };

        (bool slowOk, IReadOnlyList<string> slowFailures) = P0EReplayReportCodec.EvaluatePass(slowDellPass, P0EReplayReportCodec.MaxDualStandardPrivateRamMb);
        Assert.False(slowOk);
        Assert.Contains(slowFailures, static f => f.Contains("commitToTrMs p95=521 ms", StringComparison.Ordinal) && f.Contains("<= 520 ms", StringComparison.Ordinal));
        Assert.Contains(slowFailures, static f => f.Contains("finalToTrMs p95=551 ms", StringComparison.Ordinal) && f.Contains("<= 550 ms", StringComparison.Ordinal));
        Assert.Contains(slowFailures, static f => f.Contains("processorCount=4 (expected 1..3)", StringComparison.Ordinal));
    }
}
