using System.Text;
using SubFloat.Bench;

if (!BenchCliOptions.TryParse(args, out BenchCliOptions options, out string? parseError))
{
    Console.Error.WriteLine($"Error: {parseError}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(BenchCliOptions.Usage);
    return 2;
}

if (options.ShowHelp)
{
    Console.WriteLine(BenchCliOptions.Usage);
    return 0;
}

using var cts = new CancellationTokenSource();
ConsoleCancelEventHandler cancelHandler = (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};
Console.CancelKeyPress += cancelHandler;

try
{
    BenchReport report = await BenchRunner.RunAsync(options, cts.Token).ConfigureAwait(false);
    bool needsMarkdown = options.Format is OutputFormat.Markdown or OutputFormat.Both
        || !string.IsNullOrWhiteSpace(options.MarkdownOutputPath);
    bool needsJson = options.Format is OutputFormat.Json or OutputFormat.Both
        || !string.IsNullOrWhiteSpace(options.JsonOutputPath);

    string? markdown = needsMarkdown ? BenchReportFormatter.ToMarkdown(report) : null;
    string? json = needsJson ? BenchReportFormatter.ToJson(report) : null;

    if (!string.IsNullOrWhiteSpace(options.JsonOutputPath))
    {
        WriteUtf8File(options.JsonOutputPath, json!);
    }

    if (!string.IsNullOrWhiteSpace(options.MarkdownOutputPath))
    {
        WriteUtf8File(options.MarkdownOutputPath, markdown!);
    }

    switch (options.Format)
    {
        case OutputFormat.Markdown:
            Console.Write(markdown);
            break;
        case OutputFormat.Json:
            Console.Write(json);
            break;
        case OutputFormat.Both:
            Console.Write(markdown);
            Console.WriteLine();
            Console.WriteLine("```json");
            Console.Write(json);
            Console.WriteLine("```");
            break;
    }

    if (report.Summary.TotalErrorCount > 0 || report.Summary.TotalDrainTimeouts > 0)
    {
        Console.Error.WriteLine(
            $"Benchmark completed with pipeline failures (errors: {report.Summary.TotalErrorCount}, drain timeouts: {report.Summary.TotalDrainTimeouts}).");
        return 3;
    }

    if (report.Summary.CoverageGatePassed == false)
    {
        Console.Error.WriteLine(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"Coverage gate failed: lowest speech coverage {report.Summary.MinSpeechCoverage:P1} < required {options.MinCoverage:P1}."));
        return 4;
    }

    if (report.Summary.FirstPartialGatePassed == false)
    {
        Console.Error.WriteLine(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"First-partial gate failed: script onset max {report.Summary.FirstPartialAfterScriptOnsetMs.Max} ms, VAD onset p95 {report.Summary.VadOnsetToFirstPartialMs.P95} ms > {options.MaxFirstPartialMs} ms."));
        return 5;
    }

    if (report.Summary.MemoryGatePassed == false)
    {
        Console.Error.WriteLine(string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"Memory gate failed: active peak {report.MemoryMb.ActivePeakRssMb:F1} MB > {options.MaxRssMb} MB."));
        return 6;
    }

    return 0;
}
catch (OperationCanceledException) when (cts.IsCancellationRequested)
{
    Console.Error.WriteLine("Benchmark cancelled.");
    return 130;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Benchmark failed: {ex.Message}");
    return 1;
}
finally
{
    Console.CancelKeyPress -= cancelHandler;
}

static void WriteUtf8File(string path, string content)
{
    string fullPath = Path.GetFullPath(path.Trim());
    string? directory = Path.GetDirectoryName(fullPath);
    if (!string.IsNullOrEmpty(directory))
    {
        Directory.CreateDirectory(directory);
    }

    File.WriteAllText(fullPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
}
