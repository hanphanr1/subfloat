using System.IO.Packaging;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.App.Tests.Controller;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using Xunit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>
/// The caption renderer on real WPF objects (CI windows): the overlay window keeps its size through 200 caption updates
/// per mode (gate 7, AC9), in-line text changes start no animation, glyph geometry is cached per line, and every
/// timeline animates only opacity or a transform within 300 ms and without <c>From</c>. Each test runs on its own STA
/// thread with a bounded wait.
/// </summary>
[SupportedOSPlatform("windows")]
[Collection("OverlayWindowWindowsTests")]
public sealed class CaptionRenderingWindowsTests
{
    private static readonly TimeSpan StaTimeout = TimeSpan.FromSeconds(60);

    [ThreadStatic]
    private static List<Window>? t_windows;

    private static readonly string[] Words =
    [
        "xin", "chào", "các", "bạn", "Nghiêng", "ngoẵng", "the", "weather", "today", "extraordinarily", "東京", "서울",
    ];

    [Theory]
    [InlineData(CaptionMode.Source)]
    [InlineData(CaptionMode.Translation)]
    [InlineData(CaptionMode.Dual)]
    public void Overlay_window_size_is_identical_before_and_after_200_updates(CaptionMode mode)
    {
        RunOnSta(() =>
        {
            (OverlayWindow window, CaptionOverlayView view) = ShowCaptionOverlay();
            var clock = new CaptionTestClock();
            using var presenter = new CaptionPresenter(
                new CaptionPresenterOptions { Mode = mode, CellsPerLine = view.ComputeCellsPerLine() }, clock);
            view.ViewModel.AttachPresenter();
            Apply(view, presenter.CurrentSnapshot);
            Size before = new(window.ActualWidth, window.ActualHeight);
            Assert.True(before.Height > 0);

            var random = new Random(31);
            var committed = new StringBuilder();
            long segment = 1;
            for (int update = 0; update < 200; update++)
            {
                string word = Words[random.Next(Words.Length)];
                int roll = random.Next(10);
                if (roll < 6)
                {
                    committed.Append(word).Append(' ');
                    presenter.UpdatePartial(new CaptionPartialUpdate(segment, committed.ToString().TrimEnd(), word, "en"));
                }
                else if (roll < 8)
                {
                    presenter.ApplyFinal(new CaptionFinalUpdate(segment, (committed + word).Trim(), TimeSpan.Zero, TimeSpan.FromSeconds(1), "en"));
                    presenter.UpdateTranslation(new CaptionTranslationUpdate(segment, "bản dịch " + word, IsFinal: true));
                    committed.Clear();
                    segment++;
                }
                else
                {
                    clock.Advance(TimeSpan.FromMilliseconds(random.Next(100, 3_000)));
                }

                Apply(view, presenter.CurrentSnapshot);
                Pump();
                Assert.Equal(before, new Size(window.ActualWidth, window.ActualHeight));
            }

            Assert.Equal(before, new Size(window.ActualWidth, window.ActualHeight));
        });
    }

    [Fact]
    public void Text_change_inside_a_line_starts_no_animation()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: ["xin"])));
            OutlinedCaptionLine line = view.SourceLineElement(0);
            Assert.False(line.HasAnimatedProperties);

            for (int i = 1; i <= 20; i++)
            {
                string text = "xin chào" + new string('!', i);
                view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(i, CaptionMode.Dual, source: [text])));
                Assert.Equal(text, line.Text);
                Assert.False(line.HasAnimatedProperties);
                Assert.False(line.Offset.HasAnimatedProperties);
                Assert.False(line.TailLayer.HasAnimatedProperties);
            }

            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(
                30, CaptionMode.Dual, source: ["xin chào", "dòng mới"], sourceTransition: CaptionTrackTransition.LineAdded)));
            Assert.True(view.SourceLineElement(1).HasAnimatedProperties, "a new line enters with motion");
        });
    }

    [Fact]
    public void Unchanged_lines_rebuild_no_geometry_and_a_promoted_line_comes_from_the_cache()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: ["first", "second"], translation: ["một"])));
            long built = view.GeometryCache.BuildCount;
            Assert.True(built > 0);

            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Dual, source: ["first", "second"], translation: ["một hai"])));
            Assert.Equal(built + 1, view.GeometryCache.BuildCount);

            for (int i = 0; i < 10; i++)
            {
                view.Render(CaptionChanges.Lines);
                view.SourceLineElement(0).InvalidateVisual();
                Pump();
            }

            Assert.Equal(built + 1, view.GeometryCache.BuildCount);

            CaptionLine second = view.ViewModel.SourceLine(1);
            CaptionPresentationSnapshot scrolled = CaptionOverlayViewModelTests.Snapshot(2, CaptionMode.Dual, translation: ["một hai"]) with
            {
                SourceLines = [second, CaptionMotionTests.Line(second.LineId + 1, "third", tailFrom: -1)],
                SourceTransition = CaptionTrackTransition.LineScrolled,
                SourceScrollDelta = 1,
            };
            view.Render(vm.ApplySnapshot(scrolled));

            Assert.Equal(CaptionMotionKind.Promote, vm.SourceMotion(0));
            Assert.Equal("second", view.SourceLineElement(0).Text);
            Assert.Equal(built + 2, view.GeometryCache.BuildCount); // only "third" was new
            Assert.InRange(view.GeometryCache.Count, 0, CaptionGeometryCache.DefaultCapacity);
        });
    }

    [Fact]
    public void The_tail_is_drawn_at_sixty_percent_and_settles_to_full_opacity()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            CaptionPresentationSnapshot partial = CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual) with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello world", tailFrom: 6), CaptionLine.Empty],
            };
            view.Render(vm.ApplySnapshot(partial));
            OutlinedCaptionLine line = view.SourceLineElement(0);

            Assert.Equal(1.0, line.Opacity);
            Assert.Equal(CaptionMotion.TailOpacity, line.TailLayer.Opacity, 6);
            Assert.Equal(6, line.TailStart);

            CaptionPresentationSnapshot final = partial with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello world", tailFrom: -1), CaptionLine.Empty],
                SequenceNumber = 1,
            };
            view.Render(vm.ApplySnapshot(final));

            Assert.Equal(CaptionMotionKind.TailSettle, vm.SourceMotion(0));
            Assert.True(line.TailLayer.HasAnimatedProperties);
            Assert.False(line.Offset.HasAnimatedProperties);
        });
    }

    [Fact]
    public void Outline_is_forced_on_when_the_plate_is_below_seventy_percent()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();

            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { Outline = false, PlateOpacity = 0.5 }));
            Assert.True(view.SourceLineElement(0).IsOutlineDrawn);
            Assert.True(view.TranslationLineElement(1).IsOutlineDrawn);

            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { Outline = false, PlateOpacity = 0.9 }));
            Assert.False(view.SourceLineElement(0).IsOutlineDrawn);

            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { Outline = true, PlateOpacity = 0.9 }));
            Assert.True(view.SourceLineElement(0).IsOutlineDrawn);
        });
    }

    [Fact]
    public void Every_timeline_animates_only_opacity_or_a_transform_within_300_ms_without_from()
    {
        RunOnSta(() =>
        {
            var animator = new CaptionAnimator(reducedMotion: null);
            foreach (CaptionMotionKind kind in Enum.GetValues<CaptionMotionKind>())
            {
                ReadOnlySpan<CaptionMotionStep> steps = CaptionMotion.Steps(kind);
                for (int i = 0; i < steps.Length; i++)
                {
                    DependencyProperty property = CaptionAnimator.Property(steps[i].Target);
                    Assert.True(
                        property == UIElement.OpacityProperty || property == DrawingGroup.OpacityProperty || property == TranslateTransform.YProperty,
                        $"{kind} animates {property.Name}");

                    var timeline = Assert.IsType<DoubleAnimationUsingKeyFrames>(animator.Timeline(kind, i, plateOpacity: 0.72));
                    Assert.True(timeline.IsFrozen);
                    Assert.Equal(new RepeatBehavior(1), timeline.RepeatBehavior);
                    Assert.False(timeline.AutoReverse);
                    Assert.Equal(1.0, timeline.SpeedRatio);
                    Assert.Equal(TimeSpan.Zero, timeline.BeginTime);
                    Assert.False(timeline.IsAdditive);
                    Assert.False(timeline.IsCumulative);

                    DoubleKeyFrame frame = Assert.Single(timeline.KeyFrames.Cast<DoubleKeyFrame>());
                    Assert.InRange(frame.KeyTime.TimeSpan, TimeSpan.FromMilliseconds(1), MotionPolicy.MaxAllowedDuration);
                    Assert.Equal(steps[i].Duration, frame.KeyTime.TimeSpan);
                    SplineDoubleKeyFrame spline = Assert.IsType<SplineDoubleKeyFrame>(frame);
                    (double x1, double y1, double x2, double y2) = CaptionMotion.SplinePoints(steps[i].Curve);
                    Assert.Equal(new Point(x1, y1), spline.KeySpline.ControlPoint1);
                    Assert.Equal(new Point(x2, y2), spline.KeySpline.ControlPoint2);
                }
            }
        });
    }

    [Fact]
    public void Reduced_motion_timelines_move_instantly_and_fade_within_80_ms()
    {
        RunOnSta(() =>
        {
            using var reduced = new ReducedMotionService(new CaptionMotionTests.FixedAnimations(enabled: false));
            var animator = new CaptionAnimator(reduced);
            foreach (CaptionMotionKind kind in Enum.GetValues<CaptionMotionKind>())
            {
                ReadOnlySpan<CaptionMotionStep> steps = CaptionMotion.Steps(kind);
                for (int i = 0; i < steps.Length; i++)
                {
                    var timeline = Assert.IsType<DoubleAnimationUsingKeyFrames>(animator.Timeline(kind, i));
                    DoubleKeyFrame frame = Assert.Single(timeline.KeyFrames.Cast<DoubleKeyFrame>());
                    if (steps[i].Kind == MotionKind.Transform)
                    {
                        Assert.IsType<DiscreteDoubleKeyFrame>(frame);
                        Assert.Equal(TimeSpan.Zero, frame.KeyTime.TimeSpan);
                    }
                    else
                    {
                        Assert.InRange(frame.KeyTime.TimeSpan, TimeSpan.Zero, ReducedMotionService.MaxReducedFade);
                    }
                }
            }
        });
    }

    [Fact]
    public void Host_shows_captions_with_localised_chrome_and_reports_cells_per_line()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();
            var rig = new ControllerRig();
            var localizer = new Localizer();
            using var appText = new LocalizedAppState(localizer, rig.Controller);
            var windows = new OverlayWindowService();
            using var reduced = new ReducedMotionService(new CaptionMotionTests.FixedAnimations(enabled: true));
            using var host = new CaptionOverlayHost(rig.Controller, appText, localizer, windows, reduced);
            host.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            Pump();
            Assert.False(rig.Controller.State.OverlayShown);
            Assert.False(windows.IsCreated, "no window while captions are off");

            Task start = Task.Run(rig.StartListeningAsync);
            PumpUntil(() => start.IsCompleted && windows.Window is { IsVisible: true } && host.View is { ActualWidth: > 0 });
            start.GetAwaiter().GetResult();

            OverlayWindow window = windows.Window!;
            Track(window);
            Assert.Same(host.View, window.CaptionContent);
            Assert.Equal("Kéo để di chuyển", window.DragHintText);
            Assert.Equal("Khóa vị trí", window.LockButtonLabel);
            PumpUntil(() => rig.Pipeline.Options.CellsPerLine == host.View!.ComputeCellsPerLine());

            localizer.SetCulture("en");
            PumpUntil(() => window.DragHintText == "Drag to move");
            Assert.Equal("Lock position", window.LockButtonLabel);

            Task stop = Task.Run(rig.Controller.StopAsync);
            PumpUntil(() => stop.IsCompleted && !window.IsVisible);

            host.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            windows.Dispose();
            rig.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    private static void Apply(CaptionOverlayView view, CaptionPresentationSnapshot snapshot) =>
        view.Render(view.ViewModel.ApplySnapshot(snapshot));

    private static (OverlayWindow Window, CaptionOverlayView View) ShowCaptionOverlay()
    {
        EnsurePackScheme();
        var vm = new CaptionOverlayViewModel(new Localizer());
        var view = new CaptionOverlayView(vm, reducedMotion: null);
        var window = new OverlayWindow(new OverlaySettings { Locked = true });
        window.Resources.MergedDictionaries.Add(DesignResources());
        window.CaptionContent = view;
        Track(window);
        window.ShowOverlay();
        Pump();
        Assert.True(view.ActualWidth > 0);
        return (window, view);
    }

    private static ResourceDictionary DesignResources()
    {
        var root = new ResourceDictionary();
        root.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
        root.MergedDictionaries.Add(new ControlsDictionary());
        foreach (string path in new[] { "Tokens.Dark", "Typography", "Layout", "Motion", "Icons", "Controls" })
        {
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri($"Design/{path}.xaml") });
        }

        return root;
    }

    private static void EnsurePackScheme()
    {
        if (!UriParser.IsKnownScheme("pack"))
        {
            _ = PackUriHelper.UriSchemePack;
        }

        _ = Application.Current;
        if (Application.ResourceAssembly is null)
        {
            try
            {
                Application.ResourceAssembly = typeof(App).Assembly;
            }
            catch (InvalidOperationException)
            {
                // Already set by another test in the same process.
            }
        }
    }

    private static void Track(Window window) => (t_windows ??= []).Add(window);

    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.ApplicationIdle);

    private static void PumpUntil(Func<bool> condition)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "condition not reached in time");
            Pump();
            Thread.Sleep(10);
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                foreach (Window open in t_windows ?? [])
                {
                    open.Close();
                }

                t_windows = null;

                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
        };

        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(StaTimeout), "WPF STA test thread timed out.");
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
