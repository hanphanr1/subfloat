using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using SubFloat.App.Features.Demo;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Asr;
using SubFloat.Core.Audio;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Engines.Translation.Local;
using Xunit;

namespace SubFloat.App.Tests.Replay;

/// <summary>
/// Real-audio continuous replay proof gate: launches the real <c>SubFloat.exe --demo &lt;nasa424_music_48k.wav&gt;</c>
/// process inside a Windows 4-logical-CPU Job Object (<c>JOB_OBJECT_LIMIT_AFFINITY</c> + <c>DOTNET_PROCESSOR_COUNT=4</c>,
/// assigned while suspended before the first instruction executes) under idle and verified 2-thread 50% duty-cycle
/// C# CPU contention, checking Vi lag, bounded freshness, whole-session ASR RTF, smoothness, translation coverage,
/// Dual+Standard RAM ceiling, post-stop memory release, privacy-safe logging, continuous EN WER, and 30 real EN/VI outputs.
/// </summary>
[Trait("Category", "ReplayGate")]
[SupportedOSPlatform("windows")]
public sealed class P0ERealAudioReplayGateTests(ITestOutputHelper output) : IDisposable
{
    private const string Ct2NativeEnvVar = "SUBFLOAT_CT2_NATIVE";
    private const double ExpectedClipDurationSec = 224.30;
    private const long ExpectedFrameCount = 10_766_400;
    private static readonly TimeSpan PassTimeout = TimeSpan.FromSeconds(ExpectedClipDurationSec + 75);
    private static readonly TimeSpan MemoryPollInterval = TimeSpan.FromSeconds(2);

    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Continuous_nasa_music_replay_meets_4core_idle_and_contended_proof_gates()
    {
        bool required = string.Equals(
            Environment.GetEnvironmentVariable("SUBFLOAT_REQUIRE_REPLAY_GATE"),
            "1",
            StringComparison.Ordinal);

        string? replayWav = ResolveReplayWav();
        if (string.IsNullOrWhiteSpace(replayWav) || !File.Exists(replayWav))
        {
            FailOrSkip(required, "SUBFLOAT_REPLAY_WAV (nasa424_music_48k.wav) not found. Run tools/fixtures/fetch-replay-fixture.sh --verify.");
            return;
        }

        string? appExe = ResolveAppExe();
        if (string.IsNullOrWhiteSpace(appExe) || !File.Exists(appExe))
        {
            FailOrSkip(required, $"SubFloat.exe not found (checked SUBFLOAT_REPLAY_APP_EXE and build outputs; got '{appExe ?? "<null>"}').");
            return;
        }

        string? burnerExe = ResolveBurnerExe();
        if (string.IsNullOrWhiteSpace(burnerExe) || !File.Exists(burnerExe))
        {
            FailOrSkip(required, $"SubFloat.ReplayBurner.exe not found (checked tests/SubFloat.ReplayBurner build outputs; got '{burnerExe ?? "<null>"}').");
            return;
        }

        string? modelDir = Environment.GetEnvironmentVariable(ModelStore.ModelDirEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(modelDir) || !Directory.Exists(modelDir))
        {
            FailOrSkip(required, $"{ModelStore.ModelDirEnvironmentVariable} is not set or missing.");
            return;
        }

        string? ct2Native = Environment.GetEnvironmentVariable(Ct2NativeEnvVar);
        if (string.IsNullOrWhiteSpace(ct2Native) || !File.Exists(ct2Native))
        {
            FailOrSkip(required, $"{Ct2NativeEnvVar} (subfloat_ct2.dll) is not set or missing.");
            return;
        }

        // Verify required models are installed in SUBFLOAT_MODEL_DIR.
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var modelStore = new ModelStore(modelDir);
        string[] requiredModels =
        [
            AsrModelAdvisor.StreamingEnglish,
            AsrModelAdvisor.OnlinePunctuationEnglish,
            OfflineTranslationModelAdvisor.StandardPack,
            OfflineTranslationModelAdvisor.LightPack,
        ];
        foreach (string modelId in requiredModels)
        {
            ModelCatalogEntry? entry = catalog.FindById(modelId);
            if (entry is null || !modelStore.GetInstallInfo(entry).IsInstalled)
            {
                FailOrSkip(required, $"Required catalog model '{modelId}' is not installed in SUBFLOAT_MODEL_DIR.");
                return;
            }
        }

        // Verify WAV header matches the pinned 48 kHz 2 ch float32 224.30 s fixture.
        using (var wavStream = File.OpenRead(replayWav))
        {
            var reader = new WavReader(wavStream);
            Assert.Equal(48_000, reader.Format.SampleRate);
            Assert.Equal(2, reader.Format.Channels);
            Assert.Equal(WavEncoding.Float32, reader.Encoding);
            Assert.Equal(ExpectedFrameCount, reader.FrameCount);
        }

        string repoRoot = FindRepoRoot();
        string refTextPath = Path.Combine(repoRoot, "tests", "fixtures", "replay", "nasa424_ref.txt");
        Assert.True(File.Exists(refTextPath), $"Missing reference transcript: {refTextPath}");
        string referenceText = await File.ReadAllTextAsync(refTextPath, TestContext.Current.CancellationToken);

        bool standardPack = OfflineTranslationModelAdvisor.SelectEnglishToVietnamese(
            OfflineTranslationTier.Auto,
            HardwareProfile.Detect(null).TotalMemoryBytes) == OfflineTranslationModelAdvisor.StandardPack;
        double privateRamCeilingMb = standardPack
            ? P0EReplayReportCodec.MaxDualStandardPrivateRamMb
            : P0EReplayReportCodec.MaxDualLightPrivateRamMb;

        string outDir = Environment.GetEnvironmentVariable("SUBFLOAT_REPLAY_OUT_DIR")
            ?? Path.Combine(repoRoot, "artifacts", "p0e-replay-gate");
        Directory.CreateDirectory(outDir);

        output.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"Replay gate starting: exe={Path.GetFileName(appExe)}, burner={Path.GetFileName(burnerExe)}, tier={(standardPack ? "Standard" : "Light")}, privateCeiling={privateRamCeilingMb:0} MB, hostCPUs={Environment.ProcessorCount}"));

        // Pass 1: CI fast VM pass (4 logical CPUs idle, auto ASR threads matching the real app default on this VM).
        (P0EReplayPassReport idlePass, IReadOnlyList<TranscriptDumpRecord> idleRecords, string idleLog) =
            await RunPassAsync(
                passName: P0EReplayReportCodec.CiFastVmPassName,
                appExe: appExe,
                burnerExe: burnerExe,
                replayWav: replayWav,
                modelDir: modelDir,
                ct2Native: ct2Native,
                referenceText: referenceText,
                privateRamCeilingMb: privateRamCeilingMb,
                logicalCoreCount: P0EReplayReportCodec.CiFastVmAffinityCores,
                asrThreads: 0,
                withCpuContention: false,
                ct: TestContext.Current.CancellationToken);

        // Pass 2: Dell-class constrained pass (3 logical CPUs + 2-thread 50% duty-cycle C# burner ≈ 2 effective cores,
        // with explicit 2-thread ASR running simultaneously against local MT; enforces <= 520 ms commit->tr p95 (target ~500 ms) and <= 550 ms final->tr p95).
        (P0EReplayPassReport contendedPass, IReadOnlyList<TranscriptDumpRecord> contendedRecords, string contendedLog) =
            await RunPassAsync(
                passName: P0EReplayReportCodec.DellConstrainedPassName,
                appExe: appExe,
                burnerExe: burnerExe,
                replayWav: replayWav,
                modelDir: modelDir,
                ct2Native: ct2Native,
                referenceText: referenceText,
                privateRamCeilingMb: privateRamCeilingMb,
                logicalCoreCount: P0EReplayReportCodec.DellConstrainedAffinityCores,
                asrThreads: 2,
                withCpuContention: true,
                ct: TestContext.Current.CancellationToken);

        bool overallPassed = idlePass.Passed && contendedPass.Passed;
        var report = new P0EReplayReport(
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            RuntimeOs: Environment.OSVersion.VersionString,
            HostProcessorCount: Environment.ProcessorCount,
            FixtureId: "nasa424_music_48k",
            FixtureDurationSec: ExpectedClipDurationSec,
            PrivateRamCeilingMb: privateRamCeilingMb,
            StandardOfflinePack: standardPack,
            IdlePass: idlePass,
            ContendedPass: contendedPass,
            OverallPassed: overallPassed);

        string reportMd = P0EReplayReportCodec.BuildReportMarkdown(report);
        string thirtyMd = P0EReplayReportCodec.BuildThirtySegmentsMarkdown(idleRecords, report);

        CancellationToken ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(Path.Combine(outDir, "p0e-replay-report.json"), P0EReplayReportCodec.SerializeJson(report), new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(outDir, "p0e-replay-report.md"), reportMd, new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(outDir, "p0e-replay-30-segments.md"), thirtyMd, new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(outDir, "subfloat-idle.log"), idleLog, new UTF8Encoding(false), ct);
        await File.WriteAllTextAsync(Path.Combine(outDir, "subfloat-contended.log"), contendedLog, new UTF8Encoding(false), ct);

        output.WriteLine(reportMd);

        // Privacy check: default subfloat.log must NEVER contain English or Vietnamese transcript text.
        AssertNoTranscriptLeak(P0EReplayReportCodec.CiFastVmPassName, idleLog, idleRecords);
        AssertNoTranscriptLeak(P0EReplayReportCodec.DellConstrainedPassName, contendedLog, contendedRecords);

        Assert.True(idlePass.Passed, $"CI fast VM pass failed: {string.Join("; ", idlePass.Failures)}\nIdle log tail:\n{Tail(idleLog)}");
        Assert.True(contendedPass.Passed, $"Dell-class constrained pass failed: {string.Join("; ", contendedPass.Failures)}\nContended log tail:\n{Tail(contendedLog)}");
        Assert.True(contendedRecords.Count >= P0EReplayReportCodec.MinTranslatedFinals);
    }

    private async Task<(P0EReplayPassReport Report, IReadOnlyList<TranscriptDumpRecord> Records, string LogText)> RunPassAsync(
        string passName,
        string appExe,
        string burnerExe,
        string replayWav,
        string modelDir,
        string ct2Native,
        string referenceText,
        double privateRamCeilingMb,
        int logicalCoreCount,
        int asrThreads,
        bool withCpuContention,
        CancellationToken ct)
    {
        string dataDir = _temp.Combine(passName);
        Directory.CreateDirectory(dataDir);
        string dumpPath = _temp.Combine($"{passName}-transcript.jsonl");
        string logFile = Path.Combine(dataDir, "logs", RollingFileLogSink.FileName);

        SeedDualStandardSettings(dataDir, asrThreads);

        nuint affinityMask = ComputeAffinityMask(logicalCoreCount);
        string requestedMaskHex = $"0x{(ulong)affinityMask:X}";

        using var job = FourCoreJobObject.Create(affinityMask);
        Process? contentionHelper = null;
        Process? appProcess = null;

        try
        {
            if (withCpuContention)
            {
                contentionHelper = await StartContentionHelperAsync(burnerExe, job, ct).ConfigureAwait(false);
            }

            string[] appArgs =
            [
                "--demo",
                replayWav,
                "--data-dir",
                dataDir,
                "--dump-transcript",
                dumpPath,
                DemoOptions.AutoExitFlag,
            ];
            var envOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["DOTNET_PROCESSOR_COUNT"] = logicalCoreCount.ToString(CultureInfo.InvariantCulture),
                [ModelStore.ModelDirEnvironmentVariable] = modelDir,
                [Ct2NativeEnvVar] = ct2Native,
            };

            var sw = Stopwatch.StartNew();
            appProcess = job.StartSuspendedAndResume(appExe, appArgs, envOverrides);

            double peakWsMb = 0;
            double peakPrivMb = 0;
            double lastWsMb = 0;
            double lastPrivMb = 0;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(PassTimeout);

            Task exitTask = appProcess.WaitForExitAsync(timeoutCts.Token);
            while (!exitTask.IsCompleted)
            {
                SampleProcessMemory(appProcess, ref peakWsMb, ref peakPrivMb, ref lastWsMb, ref lastPrivMb);
                try
                {
                    await Task.WhenAny(exitTask, Task.Delay(MemoryPollInterval, timeoutCts.Token)).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            if (!appProcess.HasExited)
            {
                TryKill(appProcess);
                throw new TimeoutException($"Pass '{passName}' exceeded hard cap of {PassTimeout.TotalSeconds:0} s.");
            }

            sw.Stop();
            int exitCode = appProcess.ExitCode;

            double? burnerCpuSec = null;
            bool? burnerAliveAtEnd = null;
            if (contentionHelper is not null)
            {
                contentionHelper.Refresh();
                burnerAliveAtEnd = !contentionHelper.HasExited;
                burnerCpuSec = Math.Round(contentionHelper.TotalProcessorTime.TotalSeconds, 2);
                StopContentionHelperGracefully(contentionHelper);
            }

            string logText = ReadShared(logFile);
            string dumpText = File.Exists(dumpPath) ? await File.ReadAllTextAsync(dumpPath, ct).ConfigureAwait(false) : string.Empty;
            IReadOnlyList<TranscriptDumpRecord> records = P0EReplayReportCodec.ParseTranscriptDump(dumpText);

            P0ESessionSummaryMetrics? summary = P0EReplayReportCodec.ParseSessionSummary(logText);
            P0EProcessAffinityInfo? affinity = P0EReplayReportCodec.ParseProcessAffinity(logText);
            P0EPostReleaseMemoryInfo? postMem = P0EReplayReportCodec.ParsePostReleaseMemory(logText);
            int slowLogWarnings = P0EReplayReportCodec.CountSlowWarningsInLog(logText);

            double postWsMb = postMem?.WorkingSetMb ?? lastWsMb;
            double postPrivMb = postMem?.PrivateMb ?? lastPrivMb;
            double postReleaseMb = Math.Max(0, peakPrivMb - postPrivMb);

            string hypothesis = string.Join(' ', records.Select(static r => r.SourceText));
            (double wer, int edits, int refWords, int hypWords) = P0EReplayReportCodec.ComputeFillerStrippedWer(referenceText, hypothesis);
            int translatedCount = records.Count(static r => r.HasFinalTranslation);
            int refinedCount = records.Count(static r => r.Refined);
            int[] untranslatedSegIds = records
                .Where(static r => !r.HasFinalTranslation)
                .Select(static r => r.SegmentId)
                .ToArray();

            var rawReport = new P0EReplayPassReport(
                PassName: passName,
                ExitCode: exitCode,
                WallDurationSec: Math.Round(sw.Elapsed.TotalSeconds, 2),
                RequestedAffinityMaskHex: requestedMaskHex,
                ObservedAffinityMaskHex: affinity?.AffinityMaskHex ?? "missing",
                ObservedProcessorCount: affinity?.ProcessorCount ?? 0,
                SessionSummary: summary,
                PeakWorkingSetMb: Math.Round(peakWsMb, 1),
                PeakPrivateMb: Math.Round(peakPrivMb, 1),
                PostStopWorkingSetMb: Math.Round(postWsMb, 1),
                PostStopPrivateMb: Math.Round(postPrivMb, 1),
                PostStopPrivateReleaseMb: Math.Round(postReleaseMb, 1),
                EnglishWer: wer,
                WordEdits: edits,
                RefWords: refWords,
                HypWords: hypWords,
                DumpedFinalsCount: records.Count,
                TranslatedFinalsCount: translatedCount,
                RefinedFinalsCount: refinedCount,
                UntranslatedFinalSegmentIds: untranslatedSegIds,
                SlowerThanRealTimeLogWarnings: slowLogWarnings,
                ContentionHelperCpuSeconds: burnerCpuSec,
                ContentionHelperAliveAtEnd: burnerAliveAtEnd,
                Passed: false,
                Failures: []);

            (bool passed, IReadOnlyList<string> failures) = P0EReplayReportCodec.EvaluatePass(rawReport, privateRamCeilingMb);
            P0EReplayPassReport finalReport = rawReport with { Passed = passed, Failures = failures };

            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[{passName}] exit={exitCode}, wall={finalReport.WallDurationSec:0.0}s, affinity={finalReport.ObservedAffinityMaskHex}/{finalReport.ObservedProcessorCount}, finals={summary?.Finals ?? -1} (forced={summary?.ForcedFinals ?? -1}), commitToTr p95={summary?.CommitToTrP95Ms ?? -1}ms, finalToTr p95={summary?.FinalToTrP95Ms ?? -1}ms, asrRtf p95={summary?.AsrRtfP95 ?? -1:0.000}, behind={summary?.MaxChunksBehind ?? -1}, rewrites={summary?.CommittedRewrites ?? -1}, trFail={summary?.TranslationFailures ?? -1}, untr={summary?.UntranslatedFinals ?? -1}, WER={wer * 100:0.00}% ({edits}/{refWords}), peakPriv={peakPrivMb:0.0}MB -> post={postPrivMb:0.0}MB (release {postReleaseMb:0.0}MB), burnerCpu={(burnerCpuSec is { } bc ? $"{bc:0.0}s" : "n/a")}, passed={passed}"));

            return (finalReport, records, logText);
        }
        finally
        {
            TryKill(contentionHelper);
            contentionHelper?.Dispose();
            TryKill(appProcess);
            appProcess?.Dispose();
        }
    }

    private static void SeedDualStandardSettings(string dataDir, int asrThreads)
    {
        var store = new SettingsStore(Path.Combine(dataDir, "settings.json"));
        var settings = new AppSettings();
        settings.Languages.Source = "en";
        settings.Languages.SourceExplicit = true;
        settings.Languages.Target = "vi";
        settings.Captions.Mode = CaptionMode.Dual;
        settings.Asr.ModelId = AsrModelAdvisor.StreamingEnglish;
        settings.Asr.Threads = asrThreads;
        settings.Translation.Provider = TranslationProvider.Local;
        settings.Translation.OfflineTier = OfflineTranslationTier.Auto;
        settings.History.Enabled = true;
        store.Save(settings);
    }

    /// <summary>
    /// Starts the isolated test-only C# 2-thread 50% duty-cycle CPU contention helper inside the same 4-core Job
    /// Object and waits for its <c>READY</c> handshake so real CPU contention is guaranteed before the app starts.
    /// </summary>
    private static async Task<Process> StartContentionHelperAsync(string burnerExe, FourCoreJobObject job, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(burnerExe)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--threads");
        psi.ArgumentList.Add("2");
        psi.ArgumentList.Add("--duty");
        psi.ArgumentList.Add("0.50");
        psi.ArgumentList.Add("--sleep-ms");
        psi.ArgumentList.Add("10");
        psi.ArgumentList.Add("--max-seconds");
        psi.ArgumentList.Add(((int)Math.Ceiling(PassTimeout.TotalSeconds) + 30).ToString(CultureInfo.InvariantCulture));

        Process helper = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start CPU contention helper '{burnerExe}'.");
        try
        {
            job.Assign(helper);
            using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readyCts.CancelAfter(TimeSpan.FromSeconds(10));
            string? line = await helper.StandardOutput.ReadLineAsync(readyCts.Token).ConfigureAwait(false);
            if (!string.Equals(line?.Trim(), "READY", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"CPU contention helper did not emit READY handshake (got '{line ?? "<eof>"}').");
            }

            return helper;
        }
        catch
        {
            TryKill(helper);
            helper.Dispose();
            throw;
        }
    }

    private static void StopContentionHelperGracefully(Process helper)
    {
        try
        {
            if (!helper.HasExited)
            {
                helper.StandardInput.Close();
                helper.WaitForExit(3_000);
            }
        }
        catch (Exception)
        {
        }
    }

    private static void SampleProcessMemory(
        Process process,
        ref double peakWsMb,
        ref double peakPrivMb,
        ref double lastWsMb,
        ref double lastPrivMb)
    {
        try
        {
            if (process.HasExited)
            {
                return;
            }

            process.Refresh();
            double ws = process.WorkingSet64 / (1024.0 * 1024.0);
            double priv = process.PrivateMemorySize64 / (1024.0 * 1024.0);
            lastWsMb = ws;
            lastPrivMb = priv;
            if (ws > peakWsMb)
            {
                peakWsMb = ws;
            }

            if (priv > peakPrivMb)
            {
                peakPrivMb = priv;
            }
        }
        catch (InvalidOperationException)
        {
            // Process exited between HasExited and Refresh.
        }
    }

    private static void AssertNoTranscriptLeak(string passName, string logText, IReadOnlyList<TranscriptDumpRecord> records)
    {
        Assert.True(logText.Length > 0, $"Expected non-empty subfloat.log for {passName}.");
        string? leak = P0EReplayReportCodec.FindTranscriptLeak(logText, records);
        Assert.True(leak is null, $"Transcript text leaked into {passName} subfloat.log: '{leak}'.");
    }

    private static void FailOrSkip(bool required, string reason)
    {
        if (required)
        {
            Assert.Fail($"[SUBFLOAT_REQUIRE_REPLAY_GATE=1] {reason}");
        }

        Assert.Skip(reason);
    }

    private static string? ResolveReplayWav()
    {
        string? explicitWav = Environment.GetEnvironmentVariable("SUBFLOAT_REPLAY_WAV");
        if (!string.IsNullOrWhiteSpace(explicitWav))
        {
            return explicitWav;
        }

        string? fixtureDir = Environment.GetEnvironmentVariable("SUBFLOAT_FIXTURE_DIR");
        if (!string.IsNullOrWhiteSpace(fixtureDir))
        {
            string candidate = Path.Combine(fixtureDir, "replay", "nasa424_music_48k.wav");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? ResolveAppExe()
    {
        string? explicitExe = Environment.GetEnvironmentVariable("SUBFLOAT_REPLAY_APP_EXE");
        if (!string.IsNullOrWhiteSpace(explicitExe))
        {
            return explicitExe;
        }

        string repoRoot = FindRepoRoot();
        string[] candidates =
        [
            Path.Combine(repoRoot, "src", "SubFloat.App", "bin", "Release", "net10.0-windows", "SubFloat.exe"),
            Path.Combine(repoRoot, "src", "SubFloat.App", "bin", "Debug", "net10.0-windows", "SubFloat.exe"),
            Path.Combine(AppContext.BaseDirectory, "SubFloat.exe"),
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    private static string? ResolveBurnerExe()
    {
        string repoRoot = FindRepoRoot();
        string[] candidates =
        [
            Path.Combine(repoRoot, "tests", "SubFloat.ReplayBurner", "bin", "Release", "net10.0", "SubFloat.ReplayBurner.exe"),
            Path.Combine(repoRoot, "tests", "SubFloat.ReplayBurner", "bin", "Debug", "net10.0", "SubFloat.ReplayBurner.exe"),
            Path.Combine(AppContext.BaseDirectory, "SubFloat.ReplayBurner.exe"),
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return candidates[0];
    }

    private static string FindRepoRoot()
    {
        for (string? dir = AppContext.BaseDirectory; dir is not null; dir = Path.GetDirectoryName(dir))
        {
            if (File.Exists(Path.Combine(dir, "SubFloat.slnx")))
            {
                return dir;
            }
        }

        throw new DirectoryNotFoundException($"Could not locate SubFloat.slnx walking up from {AppContext.BaseDirectory}.");
    }

    private static nuint ComputeAffinityMask(int maxLogicalCores)
    {
        int targetCores = Math.Max(1, maxLogicalCores);
        nuint available = 0xF;
        if (GetProcessAffinityMask(GetCurrentProcess(), out nuint processMask, out _))
        {
            available = processMask;
        }

        ulong mask = 0;
        ulong bits = available;
        int picked = 0;
        for (int bit = 0; bit < 64 && picked < targetCores; bit++)
        {
            ulong flag = 1UL << bit;
            if ((bits & flag) != 0)
            {
                mask |= flag;
                picked++;
            }
        }

        return mask == 0 ? (nuint)1 : (nuint)mask;
    }

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static string Tail(string text, int maxChars = 4_000) =>
        text.Length <= maxChars ? text : text[^maxChars..];

    private static void TryKill(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5_000);
            }
        }
        catch (Exception)
        {
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetProcessAffinityMask(nint hProcess, out nuint lpProcessAffinityMask, out nuint lpSystemAffinityMask);

    /// <summary>
    /// Windows Job Object enforcing both <c>JOB_OBJECT_LIMIT_AFFINITY</c> (4 logical CPUs) and
    /// <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so every assigned child process stays CPU-clamped and is
    /// unconditionally terminated on cleanup. Supports <c>CREATE_SUSPENDED</c> launch so assigned processes execute
    /// zero instructions outside the affinity mask.
    /// </summary>
    private sealed class FourCoreJobObject : IDisposable
    {
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitAffinity = 0x00000010;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const uint CreateSuspended = 0x00000004;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint CreateNoWindow = 0x08000000;

        private nint _handle;

        private FourCoreJobObject(nint handle) => _handle = handle;

        public static FourCoreJobObject Create(nuint affinityMask)
        {
            nint handle = CreateJobObjectW(0, null);
            if (handle == 0)
            {
                throw new InvalidOperationException($"CreateJobObjectW failed (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose | JobObjectLimitAffinity,
                    Affinity = affinityMask,
                },
            };

            int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            nint ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, ptr, (uint)size))
                {
                    int err = Marshal.GetLastWin32Error();
                    _ = CloseHandle(handle);
                    throw new InvalidOperationException($"SetInformationJobObject(affinity=0x{(ulong)affinityMask:X}) failed (Win32 error {err}).");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return new FourCoreJobObject(handle);
        }

        public void Assign(Process process)
        {
            if (_handle == 0)
            {
                return;
            }

            if (!AssignProcessToJobObject(_handle, process.Handle))
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException($"AssignProcessToJobObject(pid={process.Id}) failed (Win32 error {err}).");
            }
        }

        /// <summary>
        /// Creates a child process in the suspended state, assigns it to this 4-CPU Job Object before its first
        /// instruction runs, and then resumes its primary thread.
        /// </summary>
        public Process StartSuspendedAndResume(string exePath, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> envOverrides)
        {
            if (_handle == 0)
            {
                throw new ObjectDisposedException(nameof(FourCoreJobObject));
            }

            var cmdLine = new StringBuilder(QuoteArg(exePath));
            foreach (string arg in args)
            {
                cmdLine.Append(' ');
                cmdLine.Append(QuoteArg(arg));
            }

            char[] envBlock = BuildUnicodeEnvironmentBlock(envOverrides);
            GCHandle envHandle = GCHandle.Alloc(envBlock, GCHandleType.Pinned);
            var startupInfo = new StartupInfoW
            {
                Cb = (uint)Marshal.SizeOf<StartupInfoW>(),
            };
            ProcessInformation procInfo = default;

            try
            {
                bool created = CreateProcessW(
                    lpApplicationName: exePath,
                    lpCommandLine: cmdLine,
                    lpProcessAttributes: 0,
                    lpThreadAttributes: 0,
                    bInheritHandles: false,
                    dwCreationFlags: CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow,
                    lpEnvironment: envHandle.AddrOfPinnedObject(),
                    lpCurrentDirectory: Path.GetDirectoryName(exePath),
                    ref startupInfo,
                    out procInfo);
                if (!created)
                {
                    throw new InvalidOperationException($"CreateProcessW('{exePath}') failed (Win32 error {Marshal.GetLastWin32Error()}).");
                }

                if (!AssignProcessToJobObject(_handle, procInfo.ProcessHandle))
                {
                    int err = Marshal.GetLastWin32Error();
                    _ = TerminateProcess(procInfo.ProcessHandle, 1);
                    throw new InvalidOperationException($"AssignProcessToJobObject(pid={procInfo.ProcessId}) failed (Win32 error {err}).");
                }

                // Open the managed Process and force its OS handle open while suspended so ExitCode/WaitForExitAsync
                // remain valid even if the child exits immediately after ResumeThread.
                Process managed = Process.GetProcessById((int)procInfo.ProcessId);
                _ = managed.Handle;
                uint prevSuspend = ResumeThread(procInfo.ThreadHandle);
                if (prevSuspend == uint.MaxValue)
                {
                    int err = Marshal.GetLastWin32Error();
                    _ = TerminateProcess(procInfo.ProcessHandle, 1);
                    managed.Dispose();
                    throw new InvalidOperationException($"ResumeThread(pid={procInfo.ProcessId}) failed (Win32 error {err}).");
                }

                return managed;
            }
            finally
            {
                envHandle.Free();
                if (procInfo.ThreadHandle != 0)
                {
                    _ = CloseHandle(procInfo.ThreadHandle);
                }

                if (procInfo.ProcessHandle != 0)
                {
                    _ = CloseHandle(procInfo.ProcessHandle);
                }
            }
        }

        public void Dispose()
        {
            nint h = Interlocked.Exchange(ref _handle, 0);
            if (h != 0)
            {
                _ = CloseHandle(h);
            }
        }

        private static char[] BuildUnicodeEnvironmentBlock(IReadOnlyDictionary<string, string> overrides)
        {
            var merged = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                if (entry.Key is string key && entry.Value is string value)
                {
                    merged[key] = value;
                }
            }

            foreach (KeyValuePair<string, string> kv in overrides)
            {
                merged[kv.Key] = kv.Value;
            }

            var sb = new StringBuilder(4_096);
            foreach (KeyValuePair<string, string> kv in merged)
            {
                sb.Append(kv.Key);
                sb.Append('=');
                sb.Append(kv.Value);
                sb.Append('\0');
            }

            sb.Append('\0');
            return sb.ToString().ToCharArray();
        }

        private static string QuoteArg(string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0)
            {
                return arg;
            }

            var sb = new StringBuilder(arg.Length + 4);
            sb.Append('"');
            int backslashes = 0;
            foreach (char ch in arg)
            {
                if (ch == '\\')
                {
                    backslashes++;
                }
                else if (ch == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }

                    sb.Append(ch);
                }
            }

            if (backslashes > 0)
            {
                sb.Append('\\', backslashes * 2);
            }

            sb.Append('"');
            return sb.ToString();
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct StartupInfoW
        {
            public uint Cb;
            public string? Reserved;
            public string? Desktop;
            public string? Title;
            public uint X;
            public uint Y;
            public uint XSize;
            public uint YSize;
            public uint XCountChars;
            public uint YCountChars;
            public uint FillAttribute;
            public uint Flags;
            public ushort ShowWindow;
            public ushort Reserved2;
            public nint Reserved2Ptr;
            public nint StdInput;
            public nint StdOutput;
            public nint StdError;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessInformation
        {
            public nint ProcessHandle;
            public nint ThreadHandle;
            public uint ProcessId;
            public uint ThreadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern nint CreateJobObjectW(nint lpJobAttributes, string? lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool SetInformationJobObject(nint hJob, int infoType, nint lpJobObjectInfo, uint cbJobObjectInfoLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool AssignProcessToJobObject(nint hJob, nint hProcess);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CreateProcessW(
            string? lpApplicationName,
            StringBuilder lpCommandLine,
            nint lpProcessAttributes,
            nint lpThreadAttributes,
            bool bInheritHandles,
            uint dwCreationFlags,
            nint lpEnvironment,
            string? lpCurrentDirectory,
            ref StartupInfoW lpStartupInfo,
            out ProcessInformation lpProcessInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern uint ResumeThread(nint hThread);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool TerminateProcess(nint hProcess, uint uExitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CloseHandle(nint hObject);
    }
}
