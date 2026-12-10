using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>
/// Deterministic Windows CPU-budget proof gate for P0-F overlay animations: compares realistic 2+2
/// word-by-word streaming updates (word append entrance, line scroll-up promote, and provisional-to-final
/// VI crossfade) with animations ON vs ReducedMotion baseline on the isolated STA UI thread
/// (<c>QueryThreadCycleTime</c> calibrated against <c>GetThreadTimes</c>, immune to sibling xUnit threads
/// and 15.6 ms timer quantization) and enforces p95 CPU delta &lt;= +2.0 %, zero extra geometry rebuilds,
/// zero idle layout/geometry churn after animations settle, and bounded LRU geometry cache size.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class OverlayAnimationBudgetWindowsTests
{
    private const double MaxP95CpuDeltaPercent = 2.0;
    private const int SampleWindows = 12;
    private const int WindowDurationMs = 150;

    [Fact]
    public void Overlay_animations_stay_within_2_percent_p95_cpu_delta_and_zero_idle_churn()
    {
        BudgetResult result = RunOnSta(() =>
        {
            var localizer = new Localizer();
            var systemAnim = new ToggleAnimationSource(true);
            using var motionService = new ReducedMotionService(systemAnim, ReducedMotionPreference.System);
            var vm = new CaptionOverlayViewModel(localizer);
            vm.AttachPresenter();
            vm.ApplySettings(new CaptionSettings
            {
                Mode = CaptionMode.Dual,
                VisualStyle = CaptionVisualStyle.Custom,
                BackgroundMode = OverlayBackgroundMode.TranslucentDark,
                PlateOpacity = 0.65,
                Outline = true,
                SubtleDropShadow = true,
                FontSize = 28,
                ReducedMotion = false,
            });

            var view = new CaptionOverlayView(vm, motionService)
            {
                Width = 860,
            };

            var host = new Window
            {
                Width = 900,
                Height = 320,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = Brushes.Transparent,
                ShowInTaskbar = false,
                ShowActivated = false,
                Left = -2400,
                Top = -2400,
                Content = view,
            };

            host.Show();
            try
            {
                PumpDispatcher();

                long seq = 1;
                long lineIdBase = 1;
                var renderTarget = new RenderTargetBitmap(860, 240, 96, 96, PixelFormats.Pbgra32);

                // Calibrate per-thread CPU cycles per active CPU millisecond once on the STA thread so
                // measurements are isolated from parallel sibling xUnit tests and 15.6 ms timer quanta.
                double cyclesPerCpuMs = CalibrateCyclesPerCpuMs();

                // Warm-up both paths so JIT, typeface loading, geometry cache, and WPF media setup are hot.
                ApplyMotionSetting(view, vm, reducedMotion: true);
                RunPass(view, vm, renderTarget, ref seq, ref lineIdBase, WindowDurationMs);
                ApplyMotionSetting(view, vm, reducedMotion: false);
                RunPass(view, vm, renderTarget, ref seq, ref lineIdBase, WindowDurationMs);

                double[] baselineSamples = new double[SampleWindows];
                double[] animatedSamples = new double[SampleWindows];
                long baselineGeometryBuilds = 0;
                long animatedGeometryBuilds = 0;

                // Interleave baseline and animated windows so any host background jitter hits both equally.
                for (int i = 0; i < SampleWindows; i++)
                {
                    ApplyMotionSetting(view, vm, reducedMotion: true);
                    long buildsBefore = view.GeometryCache.BuildCount;
                    baselineSamples[i] = MeasureWindowCpuPercent(view, vm, renderTarget, cyclesPerCpuMs, ref seq, ref lineIdBase, WindowDurationMs);
                    baselineGeometryBuilds += view.GeometryCache.BuildCount - buildsBefore;

                    ApplyMotionSetting(view, vm, reducedMotion: false);
                    buildsBefore = view.GeometryCache.BuildCount;
                    animatedSamples[i] = MeasureWindowCpuPercent(view, vm, renderTarget, cyclesPerCpuMs, ref seq, ref lineIdBase, WindowDurationMs);
                    animatedGeometryBuilds += view.GeometryCache.BuildCount - buildsBefore;
                }

                // Wait for the final 200 ms transition to complete cleanly, then verify 0 idle churn over 1.2 s.
                Thread.Sleep(320);
                PumpDispatcher();

                int idleLayoutUpdates = 0;
                void OnLayoutUpdated(object? sender, EventArgs e) => idleLayoutUpdates++;

                long buildsBeforeIdle = view.GeometryCache.BuildCount;
                host.LayoutUpdated += OnLayoutUpdated;
                try
                {
                    var idleSw = Stopwatch.StartNew();
                    while (idleSw.Elapsed < TimeSpan.FromMilliseconds(1200))
                    {
                        PumpDispatcher();
                        Thread.Sleep(40);
                    }
                }
                finally
                {
                    host.LayoutUpdated -= OnLayoutUpdated;
                }

                long buildsAfterIdle = view.GeometryCache.BuildCount;
                int cacheCount = view.GeometryCache.Count;

                return new BudgetResult(
                    BaselineP50: Percentile(baselineSamples, 0.50),
                    BaselineP95: Percentile(baselineSamples, 0.95),
                    AnimatedP50: Percentile(animatedSamples, 0.50),
                    AnimatedP95: Percentile(animatedSamples, 0.95),
                    BaselineGeometryBuilds: baselineGeometryBuilds,
                    AnimatedGeometryBuilds: animatedGeometryBuilds,
                    IdleLayoutUpdates: idleLayoutUpdates,
                    IdleGeometryBuilds: buildsAfterIdle - buildsBeforeIdle,
                    GeometryCacheCount: cacheCount,
                    CyclesPerCpuMs: cyclesPerCpuMs);
            }
            finally
            {
                host.Close();
            }
        });

        double p95Delta = result.AnimatedP95 - result.BaselineP95;
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Overlay animation STA-thread CPU budget ({SampleWindows} interleaved windows x {WindowDurationMs} ms, {Environment.ProcessorCount} logical CPUs, cal={result.CyclesPerCpuMs:N0} cyc/ms): " +
            $"baseline p50/p95={result.BaselineP50:F2}%/{result.BaselineP95:F2}% (geomBuilds={result.BaselineGeometryBuilds}), " +
            $"animated p50/p95={result.AnimatedP50:F2}%/{result.AnimatedP95:F2}% (geomBuilds={result.AnimatedGeometryBuilds}), " +
            $"p95Delta={p95Delta:+0.00;-0.00;0.00}% (gate <= +{MaxP95CpuDeltaPercent:F1}%), " +
            $"idleLayout={result.IdleLayoutUpdates}, idleGeomBuilds={result.IdleGeometryBuilds}, cacheCount={result.GeometryCacheCount}/{CaptionGeometryCache.DefaultCapacity}");

        Assert.True(
            p95Delta <= MaxP95CpuDeltaPercent,
            $"Animated overlay p95 CPU delta exceeded +{MaxP95CpuDeltaPercent:F1}% gate: baseline p95={result.BaselineP95:F2}%, animated p95={result.AnimatedP95:F2}%, delta={p95Delta:F2}%.");
        Assert.True(
            result.AnimatedGeometryBuilds <= result.BaselineGeometryBuilds,
            $"Animations triggered extra steady-state geometry rebuilds (animated={result.AnimatedGeometryBuilds}, baseline={result.BaselineGeometryBuilds}).");
        Assert.Equal(0, result.IdleLayoutUpdates);
        Assert.Equal(0, result.IdleGeometryBuilds);
        Assert.True(result.GeometryCacheCount <= CaptionGeometryCache.DefaultCapacity);
    }

    private static void ApplyMotionSetting(CaptionOverlayView view, CaptionOverlayViewModel vm, bool reducedMotion)
    {
        view.Render(vm.ApplySettings(new CaptionSettings
        {
            Mode = CaptionMode.Dual,
            VisualStyle = CaptionVisualStyle.Custom,
            BackgroundMode = OverlayBackgroundMode.TranslucentDark,
            PlateOpacity = 0.65,
            Outline = true,
            SubtleDropShadow = true,
            FontSize = 28,
            ReducedMotion = reducedMotion,
        }));
        PumpDispatcher();
    }

    private static double MeasureWindowCpuPercent(
        CaptionOverlayView view,
        CaptionOverlayViewModel vm,
        RenderTargetBitmap renderTarget,
        double cyclesPerCpuMs,
        ref long seq,
        ref long lineIdBase,
        int targetWallMs)
    {
        nint thread = NativeMethods.GetCurrentThread();
        ulong cyclesBefore = 0;
        bool useCycles = cyclesPerCpuMs > 0 && NativeMethods.QueryThreadCycleTime(thread, out cyclesBefore);
        long threadTicksBefore = useCycles ? 0 : ReadCurrentThreadCpuTicks(thread);
        var sw = Stopwatch.StartNew();

        RunPass(view, vm, renderTarget, ref seq, ref lineIdBase, targetWallMs);

        sw.Stop();

        double cpuMs;
        if (useCycles && NativeMethods.QueryThreadCycleTime(thread, out ulong cyclesAfter) && cyclesAfter >= cyclesBefore)
        {
            cpuMs = (cyclesAfter - cyclesBefore) / cyclesPerCpuMs;
        }
        else
        {
            long threadTicksAfter = ReadCurrentThreadCpuTicks(thread);
            cpuMs = Math.Max(0.0, (threadTicksAfter - threadTicksBefore) / 10_000.0);
        }

        double wallMs = Math.Max(1.0, sw.Elapsed.TotalMilliseconds);
        return (cpuMs / (wallMs * Math.Max(1, Environment.ProcessorCount))) * 100.0;
    }

    private static void RunPass(
        CaptionOverlayView view,
        CaptionOverlayViewModel vm,
        RenderTargetBitmap renderTarget,
        ref long seq,
        ref long lineIdBase,
        int targetWallMs)
    {
        CaptionPresentationSnapshot[] workload = BuildStreamingSequence(ref seq, ref lineIdBase);
        int stepDelayMs = Math.Max(10, targetWallMs / Math.Max(1, workload.Length));

        foreach (CaptionPresentationSnapshot snap in workload)
        {
            view.Render(vm.ApplySnapshot(snap));
            PumpDispatcher();
            renderTarget.Render(view);
            Thread.Sleep(stepDelayMs);
        }

        PumpDispatcher();
    }

    private static double CalibrateCyclesPerCpuMs()
    {
        nint thread = NativeMethods.GetCurrentThread();
        if (!NativeMethods.QueryThreadCycleTime(thread, out ulong c0))
        {
            return 0;
        }

        long t0 = ReadCurrentThreadCpuTicks(thread);
        var wall = Stopwatch.StartNew();
        ulong sink = 1;

        // Spin until GetThreadTimes advances by at least 120 ms of active thread CPU (bounded at 1.5 s wall).
        while (wall.Elapsed < TimeSpan.FromMilliseconds(1500))
        {
            for (int i = 0; i < 200_000; i++)
            {
                sink = unchecked((sink * 6364136223846793005UL) + 1442695040888963407UL);
            }

            long elapsedTicks = ReadCurrentThreadCpuTicks(thread) - t0;
            if (elapsedTicks >= 120 * 10_000L)
            {
                break;
            }
        }

        // Prevent dead-code elimination of the calibration spin.
        if (sink == 0)
        {
            Thread.MemoryBarrier();
        }

        long t1 = ReadCurrentThreadCpuTicks(thread);
        if (!NativeMethods.QueryThreadCycleTime(thread, out ulong c1) || c1 <= c0 || t1 <= t0)
        {
            return 0;
        }

        double cpuMs = (t1 - t0) / 10_000.0;
        return (c1 - c0) / cpuMs;
    }

    private static long ReadCurrentThreadCpuTicks(nint thread) =>
        NativeMethods.GetThreadTimes(thread, out _, out _, out long kernel, out long user)
            ? kernel + user
            : 0;

    private static CaptionPresentationSnapshot[] BuildStreamingSequence(ref long seq, ref long lineIdBase)
    {
        long id1 = lineIdBase++;
        long id2 = lineIdBase++;
        long id3 = lineIdBase++;
        long tr1 = id1 + 10_000;
        long tr2 = id2 + 10_000;
        long tr3 = id3 + 10_000;

        // Realistic 2+2 streaming cycle: word append -> word append -> provisional VI -> final VI crossfade -> line promote.
        CaptionPresentationSnapshot s0 = MakeSnapshot(
            seq++,
            [Line(id1, "Tomorrow morning", 16), CaptionLine.Empty],
            [Line(tr1, "Sáng mai", 8), CaptionLine.Empty]);

        CaptionPresentationSnapshot s1 = MakeSnapshot(
            seq++,
            [Line(id1, "Tomorrow morning brings clear", 24), CaptionLine.Empty],
            [Line(tr1, "Sáng mai trời quang", 19), CaptionLine.Empty]);

        CaptionPresentationSnapshot s2 = MakeSnapshot(
            seq++,
            [Line(id1, "Tomorrow morning brings clear skies across", 35), CaptionLine.Empty],
            [Line(tr1, "Sáng mai trời quang đãng khắp thung lũng", 40), CaptionLine.Empty]);

        CaptionPresentationSnapshot s3 = MakeSnapshot(
            seq++,
            [Line(id1, "Tomorrow morning brings clear skies across", 42), Line(id2, "followed by light", 11)],
            [Line(tr1, "Sáng mai trời sẽ quang đãng khắp vùng bắc", 41), Line(tr2, "sau đó có mưa", 13)]);

        CaptionPresentationSnapshot s4 = MakeSnapshot(
            seq++,
            [Line(id2, "followed by light afternoon rain near coast", 43), Line(id3, "with mild evening winds", 18)],
            [Line(tr2, "sau đó có mưa nhẹ buổi chiều gần bờ biển", 40), Line(tr3, "cùng gió nhẹ buổi tối", 21)]);

        return [s0, s1, s2, s3, s4];
    }

    private static CaptionPresentationSnapshot MakeSnapshot(long seq, CaptionLine[] source, CaptionLine[] translation) =>
        new(
            SourceLines: [.. source],
            TranslationLines: [.. translation],
            Mode: CaptionMode.Dual,
            Pill: CaptionPillState.Hidden,
            IsOverlayVisible: true,
            IsSameLanguageActive: false,
            SourceTransition: CaptionTrackTransition.None,
            TranslationTransition: CaptionTrackTransition.None,
            SourceScrollDelta: 0,
            TranslationScrollDelta: 0,
            SequenceNumber: seq,
            ExpiresAtUtc: null);

    private static CaptionLine Line(long id, string text, int committedLen)
    {
        int clamped = Math.Clamp(committedLen, 0, text.Length);
        int tail = text.Length - clamped;
        return new CaptionLine(
            id,
            text,
            new CaptionTextSpan(0, clamped),
            tail > 0 ? new CaptionTextSpan(clamped, tail) : default,
            text.Length,
            id);
    }

    private static double Percentile(double[] values, double p)
    {
        double[] copy = [.. values];
        Array.Sort(copy);
        int idx = Math.Clamp((int)Math.Ceiling(p * copy.Length) - 1, 0, copy.Length - 1);
        return copy[idx];
    }

    private static void PumpDispatcher()
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() => { }));
        dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static T RunOnSta<T>(Func<T> body)
    {
        T result = default!;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = body();
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(45)), "STA budget test timed out.");
        if (error is not null)
        {
            throw new AggregateException(error);
        }

        return result;
    }

    private readonly record struct BudgetResult(
        double BaselineP50,
        double BaselineP95,
        double AnimatedP50,
        double AnimatedP95,
        long BaselineGeometryBuilds,
        long AnimatedGeometryBuilds,
        int IdleLayoutUpdates,
        long IdleGeometryBuilds,
        int GeometryCacheCount,
        double CyclesPerCpuMs);

    private static class NativeMethods
    {
        [DllImport("kernel32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern nint GetCurrentThread();

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetThreadTimes(
            nint hThread,
            out long lpCreationTime,
            out long lpExitTime,
            out long lpKernelTime,
            out long lpUserTime);

        [DllImport("kernel32.dll", SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryThreadCycleTime(nint threadHandle, out ulong cycleTime);
    }

    private sealed class ToggleAnimationSource(bool enabled) : ISystemAnimationSource
    {
        public bool AnimationsEnabled { get; } = enabled;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }
}
