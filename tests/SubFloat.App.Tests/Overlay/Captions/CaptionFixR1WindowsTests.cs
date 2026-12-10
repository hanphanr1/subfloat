using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Media;
using System.Windows.Threading;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.App.Tests.Controller;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;
using static SubFloat.App.Tests.Overlay.Captions.CaptionWindowsTestKit;

namespace SubFloat.App.Tests.Overlay.Captions;

/// <summary>Review r1 regressions on real WPF objects (CI windows). Each test runs on its own STA thread, bounded.</summary>
[SupportedOSPlatform("windows")]
[Collection("OverlayWindowWindowsTests")]
public sealed class CaptionFixR1WindowsTests
{
    private static readonly string[] Grips = ["GripTopLeft", "GripTopRight", "GripBottomLeft", "GripBottomRight"];

    [Fact]
    public void Controller_translation_issue_shows_the_badge_while_a_presenter_runs()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();
            var rig = new ControllerRig();
            rig.Models.Set("opus-mt-en-vi", ModelReadiness.Missing);
            rig.Models.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var localizer = new Localizer();
            using var appText = new LocalizedAppState(localizer, rig.Controller);
            var windows = new OverlayWindowService();
            using var host = new CaptionOverlayHost(rig.Controller, appText, localizer, windows);
            using var presenter = new CaptionPresenter(new CaptionPresenterOptions(), TimeProvider.System);
            host.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

            Task start = Task.Run(rig.StartListeningAsync);
            PumpUntil(() => start.IsCompleted && host.View is { ActualWidth: > 0 });
            start.GetAwaiter().GetResult();
            Assert.NotNull(rig.Controller.State.TranslationIssue);

            host.OnPresenterChanged(presenter);
            presenter.UpdatePartial(new CaptionPartialUpdate(1, "only the source line", string.Empty, "en"));
            PumpUntil(() => host.ViewModel.IsBadgeVisible);

            Assert.False(host.ViewModel.SourceLine(0).IsEmpty);
            Assert.Equal(Visibility.Visible, host.View!.BadgeBand.Visibility);
            Assert.Equal("Chỉ phụ đề gốc", host.View.BadgeLabel.Text);

            host.OnPresenterChanged(null);
            Task stop = Task.Run(rig.Controller.StopAsync);
            PumpUntil(() => stop.IsCompleted);
            host.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            windows.Dispose();
            rig.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Theory]
    [InlineData(CaptionTrackTransition.None)]
    [InlineData(CaptionTrackTransition.Updated)]
    public void A_reused_line_id_after_expiry_and_restart_is_visible(CaptionTrackTransition transition)
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            OutlinedCaptionLine line = view.SourceLineElement(0);
            vm.AttachPresenter();
            view.Render(vm.ApplySnapshot(Snapshot(0, [CaptionMotionTests.Line(1, "old session", tailFrom: -1)], CaptionTrackTransition.LineAdded)));
            view.Render(vm.ApplySnapshot(Snapshot(1, [], CaptionTrackTransition.Expired)));
            Assert.True(line.IsExpiring);

            view.Render(vm.DetachPresenter(CaptionMode.Dual));
            Assert.False(line.IsExpiring);
            Assert.Equal(string.Empty, line.Text);
            Assert.Equal(0, line.LineId);
            Assert.Equal(1.0, line.Opacity);
            Assert.Equal(0.0, line.Offset.Y);

            vm.AttachPresenter();
            view.Render(vm.ApplySnapshot(Snapshot(0, [CaptionMotionTests.Line(1, "new session", tailFrom: -1)], transition)));

            Assert.Equal("new session", line.Text);
            Assert.Equal(1.0, line.Opacity);
            Assert.Equal(0.0, line.Offset.Y);
        });
    }

    [Fact]
    public void A_line_reusing_the_id_of_a_line_still_fading_out_snaps_visible()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            OutlinedCaptionLine line = view.SourceLineElement(0);
            vm.AttachPresenter();
            view.Render(vm.ApplySnapshot(Snapshot(0, [CaptionMotionTests.Line(1, "old", tailFrom: -1)], CaptionTrackTransition.LineAdded)));
            view.Render(vm.ApplySnapshot(Snapshot(1, [], CaptionTrackTransition.Expired)));

            view.Render(vm.ApplySnapshot(Snapshot(2, [CaptionMotionTests.Line(1, "new", tailFrom: -1)], CaptionTrackTransition.Updated)));

            Assert.False(line.IsExpiring);
            Assert.Equal("new", line.Text);
            Assert.Equal(1.0, line.Opacity);
        });
    }

    [Fact]
    public void Expiring_and_cleared_lines_report_nothing_to_ui_automation()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            OutlinedCaptionLine line = view.SourceLineElement(0);
            AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(line);
            vm.AttachPresenter();
            view.Render(vm.ApplySnapshot(Snapshot(0, [CaptionMotionTests.Line(1, "spoken words", tailFrom: -1)], CaptionTrackTransition.LineAdded)));
            Assert.Equal("spoken words", peer.GetName());
            Assert.True(peer.IsControlElement());

            view.Render(vm.ApplySnapshot(Snapshot(1, [], CaptionTrackTransition.Expired)));
            Assert.Equal(string.Empty, peer.GetName());
            Assert.False(peer.IsControlElement());
            Assert.False(peer.IsContentElement());

            view.Render(vm.DetachPresenter(CaptionMode.Dual));
            Assert.Equal(string.Empty, peer.GetName());
            Assert.False(peer.IsControlElement());
        });
    }

    [Fact]
    public void A_cross_track_update_after_commit_starts_no_animation_and_builds_only_new_translation()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();
            CaptionOverlayViewModel vm = view.ViewModel;
            OutlinedCaptionLine line = view.SourceLineElement(0);
            vm.AttachPresenter();
            CaptionPresentationSnapshot partial = CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, translation: ["một"]) with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello world", tailFrom: 6), CaptionLine.Empty],
            };
            view.Render(vm.ApplySnapshot(partial));
            view.Render(vm.ApplySnapshot(partial with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello world", tailFrom: -1), CaptionLine.Empty],
                SequenceNumber = 1,
            }));
            Assert.Equal(CaptionMotionKind.None, vm.SourceMotion(0));
            Assert.False(line.TailLayer.HasAnimatedProperties);
            long built = view.GeometryCache.BuildCount;

            CaptionPresentationSnapshot crossTrack = CaptionOverlayViewModelTests.Snapshot(2, CaptionMode.Dual, translation: ["một hai"]) with
            {
                SourceLines = [CaptionMotionTests.Line(5, "hello world", tailFrom: -1), CaptionLine.Empty],
            };
            view.Render(vm.ApplySnapshot(crossTrack));

            Assert.Equal(CaptionMotionKind.None, vm.SourceMotion(0));
            Assert.False(line.TailLayer.HasAnimatedProperties);
            Assert.Equal("hello world".Length, line.TailStart);
            Assert.Equal(built + 1, view.GeometryCache.BuildCount); // only the new translation words
        });
    }

    [Fact]
    public void Stopping_the_host_off_the_ui_thread_releases_the_window()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();
            var rig = new ControllerRig();
            var localizer = new Localizer();
            using var appText = new LocalizedAppState(localizer, rig.Controller);
            var windows = new OverlayWindowService();
            var host = new CaptionOverlayHost(rig.Controller, appText, localizer, windows);
            host.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            Task start = Task.Run(rig.StartListeningAsync);
            PumpUntil(() => start.IsCompleted && windows.Window is { IsVisible: true } && host.View is not null);
            OverlayWindow window = windows.Window!;
            Track(window);
            Assert.Same(host.View, window.CaptionContent);

            Task.Run(() => host.StopAsync(CancellationToken.None)).GetAwaiter().GetResult();
            PumpUntil(() => window.CaptionContent is null);

            window.SetLocked(false);
            Pump();
            Thread.Sleep(50);
            Pump();
            Assert.True(rig.Controller.State.OverlayLocked, "a stopped host no longer forwards the window's lock");

            host.Dispose();
            windows.Dispose();
            rig.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Fact]
    public void Dispatcher_comes_from_the_calling_ui_thread_else_the_application_else_none()
    {
        RunOnSta(() =>
        {
            Dispatcher ui = Dispatcher.CurrentDispatcher;
            Assert.Same(ui, CaptionOverlayHost.ResolveDispatcher(Thread.CurrentThread, application: null));

            Dispatcher? fromPoolWithApp = Task.Run(() => CaptionOverlayHost.ResolveDispatcher(Thread.CurrentThread, ui)).GetAwaiter().GetResult();
            Dispatcher? fromPoolHeadless = Task.Run(() => CaptionOverlayHost.ResolveDispatcher(Thread.CurrentThread, null)).GetAwaiter().GetResult();

            Assert.Same(ui, fromPoolWithApp);
            Assert.Null(fromPoolHeadless);
        });
    }

    [Fact]
    public void Settings_applied_before_startup_settings_arrive_are_kept()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();
            var rig = new ControllerRig();
            var localizer = new Localizer();
            using var appText = new LocalizedAppState(localizer, rig.Controller);
            var windows = new OverlayWindowService();
            using var host = new CaptionOverlayHost(rig.Controller, appText, localizer, windows);

            host.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
            host.ApplyCaptionSettings(new CaptionSettings { FontSize = 44, PlateOpacity = 0.78 });
            PumpUntil(() => host.ViewModel.FontSize == 44);
            for (int i = 0; i < 10; i++)
            {
                Pump();
                Thread.Sleep(10);
            }

            Assert.Equal(44, host.ViewModel.FontSize);
            Assert.Equal(0.78, host.ViewModel.PlateOpacity);
            host.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            windows.Dispose();
            rig.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Theory]
    [InlineData(960)]
    [InlineData(OverlayDrag.MinWidthDips)]
    public void The_badge_never_covers_caption_text_or_the_corner_grips_and_moves_nothing(double width)
    {
        RunOnSta(() =>
        {
            (OverlayWindow window, CaptionOverlayView view) = ShowCaptionOverlay();
            window.CaptionWidthDips = width;
            window.SetLocked(false);
            Pump();
            CaptionOverlayViewModel vm = view.ViewModel;
            vm.AttachPresenter();
            string longLine = new('W', 400);
            view.Render(vm.ApplySnapshot(CaptionOverlayViewModelTests.Snapshot(0, CaptionMode.Dual, source: [longLine, longLine], translation: [])));
            Pump();
            Size before = new(window.ActualWidth, window.ActualHeight);

            view.Render(vm.SetAppTranslationIssue(true));
            PumpUntil(() => view.Badge.Opacity >= 1);

            Assert.Equal(before, new Size(window.ActualWidth, window.ActualHeight));
            Rect badge = Bounds(view.Badge, window);
            Assert.False(badge.IntersectsWith(Bounds(view.Slots, window)), $"badge {badge} covers the line slots");
            Assert.False(badge.IntersectsWith(Bounds(view.Block, window)), $"badge {badge} sits on the plate");
            foreach (string grip in Grips)
            {
                var element = (FrameworkElement)window.FindName(grip);
                Assert.False(badge.IntersectsWith(Bounds(element, window)), $"badge {badge} covers {grip}");
            }

            view.Render(vm.SetAppTranslationIssue(false));
            Pump();
            Assert.Equal(before, new Size(window.ActualWidth, window.ActualHeight));
        });
    }

    [Fact]
    public void Outline_follows_the_theme_including_high_contrast()
    {
        RunOnSta(() =>
        {
            (OverlayWindow window, CaptionOverlayView view) = ShowCaptionOverlay();
            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom }));
            OutlinedCaptionLine line = view.TranslationLineElement(0);
            Assert.True(line.IsOutlineDrawn);

            ThemeManager.ApplyTo(window.Resources.MergedDictionaries[0], ResolvedTheme.HighContrast);
            Pump();

            var outline = (SolidColorBrush)view.FindResource(DesignTokenKeys.Brushes.OverlayOutline);
            var fill = (SolidColorBrush)view.FindResource(DesignTokenKeys.Brushes.OverlayTranslation);
            Assert.Equal(outline.Color, Assert.IsType<SolidColorBrush>(line.TextStyle!.Outline!.Brush).Color);
            Assert.Equal(fill.Color, Assert.IsType<SolidColorBrush>(line.TextStyle.Fill).Color);
        });
    }

    [Fact]
    public void The_bundled_caption_font_is_found_whatever_the_letter_case()
    {
        RunOnSta(() =>
        {
            (_, CaptionOverlayView view) = ShowCaptionOverlay();

            view.Render(view.ViewModel.ApplySettings(new CaptionSettings { FontFamily = "be vietnam pro" }));

            var bundled = (FontFamily)view.FindResource(DesignTokenKeys.Fonts.Caption);
            Assert.Equal(bundled.Source, view.TranslationLineElement(0).TextStyle!.Typeface.FontFamily.Source);
            Assert.StartsWith(CaptionOverlayView.BundledCaptionFontSource, bundled.Source, StringComparison.Ordinal);
        });
    }

    private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
        element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

    private static CaptionPresentationSnapshot Snapshot(long sequence, CaptionLine[] source, CaptionTrackTransition transition) =>
        CaptionOverlayViewModelTests.Snapshot(sequence, CaptionMode.Dual, sourceTransition: transition) with
        {
            SourceLines = [source.Length > 0 ? source[0] : CaptionLine.Empty, source.Length > 1 ? source[1] : CaptionLine.Empty],
        };
}
