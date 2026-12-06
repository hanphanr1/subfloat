using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using SubFloat.App.Features.Demo;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.App.Features.Shell;
using SubFloat.App.Infrastructure.Logging;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;
using FlaUiApplication = FlaUI.Core.Application;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// End-to-end FlaUI UIA3 demo launch test, AC22 RAM-light &amp; idle-CPU probe, and idle motion budget probe
/// (PLAN LC-40, SPEC §4.9, §5.4, AC22).
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(UiSmokeCollection.Name)]
public sealed class DemoE2eFlaUiTests(UiSmokeWpfHost wpf) : IDisposable
{
    /// <summary>
    /// CI hard working-set ceiling for idle WPF + WPF-UI + tray process (subtitles OFF, no model loaded).
    /// Product target for Release ReadyToRun is ~30-60 MB; Debug builds in CI carry JIT/symbol overhead while any
    /// accidental eager model load adds >= 100 MB and trips this ceiling.
    /// TODO(LC-44): document this CI hard ceiling alongside measured numbers in docs/PERF.md (SPEC AC22).
    /// </summary>
    public const double CiIdleWorkingSetCeilingMb = 160.0;

    /// <summary>
    /// Tight idle CPU ceiling (single-core percentage) over a 5 s observation window after a 3 s startup settle.
    /// Allows shared 2-vCPU CI runner scheduling jitter while catching any continuous polling timer or render loop.
    /// </summary>
    public const double CiIdleCpuCeilingPercent = 2.0;

    /// <summary>Expected keywords from tests/fixtures/speech/en_weather_forecast.wav (scripts.json).</summary>
    private static readonly string[] WeatherFixtureKeywords =
    [
        "evening", "tomorrow", "clear", "valley", "afternoon", "rain", "coast", "sunset",
        "good", "everyone", "morning", "skies", "northern", "mild", "winds",
    ];

    private static readonly TimeSpan CaptionAppearanceTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan CleanExitTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task Demo_launch_shows_live_captions_via_flaui_and_exits_cleanly()
    {
        UiSmokePaths.EnsureOutputDirectories();
        string appExe = UiSmokePaths.AppExePath;
        Assert.True(File.Exists(appExe), $"SubFloat.exe not found at {appExe}");

        string wavFixture = UiSmokePaths.ResolveSpeechFixture("en_weather_forecast.wav");
        string dataDir = _temp.Combine("demo-e2e");
        string logFile = Path.Combine(dataDir, "logs", RollingFileLogSink.FileName);

        bool hasRealAsr = HasInstalledRealAsrModel(dataDir);
        bool isCi = string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
        if (isCi)
        {
            Assert.True(
                hasRealAsr,
                "CI ui job must cache whisper-tiny in SUBFLOAT_MODEL_DIR so real Whisper ASR runs in --demo E2E.");
        }

        // Real ASR is the default for --demo; opt into scripted fallback ONLY on offline non-CI dev runs with no model.
        List<string> args =
        [
            "--demo",
            wavFixture,
            "--data-dir",
            dataDir,
            DemoOptions.AutoExitFlag,
        ];
        if (!hasRealAsr)
        {
            args.Add(DemoOptions.ScriptedAsrFlag);
        }

        var psi = new ProcessStartInfo(appExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = false,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var job = ChildProcessJob.TryCreate();
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start SubFloat.exe.");
        job?.Assign(process);
        try
        {
            using var automation = new UIA3Automation();
            // Attach by PID so FlaUI owns its own Process wrapper and never disposes the test's Process handle.
            using FlaUiApplication flaApp = FlaUiApplication.Attach(process.Id);

            List<string> observedCaptions = [];
            string? matchedKeyword = null;
            bool overlayFound = false;
            var sw = Stopwatch.StartNew();

            while (sw.Elapsed < CaptionAppearanceTimeout && !process.HasExited)
            {
                try
                {
                    Window[] windows = flaApp.GetAllTopLevelWindows(automation);
                    foreach (Window win in windows)
                    {
                        if (!string.Equals(win.Title, "SubFloat", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        overlayFound = true;
                        AutomationElement[] texts = win.FindAllDescendants(cf => cf.ByControlType(ControlType.Text));
                        foreach (AutomationElement textEl in texts)
                        {
                            string className = SafeRead(() => textEl.ClassName);
                            string name = SafeRead(() => textEl.Name);
                            if (string.Equals(className, nameof(OutlinedCaptionLine), StringComparison.Ordinal)
                                && !string.IsNullOrWhiteSpace(name))
                            {
                                if (observedCaptions.Count == 0 || !string.Equals(observedCaptions[^1], name, StringComparison.Ordinal))
                                {
                                    observedCaptions.Add(name);
                                }

                                matchedKeyword ??= FindMatchingKeyword(name, WeatherFixtureKeywords);
                            }
                        }
                    }
                }
                catch (Exception)
                {
                    // UIA tree can transiently throw while the overlay updates or initializes.
                }

                if (matchedKeyword is not null)
                {
                    break;
                }

                await Task.Delay(200, TestContext.Current.CancellationToken);
            }

            string latestCaption = observedCaptions.Count > 0 ? observedCaptions[^1] : "<none>";
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Demo E2E: realAsr={hasRealAsr}, overlayFound={overlayFound}, matchedKeyword='{matchedKeyword ?? "<none>"}', latestCaption='{latestCaption}', elapsed={sw.Elapsed.TotalSeconds:F2}s");

            Assert.True(overlayFound, "OverlayWindow ('SubFloat') did not appear during --demo launch.\nLog:\n" + ReadShared(logFile));
            Assert.NotEmpty(observedCaptions);
            Assert.False(
                string.IsNullOrWhiteSpace(matchedKeyword),
                $"Expected at least one fixture keyword from en_weather_forecast.wav in overlay captions; saw: {string.Join(" | ", observedCaptions)}\nLog:\n" + ReadShared(logFile));

            // Wait for clean auto-exit after the demo clip completes.
            using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            exitCts.CancelAfter(CleanExitTimeout);
            await process.WaitForExitAsync(exitCts.Token);

            string logText = ReadShared(logFile);
            TestContext.Current.TestOutputHelper?.WriteLine($"Demo E2E exitCode={process.ExitCode}");

            Assert.Equal(0, process.ExitCode);
            Assert.True(
                logText.Contains("Shutdown finished: clean.", StringComparison.Ordinal),
                $"Expected 'Shutdown finished: clean.' in subfloat.log.\nLog:\n{logText}");
            if (hasRealAsr)
            {
                Assert.True(
                    logText.Contains("Demo mode starting with real ASR model", StringComparison.Ordinal),
                    $"Expected 'Demo mode starting with real ASR model' in subfloat.log.\nLog:\n{logText}");
            }

            string logsDir = Path.Combine(dataDir, "logs");
            if (Directory.Exists(logsDir))
            {
                string[] crashFiles = Directory.GetFiles(logsDir, "crash-*.txt");
                Assert.Empty(crashFiles);
            }
        }
        finally
        {
            TryKillProcessTree(process);
        }
    }

    [Fact]
    public async Task Idle_app_working_set_meets_ac22_ram_light_budget()
    {
        UiSmokePaths.EnsureOutputDirectories();
        string appExe = UiSmokePaths.AppExePath;
        Assert.True(File.Exists(appExe), $"SubFloat.exe not found at {appExe}");

        string dataDir = _temp.Combine("idle-ram");
        string logFile = Path.Combine(dataDir, "logs", RollingFileLogSink.FileName);

        // Configure an installed ASR model when available (in CI, whisper-tiny is cached in SUBFLOAT_MODEL_DIR) so
        // AppController.Initialize() enters true tray-only AppStatus.Off (zero model bytes loaded, zero SetupWindow
        // opened) rather than popping up the first-run SetupWindow during the idle-RAM measurement.
        string? configuredAsrModelId = FindInstalledRealAsrModel(dataDir);
        if (configuredAsrModelId is not null)
        {
            Directory.CreateDirectory(dataDir);
            var settingsStore = new SettingsStore(Path.Combine(dataDir, "settings.json"));
            var idleSettings = new AppSettings();
            idleSettings.Asr.ModelId = configuredAsrModelId;
            settingsStore.Save(idleSettings);
        }

        var psi = new ProcessStartInfo(appExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(dataDir);

        using var job = ChildProcessJob.TryCreate();
        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start SubFloat.exe.");
        job?.Assign(process);
        try
        {
            bool started = await WaitForLogContainsAsync(logFile, " started (", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.True(started, "Idle SubFloat.exe did not report startup.\nLog:\n" + ReadShared(logFile));

            // Settle >= 3 s after startup, then observe idle CPU over >= 5 s (subtitles OFF, no model loaded).
            await Task.Delay(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);

            process.Refresh();
            Assert.False(process.HasExited, "Idle SubFloat.exe exited unexpectedly.");
            TimeSpan cpuBefore = process.TotalProcessorTime;
            var cpuWall = Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            cpuWall.Stop();

            process.Refresh();
            Assert.False(process.HasExited, "Idle SubFloat.exe exited unexpectedly during idle observation.");
            TimeSpan cpuDelta = process.TotalProcessorTime - cpuBefore;
            double idleCpuPercent = Math.Round((cpuDelta.TotalMilliseconds / Math.Max(1.0, cpuWall.Elapsed.TotalMilliseconds)) * 100.0, 2);

            double workingSetMb = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 2);
            double privateMb = Math.Round(process.PrivateMemorySize64 / (1024.0 * 1024.0), 2);
            double pagedMb = Math.Round(process.PagedMemorySize64 / (1024.0 * 1024.0), 2);
            int visibleWindowCount = CountVisibleTopLevelWindows(process.Id);
            IReadOnlyList<IdleModuleEntry> loadedModules = SnapshotProcessModules(process);
            IdleModuleBreakdown moduleBreakdown = IdleModuleClassifier.Analyze(loadedModules);
            string idleLogText = ReadShared(logFile);
            double? startupManagedHeapMb = IdleModuleClassifier.TryParseStartupManagedHeapMb(idleLogText, out double heapMb)
                ? heapMb
                : null;

            var metrics = new
            {
                timestampUtc = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                osVersion = Environment.OSVersion.VersionString,
                processorCount = Environment.ProcessorCount,
#if DEBUG
                buildConfiguration = "Debug",
#else
                buildConfiguration = "Release",
#endif
                configuredAsrModelId,
                visibleWindowCount,
                settleSeconds = 3,
                observationSeconds = Math.Round(cpuWall.Elapsed.TotalSeconds, 2),
                idleWorkingSetMb = workingSetMb,
                idlePrivateMemoryMb = privateMb,
                idlePagedMemoryMb = pagedMb,
                startupManagedHeapMb,
                idleCpuPercent,
                ciHardCeilingMb = CiIdleWorkingSetCeilingMb,
                ciIdleCpuCeilingPercent = CiIdleCpuCeilingPercent,
                productTargetRangeMb = "30-60",
                wpfUiLoaded = moduleBreakdown.WpfUiLoaded,
                wpfUiModules = moduleBreakdown.WpfUiModules,
                nativeAsrCt2AudioModules = moduleBreakdown.NativeAsrCt2AudioModules,
                loadedModuleCount = moduleBreakdown.TotalModules,
                loadedModuleImageMb = moduleBreakdown.TotalImageMb,
                moduleBreakdown = moduleBreakdown.Categories,
            };

            File.WriteAllText(UiSmokePaths.RamMetricsFile, JsonSerializer.Serialize(metrics, JsonOptions));
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"AC22 Idle RAM & CPU (5 s window, model={configuredAsrModelId ?? "<none>"}, visibleWindows={visibleWindowCount}): workingSet={workingSetMb:F2} MB, private={privateMb:F2} MB, paged={pagedMb:F2} MB, startupManagedHeap={startupManagedHeapMb?.ToString("F2", CultureInfo.InvariantCulture) ?? "n/a"} MB, idleCpu={idleCpuPercent:F2}%, modules={moduleBreakdown.TotalModules} ({moduleBreakdown.TotalImageMb:F2} MB images), wpfUiLoaded={moduleBreakdown.WpfUiLoaded}, nativeAsrCt2Audio={moduleBreakdown.NativeAsrCt2AudioModules.Count} (ceilings <= {CiIdleWorkingSetCeilingMb:F0} MB, <= {CiIdleCpuCeilingPercent:F1}% CPU)");

            foreach ((string category, IdleModuleCategorySummary summary) in moduleBreakdown.Categories)
            {
                TestContext.Current.TestOutputHelper?.WriteLine(
                    $"  Modules[{category}]: count={summary.Count}, image={summary.TotalImageMb:F2} MB, top=[{string.Join(", ", summary.TopModules)}]");
            }

            Assert.True(
                workingSetMb <= CiIdleWorkingSetCeilingMb,
                $"Idle WorkingSet {workingSetMb:F2} MB exceeded CI hard ceiling {CiIdleWorkingSetCeilingMb:F0} MB.");
            Assert.True(
                idleCpuPercent <= CiIdleCpuCeilingPercent,
                $"Idle CPU {idleCpuPercent:F2}% over {cpuWall.Elapsed.TotalSeconds:F1} s exceeded idle budget (<= {CiIdleCpuCeilingPercent:F1}% single-core ceiling).");
            Assert.Empty(moduleBreakdown.NativeAsrCt2AudioModules);

            if (configuredAsrModelId is not null)
            {
                Assert.Equal(0, visibleWindowCount);
                Assert.False(
                    moduleBreakdown.WpfUiLoaded,
                    $"Wpf.Ui assemblies must not load during tray-only idle (loaded: {string.Join(", ", moduleBreakdown.WpfUiModules)}).");
            }
        }
        finally
        {
            TryKillProcessTree(process);
        }
    }

    [Fact]
    public void Idle_overlay_has_zero_continuous_animations_zero_layout_churn_and_zero_render_loop_over_two_seconds()
    {
        (int layoutUpdates, long geometryDelta, int compositionListeners) = wpf.Invoke(() =>
        {
            var localizer = new Localizer();
            using var reduced = new ReducedMotionService(new StaticAnimationSource(animationsEnabled: false), ReducedMotionPreference.On);
            var vm = new CaptionOverlayViewModel(localizer);
            vm.AttachPresenter();
            var view = new CaptionOverlayView(vm, reduced);
            var window = new OverlayWindow(new OverlaySettings { Locked = true });
            window.CaptionContent = view;
            wpf.Track(window);
            window.ShowOverlay();
            wpf.Pump();

            // Render one static bilingual caption snapshot and allow entry fade (<= 80 ms under reduced motion) to finish.
            CaptionPresentationSnapshot snapshot = UiScreenshotGenerator.CreateSampleSnapshot(
                1,
                CaptionMode.Dual,
                "Tomorrow morning brings clear skies across the valley.",
                "Sáng mai trời quang đãng khắp vùng thung lũng phía bắc.");
            view.Render(vm.ApplySnapshot(snapshot));
            wpf.Pump();
            Thread.Sleep(250);
            wpf.Pump();

            long buildsBefore = view.GeometryCache.BuildCount;
            int layoutCount = 0;
            void OnLayoutUpdated(object? sender, EventArgs e) => layoutCount++;

            window.LayoutUpdated += OnLayoutUpdated;
            try
            {
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(2))
                {
                    wpf.Pump();
                    Thread.Sleep(50);
                }
            }
            finally
            {
                window.LayoutUpdated -= OnLayoutUpdated;
            }

            long buildsAfter = view.GeometryCache.BuildCount;
            // Attaching our own CompositionTarget.Rendering handler would itself force WPF's MediaContext into a 60 Hz
            // render loop, so we verify that no overlay element registered a per-frame Rendering hook and no active
            // layout/geometry churn occurred over the 2-second idle window.
            int activeRenderingSubscribers = CountCompositionTargetRenderingSubscribers();
            wpf.CloseTrackedWindows();

            return (layoutCount, buildsAfter - buildsBefore, activeRenderingSubscribers);
        });

        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Idle motion probe (2.0 s): layoutUpdates={layoutUpdates}, geometryBuildDelta={geometryDelta}, compositionRenderingSubscribers={compositionListeners}");

        Assert.Equal(0, layoutUpdates);
        Assert.Equal(0, geometryDelta);
        Assert.Equal(0, compositionListeners);
    }

    [Fact]
    public async Task Wpf_app_shutdown_hook_dispose_from_thread_pool_detaches_cleanly_without_throwing()
    {
        WpfAppShutdownHook hook = wpf.Invoke(() => new WpfAppShutdownHook());
        Assert.True(hook.IsAttached);

        // Reproduce AppHost.StopCoreAsync running service disposal on a thread-pool thread.
        await Task.Run(() => hook.Dispose(), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.False(hook.IsAttached);
        wpf.Pump();

        // Second Dispose from another thread-pool thread must stay an idempotent no-op.
        await Task.Run(() => hook.Dispose(), TestContext.Current.CancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private static string? FindMatchingKeyword(string captionText, IReadOnlyList<string> keywords)
    {
        string normalized = StripDiacritics(captionText).ToLowerInvariant();
        foreach (string keyword in keywords)
        {
            if (normalized.Contains(keyword, StringComparison.Ordinal))
            {
                return keyword;
            }
        }

        return null;
    }

    private static string StripDiacritics(string text)
    {
        string decomposed = text.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (char c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    private static int CountCompositionTargetRenderingSubscribers()
    {
        try
        {
            Type? mediaContextType = typeof(CompositionTarget).Assembly.GetType("System.Windows.Media.MediaContext");
            var fromMethod = mediaContextType?.GetMethod(
                "From",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static,
                binder: null,
                [typeof(System.Windows.Threading.Dispatcher)],
                modifiers: null);
            object? mediaContext = fromMethod?.Invoke(null, [System.Windows.Threading.Dispatcher.CurrentDispatcher]);
            var renderingField = mediaContextType?.GetField(
                "_rendering",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            if (renderingField?.GetValue(mediaContext) is Delegate del)
            {
                return del.GetInvocationList().Length;
            }
        }
        catch (Exception)
        {
            // Non-fatal fallback if internal WPF field name changes across .NET versions.
        }

        return 0;
    }

    private static bool HasInstalledRealAsrModel(string dataDir) =>
        FindInstalledRealAsrModel(dataDir) is not null;

    private static string? FindInstalledRealAsrModel(string dataDir)
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        AppPaths paths = AppPaths.Resolve(AppContext.BaseDirectory, dataDir);
        ModelStore store = ModelStore.FromPaths(paths);
        string? firstInstalled = null;
        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            if (store.GetInstallInfo(entry).IsInstalled)
            {
                if (entry.IsDefault)
                {
                    return entry.Id;
                }

                firstInstalled ??= entry.Id;
            }
        }

        return firstInstalled;
    }

    private static IReadOnlyList<IdleModuleEntry> SnapshotProcessModules(Process process)
    {
        List<IdleModuleEntry> entries = [];
        try
        {
            process.Refresh();
            foreach (ProcessModule module in process.Modules)
            {
                entries.Add(new IdleModuleEntry(module.ModuleName ?? string.Empty, module.ModuleMemorySize));
            }
        }
        catch (Exception)
        {
            // Process may be terminating or module list changed mid-snapshot.
        }

        return entries;
    }

    private static int CountVisibleTopLevelWindows(int processId)
    {
        int visible = 0;
        EnumWindows(
            (hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == (uint)processId && IsWindowVisible(hwnd))
                {
                    visible++;
                }

                return true;
            },
            0);
        return visible;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool IsWindowVisible(nint hWnd);

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5_000);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited or its handle was already closed.
        }
        catch (Exception)
        {
        }
    }

    private static string SafeRead(Func<string?> getter)
    {
        try
        {
            return getter() ?? string.Empty;
        }
        catch (Exception)
        {
            return string.Empty;
        }
    }

    private static async Task<bool> WaitForLogContainsAsync(string path, string needle, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (ReadShared(path).Contains(needle, StringComparison.Ordinal))
            {
                return true;
            }

            await Task.Delay(100, ct);
        }

        return false;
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

    private sealed class StaticAnimationSource(bool animationsEnabled) : ISystemAnimationSource
    {
        public bool AnimationsEnabled { get; } = animationsEnabled;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }

    /// <summary>
    /// Win32 Job Object with <c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c> so child <c>SubFloat.exe</c> processes are
    /// automatically terminated by the OS even if the test host crashes or is killed by <c>--blame-hang</c>.
    /// </summary>
    private sealed class ChildProcessJob : IDisposable
    {
        private const int JobObjectExtendedLimitInformationClass = 9;
        private const uint JobObjectLimitKillOnJobClose = 0x00002000;

        private nint _handle;

        private ChildProcessJob(nint handle) => _handle = handle;

        public static ChildProcessJob? TryCreate()
        {
            nint handle = CreateJobObjectW(0, null);
            if (handle == 0)
            {
                return null;
            }

            var info = new JobObjectExtendedLimitInformation
            {
                BasicLimitInformation = new JobObjectBasicLimitInformation
                {
                    LimitFlags = JobObjectLimitKillOnJobClose,
                },
            };

            int size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            nint ptr = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, ptr, fDeleteOld: false);
                if (!SetInformationJobObject(handle, JobObjectExtendedLimitInformationClass, ptr, (uint)size))
                {
                    _ = CloseHandle(handle);
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(ptr);
            }

            return new ChildProcessJob(handle);
        }

        public void Assign(Process process)
        {
            if (_handle == 0)
            {
                return;
            }

            try
            {
                if (!process.HasExited)
                {
                    _ = AssignProcessToJobObject(_handle, process.Handle);
                }
            }
            catch (InvalidOperationException)
            {
                // Process already exited before job assignment.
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
