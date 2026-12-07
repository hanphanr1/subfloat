using System.Diagnostics;
using System.Text.Json;
using SubFloat.Core.Audio;
using SubFloat.Core.Catalog;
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
        Assert.Contains("--fixture-timeout", stdout, StringComparison.Ordinal);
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
        Assert.Equal(JsonValueKind.Number, config.GetProperty("playbackSpeed").ValueKind);
        Assert.Equal(1.0, config.GetProperty("playbackSpeed").GetDouble());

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
        Assert.Equal(0, summary.GetProperty("totalErrorCount").GetInt32());
        Assert.Equal(0, summary.GetProperty("totalDrainTimeouts").GetInt32());
        Assert.True(summary.GetProperty("totalSlowStateCount").GetInt32() >= 0);

        JsonElement memory = root.GetProperty("memoryMb");
        Assert.True(memory.GetProperty("baselineRssMb").GetDouble() > 0);
        Assert.True(memory.GetProperty("asrLoadedRssMb").GetDouble() > 0);
        Assert.True(memory.GetProperty("activePeakRssMb").GetDouble() > 0);
        Assert.True(memory.GetProperty("postUnloadRssMb").GetDouble() > 0);

        JsonElement fixtures = root.GetProperty("fixtures");
        Assert.Equal(1, fixtures.GetArrayLength());
        Assert.Equal("en_pauses_segments", fixtures[0].GetProperty("id").GetString());
        Assert.Equal(3, fixtures[0].GetProperty("finalSegments").GetInt32());
        Assert.False(fixtures[0].GetProperty("drainTimedOut").GetBoolean());

        Assert.Contains("en_pauses_segments", mdText, StringComparison.Ordinal);
        Assert.Contains("whisper-tiny", mdText, StringComparison.Ordinal);
        Assert.Contains("p50", mdText, StringComparison.Ordinal);
        Assert.Contains("p95", mdText, StringComparison.Ordinal);
        Assert.Contains("slow states:", mdText, StringComparison.Ordinal);
        Assert.Contains("errors:", mdText, StringComparison.Ordinal);
        Assert.Contains("drain timeouts:", mdText, StringComparison.Ordinal);
        Assert.Equal(mdText.Trim(), stdout.Trim());
    }

    [Fact]
    public async Task Unsupported_wav_sample_rate_pipeline_error_exits_non_zero_and_reports_error()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        _ = await models.EnsureTinyModelAsync(timeout.Token);
        using var tempDir = new TempDirectory("subfloat-bench-err-");
        string unsupportedWav = tempDir.Combine("unsupported_rate.wav");
        string jsonPath = tempDir.Combine("err.json");
        string mdPath = tempDir.Combine("err.md");

        // Valid 400 kHz PCM16 WAV passes WavReader header inspection, then FileAudioSource rejects
        // SampleRate > MaxSampleRate (384 kHz) inside CaptionPipeline, triggering CaptionPipelineStatus.Error.
        using (FileStream fs = File.Create(unsupportedWav))
        {
            WavWriter.Write(fs, new AudioFormat(400_000, 1), WavEncoding.Pcm16, new float[400]);
        }

        (int exitCode, string stdout, string stderr) = await RunBenchAsync(
            [
                "--model", WhisperModelFixture.TinyModelId,
                "--model-dir", models.CacheDirectory,
                "--wav", unsupportedWav,
                "--threads", "2",
                "--speed", "1.0",
                "--json", jsonPath,
                "--markdown", mdPath,
            ],
            timeout.Token);

        Assert.Equal(3, exitCode);
        Assert.Contains("error", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(jsonPath), "Expected JSON report file even on pipeline error.");
        Assert.True(File.Exists(mdPath), "Expected Markdown report file even on pipeline error.");

        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath, timeout.Token));
        JsonElement root = doc.RootElement;
        Assert.True(root.GetProperty("summary").GetProperty("totalErrorCount").GetInt32() >= 1);
        Assert.True(root.GetProperty("fixtures")[0].GetProperty("errorCount").GetInt32() >= 1);

        string mdText = await File.ReadAllTextAsync(mdPath, timeout.Token);
        Assert.Contains("errors: 1", mdText, StringComparison.Ordinal);
        Assert.Equal(mdText.Trim(), stdout.Trim());
    }

    [Fact]
    public async Task Fixture_timeout_flag_rejects_invalid_value_and_bounds_exceeded_run()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));

        (int badExit, _, string badErr) = await RunBenchAsync(["--fixture-timeout", "0"], timeout.Token);
        Assert.Equal(2, badExit);
        Assert.Contains("--fixture-timeout", badErr, StringComparison.Ordinal);

        _ = await models.EnsureTinyModelAsync(timeout.Token);
        var sw = Stopwatch.StartNew();
        (int timeoutExit, _, string timeoutErr) = await RunBenchAsync(
            [
                "--model", WhisperModelFixture.TinyModelId,
                "--model-dir", models.CacheDirectory,
                "--fixtures-dir", SpeechFixtureLoader.ResolveSpeechDirectory(),
                "--fixture", "en_pauses_segments",
                "--speed", "1.0",
                "--fixture-timeout", "0.2",
            ],
            timeout.Token);
        sw.Stop();

        Assert.NotEqual(0, timeoutExit);
        Assert.Contains("timed out", timeoutErr, StringComparison.OrdinalIgnoreCase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"Expected bounded timeout to fail promptly, took {sw.Elapsed.TotalSeconds:F1} s.");
    }

    [Fact]
    public async Task Infinite_speed_run_succeeds_for_json_and_markdown_formats()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        _ = await models.EnsureTinyModelAsync(timeout.Token);

        (int jsonExit, string jsonStdout, string jsonStderr) = await RunBenchAsync(
            [
                "--model", WhisperModelFixture.TinyModelId,
                "--model-dir", models.CacheDirectory,
                "--fixtures-dir", SpeechFixtureLoader.ResolveSpeechDirectory(),
                "--fixture", "en_pauses_segments",
                "--threads", "2",
                "--speed", "inf",
                "--format", "json",
            ],
            timeout.Token);

        Assert.True(
            jsonExit == 0,
            $"SubFloat.Bench --speed inf --format json failed with exit {jsonExit}.\nSTDOUT:\n{jsonStdout}\nSTDERR:\n{jsonStderr}");
        Assert.True(string.IsNullOrWhiteSpace(jsonStderr), $"Expected empty stderr on --speed inf --format json, got: {jsonStderr}");

        using JsonDocument doc = JsonDocument.Parse(jsonStdout);
        JsonElement root = doc.RootElement;
        JsonElement speedProp = root.GetProperty("configuration").GetProperty("playbackSpeed");
        Assert.Equal(JsonValueKind.String, speedProp.ValueKind);
        Assert.Equal("inf", speedProp.GetString());
        Assert.Equal(0, root.GetProperty("summary").GetProperty("totalErrorCount").GetInt32());
        Assert.Equal(0, root.GetProperty("summary").GetProperty("totalDrainTimeouts").GetInt32());
        Assert.Equal("en_pauses_segments", root.GetProperty("fixtures")[0].GetProperty("id").GetString());
        Assert.True(root.GetProperty("fixtures")[0].GetProperty("finalSegments").GetInt32() >= 1);

        (int mdExit, string mdStdout, string mdStderr) = await RunBenchAsync(
            [
                "--model", WhisperModelFixture.TinyModelId,
                "--model-dir", models.CacheDirectory,
                "--fixtures-dir", SpeechFixtureLoader.ResolveSpeechDirectory(),
                "--fixture", "en_pauses_segments",
                "--threads", "2",
                "--speed", "inf",
                "--format", "markdown",
            ],
            timeout.Token);

        Assert.True(
            mdExit == 0,
            $"SubFloat.Bench --speed inf --format markdown failed with exit {mdExit}.\nSTDOUT:\n{mdStdout}\nSTDERR:\n{mdStderr}");
        Assert.True(string.IsNullOrWhiteSpace(mdStderr), $"Expected empty stderr on --speed inf --format markdown, got: {mdStderr}");
        Assert.Contains("unpaced (inf)", mdStdout, StringComparison.Ordinal);
        Assert.Contains("en_pauses_segments", mdStdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Streaming_model_run_reports_wer_and_passes_its_gates()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));
        _ = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, timeout.Token);
        using var outDir = new TempDirectory("subfloat-bench-stream-");
        string jsonPath = outDir.Combine("bench.json");

        (int exitCode, string stdout, string stderr) = await RunBenchAsync(
            [
                "--model", AsrModelAdvisor.StreamingEnglish,
                "--model-dir", models.CacheDirectory,
                "--fixtures-dir", SpeechFixtureLoader.ResolveSpeechDirectory(),
                "--fixture", "en_pauses_segments",
                "--threads", "auto",
                "--speed", "1.0",
                "--max-first-partial-ms", "3000",
                "--max-rss-mb", "4000",
                "--json", jsonPath,
            ],
            timeout.Token);

        Assert.True(exitCode == 0, $"SubFloat.Bench failed with exit {exitCode}.\nSTDOUT:\n{stdout}\nSTDERR:\n{stderr}");
        using JsonDocument doc = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath, timeout.Token));
        JsonElement root = doc.RootElement;
        JsonElement config = root.GetProperty("configuration");
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, config.GetProperty("asrModelId").GetString());
        Assert.Equal(1, config.GetProperty("asrThreads").GetInt32());
        Assert.StartsWith("sherpa-onnx", config.GetProperty("asrRuntime").GetString(), StringComparison.Ordinal);

        JsonElement summary = root.GetProperty("summary");
        Assert.True(summary.GetProperty("firstPartialGatePassed").GetBoolean());
        Assert.True(summary.GetProperty("memoryGatePassed").GetBoolean());
        Assert.Equal(15, summary.GetProperty("referenceWords").GetInt32());
        Assert.InRange(summary.GetProperty("wer").GetDouble(), 0, 0.3);
        Assert.Equal(0, summary.GetProperty("totalErrorCount").GetInt32());

        // Streaming decodes every 320 ms chunk once: many small decodes, each far faster than real time.
        Assert.True(summary.GetProperty("totalDecodeCalls").GetInt32() >= 15);
        Assert.InRange(summary.GetProperty("streamingRtf").GetDouble(), 0.001, 0.9);

        JsonElement fixture = root.GetProperty("fixtures")[0];
        Assert.Equal(3, fixture.GetProperty("finalSegments").GetInt32());
        Assert.InRange(fixture.GetProperty("captionWords").GetInt32(), 12, 18);
        Assert.True(root.GetProperty("memoryMb").GetProperty("postUnloadRssMb").GetDouble() > 0);
    }

    [Fact]
    public async Task Latency_and_memory_gates_fail_with_their_own_exit_codes()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(4));

        (int badExit, _, string badErr) = await RunBenchAsync(["--max-rss-mb", "-5"], timeout.Token);
        Assert.Equal(2, badExit);
        Assert.Contains("--max-rss-mb", badErr, StringComparison.Ordinal);

        _ = await models.EnsureModelAsync(AsrModelAdvisor.StreamingEnglish, timeout.Token);
        string[] run =
        [
            "--model", AsrModelAdvisor.StreamingEnglish,
            "--model-dir", models.CacheDirectory,
            "--fixtures-dir", SpeechFixtureLoader.ResolveSpeechDirectory(),
            "--fixture", "en_pauses_segments",
            "--speed", "4",
            "--format", "json",
        ];

        (int memoryExit, string memoryOut, string memoryErr) = await RunBenchAsync([.. run, "--max-rss-mb", "1"], timeout.Token);
        Assert.True(memoryExit == 6, $"Expected exit 6, got {memoryExit}.\nSTDERR:\n{memoryErr}");
        Assert.Contains("Memory gate failed", memoryErr, StringComparison.Ordinal);
        using (JsonDocument doc = JsonDocument.Parse(memoryOut))
        {
            Assert.False(doc.RootElement.GetProperty("summary").GetProperty("memoryGatePassed").GetBoolean());
        }

        (int latencyExit, _, string latencyErr) = await RunBenchAsync([.. run, "--max-first-partial-ms", "1"], timeout.Token);
        Assert.True(latencyExit == 5, $"Expected exit 5, got {latencyExit}.\nSTDERR:\n{latencyErr}");
        Assert.Contains("First-partial gate failed", latencyErr, StringComparison.Ordinal);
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
