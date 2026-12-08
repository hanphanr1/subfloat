using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Engines.Tests.Translation.Local;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.Engines.Tests.Translation.Eval;

/// <summary>
/// Runs the 30-segment tech-speech eval through the real native library on the enhanced <c>opus-mt-tc-big-en-vi</c>
/// pack and the light <c>opus-mt-en-vi</c> pack at 1 and 2 intra threads, and reports latency, private memory, unload
/// release, proper nouns and number/unit fidelity. Writes the outputs to <c>SUBFLOAT_EVAL_PACKS_REPORT_OUT</c> when set.
/// Skipped unless <c>SUBFLOAT_CT2_MODEL_DIR</c> holds both packs and the native library is available.
/// </summary>
[Trait("Category", "LocalMt")]
[Collection(LocalMtCollection.Name)]
public sealed class OfflinePackComparisonEvalTests
{
    public const string ReportOutEnvVar = "SUBFLOAT_EVAL_PACKS_REPORT_OUT";

    private sealed record PackRun(
        string Name,
        string PackId,
        int Threads,
        EvalRunResult Result,
        double LoadMs,
        double PrivateBeforeMb,
        double PrivateActiveMb,
        double PrivateAfterUnloadMb,
        int FactRejections,
        int PublishedFactErrors);

    [Fact]
    public async Task Enhanced_and_light_packs_publish_no_changed_number_or_unit_on_the_thirty_segment_eval()
    {
        string root = PackRootOrSkip();
        CancellationToken ct = TestContext.Current.CancellationToken;
        EvalDataset dataset = TranslationEvalHarness.LoadDataset();

        var runs = new List<PackRun>();
        foreach (bool enhanced in new[] { true, false })
        {
            foreach (int threads in new[] { 2, 1 })
            {
                runs.Add(await RunAsync(root, dataset, enhanced, threads, ct));
            }
        }

        string report = FormatReport(dataset, runs);
        string? path = Environment.GetEnvironmentVariable(ReportOutEnvVar);
        if (!string.IsNullOrWhiteSpace(path))
        {
            File.WriteAllText(path, report, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        TestContext.Current.TestOutputHelper?.WriteLine(report);
        foreach (PackRun run in runs)
        {
            Assert.Equal(0, run.PublishedFactErrors);
            Assert.Equal(0.0, run.Result.Summary.PassthroughRate);
            Assert.Equal(0, run.Result.Summary.ReasoningLeakCount);
        }

        foreach (PackRun run in runs.Where(r => r.PackId == "opus-mt-tc-big-en-vi"))
        {
            Assert.True(run.Result.Summary.SuccessCount >= 29, $"{run.Name}: {run.Result.Summary.SuccessCount}/30 published.");
            Assert.True(
                run.Result.Summary.ProperNounPreservationAllSegmentsRate >= 0.95,
                $"{run.Name}: proper nouns {run.Result.Summary.ProperNounPreservationAllSegmentsRate:P1}.");
            Assert.InRange(run.PrivateActiveMb - run.PrivateAfterUnloadMb, 150, double.MaxValue);
        }
    }

    private static async Task<PackRun> RunAsync(string root, EvalDataset dataset, bool enhanced, int threads, CancellationToken ct)
    {
        var logs = new ConcurrentQueue<OpusMtLogEntry>();
        double before = ProcessMemory.PrivateMegabytes();
        await using var translator = new OpusMtTranslator(new OpusMtTranslatorOptions(
            root, intraThreads: threads, log: logs.Enqueue, preferEnhancedPacks: enhanced));
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        await translator.LoadAsync("en", "vi", ct);
        double loadMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        string packId = translator.LoadedPackIds[0];
        await translator.TranslateAsync(new TranslationRequest("Warm up the decoder before measuring.", "en", "vi"), ct);

        EvalRunResult result = await TranslationEvalHarness.EvaluateAsync(
            string.Create(CultureInfo.InvariantCulture, $"{packId} {threads}T"), translator, dataset, ct);
        double active = ProcessMemory.PrivateMegabytes();
        await translator.UnloadAsync(ct);
        double after = ProcessMemory.PrivateMegabytes();

        int publishedFactErrors = result.Outcomes.Count(o =>
            o.Output is not null && OpusMtFactGuard.Check(o.Source, o.Output) != OpusMtDegenerationReason.None);
        int factRejections = logs.Count(e => e.EventName is "degeneration.retry" or "degeneration.rejected"
            && (e.Message.Contains("NumericMismatch", StringComparison.Ordinal) || e.Message.Contains("UnitMismatch", StringComparison.Ordinal)));
        return new PackRun(
            string.Create(CultureInfo.InvariantCulture, $"{packId} {threads}T"),
            packId,
            threads,
            result,
            loadMs,
            before,
            active,
            after,
            factRejections,
            publishedFactErrors);
    }

    private static string FormatReport(EvalDataset dataset, List<PackRun> runs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("| Run | Published | Rejected | p50 / p95 / max ms | Load ms | Δ Private active MB | Released on unload MB | Proper nouns | Fact-guard retries/rejections | Published number/unit errors |");
        sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
        foreach (PackRun run in runs)
        {
            EvalSummary s = run.Result.Summary;
            int nouns = run.Result.Outcomes.Sum(o => o.ProperNounsPreserved);
            int expected = run.Result.Outcomes.Sum(o => o.ProperNounsExpected);
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"| {run.Name} | {s.SuccessCount}/30 | {s.ValidationFailedCount + s.UnavailableCount} | {s.LatencyP50Ms:F0} / {s.LatencyP95Ms:F0} / {s.LatencyMaxMs:F0} | {run.LoadMs:F0} | +{run.PrivateActiveMb - run.PrivateBeforeMb:F1} | {run.PrivateActiveMb - run.PrivateAfterUnloadMb:F1} | {nouns}/{expected} | {run.FactRejections} | {run.PublishedFactErrors} |");
        }

        foreach (PackRun run in runs.Where(r => r.Threads == 2))
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"## {run.PackId} (2T) outputs");
            sb.AppendLine();
            sb.AppendLine("| # | EN source | VI output | ms |");
            sb.AppendLine("|---:|---|---|---:|");
            foreach (EvalSegmentOutcome o in run.Result.Outcomes)
            {
                string output = o.Output ?? $"*(rejected: {o.Status})*";
                sb.AppendLine(CultureInfo.InvariantCulture, $"| {o.SegmentId} | {Cell(o.Source)} | {Cell(output)} | {o.LatencyMs:F0} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("## Number and unit audit (segments with numbers or units, 2T)");
        sb.AppendLine();
        sb.AppendLine("| # | EN source | " + string.Join(" | ", runs.Where(r => r.Threads == 2).Select(r => r.PackId)) + " |");
        sb.AppendLine("|---:|---|" + string.Concat(runs.Where(r => r.Threads == 2).Select(_ => "---|")));
        int[] numeric = [7, 8, 10, 12, 14, 15, 16, 17, 18, 19, 22, 23, 29];
        foreach (int id in numeric)
        {
            EvalSegment segment = dataset.Segments.Single(s => s.Id == id);
            IEnumerable<string> outputs = runs.Where(r => r.Threads == 2)
                .Select(r => Cell(r.Result.Outcomes.Single(o => o.SegmentId == id).Output ?? "*(rejected)*"));
            sb.AppendLine(CultureInfo.InvariantCulture, $"| {id} | {Cell(segment.Source)} | {string.Join(" | ", outputs)} |");
        }

        return sb.ToString();
    }

    private static string Cell(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);

    private static string PackRootOrSkip()
    {
        string? root = Environment.GetEnvironmentVariable("SUBFLOAT_CT2_MODEL_DIR");
        string? native = Environment.GetEnvironmentVariable(OpusMtNative.LibraryPathEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(root)
            || !File.Exists(Path.Combine(root, "opus-mt-en-vi", "model.bin"))
            || !File.Exists(Path.Combine(root, "opus-mt-tc-big-en-vi", "model.bin"))
            || string.IsNullOrWhiteSpace(native) || !File.Exists(native))
        {
            Assert.Skip("SUBFLOAT_CT2_MODEL_DIR with opus-mt-en-vi and opus-mt-tc-big-en-vi, and SUBFLOAT_CT2_NATIVE, are required.");
        }

        return root;
    }
}
