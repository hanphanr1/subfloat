using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Translation.Local;

namespace SubFloat.Engines.Tests.Translation.Eval;

internal sealed class EvalDataset
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; set; }

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("sourceLanguage")]
    public string SourceLanguage { get; set; } = "en";

    [JsonPropertyName("targetLanguage")]
    public string TargetLanguage { get; set; } = "vi";

    [JsonPropertyName("provenance")]
    public string Provenance { get; set; } = string.Empty;

    [JsonPropertyName("glossary")]
    public List<EvalGlossaryEntry> Glossary { get; set; } = [];

    [JsonPropertyName("segments")]
    public List<EvalSegment> Segments { get; set; } = [];

    public Glossary BuildGlossary()
    {
        if (Glossary.Count == 0)
        {
            return Core.Translation.Primitives.Glossary.Empty;
        }

        var terms = new List<GlossaryTerm>(Glossary.Count);
        foreach (EvalGlossaryEntry entry in Glossary)
        {
            if (!string.IsNullOrWhiteSpace(entry.Source) && !string.IsNullOrWhiteSpace(entry.Target))
            {
                terms.Add(new GlossaryTerm(entry.Source, entry.Target));
            }
        }

        return Core.Translation.Primitives.Glossary.Create(terms);
    }
}

internal sealed class EvalGlossaryEntry
{
    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("target")]
    public string Target { get; set; } = string.Empty;
}

internal sealed class EvalSegment
{
    [JsonPropertyName("id")]
    public int Id { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = string.Empty;

    [JsonPropertyName("contextGroup")]
    public string ContextGroup { get; set; } = string.Empty;

    [JsonPropertyName("source")]
    public string Source { get; set; } = string.Empty;

    [JsonPropertyName("referenceVi")]
    public string ReferenceVi { get; set; } = string.Empty;

    [JsonPropertyName("properNouns")]
    public List<string> ProperNouns { get; set; } = [];

    [JsonPropertyName("chunks")]
    public List<string> Chunks { get; set; } = [];
}

internal sealed record EvalChunkOutcome(string Source, TranslationStatus Status, string? Output, double LatencyMs, double? TtftMs);

internal sealed record EvalRubricScores(
    double Adequacy,
    double Fluency,
    double TechnicalTerms,
    double Overall);

internal sealed record EvalChunkedRefinementSummary(
    int ChunkedSegmentCount,
    int TotalChunksEvaluated,
    int ChunkSuccessCount,
    int RefinementSuccessCount,
    double ChunkLatencyP50Ms,
    double ChunkLatencyP95Ms);

internal sealed record EvalSegmentOutcome(
    int SegmentId,
    string Source,
    string ReferenceVi,
    TranslationStatus Status,
    string? Output,
    double LatencyMs,
    double? TtftMs,
    bool IsPassthrough,
    bool IsDegenerated,
    bool HasReasoningLeak,
    bool HasVietnameseDiacritics,
    int ProperNounsExpected,
    int ProperNounsPreserved,
    IReadOnlyList<EvalChunkOutcome> Chunks,
    EvalRubricScores Rubric);

internal sealed record EvalSummary(
    string SystemName,
    int TotalSegments,
    int SuccessCount,
    int ValidationFailedCount,
    int UnavailableCount,
    double PassthroughRate,
    double DegenerationRate,
    int ReasoningLeakCount,
    double ProperNounPreservationRate,
    double ProperNounPreservationAllSegmentsRate,
    double VietnameseDiacriticRate,
    double LatencyP50Ms,
    double LatencyP95Ms,
    double LatencyMaxMs,
    double? TtftP50Ms,
    double? TtftP95Ms,
    EvalChunkedRefinementSummary ChunkedRefinement,
    EvalRubricScores Rubric);

internal sealed record EvalRunResult(EvalSummary Summary, IReadOnlyList<EvalSegmentOutcome> Outcomes);

internal sealed record EvalJsonReport(
    DateTimeOffset GeneratedAtUtc,
    string DatasetName,
    string SourceLanguage,
    string TargetLanguage,
    EvalSummary Summary,
    IReadOnlyList<EvalSegmentOutcome> Outcomes);

/// <summary>
/// Deterministic automated evaluation harness for comparing local Opus-MT against OpenAI-compatible LLM
/// translators across the 30-segment en-&gt;vi developer/tech-video benchmark (including 5 chunked-sentence
/// refinement segments). Computes TTFT, p50/p95/max latency, passthrough/degeneration rates, proper-noun
/// preservation, deterministic 0-5 rubric scores, and emits structured JSON, Markdown, and LLM-judge payloads.
/// </summary>
internal static class TranslationEvalHarness
{
    public const string RequireLocalMtEnvVar = "SUBFLOAT_REQUIRE_LOCAL_MT";
    public const string ReportOutEnvVar = "SUBFLOAT_EVAL_REPORT_OUT";
    public const string JsonOutEnvVar = "SUBFLOAT_EVAL_JSON_OUT";

    private const int RollingContextLimit = 3;

    private static readonly JsonSerializerOptions ReportJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    public static bool IsTruthyFlag(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (string.Equals(value.Trim(), "1", StringComparison.Ordinal)
            || string.Equals(value.Trim(), "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "yes", StringComparison.OrdinalIgnoreCase));

    public static string LocateFixturePath()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current is not null)
        {
            string candidate = Path.Combine(current.FullName, "tests", "fixtures", "eval", "en-vi-tech-youtube-eval.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            current = current.Parent;
        }

        throw new FileNotFoundException("Could not locate tests/fixtures/eval/en-vi-tech-youtube-eval.json from test base directory.");
    }

    public static EvalDataset LoadDataset(string? path = null)
    {
        string filePath = path ?? LocateFixturePath();
        string json = File.ReadAllText(filePath, Encoding.UTF8);
        return JsonSerializer.Deserialize<EvalDataset>(json)
            ?? throw new InvalidOperationException("Failed to deserialize evaluation dataset.");
    }

    public static async Task<EvalRunResult> EvaluateAsync(
        string systemName,
        ITranslator translator,
        EvalDataset dataset,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(systemName);
        ArgumentNullException.ThrowIfNull(translator);
        ArgumentNullException.ThrowIfNull(dataset);

        Glossary glossary = dataset.BuildGlossary();
        var outcomes = new List<EvalSegmentOutcome>(dataset.Segments.Count);
        var rollingContext = new Queue<string>(RollingContextLimit);
        var rollingPairs = new Queue<TranslationContextPair>(RollingContextLimit);
        string? activeGroup = null;

        foreach (EvalSegment segment in dataset.Segments)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.Equals(segment.ContextGroup, "standalone", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(segment.ContextGroup, activeGroup, StringComparison.OrdinalIgnoreCase))
            {
                rollingContext.Clear();
                rollingPairs.Clear();
                activeGroup = segment.ContextGroup;
            }

            string[] contextSnapshot = [.. rollingContext];
            TranslationContextPair[] pairSnapshot = [.. rollingPairs];
            var chunkOutcomes = new EvalChunkOutcome[segment.Chunks.Count];
            for (int index = 0; index < segment.Chunks.Count; index++)
            {
                string chunk = segment.Chunks[index];
                var chunkRequest = new TranslationRequest(chunk, dataset.SourceLanguage, dataset.TargetLanguage,
                    contextSnapshot, glossary, isPartial: true, contextPairs: pairSnapshot);
                var partial = await TranslateTimedAsync(translator, chunkRequest, cancellationToken).ConfigureAwait(false);
                chunkOutcomes[index] = new EvalChunkOutcome(chunk, partial.Result.Status, partial.Result.Text, partial.Latency, partial.Ttft);
            }

            var request = new TranslationRequest(segment.Source, dataset.SourceLanguage, dataset.TargetLanguage,
                contextSnapshot, glossary, contextPairs: pairSnapshot, isRefinement: segment.Chunks.Count >= 2);
            (TranslationResult result, double latencyMs, double? ttftMs) =
                await TranslateTimedAsync(translator, request, cancellationToken).ConfigureAwait(false);
            string? output = result.IsSuccess ? result.Text : null;

            bool isPassthrough = false;
            bool isDegenerated = false;
            bool hasReasoningLeak = false;
            bool hasDiacritics = false;
            int preservedNouns = 0;

            if (output is not null)
            {
                OpusMtDegenerationReason reason = OpusMtDegenerationGuard.Detect(
                    segment.Source,
                    output,
                    dataset.SourceLanguage,
                    dataset.TargetLanguage);
                isPassthrough = reason == OpusMtDegenerationReason.UntranslatedSourcePassthrough
                    || string.Equals(output.Trim(), segment.Source.Trim(), StringComparison.OrdinalIgnoreCase);
                isDegenerated = reason != OpusMtDegenerationReason.None && !isPassthrough;
                hasReasoningLeak = ContainsReasoningLeak(output);
                hasDiacritics = OpusMtDegenerationGuard.HasVietnameseDiacritic(output);

                foreach (string noun in segment.ProperNouns)
                {
                    if (output.Contains(noun, StringComparison.OrdinalIgnoreCase))
                    {
                        preservedNouns++;
                    }
                }
            }

            EvalRubricScores rubric = ScoreSegmentRubric(
                segment.Source,
                segment.ReferenceVi,
                result.Status,
                output,
                isPassthrough,
                isDegenerated,
                hasReasoningLeak,
                hasDiacritics,
                segment.ProperNouns.Count,
                preservedNouns);

            outcomes.Add(new EvalSegmentOutcome(
                segment.Id,
                segment.Source,
                segment.ReferenceVi,
                result.Status,
                output,
                latencyMs,
                ttftMs,
                isPassthrough,
                isDegenerated,
                hasReasoningLeak,
                hasDiacritics,
                segment.ProperNouns.Count,
                preservedNouns,
                chunkOutcomes,
                rubric));

            if (!string.Equals(segment.ContextGroup, "standalone", StringComparison.OrdinalIgnoreCase))
            {
                if (rollingContext.Count >= RollingContextLimit)
                {
                    rollingContext.Dequeue();
                }

                rollingContext.Enqueue(segment.Source);
                if (output is not null)
                {
                    if (rollingPairs.Count == RollingContextLimit)
                    {
                        rollingPairs.Dequeue();
                    }

                    rollingPairs.Enqueue(new TranslationContextPair(segment.Source, output));
                }
            }
        }

        return new EvalRunResult(Summarize(systemName, outcomes), outcomes);
    }

    public static string FormatJsonReport(EvalDataset dataset, EvalRunResult result)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(result);

        var payload = new EvalJsonReport(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            DatasetName: dataset.Name,
            SourceLanguage: dataset.SourceLanguage,
            TargetLanguage: dataset.TargetLanguage,
            Summary: result.Summary,
            Outcomes: result.Outcomes);
        return JsonSerializer.Serialize(payload, ReportJsonOptions) + "\n";
    }

    private static async Task<(TranslationResult Result, double Latency, double? Ttft)> TranslateTimedAsync(
        ITranslator translator, TranslationRequest request, CancellationToken cancellationToken)
    {
        long started = Stopwatch.GetTimestamp();
        double? ttft = null;
        TranslationResult result;
        if (translator is IStreamingTranslator { SupportsStreaming: true } streaming)
        {
            result = await streaming.TranslateStreamingAsync(request, chunk =>
            {
                if (ttft is null && !chunk.IsCompleted && !chunk.IsRetraction && !string.IsNullOrWhiteSpace(chunk.Delta))
                {
                    ttft = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            result = await translator.TranslateAsync(request, cancellationToken).ConfigureAwait(false);
        }

        return (result, Stopwatch.GetElapsedTime(started).TotalMilliseconds, ttft);
    }

    public static string FormatComparisonReport(EvalRunResult baseline, EvalRunResult candidate)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(candidate);

        var sb = new StringBuilder(4_096);
        sb.AppendLine(CultureInfo.InvariantCulture, $"# En -> Vi Tech-Video Translation Evaluation Report ({baseline.Summary.TotalSegments} Segments)");
        sb.AppendLine();
        sb.AppendLine("| Metric | " + baseline.Summary.SystemName + " | " + candidate.Summary.SystemName + " |");
        sb.AppendLine("|---|---:|---:|");
        AppendRow(sb, "Success", $"{baseline.Summary.SuccessCount}/{baseline.Summary.TotalSegments}", $"{candidate.Summary.SuccessCount}/{candidate.Summary.TotalSegments}");
        AppendRow(sb, "Passthrough rate", FormatPercent(baseline.Summary.PassthroughRate), FormatPercent(candidate.Summary.PassthroughRate));
        AppendRow(sb, "Degeneration rate", FormatPercent(baseline.Summary.DegenerationRate), FormatPercent(candidate.Summary.DegenerationRate));
        AppendRow(sb, "Reasoning leaks", baseline.Summary.ReasoningLeakCount.ToString(CultureInfo.InvariantCulture), candidate.Summary.ReasoningLeakCount.ToString(CultureInfo.InvariantCulture));
        AppendRow(sb, "Proper-noun preservation", FormatPercent(baseline.Summary.ProperNounPreservationRate), FormatPercent(candidate.Summary.ProperNounPreservationRate));
        AppendRow(sb, "Vietnamese diacritics", FormatPercent(baseline.Summary.VietnameseDiacriticRate), FormatPercent(candidate.Summary.VietnameseDiacriticRate));
        AppendRow(sb, "Deterministic rubric (Adeq / Flu / Terms / Overall)", FormatRubric(baseline.Summary.Rubric), FormatRubric(candidate.Summary.Rubric));
        AppendRow(sb, "TTFT p50 / p95 (ms)", FormatOptionalPair(baseline.Summary.TtftP50Ms, baseline.Summary.TtftP95Ms), FormatOptionalPair(candidate.Summary.TtftP50Ms, candidate.Summary.TtftP95Ms));
        AppendRow(sb, "Latency p50 / p95 / max (ms)", FormatTriple(baseline.Summary.LatencyP50Ms, baseline.Summary.LatencyP95Ms, baseline.Summary.LatencyMaxMs), FormatTriple(candidate.Summary.LatencyP50Ms, candidate.Summary.LatencyP95Ms, candidate.Summary.LatencyMaxMs));
        sb.AppendLine();
        sb.AppendLine("## Per-segment outputs");
        sb.AppendLine();

        for (int i = 0; i < baseline.Outcomes.Count && i < candidate.Outcomes.Count; i++)
        {
            EvalSegmentOutcome a = baseline.Outcomes[i];
            EvalSegmentOutcome b = candidate.Outcomes[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"### Segment {a.SegmentId}");
            sb.AppendLine($"- Source: {a.Source}");
            sb.AppendLine($"- Reference (vi): {a.ReferenceVi}");
            sb.AppendLine($"- {baseline.Summary.SystemName}: {(a.Output ?? $"[{a.Status}]")}");
            sb.AppendLine($"- {candidate.Summary.SystemName}: {(b.Output ?? $"[{b.Status}]")}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds a deterministic, blind A/B LLM-judge prompt payload for scoring translation quality across all segments.
    /// </summary>
    public static string BuildLlmJudgePrompt(EvalDataset dataset, EvalRunResult systemA, EvalRunResult systemB)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(systemA);
        ArgumentNullException.ThrowIfNull(systemB);

        var sb = new StringBuilder(8_192);
        sb.AppendLine("You are an impartial bilingual English-to-Vietnamese subtitle quality evaluator.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Evaluate System A and System B across all {dataset.Segments.Count} developer/tech-video segments below against the English source and reference Vietnamese.");
        sb.AppendLine();
        sb.AppendLine("Score each system from 1 to 5 on:");
        sb.AppendLine("1. accuracy: faithful meaning without hallucinations, omissions, or untranslated English passthrough.");
        sb.AppendLine("2. fluency: natural spoken Vietnamese suitable for live video subtitles (no robotic literal phrasing).");
        sb.AppendLine("3. proper_nouns: product names, libraries, and technical identifiers preserved accurately.");
        sb.AppendLine("4. conciseness: crisp single-line subtitle length with zero meta-commentary or reasoning leakage.");
        sb.AppendLine();
        sb.AppendLine("Return strict JSON matching:");
        sb.AppendLine("""{"segments":[{"id":1,"systemA":{"accuracy":5,"fluency":5,"proper_nouns":5,"conciseness":5},"systemB":{"accuracy":5,"fluency":5,"proper_nouns":5,"conciseness":5},"winner":"A|B|tie","note":"short reason"}],"overall":{"winner":"A|B|tie","summary":"..."}}""");
        sb.AppendLine();
        sb.AppendLine("Segments:");

        for (int i = 0; i < dataset.Segments.Count; i++)
        {
            EvalSegment seg = dataset.Segments[i];
            EvalSegmentOutcome outA = systemA.Outcomes[i];
            EvalSegmentOutcome outB = systemB.Outcomes[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{seg.Id}] ({seg.Category})");
            sb.AppendLine($"  source_en: {seg.Source}");
            sb.AppendLine($"  reference_vi: {seg.ReferenceVi}");
            sb.AppendLine($"  system_a: {outA.Output ?? $"<{outA.Status}>"}");
            sb.AppendLine($"  system_b: {outB.Output ?? $"<{outB.Status}>"}");
        }

        return sb.ToString();
    }

    /// <summary>
    /// Formats a detailed single-system evaluation report (summary metrics, deterministic 0-5 rubric breakdown,
    /// chunked-sentence refinement metrics, per-segment table with latencies and outputs, and LLM-judge prompt).
    /// </summary>
    public static string FormatDetailedEvalReport(EvalDataset dataset, EvalRunResult result)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(result);

        var sb = new StringBuilder(8_192);
        EvalSummary s = result.Summary;
        int passthroughCount = result.Outcomes.Count(o => o.Status == TranslationStatus.Success && o.IsPassthrough);
        int degenerationCount = result.Outcomes.Count(o => o.Status == TranslationStatus.Success && o.IsDegenerated);
        int totalExpectedNouns = result.Outcomes.Where(o => o.Status == TranslationStatus.Success).Sum(o => o.ProperNounsExpected);
        int totalPreservedNouns = result.Outcomes.Where(o => o.Status == TranslationStatus.Success).Sum(o => o.ProperNounsPreserved);
        int allExpectedNouns = result.Outcomes.Sum(o => o.ProperNounsExpected);
        int allPreservedNouns = result.Outcomes.Sum(o => o.ProperNounsPreserved);
        int diacriticCount = result.Outcomes.Count(o => o.Status == TranslationStatus.Success && o.HasVietnameseDiacritics);

        sb.AppendLine(CultureInfo.InvariantCulture, $"# En -> Vi Tech-Speech Translation Evaluation Report — {s.SystemName} ({s.TotalSegments} Segments)");
        sb.AppendLine();
        sb.AppendLine("## Summary Metrics");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("|---|---:|");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Total segments | {s.TotalSegments} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Success | {s.SuccessCount}/{s.TotalSegments} ({FormatPercent((double)s.SuccessCount / Math.Max(1, s.TotalSegments))}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| ValidationFailed (caught by guard) | {s.ValidationFailedCount}/{s.TotalSegments} ({FormatPercent((double)s.ValidationFailedCount / Math.Max(1, s.TotalSegments))}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Unavailable | {s.UnavailableCount}/{s.TotalSegments} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Passthrough (on succeeded outputs) | {passthroughCount}/{s.SuccessCount} ({FormatPercent(s.PassthroughRate)}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Degeneration (on succeeded outputs) | {degenerationCount}/{s.SuccessCount} ({FormatPercent(s.DegenerationRate)}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Reasoning leaks | {s.ReasoningLeakCount} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Proper-noun preservation (on succeeded) | {totalPreservedNouns}/{totalExpectedNouns} ({FormatPercent(s.ProperNounPreservationRate)}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Proper-noun preservation (all {s.TotalSegments} segments) | {allPreservedNouns}/{allExpectedNouns} ({FormatPercent(s.ProperNounPreservationAllSegmentsRate)}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Vietnamese diacritics (on succeeded) | {diacriticCount}/{s.SuccessCount} ({FormatPercent(s.VietnameseDiacriticRate)}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Latency p50 / p95 / max (ms) | {FormatTriple(s.LatencyP50Ms, s.LatencyP95Ms, s.LatencyMaxMs)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| TTFT p50 / p95 (ms) | {FormatOptionalPair(s.TtftP50Ms, s.TtftP95Ms)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Chunked-sentence refinement (segs / chunks ok / refined ok) | {s.ChunkedRefinement.ChunkedSegmentCount} / {s.ChunkedRefinement.ChunkSuccessCount}/{s.ChunkedRefinement.TotalChunksEvaluated} / {s.ChunkedRefinement.RefinementSuccessCount}/{s.ChunkedRefinement.ChunkedSegmentCount} (chunk p50/p95: {FormatPair(s.ChunkedRefinement.ChunkLatencyP50Ms, s.ChunkedRefinement.ChunkLatencyP95Ms)} ms) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Deterministic rubric (0-5: Adequacy / Fluency / Tech Terms / Overall) | {FormatRubric(s.Rubric)} |");
        sb.AppendLine();
        sb.AppendLine("## Per-Segment Real Outputs");
        sb.AppendLine();
        sb.AppendLine("| # | Category | Status | Latency (ms) | Nouns | Rubric (0-5) | Output |");
        sb.AppendLine("|---:|---|---|---:|---:|---:|---|");

        for (int i = 0; i < result.Outcomes.Count && i < dataset.Segments.Count; i++)
        {
            EvalSegment seg = dataset.Segments[i];
            EvalSegmentOutcome o = result.Outcomes[i];
            string cellOutput = (o.Output ?? $"[{o.Status}]").Replace("|", "\\|", StringComparison.Ordinal);
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {o.SegmentId} | {seg.Category} | {o.Status} | {o.LatencyMs:F1} | {o.ProperNounsPreserved}/{o.ProperNounsExpected} | {o.Rubric.Overall:F2} | {cellOutput} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Detailed Side-by-Side Comparison (Source vs Reference vs Real Output)");
        sb.AppendLine();

        for (int i = 0; i < result.Outcomes.Count && i < dataset.Segments.Count; i++)
        {
            EvalSegment seg = dataset.Segments[i];
            EvalSegmentOutcome o = result.Outcomes[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"### Segment {o.SegmentId} (`{seg.Category}`, `{o.Status}`, `{o.LatencyMs:F1} ms`, rubric `{o.Rubric.Overall:F2}/5`)");
            sb.AppendLine($"- **Source (en):** {o.Source}");
            sb.AppendLine($"- **Reference (vi):** {o.ReferenceVi}");
            sb.AppendLine($"- **{s.SystemName}:** {(o.Output ?? $"[{o.Status}]")}");
            foreach (EvalChunkOutcome chunk in o.Chunks)
            {
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"- **Live chunk ({chunk.LatencyMs:F1} ms)** {chunk.Source} → {chunk.Output ?? $"[{chunk.Status}]"}");
            }

            sb.AppendLine();
        }

        sb.AppendLine("## Ready-to-Score LLM-Judge Prompt");
        sb.AppendLine();
        sb.AppendLine("```text");
        sb.AppendLine("You are an impartial bilingual English-to-Vietnamese subtitle quality evaluator.");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Score the candidate across all {s.TotalSegments} developer and tech-video segments against the English source and Vietnamese reference.");
        sb.AppendLine();
        sb.AppendLine("Score each segment from 1 to 5 on:");
        sb.AppendLine("1. accuracy: faithful meaning without hallucinations, omissions, or untranslated English passthrough.");
        sb.AppendLine("2. fluency: natural spoken Vietnamese suitable for live video subtitles (no robotic literal phrasing).");
        sb.AppendLine("3. proper_nouns: product names, libraries, and technical identifiers preserved accurately.");
        sb.AppendLine("4. conciseness: crisp single-line subtitle length with zero meta-commentary or reasoning leakage.");
        sb.AppendLine("(Score <ValidationFailed> or <Unavailable> segments as accuracy=1, fluency=1, conciseness=1 and note guard rejection.)");
        sb.AppendLine();
        sb.AppendLine("Return strict JSON matching:");
        sb.AppendLine("""{"segments":[{"id":1,"accuracy":5,"fluency":5,"proper_nouns":5,"conciseness":5,"note":"short reason"}],"overall":{"mean_accuracy":0.0,"mean_fluency":0.0,"mean_proper_nouns":0.0,"mean_conciseness":0.0,"summary":"..."}}""");
        sb.AppendLine();
        sb.AppendLine("Segments:");

        for (int i = 0; i < dataset.Segments.Count && i < result.Outcomes.Count; i++)
        {
            EvalSegment seg = dataset.Segments[i];
            EvalSegmentOutcome o = result.Outcomes[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"[{seg.Id}] ({seg.Category})");
            sb.AppendLine($"  source_en: {seg.Source}");
            sb.AppendLine($"  reference_vi: {seg.ReferenceVi}");
            sb.AppendLine($"  candidate_vi: {o.Output ?? $"<{o.Status}>"}");
        }

        sb.AppendLine("```");
        return sb.ToString();
    }

    internal static EvalRubricScores ScoreSegmentRubric(
        string source,
        string referenceVi,
        TranslationStatus status,
        string? output,
        bool isPassthrough,
        bool isDegenerated,
        bool hasReasoningLeak,
        bool hasDiacritics,
        int properNounsExpected,
        int properNounsPreserved)
    {
        if (status != TranslationStatus.Success || string.IsNullOrWhiteSpace(output))
        {
            return new EvalRubricScores(0.0, 0.0, 0.0, 0.0);
        }

        double tokenF1 = ComputeTokenF1(referenceVi, output);
        double lengthRatio = source.Length == 0 ? 1.0 : (double)output.Length / source.Length;

        // Adequacy (0..5): rewards semantic/lexical alignment with reference Vietnamese and penalizes passthrough/degeneration/leaks.
        double adequacy = 1.5 + (3.5 * Math.Min(1.0, tokenF1 / 0.70));
        if (isPassthrough)
        {
            adequacy -= 4.0;
        }

        if (isDegenerated)
        {
            adequacy -= 3.5;
        }

        if (hasReasoningLeak)
        {
            adequacy -= 2.0;
        }

        if (lengthRatio < 0.35 || lengthRatio > 2.8)
        {
            adequacy -= 1.25;
        }

        adequacy = Math.Clamp(adequacy, 0.0, 5.0);

        // Fluency (0..5): rewards Vietnamese diacritics, balanced subtitle length, and non-repetitive phrasing.
        double fluency = 5.0;
        if (!hasDiacritics)
        {
            fluency -= 3.0;
        }

        if (isPassthrough)
        {
            fluency -= 3.5;
        }

        if (isDegenerated)
        {
            fluency -= 3.5;
        }

        if (hasReasoningLeak)
        {
            fluency -= 2.5;
        }

        if (lengthRatio < 0.40 || lengthRatio > 2.5)
        {
            fluency -= 1.0;
        }

        if (HasAdjacentTokenRepetition(output))
        {
            fluency -= 1.0;
        }

        fluency = Math.Clamp(fluency, 0.0, 5.0);

        // Technical terms (0..5): exact proper-noun preservation ratio (5.0 when a segment has no proper nouns and succeeded cleanly).
        double terms = properNounsExpected == 0
            ? (isPassthrough || isDegenerated ? 1.0 : 5.0)
            : Math.Clamp(5.0 * properNounsPreserved / properNounsExpected, 0.0, 5.0);

        double overall = Math.Clamp((adequacy * 0.40) + (fluency * 0.30) + (terms * 0.30), 0.0, 5.0);
        return new EvalRubricScores(
            Math.Round(adequacy, 2),
            Math.Round(fluency, 2),
            Math.Round(terms, 2),
            Math.Round(overall, 2));
    }

    private static EvalSummary Summarize(string systemName, IReadOnlyList<EvalSegmentOutcome> outcomes)
    {
        int total = outcomes.Count;
        int success = 0;
        int validationFailed = 0;
        int unavailable = 0;
        int passthrough = 0;
        int degenerated = 0;
        int reasoningLeaks = 0;
        int diacritics = 0;
        int expectedNouns = 0;
        int preservedNouns = 0;
        int allExpectedNouns = 0;
        int allPreservedNouns = 0;

        int chunkedSegments = 0;
        int totalChunks = 0;
        int chunkSuccess = 0;
        int refinementSuccess = 0;
        var chunkLatencies = new List<double>();

        double sumAdeq = 0;
        double sumFlu = 0;
        double sumTerms = 0;
        double sumOverall = 0;

        var latencies = new List<double>(total);
        var ttfts = new List<double>(total);

        foreach (EvalSegmentOutcome item in outcomes)
        {
            latencies.Add(item.LatencyMs);
            if (item.TtftMs is double ttft)
            {
                ttfts.Add(ttft);
            }

            allExpectedNouns += item.ProperNounsExpected;
            allPreservedNouns += item.ProperNounsPreserved;

            sumAdeq += item.Rubric.Adequacy;
            sumFlu += item.Rubric.Fluency;
            sumTerms += item.Rubric.TechnicalTerms;
            sumOverall += item.Rubric.Overall;

            if (item.Chunks.Count > 0)
            {
                chunkedSegments++;
                if (item.Status == TranslationStatus.Success)
                {
                    refinementSuccess++;
                }

                foreach (EvalChunkOutcome chunk in item.Chunks)
                {
                    totalChunks++;
                    chunkLatencies.Add(chunk.LatencyMs);
                    if (chunk.Status == TranslationStatus.Success)
                    {
                        chunkSuccess++;
                    }
                }
            }

            if (item.Status == TranslationStatus.Success)
            {
                success++;
                if (item.IsPassthrough)
                {
                    passthrough++;
                }

                if (item.IsDegenerated)
                {
                    degenerated++;
                }

                if (item.HasReasoningLeak)
                {
                    reasoningLeaks++;
                }

                if (item.HasVietnameseDiacritics)
                {
                    diacritics++;
                }

                expectedNouns += item.ProperNounsExpected;
                preservedNouns += item.ProperNounsPreserved;
            }
            else if (item.Status == TranslationStatus.ValidationFailed)
            {
                validationFailed++;
            }
            else if (item.Status == TranslationStatus.Unavailable)
            {
                unavailable++;
            }
        }

        double denom = Math.Max(1, total);
        var meanRubric = new EvalRubricScores(
            Math.Round(sumAdeq / denom, 2),
            Math.Round(sumFlu / denom, 2),
            Math.Round(sumTerms / denom, 2),
            Math.Round(sumOverall / denom, 2));

        var chunkedSummary = new EvalChunkedRefinementSummary(
            ChunkedSegmentCount: chunkedSegments,
            TotalChunksEvaluated: totalChunks,
            ChunkSuccessCount: chunkSuccess,
            RefinementSuccessCount: refinementSuccess,
            ChunkLatencyP50Ms: Percentile(chunkLatencies, 0.50),
            ChunkLatencyP95Ms: Percentile(chunkLatencies, 0.95));

        return new EvalSummary(
            systemName,
            total,
            success,
            validationFailed,
            unavailable,
            PassthroughRate: success == 0 ? 0.0 : (double)passthrough / success,
            DegenerationRate: success == 0 ? 0.0 : (double)degenerated / success,
            ReasoningLeakCount: reasoningLeaks,
            ProperNounPreservationRate: expectedNouns == 0 ? 1.0 : (double)preservedNouns / expectedNouns,
            ProperNounPreservationAllSegmentsRate: allExpectedNouns == 0 ? 1.0 : (double)allPreservedNouns / allExpectedNouns,
            VietnameseDiacriticRate: success == 0 ? 0.0 : (double)diacritics / success,
            LatencyP50Ms: Percentile(latencies, 0.50),
            LatencyP95Ms: Percentile(latencies, 0.95),
            LatencyMaxMs: latencies.Count > 0 ? latencies.Max() : 0.0,
            TtftP50Ms: ttfts.Count > 0 ? Percentile(ttfts, 0.50) : null,
            TtftP95Ms: ttfts.Count > 0 ? Percentile(ttfts, 0.95) : null,
            ChunkedRefinement: chunkedSummary,
            Rubric: meanRubric);
    }

    private static double ComputeTokenF1(string reference, string candidate)
    {
        string[] refTokens = TokenizeWords(reference);
        string[] candTokens = TokenizeWords(candidate);
        if (refTokens.Length == 0 || candTokens.Length == 0)
        {
            return 0.0;
        }

        var refCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string tok in refTokens)
        {
            refCounts[tok] = refCounts.GetValueOrDefault(tok) + 1;
        }

        int overlap = 0;
        foreach (string tok in candTokens)
        {
            if (refCounts.TryGetValue(tok, out int count) && count > 0)
            {
                overlap++;
                refCounts[tok] = count - 1;
            }
        }

        if (overlap == 0)
        {
            return 0.0;
        }

        double precision = (double)overlap / candTokens.Length;
        double recall = (double)overlap / refTokens.Length;
        return 2.0 * precision * recall / (precision + recall);
    }

    private static bool HasAdjacentTokenRepetition(string text)
    {
        string[] tokens = TokenizeWords(text);
        int repeats = 0;
        for (int i = 1; i < tokens.Length; i++)
        {
            if (tokens[i].Length >= 2 && string.Equals(tokens[i], tokens[i - 1], StringComparison.Ordinal))
            {
                repeats++;
            }
        }

        return repeats >= 2;
    }

    private static string[] TokenizeWords(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }

        return sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool ContainsReasoningLeak(string text) =>
        text.Contains("<think", StringComparison.OrdinalIgnoreCase)
        || text.Contains("</think", StringComparison.OrdinalIgnoreCase)
        || text.Contains("<reasoning", StringComparison.OrdinalIgnoreCase)
        || text.Contains("<thought", StringComparison.OrdinalIgnoreCase);

    private static double Percentile(List<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0.0;
        }

        double[] sorted = [.. values];
        Array.Sort(sorted);
        int index = Math.Clamp((int)Math.Ceiling(sorted.Length * p) - 1, 0, sorted.Length - 1);
        return sorted[index];
    }

    private static void AppendRow(StringBuilder sb, string label, string colA, string colB) =>
        sb.AppendLine($"| {label} | {colA} | {colB} |");

    private static string FormatPercent(double rate) =>
        string.Create(CultureInfo.InvariantCulture, $"{rate * 100.0:F1}%");

    private static string FormatPair(double p50, double p95) =>
        string.Create(CultureInfo.InvariantCulture, $"{p50:F1} / {p95:F1}");

    private static string FormatTriple(double p50, double p95, double max) =>
        string.Create(CultureInfo.InvariantCulture, $"{p50:F1} / {p95:F1} / {max:F1}");

    private static string FormatRubric(EvalRubricScores r) =>
        string.Create(CultureInfo.InvariantCulture, $"{r.Adequacy:F2} / {r.Fluency:F2} / {r.TechnicalTerms:F2} / **{r.Overall:F2}**");

    private static string FormatOptionalPair(double? p50, double? p95) =>
        p50.HasValue && p95.HasValue ? FormatPair(p50.Value, p95.Value) : "n/a";
}
