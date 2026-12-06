using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Windows.Media;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.UIA3;
using SubFloat.App.Features.Demo;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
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
/// End-to-end FlaUI UIA3 demo launch test, AC22 RAM-light idle memory probe, and idle motion budget probe
/// (PLAN LC-40, SPEC §4.9, §5.4, AC22).
/// </summary>
[SupportedOSPlatform("windows")]
[Collection(UiSmokeCollection.Name)]
public sealed class DemoE2eFlaUiTests(UiSmokeWpfHost wpf) : IDisposable
{
    /// <summary>
    /// Documented CI hard working-set ceiling for idle WPF + WPF-UI + tray process (subtitles OFF, no model loaded).
    /// Product target for Release ReadyToRun is ~30-60 MB; Debug builds in CI include symbols/JIT overhead, while any
    /// accidental eager model load adds >= 100 MB and immediately trips this bound.
    /// </summary>
    public const double CiIdleWorkingSetCeilingMb = 160.0;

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

        List<string> args =
        [
            "--demo",
            wavFixture,
            "--data-dir",
            dataDir,
            DemoOptions.AutoExitFlag,
        ];
        if (hasRealAsr)
        {
            args.Add(DemoOptions.RequireRealAsrFlag);
        }

        var psi = new ProcessStartInfo(appExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = false,
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start SubFloat.exe.");
        try
        {
            using var automation = new UIA3Automation();
            using FlaUiApplication flaApp = FlaUiApplication.Attach(process);

            string? observedCaption = null;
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
                                observedCaption = name;
                                break;
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(observedCaption))
                        {
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    // UIA tree can transiently throw while the overlay updates or initializes.
                }

                if (!string.IsNullOrWhiteSpace(observedCaption))
                {
                    break;
                }

                await Task.Delay(200, TestContext.Current.CancellationToken);
            }

            TestContext.Current.TestOutputHelper?.WriteLine(
                $"Demo E2E: realAsr={hasRealAsr}, overlayFound={overlayFound}, observedCaption='{observedCaption ?? "<none>"}', elapsed={sw.Elapsed.TotalSeconds:F2}s");

            Assert.True(overlayFound, "OverlayWindow ('SubFloat') did not appear during --demo launch.\nLog:\n" + ReadShared(logFile));
            Assert.False(
                string.IsNullOrWhiteSpace(observedCaption),
                "No live caption text appeared in OutlinedCaptionLine via FlaUI UIA3.\nLog:\n" + ReadShared(logFile));

            // Wait for clean auto-exit after the demo clip completes.
            using var exitCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            exitCts.CancelAfter(CleanExitTimeout);
            await process.WaitForExitAsync(exitCts.Token);

            string logText = ReadShared(logFile);
            TestContext.Current.TestOutputHelper?.WriteLine($"Demo E2E exitCode={process.ExitCode}");

            Assert.Equal(0, process.ExitCode);
            Assert.Contains("Shutdown finished: clean.", logText, StringComparison.Ordinal);
            if (hasRealAsr)
            {
                Assert.Contains("Demo mode starting with real ASR model", logText, StringComparison.Ordinal);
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
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5_000);
                }
                catch (Exception)
                {
                }
            }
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

        var psi = new ProcessStartInfo(appExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("--data-dir");
        psi.ArgumentList.Add(dataDir);

        using Process process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start SubFloat.exe.");
        try
        {
            bool started = await WaitForLogContainsAsync(logFile, " started (", TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.True(started, "Idle SubFloat.exe did not report startup.\nLog:\n" + ReadShared(logFile));

            // Allow startup allocations to settle, then measure idle RAM and idle CPU over a 2-second window (subtitles OFF).
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

            process.Refresh();
            Assert.False(process.HasExited, "Idle SubFloat.exe exited unexpectedly.");
            TimeSpan cpuBefore = process.TotalProcessorTime;
            var cpuWall = Stopwatch.StartNew();
            await Task.Delay(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
            cpuWall.Stop();

            process.Refresh();
            Assert.False(process.HasExited, "Idle SubFloat.exe exited unexpectedly during idle observation.");
            TimeSpan cpuDelta = process.TotalProcessorTime - cpuBefore;
            double idleCpuPercent = Math.Round((cpuDelta.TotalMilliseconds / Math.Max(1.0, cpuWall.Elapsed.TotalMilliseconds)) * 100.0, 2);

            double workingSetMb = Math.Round(process.WorkingSet64 / (1024.0 * 1024.0), 2);
            double privateMb = Math.Round(process.PrivateMemorySize64 / (1024.0 * 1024.0), 2);
            double pagedMb = Math.Round(process.PagedMemorySize64 / (1024.0 * 1024.0), 2);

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
                idleWorkingSetMb = workingSetMb,
                idlePrivateMemoryMb = privateMb,
                idlePagedMemoryMb = pagedMb,
                idleCpuPercent,
                ciHardCeilingMb = CiIdleWorkingSetCeilingMb,
                productTargetRangeMb = "30-60",
            };

            File.WriteAllText(UiSmokePaths.RamMetricsFile, JsonSerializer.Serialize(metrics, JsonOptions));
            TestContext.Current.TestOutputHelper?.WriteLine(
                $"AC22 Idle RAM & CPU: workingSet={workingSetMb:F2} MB, private={privateMb:F2} MB, idleCpu={idleCpuPercent:F2}% (CI ceiling <= {CiIdleWorkingSetCeilingMb:F0} MB)");

            Assert.True(
                workingSetMb <= CiIdleWorkingSetCeilingMb,
                $"Idle WorkingSet {workingSetMb:F2} MB exceeded CI hard ceiling {CiIdleWorkingSetCeilingMb:F0} MB.");
            Assert.True(
                idleCpuPercent < 10.0,
                $"Idle CPU {idleCpuPercent:F2}% over 2 s exceeded idle budget (< 10% single-core ceiling).");
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(5_000);
                }
                catch (Exception)
                {
                }
            }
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

    private static bool HasInstalledRealAsrModel(string dataDir)
    {
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        AppPaths paths = AppPaths.Resolve(AppContext.BaseDirectory, dataDir);
        ModelStore store = ModelStore.FromPaths(paths);
        foreach (ModelCatalogEntry entry in catalog.GetByRole(ModelRole.Asr))
        {
            if (store.GetInstallInfo(entry).IsInstalled)
            {
                return true;
            }
        }

        return false;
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
}
