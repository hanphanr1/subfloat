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
    IReadOnlyList<EvalChunkOutcome> Chunks);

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
    double VietnameseDiacriticRate,
    double LatencyP50Ms,
    double LatencyP95Ms,
    double? TtftP50Ms,
    double? TtftP95Ms);

internal sealed record EvalRunResult(EvalSummary Summary, IReadOnlyList<EvalSegmentOutcome> Outcomes);

/// <summary>
/// Deterministic automated evaluation harness for comparing local Opus-MT against OpenAI-compatible LLM
/// translators across the 25-segment en-&gt;vi developer/tech-video benchmark. Computes TTFT, p50/p95 latency,
/// passthrough/degeneration rates, proper-noun preservation, and emits a structured comparison report plus a
/// ready-to-run LLM-judge prompt payload.
/// </summary>
internal static class TranslationEvalHarness
{
    private const int RollingContextLimit = 3;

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
                chunkOutcomes));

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
        sb.AppendLine("# En -> Vi Tech-Video Translation Evaluation Report (25 Segments)");
        sb.AppendLine();
        sb.AppendLine("| Metric | " + baseline.Summary.SystemName + " | " + candidate.Summary.SystemName + " |");
        sb.AppendLine("|---|---:|---:|");
        AppendRow(sb, "Success", $"{baseline.Summary.SuccessCount}/{baseline.Summary.TotalSegments}", $"{candidate.Summary.SuccessCount}/{candidate.Summary.TotalSegments}");
        AppendRow(sb, "Passthrough rate", FormatPercent(baseline.Summary.PassthroughRate), FormatPercent(candidate.Summary.PassthroughRate));
        AppendRow(sb, "Degeneration rate", FormatPercent(baseline.Summary.DegenerationRate), FormatPercent(candidate.Summary.DegenerationRate));
        AppendRow(sb, "Reasoning leaks", baseline.Summary.ReasoningLeakCount.ToString(CultureInfo.InvariantCulture), candidate.Summary.ReasoningLeakCount.ToString(CultureInfo.InvariantCulture));
        AppendRow(sb, "Proper-noun preservation", FormatPercent(baseline.Summary.ProperNounPreservationRate), FormatPercent(candidate.Summary.ProperNounPreservationRate));
        AppendRow(sb, "Vietnamese diacritics", FormatPercent(baseline.Summary.VietnameseDiacriticRate), FormatPercent(candidate.Summary.VietnameseDiacriticRate));
        AppendRow(sb, "TTFT p50 / p95 (ms)", FormatOptionalPair(baseline.Summary.TtftP50Ms, baseline.Summary.TtftP95Ms), FormatOptionalPair(candidate.Summary.TtftP50Ms, candidate.Summary.TtftP95Ms));
        AppendRow(sb, "Latency p50 / p95 (ms)", FormatPair(baseline.Summary.LatencyP50Ms, baseline.Summary.LatencyP95Ms), FormatPair(candidate.Summary.LatencyP50Ms, candidate.Summary.LatencyP95Ms));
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
    /// Builds a deterministic, blind A/B LLM-judge prompt payload for scoring translation quality across all 25 segments.
    /// </summary>
    public static string BuildLlmJudgePrompt(EvalDataset dataset, EvalRunResult systemA, EvalRunResult systemB)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        ArgumentNullException.ThrowIfNull(systemA);
        ArgumentNullException.ThrowIfNull(systemB);

        var sb = new StringBuilder(8_192);
        sb.AppendLine("You are an impartial bilingual English-to-Vietnamese subtitle quality evaluator.");
        sb.AppendLine("Evaluate System A and System B across all 25 developer/tech-video segments below against the English source and reference Vietnamese.");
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
    /// Formats a detailed single-system evaluation report (summary metrics, per-segment table with latencies and
    /// outputs, and a ready-to-score bilingual LLM-judge prompt).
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
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Proper-noun preservation (all {s.TotalSegments} segments) | {allPreservedNouns}/{allExpectedNouns} ({FormatPercent(allExpectedNouns == 0 ? 1.0 : (double)allPreservedNouns / allExpectedNouns)}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Vietnamese diacritics (on succeeded) | {diacriticCount}/{s.SuccessCount} ({FormatPercent(s.VietnameseDiacriticRate)}) |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| Latency p50 / p95 (ms) | {FormatPair(s.LatencyP50Ms, s.LatencyP95Ms)} |");
        sb.AppendLine(CultureInfo.InvariantCulture, $"| TTFT p50 / p95 (ms) | {FormatOptionalPair(s.TtftP50Ms, s.TtftP95Ms)} |");
        sb.AppendLine();
        sb.AppendLine("## Per-Segment Real Outputs");
        sb.AppendLine();
        sb.AppendLine("| # | Category | Status | Latency (ms) | Nouns | Output |");
        sb.AppendLine("|---:|---|---|---:|---:|---|");

        for (int i = 0; i < result.Outcomes.Count && i < dataset.Segments.Count; i++)
        {
            EvalSegment seg = dataset.Segments[i];
            EvalSegmentOutcome o = result.Outcomes[i];
            string cellOutput = (o.Output ?? $"[{o.Status}]").Replace("|", "\\|", StringComparison.Ordinal);
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {o.SegmentId} | {seg.Category} | {o.Status} | {o.LatencyMs:F1} | {o.ProperNounsPreserved}/{o.ProperNounsExpected} | {cellOutput} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Detailed Side-by-Side Comparison (Source vs Reference vs Real Output)");
        sb.AppendLine();

        for (int i = 0; i < result.Outcomes.Count && i < dataset.Segments.Count; i++)
        {
            EvalSegment seg = dataset.Segments[i];
            EvalSegmentOutcome o = result.Outcomes[i];
            sb.AppendLine(CultureInfo.InvariantCulture, $"### Segment {o.SegmentId} (`{seg.Category}`, `{o.Status}`, `{o.LatencyMs:F1} ms`)");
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

        var latencies = new List<double>(total);
        var ttfts = new List<double>(total);

        foreach (EvalSegmentOutcome item in outcomes)
        {
            latencies.Add(item.LatencyMs);
            if (item.TtftMs is double ttft)
            {
                ttfts.Add(ttft);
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
            VietnameseDiacriticRate: success == 0 ? 0.0 : (double)diacritics / success,
            LatencyP50Ms: Percentile(latencies, 0.50),
            LatencyP95Ms: Percentile(latencies, 0.95),
            TtftP50Ms: ttfts.Count > 0 ? Percentile(ttfts, 0.50) : null,
            TtftP95Ms: ttfts.Count > 0 ? Percentile(ttfts, 0.95) : null);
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

    private static string FormatOptionalPair(double? p50, double? p95) =>
        p50.HasValue && p95.HasValue ? FormatPair(p50.Value, p95.Value) : "n/a";
}
