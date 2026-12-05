using System.Diagnostics;
using System.Text.Json;
using SubFloat.Engines.Tests.Support;
using Xunit;

namespace SubFloat.Engines.Tests.EndToEnd;

[Collection(WhisperModelCollection.Name)]
public sealed class BenchCliEndToEndTests(WhisperModelFixture models)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Help_flag_prints_usage_and_exits_zero()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        (int exitCode, string stdout, string stderr) = await RunBenchAsync(["--help"], timeout.Token);

        Assert.Equal(0, exitCode);
        Assert.Contains("--model", stdout, StringComparison.Ordinal);
        Assert.Contains("--local-translator", stdout, StringComparison.Ordinal);
        Assert.Contains("--json", stdout, StringComparison.Ordinal);
        Assert.Contains("--markdown", stdout, StringComparison.Ordinal);
        Assert.True(string.IsNullOrWhiteSpace(stderr), $"Expected empty stderr on --help, got: {stderr}");
    }

    [Fact]
    public async Task Unknown_option_returns_non_zero_with_error_message()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        (int exitCode, _, string stderr) = await RunBenchAsync(["--not-a-real-flag"], timeout.Token);

        Assert.NotEqual(0, exitCode);
        Assert.False(string.IsNullOrWhiteSpace(stderr));
    }

    [Fact]
    public async Task Local_translator_opus_mt_reports_clear_error_when_missing()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        _ = await models.EnsureTinyModelAsync(timeout.Token);
        using var emptyDir = new TempDirectory("subfloat-bench-noct2-");

        (int exitCode, _, string stderr) = await RunBenchAsync(
            [
                "--model", WhisperModelFixture.TinyModelId,
                "--model-dir", models.CacheDirectory,
                "--fixtures-dir", SpeechFixtureLoader.ResolveSpeechDirectory(),
                "--fixture", "en_pauses_segments",
                "--local-translator=opus-mt-ct2",
                "--ct2-model-dir", emptyDir.Path,
                "--ct2-native", emptyDir.Combine("missing-libsubfloat_ct2.so"),
            ],
            timeout.Token);

        Assert.NotEqual(0, exitCode);
        Assert.Contains("opus-mt-ct2", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Single_fixture_run_writes_valid_json_and_markdown_reports()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        _ = await models.EnsureTinyModelAsync(timeout.Token);
        using var outDir = new TempDirectory("subfloat-bench-out-");
        string jsonPath = outDir.Combine("bench.json");
        string mdPath = outDir.Combine("bench.md");

        (int exitCode, string stdout, string stderr) = await RunBenchAsync(
            [
                "--model", WhisperModelFixture.TinyModelId,
                "--model-dir", models.CacheDirectory,
                "--fixtures-dir", SpeechFixtureLoader.ResolveSpeechDirectory(),
                "--fixture", "en_pauses_segments",
                "--threads", "2",
                "--speed", "1.0",
                "--json", jsonPath,
                "--markdown", mdPath,
            ],
            timeout.Token);

        Assert.True(exitCode == 0, $"SubFloat.Bench failed with exit {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        Assert.True(File.Exists(jsonPath), "Expected JSON report file to be created.");
        Assert.True(File.Exists(mdPath), "Expected Markdown report file to be created.");

        string jsonText = await File.ReadAllTextAsync(jsonPath, timeout.Token);
        string mdText = await File.ReadAllTextAsync(mdPath, timeout.Token);

        using JsonDocument doc = JsonDocument.Parse(jsonText);
        JsonElement root = doc.RootElement;

        JsonElement env = root.GetProperty("environment");
        Assert.False(string.IsNullOrWhiteSpace(env.GetProperty("cpuModel").GetString()));
        Assert.True(env.GetProperty("logicalCores").GetInt32() >= 1);

        JsonElement config = root.GetProperty("configuration");
        Assert.Equal("whisper-tiny", config.GetProperty("asrModelId").GetString());
        Assert.Equal("none", config.GetProperty("translatorId").GetString());

        JsonElement summary = root.GetProperty("summary");
        JsonElement firstPartial = summary.GetProperty("firstPartialAfterScriptOnsetMs");
        Assert.True(firstPartial.GetProperty("sampleCount").GetInt32() >= 1);
        Assert.True(firstPartial.GetProperty("p50").GetDouble() > 0);
        Assert.True(firstPartial.GetProperty("p95").GetDouble() >= firstPartial.GetProperty("p50").GetDouble());

        JsonElement finalLatency = summary.GetProperty("endOfSpeechToFinalMs");
        Assert.True(finalLatency.GetProperty("sampleCount").GetInt32() >= 1);

        JsonElement translationLatency = summary.GetProperty("finalToTranslationMs");
        Assert.Equal(0, translationLatency.GetProperty("sampleCount").GetInt32());

        Assert.True(summary.GetProperty("streamingRtf").GetDouble() > 0);
        Assert.True(summary.GetProperty("perDecodeRtf").GetProperty("sampleCount").GetInt32() >= 1);

        JsonElement memory = root.GetProperty("memoryMb");
        Assert.True(memory.GetProperty("baselineRssMb").GetDouble() > 0);
        Assert.True(memory.GetProperty("asrLoadedRssMb").GetDouble() > 0);
        Assert.True(memory.GetProperty("activePeakRssMb").GetDouble() > 0);
        Assert.True(memory.GetProperty("postUnloadRssMb").GetDouble() > 0);

        JsonElement fixtures = root.GetProperty("fixtures");
        Assert.Equal(1, fixtures.GetArrayLength());
        Assert.Equal("en_pauses_segments", fixtures[0].GetProperty("id").GetString());
        Assert.Equal(3, fixtures[0].GetProperty("finalSegments").GetInt32());

        Assert.Contains("en_pauses_segments", mdText, StringComparison.Ordinal);
        Assert.Contains("whisper-tiny", mdText, StringComparison.Ordinal);
        Assert.Contains("p50", mdText, StringComparison.Ordinal);
        Assert.Contains("p95", mdText, StringComparison.Ordinal);
        Assert.Equal(mdText.Trim(), stdout.Trim());
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunBenchAsync(
        string[] arguments,
        CancellationToken cancellationToken)
    {
        string repoRoot = FindRepoRoot();
        string? dllPath = TryFindBenchDll(repoRoot);

        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        if (dllPath is not null)
        {
            startInfo.ArgumentList.Add(dllPath);
        }
        else
        {
            startInfo.ArgumentList.Add("run");
            startInfo.ArgumentList.Add("--project");
            startInfo.ArgumentList.Add(Path.Combine(repoRoot, "tools", "SubFloat.Bench", "SubFloat.Bench.csproj"));
            startInfo.ArgumentList.Add("--");
        }

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Failed to start dotnet process for SubFloat.Bench.");

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            throw;
        }

        string stdout = await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);
        return (process.ExitCode, stdout, stderr);
    }

    private static string? TryFindBenchDll(string repoRoot)
    {
        string preferredConfig = AppContext.BaseDirectory.Contains(
            Path.DirectorySeparatorChar + "Release" + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase)
            ? "Release"
            : "Debug";
        string secondaryConfig = preferredConfig == "Release" ? "Debug" : "Release";

        foreach (string config in new[] { preferredConfig, secondaryConfig })
        {
            string candidate = Path.Combine(repoRoot, "tools", "SubFloat.Bench", "bin", config, "net10.0", "SubFloat.Bench.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string FindRepoRoot()
    {
        string? current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "SubFloat.slnx")))
            {
                return current;
            }

            current = Directory.GetParent(current)?.FullName;
        }

        throw new DirectoryNotFoundException("Could not locate repository root containing SubFloat.slnx.");
    }
}
