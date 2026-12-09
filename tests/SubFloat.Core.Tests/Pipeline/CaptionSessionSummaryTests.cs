using System.Text.Json;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class CaptionSessionSummaryTests
{
    [Fact]
    public void Session_summary_tracker_rings_are_bounded_at_256_samples_and_compute_exact_metrics()
    {
        var tracker = new SessionSummaryTracker();

        // Fill more than WindowSize (256) partials to prove ring eviction without growth.
        long tick = 0;
        for (int i = 0; i < SessionSummaryTracker.WindowSize + 40; i++)
        {
            tick += TimeSpan.FromMilliseconds(320).Ticks;
            tracker.RecordPartial(segmentId: 1, committed: "hello", timestampTicks: tick, dispatchedCommit: i == 0);
        }

        // Emit a final and its translation 250 ms later.
        long finalAt = tick + TimeSpan.FromMilliseconds(100).Ticks;
        tracker.RecordFinal(segmentId: 1, text: "Hello world.", timestampTicks: finalAt, forced: false, expectsTranslation: true);
        double? trMs = tracker.RecordTranslation(
            segmentId: 1,
            timestampTicks: finalAt + TimeSpan.FromMilliseconds(250).Ticks,
            isFinal: true,
            isRefinement: false,
            historyOnly: false,
            hasText: true);
        Assert.NotNull(trMs);
        Assert.Equal(250.0, trMs!.Value, precision: 2);

        // Next partial arrives 400 ms after the final (firstPartialAfterFinal = 400 ms).
        long nextPartialAt = finalAt + TimeSpan.FromMilliseconds(400).Ticks;
        tracker.RecordPartial(segmentId: 2, committed: "next", timestampTicks: nextPartialAt, dispatchedCommit: true);

        // Emit a forced final on segment 2.
        tracker.RecordFinal(segmentId: 2, text: "next cut", timestampTicks: nextPartialAt + TimeSpan.FromMilliseconds(500).Ticks, forced: true, expectsTranslation: true);

        CaptionSessionSummary summary = tracker.GetSnapshot();
        Assert.Equal(2, summary.Finals);
        Assert.Equal(1, summary.ForcedFinals);
        Assert.Equal(SessionSummaryTracker.WindowSize, summary.PartialInterval.SampleCount);
        Assert.True(summary.PartialInterval.TotalSampleCount > SessionSummaryTracker.WindowSize);
        Assert.Equal(320, (long)summary.PartialInterval.P50!.Value.TotalMilliseconds);
        Assert.Equal(1, summary.FinalToTranslation.TotalSampleCount);
        Assert.Equal(250, (long)summary.FinalToTranslation.P50!.Value.TotalMilliseconds);
        Assert.Equal(1, summary.FirstPartialAfterFinal.TotalSampleCount);
        Assert.Equal(400, (long)summary.FirstPartialAfterFinal.P50!.Value.TotalMilliseconds);
        Assert.Equal(0, summary.CommittedRewrites);
        Assert.Equal(1, summary.MaxChunksBehind);
        Assert.Equal(1, summary.UntranslatedFinals);
    }

    [Fact]
    public void Committed_rewrite_detector_allows_formatting_and_glue_but_counts_real_word_changes()
    {
        Assert.True(SessionSummaryTracker.IsCommittedCorePrefixPreserved("sure artificial".AsSpan(), "Sure, artificial intelligence".AsSpan()));
        Assert.True(SessionSummaryTracker.IsCommittedCorePrefixPreserved("buzz".AsSpan(), "buzzword".AsSpan()));
        Assert.True(SessionSummaryTracker.IsCommittedCorePrefixPreserved("O N N X".AsSpan(), "ONNX runtime".AsSpan()));
        Assert.False(SessionSummaryTracker.IsCommittedCorePrefixPreserved("hello world".AsSpan(), "hello earth".AsSpan()));
        Assert.False(SessionSummaryTracker.IsCommittedCorePrefixPreserved("hello world".AsSpan(), "hello".AsSpan()));

        var tracker = new SessionSummaryTracker();
        tracker.RecordPartial(1, "hello world", 1_000, dispatchedCommit: false);
        tracker.RecordPartial(1, "Hello, world!", 2_000, dispatchedCommit: false);
        tracker.RecordPartial(1, "Hello, earth!", 3_000, dispatchedCommit: false);

        Assert.Equal(1, tracker.GetSnapshot().CommittedRewrites);
    }

    [Fact]
    public void Max_chunks_behind_tracks_concurrent_untranslated_committed_segments()
    {
        var tracker = new SessionSummaryTracker();
        tracker.RecordPartial(1, "seg one", 1_000, dispatchedCommit: true);
        tracker.RecordPartial(2, "seg two", 2_000, dispatchedCommit: true);
        Assert.Equal(2, tracker.GetSnapshot().MaxChunksBehind);

        tracker.RecordTranslation(2, 3_000, isFinal: false, isRefinement: false, historyOnly: false, hasText: true);
        tracker.RecordPartial(3, "seg three", 4_000, dispatchedCommit: true);
        Assert.Equal(2, tracker.GetSnapshot().MaxChunksBehind);
    }

    [Fact]
    public void Transcript_dump_writer_writes_jsonl_updates_refinements_and_enforces_duration_cap()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-dump-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dumpPath = Path.Combine(tempDir, "transcript.jsonl");
        List<string> warnings = [];

        try
        {
            using (var writer = new TranscriptDumpWriter(dumpPath, warnings.Add))
            {
                writer.RecordCommit(1, TimeSpan.FromSeconds(1.0).Ticks);
                writer.RecordFinal(1, TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(3.2), "AI learns", forced: true, TimeSpan.FromSeconds(3.2).Ticks);
                writer.RecordTranslation(1, "AI học", isFinal: true, isRefinement: false, TimeSpan.FromSeconds(3.6).Ticks, finalToTranslationMs: 400.0);
                writer.RecordFinal(2, TimeSpan.FromSeconds(3.2), TimeSpan.FromSeconds(5.4), "patterns at scale.", forced: false, TimeSpan.FromSeconds(5.4).Ticks);
                writer.RecordTranslation(2, "mẫu ở quy mô lớn.", isFinal: true, isRefinement: false, TimeSpan.FromSeconds(5.7).Ticks, finalToTranslationMs: 300.0);
                writer.RecordTranslation(2, "Trí tuệ nhân tạo học các mẫu ở quy mô lớn.", isFinal: true, isRefinement: true, TimeSpan.FromSeconds(6.1).Ticks, finalToTranslationMs: null, refinementStartSegmentId: 1);

                // Past the 10-minute safety cap: must be dropped with one warning.
                writer.RecordFinal(3, TimeSpan.FromMinutes(10.1), TimeSpan.FromMinutes(10.2), "Should not record.", forced: true, TimeSpan.FromMinutes(10.2).Ticks);
                writer.RecordFinal(4, TimeSpan.FromMinutes(10.3), TimeSpan.FromMinutes(10.4), "Also skipped.", forced: true, TimeSpan.FromMinutes(10.4).Ticks);
                writer.Flush();
            }

            string warning = Assert.Single(warnings);
            Assert.Contains("10 min", warning, StringComparison.Ordinal);

            string[] lines = File.ReadAllLines(dumpPath);
            Assert.Equal(2, lines.Length);
            TranscriptDumpRecord? first = JsonSerializer.Deserialize<TranscriptDumpRecord>(lines[0]);
            TranscriptDumpRecord? second = JsonSerializer.Deserialize<TranscriptDumpRecord>(lines[1]);
            Assert.NotNull(first);
            Assert.NotNull(second);
            Assert.Equal(1, first!.SegmentId);
            Assert.Equal(500, first.AudioStartMs);
            Assert.Equal(3200, first.AudioEndMs);
            Assert.Equal("AI learns", first.SourceText);
            Assert.Equal("AI học", first.TranslationText);
            Assert.True(first.Forced);
            Assert.False(first.Refined);
            Assert.Null(first.RefinementStartSegmentId);
            Assert.Equal(400.0, first.FinalToTranslationMs);

            Assert.Equal(2, second!.SegmentId);
            Assert.Equal("patterns at scale.", second.SourceText);
            Assert.Equal("Trí tuệ nhân tạo học các mẫu ở quy mô lớn.", second.TranslationText);
            Assert.False(second.Forced);
            Assert.True(second.Refined);
            Assert.Equal(1, second.RefinementStartSegmentId);
            Assert.Equal(300.0, second.FinalToTranslationMs);
            Assert.False(first.TranslationIsPrefix);
            Assert.False(second.TranslationIsPrefix);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Transcript_dump_writer_marks_prefix_only_translations_and_clears_flag_when_final_arrives()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-dump-prefix-flag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dumpPath = Path.Combine(tempDir, "transcript.jsonl");

        try
        {
            using (var writer = new TranscriptDumpWriter(dumpPath))
            {
                // Segment 1: only receives a late prefix translation, never a final -> translationIsPrefix must be true.
                writer.RecordFinal(1, TimeSpan.FromSeconds(0), TimeSpan.FromSeconds(2), "Prefix only source", forced: true, 1_000);
                writer.RecordTranslation(1, "Bản dịch tiền tố", isFinal: false, isRefinement: false, 1_500, finalToTranslationMs: null);

                // Segment 2: receives a prefix translation first, then its final translation -> translationIsPrefix must clear to false.
                writer.RecordFinal(2, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4), "Prefix then final source", forced: false, 2_000);
                writer.RecordTranslation(2, "Tiền tố tạm", isFinal: false, isRefinement: false, 2_200, finalToTranslationMs: null);
                writer.RecordTranslation(2, "Bản dịch đầy đủ.", isFinal: true, isRefinement: false, 2_500, finalToTranslationMs: 500.0);

                // Segment 3: untranslated -> TranslationText null, translationIsPrefix false.
                writer.RecordFinal(3, TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(6), "No translation", forced: true, 3_000);

                writer.Flush();
            }

            string[] lines = File.ReadAllLines(dumpPath);
            Assert.Equal(3, lines.Length);
            Assert.Contains("\"translationIsPrefix\":true", lines[0], StringComparison.Ordinal);
            Assert.Contains("\"translationIsPrefix\":false", lines[1], StringComparison.Ordinal);
            Assert.Contains("\"translationIsPrefix\":false", lines[2], StringComparison.Ordinal);

            TranscriptDumpRecord? seg1 = JsonSerializer.Deserialize<TranscriptDumpRecord>(lines[0]);
            TranscriptDumpRecord? seg2 = JsonSerializer.Deserialize<TranscriptDumpRecord>(lines[1]);
            TranscriptDumpRecord? seg3 = JsonSerializer.Deserialize<TranscriptDumpRecord>(lines[2]);
            Assert.NotNull(seg1);
            Assert.NotNull(seg2);
            Assert.NotNull(seg3);

            Assert.Equal("Bản dịch tiền tố", seg1!.TranslationText);
            Assert.True(seg1.TranslationIsPrefix);

            Assert.Equal("Bản dịch đầy đủ.", seg2!.TranslationText);
            Assert.False(seg2.TranslationIsPrefix);

            Assert.Null(seg3!.TranslationText);
            Assert.False(seg3.TranslationIsPrefix);

            // Prefix-only Vietnamese counts as untranslated, like CaptionSessionSummary.UntranslatedFinals.
            Assert.False(seg1.HasFinalTranslation);
            Assert.True(seg2.HasFinalTranslation);
            Assert.False(seg3.HasFinalTranslation);
            Assert.All(lines, static l => Assert.DoesNotContain("hasFinalTranslation", l, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void Transcript_dump_writer_swallows_io_faults_into_warning_without_throwing()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-dump-fault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        // Pointing at an existing directory causes FileStream creation / move to fail cleanly.
        List<string> warnings = [];
        try
        {
            using var writer = new TranscriptDumpWriter(tempDir, warnings.Add);
            writer.RecordFinal(1, TimeSpan.Zero, TimeSpan.FromSeconds(1), "Hello.", forced: false, 100);
            writer.Flush();

            Assert.Single(warnings);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task CaptionPipeline_populates_session_summary_and_flushes_opt_in_transcript_dump()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-pipeline-dump-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string dumpPath = Path.Combine(tempDir, "out.jsonl");
        try
        {
            var clock = new PipelineClock();
            var translator = new FakeTranslator(new(TranslatorKind.Local, canAffordPartials: false, maxConcurrency: 1), clock);
            var source = new FakeAudioSource();
            using var dump = new TranscriptDumpWriter(dumpPath);
            await using var pipeline = new CaptionPipeline(
                new ScriptedTranscriber(),
                clock,
                new CaptionPipelineOptions { SourceLanguage = "en", TargetLanguage = "vi", Translator = TranslatorKind.Local },
                localTranslator: translator,
                transcriptDump: dump);
            using var probe = new PipelineProbe(pipeline);

            await pipeline.StartAsync(source);
            Speech.Utterance(source, Speech.Quiet);
            await probe.TranslationAsync($"[vi] {ScriptedTranscriber.QuietText}");
            await pipeline.StopAsync();

            CaptionPipelineMetrics metrics = pipeline.GetMetrics();
            Assert.NotNull(metrics.SessionSummary);
            Assert.Equal(1, metrics.SessionSummary!.Finals);
            Assert.Equal(0, metrics.SessionSummary.ForcedFinals);
            Assert.Equal(0, metrics.SessionSummary.CommittedRewrites);
            Assert.True(metrics.SessionSummary.FinalToTranslation.TotalSampleCount >= 1);
            Assert.True(metrics.SessionSummary.MaxChunksBehind <= 1);

            Assert.True(File.Exists(dumpPath));
            string[] lines = File.ReadAllLines(dumpPath);
            TranscriptDumpRecord? record = JsonSerializer.Deserialize<TranscriptDumpRecord>(Assert.Single(lines));
            Assert.NotNull(record);
            Assert.Equal(ScriptedTranscriber.QuietText, record!.SourceText);
            Assert.Equal($"[vi] {ScriptedTranscriber.QuietText}", record.TranslationText);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
