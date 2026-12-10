using System.Text;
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

    [Theory]
    [InlineData("1", true)]
    [InlineData("true", true)]
    [InlineData("TRUE", true)]
    [InlineData("yes", true)]
    [InlineData("0", false)]
    [InlineData("false", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void RequireLocalMt_flag_parsing_matches_strict_ci_semantics(string? value, bool expected)
    {
        Assert.Equal(expected, TranslationEvalHarness.IsTruthyFlag(value));
    }

    [Fact]
    public void Deterministic_rubric_scores_exact_reference_at_five_and_penalizes_failures_and_degeneration()
    {
        EvalRubricScores perfect = TranslationEvalHarness.ScoreSegmentRubric(
            source: "You can use FFmpeg to convert stereo audio to PCM for SubFloat.",
            referenceVi: "Bạn có thể dùng FFmpeg để chuyển âm thanh stereo sang PCM cho SubFloat.",
            status: TranslationStatus.Success,
            output: "Bạn có thể dùng FFmpeg để chuyển âm thanh stereo sang PCM cho SubFloat.",
            isPassthrough: false,
            isDegenerated: false,
            hasReasoningLeak: false,
            hasDiacritics: true,
            properNounsExpected: 3,
            properNounsPreserved: 3);
        Assert.Equal(5.0, perfect.Adequacy);
        Assert.Equal(5.0, perfect.Fluency);
        Assert.Equal(5.0, perfect.TechnicalTerms);
        Assert.Equal(5.0, perfect.Overall);

        EvalRubricScores rejected = TranslationEvalHarness.ScoreSegmentRubric(
            source: "what people are owed",
            referenceVi: "những gì mọi người xứng đáng được nhận",
            status: TranslationStatus.ValidationFailed,
            output: null,
            isPassthrough: false,
            isDegenerated: false,
            hasReasoningLeak: false,
            hasDiacritics: false,
            properNounsExpected: 0,
            properNounsPreserved: 0);
        Assert.Equal(0.0, rejected.Overall);

        EvalRubricScores passthrough = TranslationEvalHarness.ScoreSegmentRubric(
            source: "Docker Compose spins up PostgreSQL.",
            referenceVi: "Docker Compose khởi chạy PostgreSQL.",
            status: TranslationStatus.Success,
            output: "Docker Compose spins up PostgreSQL.",
            isPassthrough: true,
            isDegenerated: false,
            hasReasoningLeak: false,
            hasDiacritics: false,
            properNounsExpected: 2,
            properNounsPreserved: 2);
        Assert.True(passthrough.Adequacy < 2.0);
        Assert.True(passthrough.Fluency < 1.0);
        Assert.True(passthrough.Overall < 2.5);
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
            string normalized = OpusMtText.Normalize(segment.Source);
            AddReference(normalized, segment.ReferenceVi);

            // A short multi-sentence segment is decoded one sentence per batch line.
            string[] sources = Sentences(normalized);
            string[] references = Sentences(segment.ReferenceVi);
            if (sources.Length > 1 && sources.Length == references.Length)
            {
                for (int i = 0; i < sources.Length; i++)
                {
                    AddReference(sources[i], references[i]);
                }
            }

            // Multi-clause segments (speculative partial->final reuse or long >140-char splits) are decoded per clause;
            // map each clause to the matching clause of ReferenceVi (or a length-matched Vietnamese fallback preserving tokens/facts).
            string[]? clauses = OpusMtText.TrySplitSpeculativeClauses(normalized)
                ?? OpusMtText.TrySplitLongClauses(normalized);
            if (clauses is not null)
            {
                string[]? refClauses = SplitReferenceToMatch(segment.ReferenceVi, clauses);
                for (int i = 0; i < clauses.Length; i++)
                {
                    string clause = clauses[i];
                    string shaped = OpusMtText.ShapeSegment(clause, "en").ShapedText;
                    string masked = OpusMtPlaceholderMasker.Mask(shaped, maskingGlossary).Input;
                    string key = masked.TrimEnd('.');
                    if (referenceByMaskedSource.ContainsKey(key))
                    {
                        continue;
                    }

                    string candidate = refClauses is not null
                        ? refClauses[i]
                        : BuildClauseFallback(clause, masked);
                    // Preserve any placeholder tokens from this masked clause so MissingSourceToken never triggers.
                    var missingTokens = System.Text.RegularExpressions.Regex.Matches(masked, @"K\d+")
                        .Select(static m => m.Value)
                        .Where(t => !candidate.Contains(t, StringComparison.Ordinal))
                        .ToArray();
                    if (missingTokens.Length > 0)
                    {
                        candidate = $"{candidate.TrimEnd('.')} {string.Join(' ', missingTokens)}.";
                    }

                    referenceByMaskedSource[key] = candidate;
                }
            }
        }

        static string[]? SplitReferenceToMatch(string referenceVi, string[] sourceClauses)
        {
            if (sourceClauses.Length == 3)
            {
                int colon = referenceVi.IndexOf(':');
                int comma = colon >= 0 ? referenceVi.IndexOf(',', colon + 1) : -1;
                if (colon >= 10 && comma > colon + 10 && comma < referenceVi.Length - 10)
                {
                    return
                    [
                        referenceVi[..(colon + 1)].Trim(),
                        referenceVi[(colon + 1)..(comma + 1)].Trim(),
                        referenceVi[(comma + 1)..].Trim(),
                    ];
                }
            }

            if (sourceClauses.Length != 2)
            {
                return null;
            }

            char leadEnd = sourceClauses[0].TrimEnd() is { Length: > 0 } lead ? lead[^1] : '\0';
            if (leadEnd is ':' or ';' or ',')
            {
                int idx = referenceVi.IndexOf(leadEnd);
                if (idx >= 10 && idx < referenceVi.Length - 10)
                {
                    return [referenceVi[..(idx + 1)].Trim(), referenceVi[(idx + 1)..].Trim()];
                }
            }

            foreach (string marker in new[] { " mà ", " rồi ", " trước khi ", " và " })
            {
                int idx = referenceVi.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (idx >= 10 && idx < referenceVi.Length - 10)
                {
                    return [referenceVi[..idx].Trim(), referenceVi[idx..].Trim()];
                }
            }

            return null;
        }

        static string BuildClauseFallback(string clause, string masked)
        {
            string digitized = OpusMtFactGuard.DigitizeEnglishNumbers(clause) ?? clause;
            var tokens = System.Text.RegularExpressions.Regex.Matches(masked, @"K\d+")
                .Select(static m => m.Value)
                .Concat(System.Text.RegularExpressions.Regex.Matches(
                    digitized,
                    @"\b\d+(?:[.,]\d+)?(?:\s*(?:%|percent|megabytes?|gigabytes?|kilohertz|milliseconds?|seconds?|p|H\d))?\b",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    .Select(static m => m.Value
                        .Replace("percent", "%", StringComparison.OrdinalIgnoreCase)
                        .Replace("seconds", "giây", StringComparison.OrdinalIgnoreCase)
                        .Replace("second", "giây", StringComparison.OrdinalIgnoreCase)
                        .Replace("milliseconds", "mili giây", StringComparison.OrdinalIgnoreCase)
                        .Replace("megabytes", "megabyte", StringComparison.OrdinalIgnoreCase)
                        .Replace("gigabytes", "gigabyte", StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            string body = "Bản dịch mệnh đề tiếng Việt đầy đủ cho nội dung kỹ thuật đang nói trên màn hình";
            return tokens.Length > 0 ? $"{body} {string.Join(' ', tokens)}." : $"{body}.";
        }

        void AddReference(string source, string vietnamese)
        {
            string shaped = OpusMtText.ShapeSegment(source, "en").ShapedText;
            referenceByMaskedSource[OpusMtPlaceholderMasker.Mask(shaped, maskingGlossary).Input.TrimEnd('.')] = vietnamese;
        }

        static string[] Sentences(string text)
        {
            var sentences = new List<string>();
            for (int start = 0; start < text.Length;)
            {
                int end = OpusMtText.FindInnerSentenceEnd(text, start);
                sentences.Add(text[start..end].Trim());
                start = end;
            }

            return [.. sentences];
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
        Assert.True(opusResult.Summary.LatencyMaxMs >= opusResult.Summary.LatencyP95Ms);
        Assert.Equal(5, opusResult.Summary.ChunkedRefinement.ChunkedSegmentCount);
        Assert.Equal(10, opusResult.Summary.ChunkedRefinement.TotalChunksEvaluated);
        Assert.Equal(10, opusResult.Summary.ChunkedRefinement.ChunkSuccessCount);
        Assert.Equal(5, opusResult.Summary.ChunkedRefinement.RefinementSuccessCount);

        // Verify MiniMax streaming mock metrics: 30/30 success, 0% passthrough, 0 reasoning leaks, 100% proper nouns, >= 4.0/5 rubric & TTFT recorded!
        Assert.Equal(30, remoteResult.Summary.TotalSegments);
        Assert.Equal(30, remoteResult.Summary.SuccessCount);
        Assert.Equal(0.0, remoteResult.Summary.PassthroughRate);
        Assert.Equal(0, remoteResult.Summary.ReasoningLeakCount);
        Assert.Equal(1.0, remoteResult.Summary.ProperNounPreservationRate);
        Assert.Equal(1.0, remoteResult.Summary.ProperNounPreservationAllSegmentsRate);
        Assert.Equal(1.0, remoteResult.Summary.VietnameseDiacriticRate);
        Assert.True(remoteResult.Summary.Rubric.Overall >= 4.0, $"Expected rubric >= 4.0, got {remoteResult.Summary.Rubric.Overall:F2}.");
        Assert.NotNull(remoteResult.Summary.TtftP50Ms);
        Assert.NotNull(remoteResult.Summary.TtftP95Ms);
        Assert.Equal(5, remoteResult.Summary.ChunkedRefinement.ChunkedSegmentCount);
        Assert.Equal(5, remoteResult.Summary.ChunkedRefinement.RefinementSuccessCount);
        Assert.All(remoteResult.Outcomes.Skip(25), outcome => Assert.InRange(outcome.Chunks.Count, 2, 3));
        Assert.All(opusResult.Outcomes.Skip(25), outcome => Assert.InRange(outcome.Chunks.Count, 2, 3));

        // Verify comparison report, detailed report, structured JSON, and LLM-judge prompt payload.
        string report = TranslationEvalHarness.FormatComparisonReport(opusResult, remoteResult);
        Assert.Contains("30 Segments", report, StringComparison.Ordinal);
        Assert.Contains("Opus-MT (local)", report, StringComparison.Ordinal);
        Assert.Contains("MiniMax-M3.1-Flash (SSE mock)", report, StringComparison.Ordinal);
        Assert.Contains("### Segment 1", report, StringComparison.Ordinal);
        Assert.Contains("### Segment 30", report, StringComparison.Ordinal);
        Assert.Contains("Proper-noun preservation", report, StringComparison.Ordinal);
        Assert.Contains("Deterministic rubric", report, StringComparison.Ordinal);

        string judgePrompt = TranslationEvalHarness.BuildLlmJudgePrompt(dataset, opusResult, remoteResult);
        Assert.Contains("[1] (tool-intro)", judgePrompt, StringComparison.Ordinal);
        Assert.Contains("[30] (video-transition)", judgePrompt, StringComparison.Ordinal);
        Assert.Contains("proper_nouns", judgePrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("<think", judgePrompt, StringComparison.OrdinalIgnoreCase);

        string detailed = TranslationEvalHarness.FormatDetailedEvalReport(dataset, opusResult);
        Assert.Contains("## Ready-to-Score LLM-Judge Prompt", detailed, StringComparison.Ordinal);
        Assert.Contains("Chunked-sentence refinement", detailed, StringComparison.Ordinal);
        Assert.Contains("Deterministic rubric", detailed, StringComparison.Ordinal);
        Assert.Contains("### Segment 1", detailed, StringComparison.Ordinal);
        Assert.Contains("### Segment 30", detailed, StringComparison.Ordinal);

        string jsonReport = TranslationEvalHarness.FormatJsonReport(dataset, remoteResult);
        using JsonDocument parsed = JsonDocument.Parse(jsonReport);
        JsonElement summary = parsed.RootElement.GetProperty("summary");
        Assert.Equal(30, summary.GetProperty("totalSegments").GetInt32());
        Assert.Equal(30, summary.GetProperty("successCount").GetInt32());
        Assert.Equal(0, summary.GetProperty("reasoningLeakCount").GetInt32());
        Assert.True(summary.GetProperty("rubric").GetProperty("overall").GetDouble() >= 4.0);
        Assert.Equal(5, summary.GetProperty("chunkedRefinement").GetProperty("chunkedSegmentCount").GetInt32());
        Assert.Equal(30, parsed.RootElement.GetProperty("outcomes").GetArrayLength());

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
            string reason = $"Local Opus-MT packs or native shim not available in this environment (SUBFLOAT_CT2_MODEL_DIR='{root ?? "<unset>"}', nativeAvailable={nativeAvailable}).";
            if (TranslationEvalHarness.IsTruthyFlag(Environment.GetEnvironmentVariable(TranslationEvalHarness.RequireLocalMtEnvVar)))
            {
                Assert.Fail($"{TranslationEvalHarness.RequireLocalMtEnvVar} is enabled: {reason}");
            }

            Assert.Skip(reason);
        }

        EvalDataset dataset = TranslationEvalHarness.LoadDataset();
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(root));
        EvalRunResult result = await TranslationEvalHarness.EvaluateAsync("Opus-MT CTranslate2 int8 (real)", translator, dataset, TestContext.Current.CancellationToken);

        // The default prefers the Standard pack whenever it is installed, as the app does on 8 GB or more.
        if (Directory.Exists(Path.Combine(root, "opus-mt-tc-big-en-vi")))
        {
            Assert.Contains("opus-mt-tc-big-en-vi", translator.LoadedPackIds);
        }

        string detailedReport = TranslationEvalHarness.FormatDetailedEvalReport(dataset, result);
        WriteOptionalArtifact(Environment.GetEnvironmentVariable(TranslationEvalHarness.ReportOutEnvVar), detailedReport);
        WriteOptionalArtifact(
            Environment.GetEnvironmentVariable(TranslationEvalHarness.JsonOutEnvVar),
            TranslationEvalHarness.FormatJsonReport(dataset, result));

        TestContext.Current.TestOutputHelper?.WriteLine(detailedReport);

        Assert.Equal(30, result.Summary.TotalSegments);
        Assert.Equal(0.0, result.Summary.PassthroughRate);
        Assert.Equal(0.0, result.Summary.DegenerationRate);
        Assert.Equal(0, result.Summary.ReasoningLeakCount);
        Assert.True(
            result.Summary.ValidationFailedCount / (double)result.Summary.TotalSegments <= 0.05,
            $"{result.Summary.ValidationFailedCount} captions rejected");
        Assert.True(
            result.Summary.ProperNounPreservationAllSegmentsRate >= 0.90,
            $"Proper-noun preservation across all 30 segments {result.Summary.ProperNounPreservationAllSegmentsRate:P2} < 90%.");
        EvalSegmentOutcome media = Assert.Single(result.Outcomes, static outcome => outcome.SegmentId == 23);
        Assert.Equal(TranslationStatus.Success, media.Status);
        Assert.Contains("FFmpeg", media.Output, StringComparison.Ordinal);
        Assert.Contains("PCM", media.Output, StringComparison.Ordinal);
        Assert.Contains("SubFloat", media.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("âm đạo", media.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FFrmprg", media.Output, StringComparison.OrdinalIgnoreCase);
    }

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

        string detailedReport = TranslationEvalHarness.FormatDetailedEvalReport(dataset, result);
        WriteOptionalArtifact(Environment.GetEnvironmentVariable(TranslationEvalHarness.ReportOutEnvVar), detailedReport);
        WriteOptionalArtifact(
            Environment.GetEnvironmentVariable(TranslationEvalHarness.JsonOutEnvVar),
            TranslationEvalHarness.FormatJsonReport(dataset, result));
        TestContext.Current.TestOutputHelper?.WriteLine(detailedReport);

        Assert.Equal(dataset.Segments.Count, result.Summary.SuccessCount);
        Assert.True(result.Summary.ProperNounPreservationAllSegmentsRate >= 0.95);
        Assert.Equal(0, result.Summary.ReasoningLeakCount);
        Assert.Equal(0, result.Summary.PassthroughRate);
        Assert.True(
            result.Summary.Rubric.Overall >= 4.0,
            $"Live MiniMax deterministic rubric overall {result.Summary.Rubric.Overall:F2}/5 < 4.0/5.");
        Assert.InRange(Assert.IsType<double>(result.Summary.TtftP95Ms), 0, 800);
        Assert.InRange(result.Summary.LatencyP95Ms, 0, 1_500);
    }

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static void WriteOptionalArtifact(string? path, string content)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, content, Utf8NoBom);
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
