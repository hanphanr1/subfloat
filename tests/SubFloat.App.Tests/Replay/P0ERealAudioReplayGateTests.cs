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
/// process inside a Windows 4-logical-CPU Job Object (<c>JOB_OBJECT_LIMIT_AFFINITY</c> + <c>DOTNET_PROCESSOR_COUNT=4</c>)
/// under idle and 2-thread 50% duty-cycle CPU contention, verifying Vi lag, bounded freshness, ASR RTF, smoothness,
/// Dual+Standard RAM ceiling, privacy-safe logging, continuous EN WER, and 30 real EN/VI outputs.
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
            $"Replay gate starting: exe={Path.GetFileName(appExe)}, tier={(standardPack ? "Standard" : "Light")}, privateCeiling={privateRamCeilingMb:0} MB, hostCPUs={Environment.ProcessorCount}"));

        // Pass 1: Idle 4-core pass.
        (P0EReplayPassReport idlePass, IReadOnlyList<TranscriptDumpRecord> idleRecords, string idleLog) =
            await RunPassAsync(
                passName: "idle-4core",
                appExe: appExe,
                replayWav: replayWav,
                modelDir: modelDir,
                ct2Native: ct2Native,
                referenceText: referenceText,
                privateRamCeilingMb: privateRamCeilingMb,
                withCpuContention: false,
                ct: TestContext.Current.CancellationToken);

        // Pass 2: Contended 4-core pass (2-thread 50% duty-cycle helper in the same 4-core Job Object).
        (P0EReplayPassReport contendedPass, IReadOnlyList<TranscriptDumpRecord> contendedRecords, string contendedLog) =
            await RunPassAsync(
                passName: "contended-4core",
                appExe: appExe,
                replayWav: replayWav,
                modelDir: modelDir,
                ct2Native: ct2Native,
                referenceText: referenceText,
                privateRamCeilingMb: privateRamCeilingMb,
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

        // Privacy check: default subfloat.log must NEVER contain NASA transcript text.
        AssertNoTranscriptLeak("idle-4core", idleLog);
        AssertNoTranscriptLeak("contended-4core", contendedLog);

        Assert.True(idlePass.Passed, $"Idle 4-core pass failed: {string.Join("; ", idlePass.Failures)}\nIdle log tail:\n{Tail(idleLog)}");
        Assert.True(contendedPass.Passed, $"Contended 4-core pass failed: {string.Join("; ", contendedPass.Failures)}\nContended log tail:\n{Tail(contendedLog)}");
        Assert.True(contendedRecords.Count >= P0EReplayReportCodec.MinTranslatedFinals);
    }

    private async Task<(P0EReplayPassReport Report, IReadOnlyList<TranscriptDumpRecord> Records, string LogText)> RunPassAsync(
        string passName,
        string appExe,
        string replayWav,
        string modelDir,
        string ct2Native,
        string referenceText,
        double privateRamCeilingMb,
        bool withCpuContention,
        CancellationToken ct)
    {
        string dataDir = _temp.Combine(passName);
        Directory.CreateDirectory(dataDir);
        string dumpPath = _temp.Combine($"{passName}-transcript.jsonl");
        string logFile = Path.Combine(dataDir, "logs", RollingFileLogSink.FileName);

        SeedDualStandardSettings(dataDir);

        nuint affinityMask = ComputeFourCoreAffinityMask();
        string requestedMaskHex = $"0x{(ulong)affinityMask:X}";

        using var job = FourCoreJobObject.Create(affinityMask);
        Process? contentionHelper = null;
        Process? appProcess = null;

        try
        {
            if (withCpuContention)
            {
                contentionHelper = StartContentionHelper(job);
            }

            var psi = new ProcessStartInfo(appExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--demo");
            psi.ArgumentList.Add(replayWav);
            psi.ArgumentList.Add("--data-dir");
            psi.ArgumentList.Add(dataDir);
            psi.ArgumentList.Add("--dump-transcript");
            psi.ArgumentList.Add(dumpPath);
            psi.ArgumentList.Add(DemoOptions.AutoExitFlag);

            psi.Environment["DOTNET_PROCESSOR_COUNT"] = "4";
            psi.Environment[ModelStore.ModelDirEnvironmentVariable] = modelDir;
            psi.Environment[Ct2NativeEnvVar] = ct2Native;

            var sw = Stopwatch.StartNew();
            appProcess = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {appExe}.");
            job.Assign(appProcess);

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
            int translatedCount = records.Count(static r => !string.IsNullOrWhiteSpace(r.TranslationText));
            int refinedCount = records.Count(static r => r.Refined);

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
                SlowerThanRealTimeLogWarnings: slowLogWarnings,
                Passed: false,
                Failures: []);

            (bool passed, IReadOnlyList<string> failures) = P0EReplayReportCodec.EvaluatePass(rawReport, privateRamCeilingMb);
            P0EReplayPassReport finalReport = rawReport with { Passed = passed, Failures = failures };

            output.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"[{passName}] exit={exitCode}, wall={finalReport.WallDurationSec:0.1}s, affinity={finalReport.ObservedAffinityMaskHex}/{finalReport.ObservedProcessorCount}, finals={summary?.Finals ?? -1} (forced={summary?.ForcedFinals ?? -1}), commitToTr p95={summary?.CommitToTrP95Ms ?? -1}ms, finalToTr p95={summary?.FinalToTrP95Ms ?? -1}ms, asrRtf p95={summary?.AsrRtfP95 ?? -1:0.000}, behind={summary?.MaxChunksBehind ?? -1}, rewrites={summary?.CommittedRewrites ?? -1}, WER={wer * 100:0.2}% ({edits}/{refWords}), peakPriv={peakPrivMb:0.1}MB -> post={postPrivMb:0.1}MB (release {postReleaseMb:0.1}MB), passed={passed}"));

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

    private static void SeedDualStandardSettings(string dataDir)
    {
        var store = new SettingsStore(Path.Combine(dataDir, "settings.json"));
        var settings = new AppSettings();
        settings.Languages.Source = "en";
        settings.Languages.SourceExplicit = true;
        settings.Languages.Target = "vi";
        settings.Captions.Mode = CaptionMode.Dual;
        settings.Asr.ModelId = AsrModelAdvisor.StreamingEnglish;
        settings.Asr.Threads = 0;
        settings.Translation.Provider = TranslationProvider.Local;
        settings.Translation.OfflineTier = OfflineTranslationTier.Auto;
        settings.History.Enabled = true;
        store.Save(settings);
    }

    /// <summary>
    /// Starts an isolated 2-thread 50% duty-cycle (10 ms busy / 10 ms sleep) helper process inside the same 4-core
    /// Job Object to simulate concurrent browser video decoding without contaminating <c>SubFloat.exe</c> RAM counters.
    /// </summary>
    private static Process StartContentionHelper(FourCoreJobObject job)
    {
        const string script =
            "$workers = 1..2 | ForEach-Object { " +
            "$t = [System.Threading.Thread]::new([System.Threading.ThreadStart]{ " +
            "$sw = [System.Diagnostics.Stopwatch]::new(); " +
            "while ($true) { $sw.Restart(); while ($sw.ElapsedMilliseconds -lt 10) { [void][Math]::Sqrt(12345.6789) }; [System.Threading.Thread]::Sleep(10) } " +
            "}); $t.IsBackground = $true; $t.Start(); $t }; " +
            "[System.Threading.Thread]::Sleep([System.Threading.Timeout]::Infinite)";

        string shell = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe"))
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PowerShell", "7", "pwsh.exe")
            : "powershell.exe";

        var psi = new ProcessStartInfo(shell)
        {
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoLogo");
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(script);

        Process helper = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start CPU contention helper process.");
        job.Assign(helper);
        return helper;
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

    private static void AssertNoTranscriptLeak(string passName, string logText)
    {
        Assert.DoesNotContain("artificial intelligence", logText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("burn scars", logText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("transformer architectures", logText, StringComparison.OrdinalIgnoreCase);
        Assert.True(logText.Length > 0, $"Expected non-empty subfloat.log for {passName}.");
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

    private static nuint ComputeFourCoreAffinityMask()
    {
        nuint available = 0xF;
        if (GetProcessAffinityMask(GetCurrentProcess(), out nuint processMask, out _))
        {
            available = processMask;
        }

        ulong mask = 0;
        ulong bits = available;
        int picked = 0;
        for (int bit = 0; bit < 64 && picked < 4; bit++)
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
    /// unconditionally terminated on cleanup.
    /// </summary>
    private sealed class FourCoreJobObject : IDisposable
    {
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitAffinity = 0x00000010;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;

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

        public void Dispose()
        {
            nint h = Interlocked.Exchange(ref _handle, 0);
            if (h != 0)
            {
                _ = CloseHandle(h);
            }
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

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern bool CloseHandle(nint hObject);
    }
}
