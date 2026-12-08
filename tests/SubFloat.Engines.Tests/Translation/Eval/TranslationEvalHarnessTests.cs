using System.Text.Json;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Tests.Translation.Local;
using SubFloat.Engines.Tests.Translation.Remote;
using SubFloat.Engines.Translation.Local;
using SubFloat.Engines.Translation.Remote;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Eval;

public sealed class TranslationEvalHarnessTests
{
    [Fact]
    public void Eval_dataset_has_thirty_segments_and_five_chunked_sentences()
    {
        EvalDataset dataset = TranslationEvalHarness.LoadDataset();

        Assert.Equal(2, dataset.SchemaVersion);
        Assert.Equal("en", dataset.SourceLanguage);
        Assert.Equal("vi", dataset.TargetLanguage);
        Assert.Equal(30, dataset.Segments.Count);
        Assert.NotEmpty(dataset.Glossary);

        var seenSources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < dataset.Segments.Count; i++)
        {
            EvalSegment seg = dataset.Segments[i];
            Assert.Equal(i + 1, seg.Id);
            Assert.False(string.IsNullOrWhiteSpace(seg.Category));
            Assert.False(string.IsNullOrWhiteSpace(seg.Source));
            Assert.False(string.IsNullOrWhiteSpace(seg.ReferenceVi));
            Assert.True(seenSources.Add(seg.Source), $"Duplicate source at segment {seg.Id}");
            Assert.True(
                OpusMtDegenerationGuard.HasVietnameseDiacritic(seg.ReferenceVi),
                $"Segment {seg.Id} reference Vietnamese lacks diacritics.");
            Assert.NotEqual(
                OpusMtDegenerationReason.UntranslatedSourcePassthrough,
                OpusMtDegenerationGuard.Detect(seg.Source, seg.ReferenceVi, "en", "vi"));

            if (seg.Id > 25)
            {
                Assert.InRange(seg.Chunks.Count, 2, 3);
                Assert.Equal(seg.Source, string.Join(' ', seg.Chunks));
            }

            foreach (string noun in seg.ProperNouns)
            {
                Assert.Contains(noun, seg.Source, StringComparison.OrdinalIgnoreCase);
                Assert.Contains(noun, seg.ReferenceVi, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task Eval_harness_evaluates_local_opus_mt_and_streaming_minimax_mock_and_emits_report_and_judge_prompt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        EvalDataset dataset = TranslationEvalHarness.LoadDataset();
        Dictionary<string, string> referenceBySource = dataset.Segments.ToDictionary(
            s => s.Source,
            s => s.ReferenceVi,
            StringComparer.OrdinalIgnoreCase);

        Glossary maskingGlossary = DefaultTechGlossary.WithUserEntries(dataset.BuildGlossary());
        var referenceByMaskedSource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (EvalSegment segment in dataset.Segments)
        {
            string shaped = OpusMtText.ShapeSegment(OpusMtText.Normalize(segment.Source), "en").ShapedText;
            referenceByMaskedSource[OpusMtPlaceholderMasker.Mask(shaped, maskingGlossary).Input.TrimEnd('.')] = segment.ReferenceVi;
        }

        // 1. Local Opus-MT translator over deterministic fake native shim:
        //    Simulates untranslated passthrough on segment 5 and degeneration on segment 6 to prove 0% passthrough leakage.
        using FakePackRoot packs = FakePackRoot.All();
        var fakeNative = new FakeOpusMtNative
        {
            Transform = (_, line) =>
            {
                string trimmed = line.TrimEnd('.');
                if (string.Equals(trimmed, "what people are owed", StringComparison.OrdinalIgnoreCase))
                {
                    return line; // Simulated untranslated English passthrough -> must be rejected, never returned!
                }

                if (trimmed.Contains("multi-agent orchestration", StringComparison.OrdinalIgnoreCase))
                {
                    return "Đa đa chiều đa tỉ tỷ đa đa kích nhiều tổ hợp."; // Simulated degeneration -> must be rejected!
                }

                return referenceByMaskedSource.GetValueOrDefault(trimmed, "Bản dịch tiếng Việt tổng quát.");
            },
        };
        using var opusMt = new OpusMtTranslator(new OpusMtTranslatorOptions(packs.Root), () => fakeNative);
        EvalRunResult opusResult = await TranslationEvalHarness.EvaluateAsync("Opus-MT (local)", opusMt, dataset, ct);

        // 2. Remote MiniMax preset translator over a local 127.0.0.1 SSE mock server emitting <think> + reasoning_content.
        await using var server = new LoopbackTestServer((req, _) =>
        {
            using JsonDocument doc = JsonDocument.Parse(req.Body);
            string userMsg = doc.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!;
            string transcript = ExtractTranscriptBody(userMsg);
            string translated = referenceBySource.TryGetValue(transcript, out string? exact)
                ? exact
                : "Bản dịch phụ đề tiếng Việt.";

            int split = Math.Max(1, translated.Length / 2);
            string sse = string.Join(
                "\n\n",
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"reasoning_content\":\"checking context\",\"content\":\"<th\"}}]}",
                "data: {\"choices\":[{\"index\":0,\"delta\":{\"content\":\"ink>keep proper nouns</think>\"}}]}",
                $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{JsonSerializer.Serialize(translated[..split])}}}}}]}}",
                $"data: {{\"choices\":[{{\"index\":0,\"delta\":{{\"content\":{JsonSerializer.Serialize(translated[split..])}}}}}]}}",
                "data: [DONE]",
                string.Empty);

            return Task.FromResult(new TestHttpResponse(200, "OK", sse, ContentType: "text/event-stream; charset=utf-8"));
        });

        using var miniMaxMock = new OpenAiCompatibleTranslator(
            OpenAiCompatibleTranslatorOptions.CreateMiniMax(baseUrl: server.BaseUrl, model: "MiniMax-M3.1-Flash"));
        EvalRunResult remoteResult = await TranslationEvalHarness.EvaluateAsync("MiniMax-M3.1-Flash (SSE mock)", miniMaxMock, dataset, ct);

        // Verify Opus-MT metrics: 0% untranslated passthrough, rejected the 2 bad segments cleanly!
        Assert.Equal(30, opusResult.Summary.TotalSegments);
        Assert.Equal(28, opusResult.Summary.SuccessCount);
        Assert.Equal(2, opusResult.Summary.ValidationFailedCount);
        Assert.Equal(0.0, opusResult.Summary.PassthroughRate);
        Assert.Equal(0.0, opusResult.Summary.DegenerationRate);

        // Verify MiniMax streaming mock metrics: 30/30 success, 0% passthrough, 0 reasoning leaks, 100% proper nouns & TTFT recorded!
        Assert.Equal(30, remoteResult.Summary.TotalSegments);
        Assert.Equal(30, remoteResult.Summary.SuccessCount);
        Assert.Equal(0.0, remoteResult.Summary.PassthroughRate);
        Assert.Equal(0, remoteResult.Summary.ReasoningLeakCount);
        Assert.Equal(1.0, remoteResult.Summary.ProperNounPreservationRate);
        Assert.Equal(1.0, remoteResult.Summary.VietnameseDiacriticRate);
        Assert.NotNull(remoteResult.Summary.TtftP50Ms);
        Assert.NotNull(remoteResult.Summary.TtftP95Ms);
        Assert.All(remoteResult.Outcomes.Skip(25), outcome => Assert.InRange(outcome.Chunks.Count, 2, 3));
        Assert.All(opusResult.Outcomes.Skip(25), outcome => Assert.InRange(outcome.Chunks.Count, 2, 3));

        // Verify comparison report and LLM-judge prompt payload.
        string report = TranslationEvalHarness.FormatComparisonReport(opusResult, remoteResult);
        Assert.Contains("Opus-MT (local)", report, StringComparison.Ordinal);
        Assert.Contains("MiniMax-M3.1-Flash (SSE mock)", report, StringComparison.Ordinal);
        Assert.Contains("### Segment 1", report, StringComparison.Ordinal);
        Assert.Contains("### Segment 25", report, StringComparison.Ordinal);
        Assert.Contains("Proper-noun preservation", report, StringComparison.Ordinal);

        string judgePrompt = TranslationEvalHarness.BuildLlmJudgePrompt(dataset, opusResult, remoteResult);
        Assert.Contains("[1] (tool-intro)", judgePrompt, StringComparison.Ordinal);
        Assert.Contains("[25] (closing)", judgePrompt, StringComparison.Ordinal);
        Assert.Contains("proper_nouns", judgePrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("<think", judgePrompt, StringComparison.OrdinalIgnoreCase);

        string detailed = TranslationEvalHarness.FormatDetailedEvalReport(dataset, opusResult);
        Assert.Contains("## Ready-to-Score LLM-Judge Prompt", detailed, StringComparison.Ordinal);
        Assert.Contains("### Segment 1", detailed, StringComparison.Ordinal);
        Assert.Contains("### Segment 25", detailed, StringComparison.Ordinal);

        TestContext.Current.TestOutputHelper?.WriteLine(report);
    }

    [Fact]
    [Trait("Category", "LocalMt")]
    public async Task Eval_harness_runs_real_opus_mt_when_local_packs_and_native_shim_are_present()
    {
        string? root = Environment.GetEnvironmentVariable("SUBFLOAT_CT2_MODEL_DIR");
        string? native = Environment.GetEnvironmentVariable(OpusMtNative.LibraryPathEnvironmentVariable);
        bool nativeAvailable = !string.IsNullOrWhiteSpace(native)
            ? File.Exists(native)
            : File.Exists(Path.Combine(AppContext.BaseDirectory, OpusMtNative.LibraryFileName));

        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(Path.Combine(root, "opus-mt-en-vi")) || !nativeAvailable)
        {
            Assert.Skip("Local Opus-MT packs or native shim not available in this environment.");
        }

        EvalDataset dataset = TranslationEvalHarness.LoadDataset();
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(root));
        EvalRunResult result = await TranslationEvalHarness.EvaluateAsync("Opus-MT CTranslate2 int8 (real)", translator, dataset, TestContext.Current.CancellationToken);

        Assert.Equal(30, result.Summary.TotalSegments);
        Assert.Equal(0.0, result.Summary.PassthroughRate);
        Assert.Equal(0.0, result.Summary.DegenerationRate);
        string detailedReport = TranslationEvalHarness.FormatDetailedEvalReport(dataset, result);
        string? reportOutPath = Environment.GetEnvironmentVariable("SUBFLOAT_EVAL_REPORT_OUT");
        if (!string.IsNullOrWhiteSpace(reportOutPath))
        {
            string? dir = Path.GetDirectoryName(reportOutPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            File.WriteAllText(reportOutPath, detailedReport, System.Text.Encoding.UTF8);
        }

        TestContext.Current.TestOutputHelper?.WriteLine(detailedReport);
        Assert.True(result.Summary.ValidationFailedCount / (double)result.Summary.TotalSegments <= 0.05,
            $"{result.Summary.ValidationFailedCount} captions rejected");
        Assert.True(TermPreservationAcrossAllSegments(result) >= 0.90);
        EvalSegmentOutcome media = Assert.Single(result.Outcomes, static outcome => outcome.SegmentId == 23);
        Assert.Equal(TranslationStatus.Success, media.Status);
        Assert.Contains("FFmpeg", media.Output, StringComparison.Ordinal);
        Assert.Contains("PCM", media.Output, StringComparison.Ordinal);
        Assert.Contains("SubFloat", media.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("âm đạo", media.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FFrmprg", media.Output, StringComparison.OrdinalIgnoreCase);
    }

    private static double TermPreservationAcrossAllSegments(EvalRunResult result) =>
        result.Outcomes.Sum(static outcome => outcome.ProperNounsPreserved) /
            (double)result.Outcomes.Sum(static outcome => outcome.ProperNounsExpected);

    [Fact]
    [Trait("Category", "MiniMaxLive")]
    public async Task Live_MiniMax_meets_streaming_latency_and_quality_gates_when_a_key_is_supplied()
    {
        string? key = Environment.GetEnvironmentVariable("SUBFLOAT_MINIMAX_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            Assert.Skip("MiniMax live evaluation requires an API key.");
        }

        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.TranslationApiKey, new Secret(key));
        using var translator = new OpenAiCompatibleTranslator(OpenAiCompatibleTranslatorOptions.CreateMiniMax(maxRetries: 0), secrets);
        EvalDataset dataset = TranslationEvalHarness.LoadDataset();
        EvalRunResult result = await TranslationEvalHarness.EvaluateAsync("MiniMax (live)", translator, dataset,
            TestContext.Current.CancellationToken);
        TestContext.Current.TestOutputHelper?.WriteLine(TranslationEvalHarness.FormatDetailedEvalReport(dataset, result));
        Assert.Equal(dataset.Segments.Count, result.Summary.SuccessCount);
        Assert.True(TermPreservationAcrossAllSegments(result) >= 0.95);
        Assert.Equal(0, result.Summary.ReasoningLeakCount);
        Assert.Equal(0, result.Summary.PassthroughRate);
        Assert.InRange(Assert.IsType<double>(result.Summary.TtftP95Ms), 0, 800);
        Assert.InRange(result.Summary.LatencyP95Ms, 0, 1_500);
    }

    private static string ExtractTranscriptBody(string userMessage)
    {
        const string openTag = "<src>";
        const string closeTag = "</src>";
        int start = userMessage.IndexOf(openTag, StringComparison.Ordinal);
        if (start < 0)
        {
            return userMessage;
        }

        start += openTag.Length;
        int end = userMessage.IndexOf(closeTag, start, StringComparison.Ordinal);
        string raw = end < 0 ? userMessage[start..] : userMessage[start..end];
        return raw.Replace("&lt;", "<", StringComparison.Ordinal)
            .Replace("&gt;", ">", StringComparison.Ordinal)
            .Replace("&amp;", "&", StringComparison.Ordinal);
    }
}
