using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.App.Tests.Controller;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;
using static SubFloat.App.Tests.Overlay.Captions.CaptionWindowsTestKit;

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
            Pump(); // the first snapshot sets the mode: measure the window after that layout pass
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

                if (update % 25 == 0)
                {
                    // The "source only" badge comes and goes without moving anything.
                    view.Render(view.ViewModel.SetAppTranslationIssue(update % 50 == 0));
                }

                Apply(view, presenter.CurrentSnapshot);
                Pump();
                Assert.Equal(before, new Size(window.ActualWidth, window.ActualHeight));
            }

            Assert.Equal(before, new Size(window.ActualWidth, window.ActualHeight));
        });
    }

    [Fact]
    public void Appending_words_inside_a_line_animates_only_the_appended_layer_and_never_moves_prefix()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: ["xin"])));
            OutlinedCaptionLine line = view.SourceLineElement(0);
            Assert.False(line.HasAnimatedProperties);

            string previous = "xin";
            for (int i = 1; i <= 10; i++)
            {
                string text = previous + " w" + i;
                view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(i, CaptionMode.Dual, source: [text])));
                Assert.Equal(text, line.Text);
                Assert.Equal(previous.Length, line.AppendStart);
                // The line container and prefix stay rock-steady; only the appended suffix animates.
                Assert.False(line.HasAnimatedProperties);
                Assert.False(line.Offset.HasAnimatedProperties);
                Assert.False(line.TailLayer.HasAnimatedProperties);
                Assert.True(line.AppendLayer.HasAnimatedProperties);
                Assert.True(line.AppendOffset.HasAnimatedProperties);
                previous = text;
            }

            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(
                30, CaptionMode.Dual, source: [previous, "dòng mới"], sourceTransition: CaptionTrackTransition.LineAdded)));
            Assert.True(view.SourceLineElement(1).HasAnimatedProperties, "a new line enters with motion");
        });
    }

    [Fact]
    public void Reduced_motion_toggle_completes_word_append_and_crossfade_immediately_with_zero_animations()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            view.Render(vm.ApplySettings(new CaptionSettings { ReducedMotion = true }));

            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: ["xin"], translation: ["tạm dịch"])));
            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(1, CaptionMode.Dual, source: ["xin chào"], translation: ["bản dịch hoàn chỉnh"])));

            OutlinedCaptionLine src = view.SourceLineElement(0);
            OutlinedCaptionLine tr = view.TranslationLineElement(0);
            Assert.False(src.AppendLayer.HasAnimatedProperties);
            Assert.False(src.AppendOffset.HasAnimatedProperties);
            Assert.False(tr.IncomingLayer.HasAnimatedProperties);
            Assert.False(tr.OutgoingLayer.HasAnimatedProperties);
            Assert.Equal("xin chào", src.Text);
            Assert.Equal("bản dịch hoàn chỉnh", tr.Text);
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
    public void The_tail_stays_at_constant_75_percent_centered_with_no_settle_flash()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            CaptionPresentationSnapshot partial1 = CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual) with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello", tailFrom: 0), CaptionLine.Empty],
            };
            view.Render(vm.ApplySnapshot(partial1));
            Pump();
            OutlinedCaptionLine line = view.SourceLineElement(0);

            Assert.Equal(HorizontalAlignment.Center, line.HorizontalAlignment);
            Assert.Equal(1.0, line.Opacity);
            Assert.Equal(0.75, line.TailLayer.Opacity, 6);
            Assert.Equal(1.0, line.FitScale, 6);
            Assert.False(line.TailLayer.HasAnimatedProperties);

            // Growing the line keeps tail opacity steady and FitScale at 1.0 with zero animation flash.
            CaptionPresentationSnapshot partial2 = partial1 with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello world from subfloat", tailFrom: 12), CaptionLine.Empty],
                SequenceNumber = 1,
            };
            view.Render(vm.ApplySnapshot(partial2));
            Pump();
            Assert.Equal(0.75, line.TailLayer.Opacity, 6);
            Assert.Equal(1.0, line.FitScale, 6);
            Assert.False(line.TailLayer.HasAnimatedProperties);

            // Committing the tail starts no opacity flash animation.
            CaptionPresentationSnapshot final = partial2 with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello world from subfloat", tailFrom: -1), CaptionLine.Empty],
                SequenceNumber = 2,
            };
            view.Render(vm.ApplySnapshot(final));
            Pump();

            Assert.Equal(CaptionMotionKind.None, vm.SourceMotion(0));
            Assert.False(line.TailLayer.HasAnimatedProperties);
            Assert.False(line.Offset.HasAnimatedProperties);
        });
    }

    [Fact]
    public void Overlay_pill_shrinks_to_content_centers_horizontally_and_uses_be_vietnam_pro_hierarchy()
    {
        RunOnSta(() =>
        {
            (OverlayWindow window, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();

            CaptionPresentationSnapshot snap = CaptionOverlayViewModelTests.Snapshot(
                0,
                CaptionMode.Dual,
                source: ["Today we deploy local models."],
                translation: ["Hôm nay chúng ta giữ vững độ ổn định — ệ ữ ộ ằ ẩ."]);
            view.Render(vm.ApplySnapshot(snap));
            Pump();

            // 1. Bundled Be Vietnam Pro is primary in the resolved default caption font stack.
            Assert.StartsWith(CaptionOverlayView.BundledCaptionFontSource, view.CaptionFontSource, StringComparison.Ordinal);

            // 2. Pro typography hierarchy: EN Medium 0.8x above, VI SemiBold 1.0x below, crisp 1.25 px outline + feathered shadow.
            OutlinedCaptionLine en = view.SourceLineElement(0);
            OutlinedCaptionLine vi = view.TranslationLineElement(0);
            Assert.Equal(FontWeights.Medium, en.TextStyle!.Typeface.Weight);
            Assert.Equal(FontWeights.SemiBold, vi.TextStyle!.Typeface.Weight);
            Assert.Equal(22.4, en.TextStyle.FontSize, 1);
            Assert.Equal(28.0, vi.TextStyle.FontSize, 1);
            Assert.Equal(2.0 * CaptionVisualStyleProfile.MinimalReferenceOutline, vi.TextStyle.Outline!.Thickness, 2);
            Assert.NotNull(vi.TextStyle.ShadowMid);
            Assert.NotNull(vi.TextStyle.ShadowOuter);
            Assert.Equal(1.0, vi.FitScale, 6);

            // 3. Shrink-to-content pill is strictly narrower than the 960 px window and horizontally centered.
            Rect plateRect = view.Plate.TransformToAncestor(window).TransformBounds(new Rect(view.Plate.RenderSize));
            Assert.True(plateRect.Width > 100 && plateRect.Width < window.ActualWidth - 60,
                $"Expected shrink-to-content pill narrower than window ({window.ActualWidth}), got plate width {plateRect.Width:F1}.");
            double plateCenterX = plateRect.Left + (plateRect.Width / 2.0);
            double windowCenterX = window.ActualWidth / 2.0;
            Assert.InRange(Math.Abs(plateCenterX - windowCenterX), 0, 2.5);

            // 4. EN line sits above VI line and both lines are centered inside the pill.
            Rect enRect = en.TransformToAncestor(window).TransformBounds(new Rect(en.RenderSize));
            Rect viRect = vi.TransformToAncestor(window).TransformBounds(new Rect(vi.RenderSize));
            Assert.True(enRect.Bottom <= viRect.Top + 1.0, $"Expected EN above VI: en={enRect}, vi={viRect}");
            Assert.InRange(Math.Abs((enRect.Left + (enRect.Width / 2.0)) - plateCenterX), 0, 2.5);
            Assert.InRange(Math.Abs((viRect.Left + (viRect.Width / 2.0)) - plateCenterX), 0, 2.5);
        });
    }

    [Fact]
    public void Frosted_glass_highlight_traces_outer_plate_edge_and_never_insets_into_caption_slots()
    {
        RunOnSta(() =>
        {
            (OverlayWindow window, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();

            view.Render(vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.Custom,
                BackgroundMode = OverlayBackgroundMode.FrostedGlass,
                ReducedMotion = true,
            }));

            CaptionPresentationSnapshot snap = CaptionOverlayViewModelTests.Snapshot(
                0,
                CaptionMode.Dual,
                source: ["Today we deploy real-time language models."],
                translation: ["Hôm nay chúng ta triển khai mô hình trực tiếp — ệ ữ ộ."]);
            view.Render(vm.ApplySnapshot(snap));
            Pump();

            // FrostedHighlight must not be nested inside Plate (whose style applies Padding="24,12").
            Assert.Null(view.Plate.Child);
            Assert.Equal(Visibility.Visible, view.FrostedHighlight.Visibility);

            Rect plateRect = view.Plate.TransformToAncestor(window).TransformBounds(new Rect(view.Plate.RenderSize));
            Rect highlightRect = view.FrostedHighlight.TransformToAncestor(window).TransformBounds(new Rect(view.FrostedHighlight.RenderSize));
            Rect slotsRect = view.Slots.TransformToAncestor(window).TransformBounds(new Rect(view.Slots.RenderSize));

            // Outer highlight bounds must match Plate's outer rounded pill edge (<= 2 px tolerance).
            Assert.InRange(Math.Abs(highlightRect.Left - plateRect.Left), 0, 2.0);
            Assert.InRange(Math.Abs(highlightRect.Top - plateRect.Top), 0, 2.0);
            Assert.InRange(Math.Abs(highlightRect.Width - plateRect.Width), 0, 2.0);
            Assert.InRange(Math.Abs(highlightRect.Height - plateRect.Height), 0, 2.0);

            // Highlight must strictly surround the padded caption Slots and never collide with text lines.
            Assert.True(
                highlightRect.Left <= slotsRect.Left - 20.0 && highlightRect.Right >= slotsRect.Right + 20.0,
                $"FrostedHighlight horizontal bounds ({highlightRect}) must enclose Slots ({slotsRect}) with ~24 px padding.");
            Assert.True(
                highlightRect.Top <= slotsRect.Top - 8.0 && highlightRect.Bottom >= slotsRect.Bottom + 8.0,
                $"FrostedHighlight vertical bounds ({highlightRect}) must enclose Slots ({slotsRect}) with ~12 px padding.");

            // Lifecycle opacity stays synchronized with Plate on silence auto-hide (no ghost border).
            Assert.True(view.Plate.Opacity > 0.5);
            Assert.Equal(view.Plate.Opacity, view.FrostedHighlightLayer.Opacity, 3);

            view.Render(vm.ApplySilenceAutoHide(SilenceAutoHideStage.PlateHidden));
            Pump();
            Assert.Equal(0.0, view.Plate.Opacity, 3);
            Assert.Equal(0.0, view.FrostedHighlightLayer.Opacity, 3);
        });
    }

    [Fact]
    public void Outline_is_forced_on_when_the_plate_is_below_seventy_percent()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();

            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom, Outline = false, PlateOpacity = 0.5 }));
            Assert.True(view.SourceLineElement(0).IsOutlineDrawn);
            Assert.True(view.TranslationLineElement(1).IsOutlineDrawn);

            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom, Outline = false, PlateOpacity = 0.78 }));
            Assert.False(view.SourceLineElement(0).IsOutlineDrawn);

            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom, Outline = true, PlateOpacity = 0.78 }));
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

    [Theory]
    [InlineData(CaptionSettings.BundledFontFamily)]
    [InlineData(CaptionSettings.BundledInterFontFamily)]
    [InlineData(CaptionSettings.BundledNunitoSansFontFamily)]
    public void Bundled_ofl_fonts_load_medium_semibold_and_bold_weights_from_pack_resources(string familyName)
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();
            Assert.True(
                CaptionOverlayView.IsBundledCaptionFontLoadable(familyName, FontWeights.Medium),
                $"Expected bundled '{familyName}' Medium to load.");
            Assert.True(
                CaptionOverlayView.IsBundledCaptionFontLoadable(familyName, FontWeights.SemiBold),
                $"Expected bundled '{familyName}' SemiBold to load.");
            Assert.True(
                CaptionOverlayView.IsBundledCaptionFontLoadable(familyName, FontWeights.Bold),
                $"Expected bundled '{familyName}' Bold to load.");
        });
    }

    [Fact]
    public void Switching_aesthetic_variants_keeps_overlay_size_click_through_and_applies_distinct_weights()
    {
        RunOnSta(() =>
        {
            (OverlayWindow window, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            CaptionPresentationSnapshot snap = CaptionOverlayViewModelTests.Snapshot(
                0,
                CaptionMode.Dual,
                source: ["You can practice your listening skills every day."],
                translation: ["Bạn có thể luyện kỹ năng nghe và giữ nhịp phát âm tiếng Việt rõ nét hơn."]);
            view.Render(vm.ApplySnapshot(snap));
            Pump();

            Size initialSize = new(window.ActualWidth, window.ActualHeight);

            // Variant A: Minimal (no plate, forced outline + shadow, SemiBold VI)
            view.Render(vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.Minimal,
                FontFamily = CaptionSettings.BundledInterFontFamily,
                Outline = false,
                SubtleDropShadow = false,
                ReducedMotion = true,
            }));
            Pump();
            Assert.Equal(initialSize, new Size(window.ActualWidth, window.ActualHeight));
            Assert.True(window.IsLocked);
            Assert.Equal(0.0, view.Plate.Opacity, 3);
            Assert.Equal(Visibility.Collapsed, view.FrostedHighlight.Visibility);
            Assert.Equal(FontWeights.SemiBold, view.TranslationLineElement(0).TextStyle!.Typeface.Weight);
            Assert.True(view.TranslationLineElement(0).IsOutlineDrawn);
            Assert.True(view.TranslationLineElement(0).IsDropShadowDrawn);
            Assert.True(view.TranslationLineElement(0).TextStyle!.Outline!.IsFrozen);
            Assert.True(view.TranslationLineElement(0).TextStyle!.Shadow!.IsFrozen);
            Assert.True(view.TranslationLineElement(0).TextStyle!.ShadowFill!.IsFrozen);
            Assert.True(view.TranslationLineElement(0).TextStyle!.ShadowMid!.IsFrozen);
            Assert.True(view.TranslationLineElement(0).TextStyle!.ShadowOuter!.IsFrozen);
            double minimalShadow = ((SolidColorBrush)view.TranslationLineElement(0).TextStyle!.ShadowFill!).Opacity;
            Assert.Equal(CaptionDropShadowProfile.For(CaptionVisualStyle.Minimal).CoreFillAlpha, minimalShadow, 3);

            // Variant B: Frosted Glass Pro (warm frosted pill, luminous outer highlight, SemiBold VI)
            view.Render(vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.FrostedGlassPro,
                FontFamily = CaptionSettings.BundledNunitoSansFontFamily,
                ReducedMotion = true,
            }));
            Pump();
            Assert.Equal(initialSize, new Size(window.ActualWidth, window.ActualHeight));
            Assert.Equal(1.0, view.Plate.Opacity, 3);
            Assert.Equal(Visibility.Visible, view.FrostedHighlight.Visibility);
            Assert.Equal(FontWeights.SemiBold, view.TranslationLineElement(0).TextStyle!.Typeface.Weight);
            double frostedShadow = ((SolidColorBrush)view.TranslationLineElement(0).TextStyle!.ShadowFill!).Opacity;
            Assert.Equal(CaptionDropShadowProfile.ReferenceCoreFillAlpha, frostedShadow, 3);
            Assert.True(view.TranslationLineElement(0).TextStyle!.Shadow!.IsFrozen);

            // Variant C: Cinematic (solid dark rounded bar, Bold VI weight, no frosted highlight)
            view.Render(vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.Cinematic,
                FontFamily = CaptionSettings.BundledFontFamily,
                ReducedMotion = true,
            }));
            Pump();
            Assert.Equal(initialSize, new Size(window.ActualWidth, window.ActualHeight));
            Assert.Equal(1.0, view.Plate.Opacity, 3);
            Assert.Equal(Visibility.Collapsed, view.FrostedHighlight.Visibility);
            Assert.Equal(FontWeights.Bold, view.TranslationLineElement(0).TextStyle!.Typeface.Weight);
        });
    }

    [Fact]
    public void Switching_to_cinematic_bold_refreshes_cell_inputs_and_width_measurer_weight()
    {
        RunOnSta(() =>
        {
            (OverlayWindow window, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();

            view.Render(vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.FrostedGlassPro,
                FontFamily = CaptionSettings.BundledNunitoSansFontFamily,
                ReducedMotion = true,
            }));
            Pump();

            Size initialSize = new(window.ActualWidth, window.ActualHeight);
            Assert.True(view.TryCreateWidthMeasurer(out CaptionTextWidthMeasurer? semiBoldMeasurer, out _));
            const string sample = "Bạn có thể luyện kỹ năng nghe và giữ nhịp phát âm tiếng Việt rõ nét hơn.";
            double semiBoldWidth = semiBoldMeasurer!(sample);

            int cellInputNotifications = 0;
            view.CellInputsChanged += (_, _) => cellInputNotifications++;

            CaptionChanges changes = vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.Cinematic,
                FontFamily = CaptionSettings.BundledNunitoSansFontFamily,
                ReducedMotion = true,
            });
            Assert.True((changes & CaptionChanges.Layout) != 0);
            Assert.True((changes & CaptionChanges.Style) != 0);

            view.Render(changes);
            Pump();

            Assert.True(cellInputNotifications >= 1, "Switching to Cinematic Bold must re-measure CellEm and notify the host.");
            Assert.Equal(initialSize, new Size(window.ActualWidth, window.ActualHeight));
            Assert.True(view.TryCreateWidthMeasurer(out CaptionTextWidthMeasurer? boldMeasurer, out _));
            double boldWidth = boldMeasurer!(sample);
            Assert.True(
                boldWidth > semiBoldWidth,
                $"Expected Cinematic Bold width ({boldWidth:F2} px) to exceed SemiBold width ({semiBoldWidth:F2} px).");
        });
    }

    private static void Apply(CaptionOverlayView view, CaptionPresentationSnapshot snapshot) =>
        view.Render(view.ViewModel.ApplySnapshot(snapshot));
}
