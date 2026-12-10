using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Demo;
using SubFloat.App.Features.History;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Overlay.Captions;
using SubFloat.App.Features.Overlay.Windowing;
using SubFloat.App.Features.Overview;
using SubFloat.App.Features.Setup;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.App.Tests.Overlay.Captions;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.Catalog;
using SubFloat.Core.Hotkeys;
using SubFloat.Core.Localization;
using SubFloat.Core.Metrics;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.UiSmoke;

/// <summary>
/// Generates every required LC-40 screenshot, SPEC §5.3 state capture, DPI-scaled Vietnamese capture,
/// History state capture, High-Contrast capture, Tray menu capture, Setup flow capture, and the 60-frame
/// (10 fps, 6 s) README animation sequence. Uses 100% synthetic copy and procedural backdrops (zero brands/media).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class UiScreenshotGenerator
{
    private const int BackdropWidth = 1280;
    private const int BackdropHeight = 720;

    private readonly UiSmokeWpfHost _wpf;
    private readonly List<string> _captureMethodLog = [];
    private readonly Dictionary<string, OverlayCaptureResult> _overlayCaptures = new(StringComparer.Ordinal);
    private bool _screenshotsGenerated;
    private bool _framesGenerated;
    private bool _modesDemoGifGenerated;

    public UiScreenshotGenerator(UiSmokeWpfHost wpf)
    {
        _wpf = wpf ?? throw new ArgumentNullException(nameof(wpf));
    }

    public IReadOnlyDictionary<string, OverlayCaptureResult> OverlayCaptures => _overlayCaptures;

    public IReadOnlyList<string> CaptureMethodLog => _captureMethodLog;

    public void EnsureAllScreenshotsGenerated()
    {
        if (_screenshotsGenerated)
        {
            return;
        }

        UiSmokePaths.EnsureOutputDirectories();
        _captureMethodLog.Clear();
        _overlayCaptures.Clear();

        _wpf.Invoke(() =>
        {
            try
            {
                _wpf.ApplyTheme(ResolvedTheme.Dark);
                GenerateOverlayAndBackdropScreenshots();
                GeneratePremiumOverlayModeScreenshots();
                GenerateP0hAestheticVariantScreenshots();
                GenerateMainWindowScreenshots();
                GenerateHistoryStateScreenshots();
                GenerateTrayMenuScreenshot();
                GenerateSetupFlowScreenshots();
            }
            finally
            {
                _wpf.ApplyTheme(ResolvedTheme.Dark);
                _wpf.CloseTrackedWindows();
            }
        });

        WriteCaptureMethodReport();
        _screenshotsGenerated = true;
    }

    public void EnsureAnimationFramesGenerated()
    {
        if (_framesGenerated)
        {
            return;
        }

        UiSmokePaths.EnsureOutputDirectories();
        _wpf.Invoke(() =>
        {
            try
            {
                _wpf.ApplyTheme(ResolvedTheme.Dark);
                GenerateReadmeAnimationFrames();
            }
            finally
            {
                _wpf.CloseTrackedWindows();
            }
        });

        _framesGenerated = true;
    }

    public void EnsureOverlayModesDemoGifGenerated()
    {
        if (_modesDemoGifGenerated)
        {
            return;
        }

        UiSmokePaths.EnsureOutputDirectories();
        _wpf.Invoke(() =>
        {
            try
            {
                _wpf.ApplyTheme(ResolvedTheme.Dark);
                GenerateOverlayModesDemoGif();
            }
            finally
            {
                _wpf.CloseTrackedWindows();
            }
        });

        _modesDemoGifGenerated = true;
    }

    /// <summary>Renders an overlay with plateOpacity=0.25 over pure white to verify forced-outline readability (SPEC §5.2).</summary>
    public OverlayCaptureResult CaptureLowPlateOpacityForcedOutlineOverWhite(string outputPath) =>
        _wpf.Invoke(() =>
        {
            try
            {
                _wpf.ApplyTheme(ResolvedTheme.Dark);
                var localizer = new Localizer();
                using var reduced = new ReducedMotionService(new FixedAnimationSource(false), ReducedMotionPreference.On);
                var vm = new CaptionOverlayViewModel(localizer);
                vm.AttachPresenter();
                vm.ApplySettings(new CaptionSettings
                {
                    VisualStyle = CaptionVisualStyle.Custom,
                    Mode = CaptionMode.Dual,
                    PlateOpacity = 0.25,
                    Outline = false, // SPEC §5.2 forces outline ON when plate opacity < 0.70.
                    FontSize = 28,
                });

                var view = new CaptionOverlayView(vm, reduced);
                var backdrop = new ProceduralBackdropWindow(DemoBackdropKind.White, BackdropWidth, BackdropHeight)
                {
                    Left = 40,
                    Top = 40,
                };
                var overlay = new OverlayWindow(new OverlaySettings { Locked = true })
                {
                    CaptionContent = view,
                };

                _wpf.Track(backdrop);
                _wpf.Track(overlay);
                backdrop.Show();
                overlay.ShowOverlay();
                _wpf.Pump();

                view.Render(vm.ApplySnapshot(CreateSampleSnapshot(
                    1,
                    CaptionMode.Dual,
                    "Tomorrow morning brings clear skies across the valley.",
                    "Sáng mai trời quang đãng khắp vùng thung lũng phía bắc.")));
                _wpf.Pump();
                Thread.Sleep(120);
                _wpf.Pump();

                Assert.True(vm.IsOutlineDrawn, "Outline must be forced ON when plate opacity < 0.70.");
                return _wpf.CaptureOverlayOverBackdrop(
                    backdrop,
                    overlay,
                    DemoBackdropKind.White,
                    outputPath,
                    preferComposedOnly: true,
                    composedReason: "isolated low-plate-opacity forced-outline probe over pure white");
            }
            finally
            {
                _wpf.CloseTrackedWindows();
            }
        });

    private void GenerateOverlayAndBackdropScreenshots()
    {
        var localizer = new Localizer();
        using var reduced = new ReducedMotionService(new FixedAnimationSource(false), ReducedMotionPreference.On);
        var vm = new CaptionOverlayViewModel(localizer);
        vm.AttachPresenter();
        // The nine overlay-{mode}-{backdrop} captures measure plate contrast. Minimal draws no plate.
        vm.ApplySettings(new CaptionSettings { VisualStyle = CaptionVisualStyle.Custom });
        var view = new CaptionOverlayView(vm, reduced);

        var backdrop = new ProceduralBackdropWindow(DemoBackdropKind.Dark, BackdropWidth, BackdropHeight)
        {
            Left = 40,
            Top = 40,
        };
        var overlay = new OverlayWindow(new OverlaySettings { Locked = true })
        {
            CaptionContent = view,
            DragHintText = vm.DragHintText,
            LockButtonLabel = vm.LockButtonText,
        };

        _wpf.Track(backdrop);
        _wpf.Track(overlay);
        backdrop.Show();
        overlay.ShowOverlay();
        _wpf.Pump();

        long seq = 1;

        // 1. All 9 combinations: Dual / Source / Translation x Dark / White / Busy.
        (CaptionMode Mode, string ModeSlug)[] modes =
        [
            (CaptionMode.Dual, "dual"),
            (CaptionMode.Source, "source"),
            (CaptionMode.Translation, "translation"),
        ];
        (DemoBackdropKind Kind, string KindSlug)[] backdrops =
        [
            (DemoBackdropKind.Dark, "dark"),
            (DemoBackdropKind.White, "white"),
            (DemoBackdropKind.Busy, "busy"),
        ];

        const string srcLine1 = "Tomorrow morning brings clear skies across the northern valley,";
        const string srcLine2 = "followed by light afternoon rain near the coast and mild winds.";
        const string trLine1 = "Sáng mai trời quang đãng khắp vùng thung lũng phía bắc,";
        const string trLine2 = "sau đó có mưa nhẹ buổi chiều gần bờ biển và gió dịu mát.";

        foreach ((CaptionMode mode, string modeSlug) in modes)
        {
            foreach ((DemoBackdropKind kind, string kindSlug) in backdrops)
            {
                backdrop.BackdropKind = kind;
                overlay.SetLocked(true);

                CaptionPresentationSnapshot snap = BuildSnapshot(
                    seq++,
                    mode,
                    [MakeLine(10, srcLine1), MakeLine(11, srcLine2)],
                    [MakeLine(20, trLine1), MakeLine(21, trLine2)],
                    CaptionPillState.Hidden);

                view.Render(vm.SetAppTranslationIssue(false));
                view.Render(vm.ApplySnapshot(snap));
                _wpf.Pump();
                Thread.Sleep(110);
                _wpf.Pump();

                string fileName = $"overlay-{modeSlug}-{kindSlug}.png";
                string fullPath = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
                OverlayCaptureResult result = _wpf.CaptureOverlayOverBackdrop(backdrop, overlay, kind, fullPath);
                _overlayCaptures[fileName] = result;
                _captureMethodLog.Add($"{fileName}: {result.CaptureMethodSummary}");
            }
        }

        // 2. Unlocked overlay showing amber dashed frame, hover slim drag grip & mini controls, and 4 corner grips.
        backdrop.BackdropKind = DemoBackdropKind.Dark;
        overlay.SetLocked(false);
        overlay.SetHoverControlsPreview(true);
        view.Render(vm.ApplySnapshot(CreateSampleSnapshot(
            seq++,
            CaptionMode.Dual,
            "Before starting the soup, rinse the fresh carrots and slice the ginger.",
            "Trước khi nấu súp, rửa sạch cà rốt tươi và thái gừng thành sợi mỏng.")));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "overlay-unlocked-dark.png");
        overlay.SetHoverControlsPreview(false);
        overlay.SetLocked(true);

        // 3. Every SPEC §5.3 overlay state.
        // Loading model
        view.Render(vm.DetachPresenter(CaptionMode.Dual));
        view.Render(vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.LoadingModel, null));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-loading.png");

        // Error: NoDevice
        var noDeviceState = new AppState(1, AppStatus.Error, AppIssue.For(AppIssueCode.AudioDeviceLost), null, null, CaptionMode.Dual, true, true);
        StateText noDeviceCopy = StateCopy.Render(noDeviceState, localizer);
        view.Render(vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.Error, noDeviceCopy.IssueTitle));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-error-nodevice.png");

        // Error: AppCaptureBlocked
        var blockedState = new AppState(2, AppStatus.Error, AppIssue.For(AppIssueCode.AppCaptureBlocked), null, null, CaptionMode.Dual, true, true);
        StateText blockedCopy = StateCopy.Render(blockedState, localizer);
        view.Render(vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.Error, blockedCopy.IssueTitle));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-error-appcaptureblocked.png");

        // Error: ModelCorrupt (SPEC §5.3)
        var corruptState = new AppState(3, AppStatus.Error, AppIssue.For(AppIssueCode.ModelCorrupt, "whisper-small-q5_1"), null, null, CaptionMode.Dual, true, true);
        StateText corruptCopy = StateCopy.Render(corruptState, localizer);
        view.Render(vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.Error, corruptCopy.IssueTitle));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-error-modelcorrupt.png");

        // Error: EndpointRefused / EndpointUnreachable (SPEC §5.3)
        var endpointState = new AppState(4, AppStatus.Error, AppIssue.For(AppIssueCode.EndpointUnreachable), null, null, CaptionMode.Dual, true, true);
        StateText endpointCopy = StateCopy.Render(endpointState, localizer);
        view.Render(vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.Error, endpointCopy.IssueTitle));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-error-endpointrefused.png");

        // Error: DiskFull (SPEC §5.3)
        var diskFullState = new AppState(5, AppStatus.Error, AppIssue.For(AppIssueCode.DiskFull, "whisper-small-q5_1"), null, null, CaptionMode.Dual, true, true);
        StateText diskFullCopy = StateCopy.Render(diskFullState, localizer);
        view.Render(vm.ApplyAppPill(CaptionMode.Dual, CaptionPillKind.Error, diskFullCopy.IssueTitle));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-error-diskfull.png");

        // Re-attach presenter for Listening / Silence / Paused / Slow / TranslationUnavailable.
        vm.AttachPresenter();
        seq = 1;

        // Listening (with committed text + 60% unstable tail)
        view.Render(vm.SetAppTranslationIssue(false));
        view.Render(vm.ApplySnapshot(BuildSnapshot(
            seq++,
            CaptionMode.Dual,
            [MakeLineWithTail(30, "The community reading room opens at nine every weekday.", 42), CaptionLine.Empty],
            [MakeLine(31, "Phòng đọc cộng đồng mở cửa lúc chín giờ mỗi ngày trong tuần."), CaptionLine.Empty],
            CaptionPillState.Hidden)));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-listening.png");

        // Silence ("Đang nghe…" first 3s pill)
        view.Render(vm.ApplySnapshot(BuildSnapshot(
            seq++,
            CaptionMode.Dual,
            [CaptionLine.Empty, CaptionLine.Empty],
            [CaptionLine.Empty, CaptionLine.Empty],
            new CaptionPillState(CaptionPillKind.Listening, IsVisible: true))));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-silence.png");

        // Paused ("Đã tạm dừng" persistent pill)
        view.Render(vm.ApplySnapshot(BuildSnapshot(
            seq++,
            CaptionMode.Dual,
            [CaptionLine.Empty, CaptionLine.Empty],
            [CaptionLine.Empty, CaptionLine.Empty],
            new CaptionPillState(CaptionPillKind.Paused, IsVisible: true))));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-paused.png");

        // Slow (captions keep running)
        view.Render(vm.ApplySnapshot(CreateSampleSnapshot(
            seq++,
            CaptionMode.Dual,
            "Simmer the broth gently for twenty minutes so the herbs blend evenly.",
            "Đun nhỏ lửa nước dùng khoảng hai mươi phút để thảo mộc hòa quyện đều.")));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-slow.png");

        // Translation unavailable (source line + small warning badge)
        view.Render(vm.SetAppTranslationIssue(true));
        view.Render(vm.ApplySnapshot(BuildSnapshot(
            seq++,
            CaptionMode.Dual,
            [MakeLine(40, "Visitors may borrow up to five books using a standard card."), CaptionLine.Empty],
            [CaptionLine.Empty, CaptionLine.Empty],
            new CaptionPillState(CaptionPillKind.TranslationUnavailable, IsVisible: true))));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();
        CaptureAndLog(backdrop, overlay, DemoBackdropKind.Dark, "state-overlay-translation-unavailable.png");

        // 4. 200% Vietnamese scaling stress-test on Overlay (all tone marks & long words — SPEC §5.4 gate 11).
        view.Render(vm.SetAppTranslationIssue(false));
        view.Render(vm.ApplySnapshot(BuildSnapshot(
            seq++,
            CaptionMode.Dual,
            [MakeLine(50, "Vietnamese diacritics and long compound phrasing check at 200% scaling."), CaptionLine.Empty],
            [
                MakeLine(51, "Sáng sớm trời mát mẻ, nắng nhẹ, người đi chợ mua rau xanh, cà chua chín đỏ"),
                MakeLine(52, "và bó hoa cúc vàng rực rỡ — nghiêng ngả, khuỷu tay, ngoằn ngoèo, tuyệt vời."),
            ],
            CaptionPillState.Hidden)));
        _wpf.Pump();
        Thread.Sleep(110);
        _wpf.Pump();

        OverlayCaptureResult scaledResult = _wpf.CaptureOverlayOverBackdrop(
            backdrop,
            overlay,
            DemoBackdropKind.Dark,
            Path.Combine(UiSmokePaths.ScreenshotsDir, "scale-overlay-vi-200.png"),
            dpi: 192.0,
            preferComposedOnly: true,
            composedReason: "200% DPI scaling cannot be switched live on the hosted runner");
        _captureMethodLog.Add($"scale-overlay-vi-200.png: {scaledResult.CaptureMethodSummary}");

        _wpf.CloseTrackedWindows();
    }

    private void GenerateMainWindowScreenshots()
    {
        using var temp = new TestTempDirectory();
        var dataDir = temp.Combine("shell-data");
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(AppContext.BaseDirectory, dataDir),
            "0.1.0");

        var settings = new AppSettings();
        settings.Ui.Language = "vi";
        settings.Ui.Theme = ThemePreference.Dark;

        var smokeController = new SmokeShellController(settings);
        var smokeLatency = new SmokeLatencySource();
        var smokeHistory = new SmokeHistoryRepository();
        smokeHistory.SeedSyntheticSessions();

        var smokeTransfer = new SmokeModelTransferService();
        smokeTransfer.MarkInstalled("whisper-small-q5_1", "opus-mt-en-vi");

        var smokeDispatcher = new SmokeUiDispatcher(_wpf.Dispatcher);
        var smokeTheme = new SmokeThemeApplier(_wpf.ApplyTheme);

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        AppHost host = AppHost.Build(context, modules, services =>
        {
            services.AddHeadlessShellServices(context.Version);
            services.Replace(ServiceDescriptor.Singleton<IUiDispatcher>(smokeDispatcher));
            services.Replace(ServiceDescriptor.Singleton<IThemeApplier>(smokeTheme));
            services.Replace(ServiceDescriptor.Singleton<IClipboardService>(new SmokeClipboardService()));
            services.Replace(ServiceDescriptor.Singleton<IShellController>(smokeController));
            services.Replace(ServiceDescriptor.Singleton<ILatencyReadoutSource>(smokeLatency));
            services.Replace(ServiceDescriptor.Singleton<IHistoryRepository>(smokeHistory));
            services.Replace(ServiceDescriptor.Singleton<IHistoryExportFileDialog>(new SmokeHistoryExportDialog()));
            services.Replace(ServiceDescriptor.Singleton<IModelTransferService>(smokeTransfer));
            services.Replace(ServiceDescriptor.Singleton<IModelLinkOpener>(new SmokeLinkOpener()));
        });
        try
        {

            Localizer localizer = host.Services.GetRequiredService<Localizer>();
            localizer.SetCulture("vi");

            // Publish realistic latency telemetry so Overview shows formatted tabular figures.
            smokeLatency.Publish(new LatencySnapshot(
                WindowSize: 20,
                OnsetToFirstPartial: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(820), TimeSpan.FromMilliseconds(1240), TimeSpan.FromMilliseconds(610), TimeSpan.FromMilliseconds(1310), TimeSpan.FromMilliseconds(790)),
                OnsetToFinal: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(1640), TimeSpan.FromMilliseconds(2280), TimeSpan.FromMilliseconds(1210), TimeSpan.FromMilliseconds(2410), TimeSpan.FromMilliseconds(1590)),
                FinalToTranslation: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(145), TimeSpan.FromMilliseconds(260), TimeSpan.FromMilliseconds(95), TimeSpan.FromMilliseconds(290), TimeSpan.FromMilliseconds(138)),
                OnsetToTranslation: new LatencyStageSnapshot(12, 12, TimeSpan.FromMilliseconds(1790), TimeSpan.FromMilliseconds(2510), TimeSpan.FromMilliseconds(1330), TimeSpan.FromMilliseconds(2640), TimeSpan.FromMilliseconds(1728)),
                TrackedSegmentCount: 12,
                EvictedSegmentCount: 0,
                IgnoredEventCount: 0));

            // Seed a listening state for the main pages showcase.
            smokeController.SetState(new AppState(10, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));

            ShellViewModel shellVm = host.Services.GetRequiredService<ShellViewModel>();
            var window = new MainWindow(shellVm)
            {
                Width = 1040,
                Height = 720,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = 60,
                Top = 40,
            };
            _wpf.Track(window);
            window.Show();
            _wpf.Pump();

            string[] pageIds = ["overview", "captions", "audio", "hotkeys", "translation", "models", "history", "about"];

            // 1. All 8 pages in Dark at 100%.
            _wpf.ApplyTheme(ResolvedTheme.Dark);
            foreach (string pageId in pageIds)
            {
                Assert.True(shellVm.Navigate(pageId), $"Failed to navigate to page '{pageId}'.");
                PumpPageLoad(shellVm);
                RenderWindow(window, 96.0, $"page-{pageId}-dark-100.png");
            }

            // 2. All 8 pages in Light at 100%. Select Light through the shell so the sidebar theme picker shows it too.
            WaitForTaskPumped(shellVm.SelectThemeAsync(ThemePreference.Light));
            foreach (string pageId in pageIds)
            {
                Assert.True(shellVm.Navigate(pageId), $"Failed to navigate to page '{pageId}'.");
                PumpPageLoad(shellVm);
                RenderWindow(window, 96.0, $"page-{pageId}-light-100.png");
            }

            // 3. 150% and 200% Vietnamese scaling captures (SPEC §5.4 gate 11).
            WaitForTaskPumped(shellVm.SelectThemeAsync(ThemePreference.Dark));
            Assert.True(shellVm.Navigate("overview"));
            PumpPageLoad(shellVm);
            RenderWindow(window, 144.0, "scale-overview-vi-dark-150.png");

            // Tighter viewport at 200% DPI (192 DPI) to stress-test Vietnamese wrapping & tone-mark headroom.
            window.Width = 840;
            window.Height = 580;
            _wpf.Pump();
            RenderWindow(window, 192.0, "scale-overview-vi-dark-200.png");

            window.Width = 1040;
            window.Height = 720;
            Assert.True(shellVm.Navigate("captions"));
            PumpPageLoad(shellVm);
            RenderWindow(window, 144.0, "scale-captions-vi-dark-150.png");

            window.Width = 840;
            window.Height = 580;
            _wpf.Pump();
            RenderWindow(window, 192.0, "scale-captions-vi-dark-200.png");

            window.Width = 1040;
            window.Height = 720;
            _wpf.Pump();

            // 4. Every SPEC §5.3 state on the Overview page (Dark, 100%).
            Assert.True(shellVm.Navigate("overview"));
            PumpPageLoad(shellVm);

            long v = 100;
            (string FileName, AppState State)[] overviewStates =
            [
                ("state-overview-idle.png", new AppState(++v, AppStatus.Off, null, null, null, CaptionMode.Dual, true, true)),
            ("state-overview-setup-required.png", new AppState(++v, AppStatus.SetupRequired, AppIssue.For(AppIssueCode.ModelMissing, "whisper-small-q5_1"), null, null, CaptionMode.Dual, true, true)),
            ("state-overview-downloading.png", new AppState(++v, AppStatus.Downloading, null, null, new DownloadStatus("whisper-small-q5_1", 1, 2, ModelDownloadPhase.Downloading, 118_500_000, 190_085_487, 14_800_000, TimeSpan.FromSeconds(5)), CaptionMode.Dual, true, true)),
            ("state-overview-loading.png", new AppState(++v, AppStatus.Loading, null, null, null, CaptionMode.Dual, true, true)),
            ("state-overview-listening.png", new AppState(++v, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true)),
            ("state-overview-paused.png", new AppState(++v, AppStatus.Paused, null, null, null, CaptionMode.Dual, true, true)),
            ("state-overview-slow.png", new AppState(++v, AppStatus.Slow, AppIssue.For(AppIssueCode.SlowDecoding, "whisper-tiny"), null, null, CaptionMode.Dual, true, true)),
            ("state-overview-translation-unavailable.png", new AppState(++v, AppStatus.Listening, null, AppIssue.For(AppIssueCode.TranslationModelMissing, "opus-mt-en-vi"), null, CaptionMode.Dual, true, true)),
            ("state-overview-error-nodevice.png", new AppState(++v, AppStatus.Error, AppIssue.For(AppIssueCode.AudioDeviceLost), null, null, CaptionMode.Dual, true, true)),
            ("state-overview-error-appcaptureblocked.png", new AppState(++v, AppStatus.Error, AppIssue.For(AppIssueCode.AppCaptureBlocked), null, null, CaptionMode.Dual, true, true)),
            ("state-overview-error-modelcorrupt.png", new AppState(++v, AppStatus.Error, AppIssue.For(AppIssueCode.ModelCorrupt, "whisper-small-q5_1"), null, null, CaptionMode.Dual, true, true)),
            ("state-overview-error-endpointrefused.png", new AppState(++v, AppStatus.Error, AppIssue.For(AppIssueCode.EndpointUnreachable), null, null, CaptionMode.Dual, true, true)),
            ("state-overview-error-diskfull.png", new AppState(++v, AppStatus.Error, AppIssue.For(AppIssueCode.DiskFull, "whisper-small-q5_1"), null, null, CaptionMode.Dual, true, true)),
        ];

            foreach ((string fileName, AppState state) in overviewStates)
            {
                smokeController.SetState(state);
                _wpf.Pump();
                RenderWindow(window, 96.0, fileName);
            }

            // 5. High-Contrast Dark and High-Contrast Light captures (distinct polarity, WPF-UI HCBlack vs HCWhite).
            smokeController.SetState(new AppState(++v, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));
            RenderHighContrast(window, darkScheme: true, "theme-highcontrast-dark.png");
            RenderHighContrast(window, darkScheme: false, "theme-highcontrast-light.png");

            _wpf.ApplyTheme(ResolvedTheme.Dark);
            _wpf.CloseTrackedWindows();
        }
        finally
        {
            WaitForTaskPumped(host.DisposeAsync().AsTask());
        }
    }

    /// <summary>
    /// Captures <paramref name="window"/> under a simulated Windows High-Contrast scheme. The SystemColors overrides go
    /// into <see cref="Application.Resources"/> BEFORE the High-Contrast token dictionary is (re)loaded, so every
    /// app-level token brush resolves the simulated scheme; they are always removed again so later captures and tests
    /// are unaffected.
    /// </summary>
    private void RenderHighContrast(Window window, bool darkScheme, string fileName)
    {
        ResourceDictionary appResources = Application.Current!.Resources;
        ResourceDictionary overrides = UiSmokeWpfHost.CreateHighContrastSystemColorOverrides(darkScheme);
        appResources.MergedDictionaries.Add(overrides);
        try
        {
            _wpf.ApplyTheme(ResolvedTheme.HighContrast, isLightHighContrast: !darkScheme);
            _wpf.Pump();
            RenderWindow(window, 96.0, fileName);
        }
        finally
        {
            appResources.MergedDictionaries.Remove(overrides);
            _wpf.ApplyTheme(ResolvedTheme.Dark);
            _wpf.Pump();
        }
    }

    private void GenerateHistoryStateScreenshots()
    {
        _wpf.ApplyTheme(ResolvedTheme.Dark);
        var localizer = new Localizer();
        localizer.SetCulture("vi");
        var dispatcher = new SmokeUiDispatcher(_wpf.Dispatcher);
        var exportDialog = new SmokeHistoryExportDialog();
        var navRouter = new ShellNavigationRouter();

        // State 1: Master-detail populated
        {
            var settings = new AppSettings();
            settings.History.Enabled = true;
            var controller = new SmokeShellController(settings);
            var repo = new SmokeHistoryRepository();
            repo.SeedSyntheticSessions();
            using var vm = new HistoryViewModel(repo, controller, localizer, exportDialog, navRouter, dispatcher, TimeProvider.System);
            RenderHistoryView(vm, "history-master-detail.png", afterLoad: () =>
            {
                WaitForTaskPumped(vm.LoadAsync());
                WaitForTaskPumped(vm.PendingLoadTask);
            });
        }

        // State 2: Empty (history enabled, 0 sessions)
        {
            var settings = new AppSettings();
            settings.History.Enabled = true;
            var controller = new SmokeShellController(settings);
            var repo = new SmokeHistoryRepository();
            using var vm = new HistoryViewModel(repo, controller, localizer, exportDialog, navRouter, dispatcher, TimeProvider.System);
            RenderHistoryView(vm, "history-empty.png", afterLoad: () => WaitForTaskPumped(vm.LoadAsync()));
        }

        // State 3: History off (explains itself + re-enable CTA)
        {
            var settings = new AppSettings();
            settings.History.Enabled = false;
            var controller = new SmokeShellController(settings);
            var repo = new SmokeHistoryRepository();
            using var vm = new HistoryViewModel(repo, controller, localizer, exportDialog, navRouter, dispatcher, TimeProvider.System);
            RenderHistoryView(vm, "history-off.png", afterLoad: () => WaitForTaskPumped(vm.LoadAsync()));
        }

        // State 4: Sessions load error
        {
            var settings = new AppSettings();
            settings.History.Enabled = true;
            var controller = new SmokeShellController(settings);
            var repo = new SmokeHistoryRepository { ThrowOnList = true };
            using var vm = new HistoryViewModel(repo, controller, localizer, exportDialog, navRouter, dispatcher, TimeProvider.System);
            RenderHistoryView(vm, "history-load-error.png", afterLoad: () => WaitForTaskPumped(vm.LoadAsync()));
        }

        // State 5: Loading card (deterministic via CaptionTestClock + ManualResetEventSlim)
        {
            var settings = new AppSettings();
            settings.History.Enabled = true;
            var controller = new SmokeShellController(settings);
            var repo = new SmokeHistoryRepository();
            using var gate = new ManualResetEventSlim(false);
            repo.SetBlockingGate(gate);
            var clock = new CaptionTestClock();
            using var vm = new HistoryViewModel(repo, controller, localizer, exportDialog, navRouter, dispatcher, clock);

            var view = new HistoryView(vm);
            var hostWindow = CreateStandaloneHostWindow(view, 920, 680);
            try
            {
                Task loadTask = vm.LoadAsync();
                _wpf.Pump();
                clock.Advance(HistoryViewModel.LoadingIndicatorDelay + TimeSpan.FromMilliseconds(50));
                _wpf.Pump();
                Assert.True(vm.ShowSessionsLoadingCard, "HistoryViewModel did not enter ShowSessionsLoadingCard state.");
                RenderWindow(hostWindow, 96.0, "history-loading.png");
                gate.Set();
                WaitForTaskPumped(loadTask);
            }
            finally
            {
                gate.Set();
                _wpf.CloseTrackedWindows();
            }
        }
    }

    private void GenerateTrayMenuScreenshot()
    {
        _wpf.ApplyTheme(ResolvedTheme.Dark);
        var localizer = new Localizer();
        localizer.SetCulture("vi");
        var nav = new TrayNavigationService();
        using var mainReg = nav.RegisterHandler(_ => { }, TrayNavigationTarget.MainWindow, TrayNavigationTarget.History, TrayNavigationTarget.Settings);

        using var tray = new TrayController(
            localizer,
            new DummyTrayCommandTarget(),
            new DummyAppShell(),
            nav,
            new SupportedProcessCapture());
        tray.ApplyState(new AppState(2, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));

        RenderTrayMenuVisual(tray.Menu, "tray-menu-dark.png", height: 520);

        // SPEC §5.3 Error: hotkey-taken conflict state visible in tray menu.
        HotkeyGesture taken = HotkeyGesture.Parse("Ctrl+Alt+C");
        var conflictSnapshot = new HotkeyRegistrationSnapshot(
            Version: 1,
            Entries:
            [
                new(HotkeyAction.ShowHideCaptions, taken, "Ctrl+Alt+C", HotkeyRegistrationStatus.ConflictTaken, HotkeyFixAction.ChangeHotkey, Win32ErrorCode: 1409),
                new(HotkeyAction.ToggleLock, HotkeyGesture.Parse("Ctrl+Alt+L"), "Ctrl+Alt+L", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.CycleMode, HotkeyGesture.Parse("Ctrl+Alt+M"), "Ctrl+Alt+M", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
                new(HotkeyAction.PauseResume, HotkeyGesture.Parse("Ctrl+Alt+P"), "Ctrl+Alt+P", HotkeyRegistrationStatus.Registered, HotkeyFixAction.None),
            ]);
        tray.ApplyHotkeys(conflictSnapshot);
        RenderTrayMenuVisual(tray.Menu, "state-tray-hotkey-conflict.png", height: 560);
    }

    private void RenderTrayMenuVisual(TrayMenuModel menuModel, string fileName, double height)
    {
        var menuResources = new ResourceDictionary
        {
            Source = ThemeManager.GetPackUri("Features/Tray/TrayMenuResources.xaml"),
        };
        var itemStyle = (Style)menuResources["SubFloat.TrayMenuItem"];
        var sepStyle = (Style)(Application.Current?.TryFindResource("SubFloat.Separator") ?? menuResources["SubFloat.Separator"]);

        var stack = new StackPanel();
        foreach (TrayMenuItemModel item in menuModel.Items)
        {
            if (item.IsSeparator)
            {
                stack.Children.Add(new Separator { Style = sepStyle });
            }
            else
            {
                var mi = new MenuItem
                {
                    Header = item.Header,
                    IsEnabled = item.IsEnabled,
                    IsCheckable = item.IsCheckable,
                    IsChecked = item.IsChecked,
                    InputGestureText = item.InputGestureText,
                    Style = itemStyle,
                };
                foreach (TrayMenuItemModel child in item.Children)
                {
                    mi.Items.Add(new MenuItem { Header = child.Header, IsChecked = child.IsChecked, Style = itemStyle });
                }

                stack.Children.Add(mi);
            }
        }

        // Composed StackPanel of production SubFloat.TrayMenuItem elements inside SubFloat.Border.Popover
        // (documented explicitly in capture-method.txt as a composed representation of SubFloat.TrayContextMenu).
        var popover = new Border
        {
            Style = (Style)Application.Current!.FindResource("SubFloat.Border.Popover"),
            Width = 310,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = stack,
        };
        var canvas = new Border
        {
            Background = (Brush)Application.Current.FindResource(DesignTokenKeys.Brushes.Background),
            Padding = new Thickness(32),
            Child = popover,
        };

        var win = CreateStandaloneHostWindow(canvas, 390, height);
        try
        {
            _wpf.Pump();
            RenderWindow(win, 96.0, fileName);
        }
        finally
        {
            _wpf.CloseTrackedWindows();
        }
    }

    private void GenerateSetupFlowScreenshots()
    {
        _wpf.ApplyTheme(ResolvedTheme.Dark);
        ModelCatalog catalog = ModelCatalog.LoadDefault();
        var localizer = new Localizer();
        localizer.SetCulture("vi");
        var settings = new AppSettings();
        settings.Ui.Language = "vi";

        var controller = new SmokeShellController(
            settings,
            new AppState(1, AppStatus.SetupRequired, AppIssue.For(AppIssueCode.ModelMissing, "whisper-small-q5_1"), null, null, CaptionMode.Dual, true, true));

        var transfer = new SmokeModelTransferService();
        var dispatcher = new SmokeUiDispatcher(_wpf.Dispatcher);
        var linkOpener = new SmokeLinkOpener();

        var downloadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        transfer.OnDownloadAsync = async (entry, progress, ct) =>
        {
            progress.Report(new ModelDownloadProgress(
                entry.Id,
                ModelDownloadPhase.Downloading,
                BytesDownloaded: (long)(entry.TotalBytes * 0.62),
                TotalBytes: entry.TotalBytes,
                BytesPerSecond: 14_600_000,
                EstimatedRemaining: TimeSpan.FromSeconds(5)));
            await downloadGate.Task.WaitAsync(ct).ConfigureAwait(false);
            progress.Report(new ModelDownloadProgress(
                entry.Id,
                ModelDownloadPhase.Completed,
                BytesDownloaded: entry.TotalBytes,
                TotalBytes: entry.TotalBytes,
                BytesPerSecond: 14_600_000,
                EstimatedRemaining: TimeSpan.Zero));
            transfer.MarkInstalled(entry.Id);
        };

        using var vm = new SetupViewModel(
            catalog,
            transfer,
            controller,
            localizer,
            linkOpener,
            dispatcher,
            TimeProvider.System);

        var window = new SetupWindow(vm)
        {
            Width = 760,
            Height = 640,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = 100,
            Top = 60,
        };
        _wpf.Track(window);
        window.Show();
        _wpf.Pump();

        // Step 1: Language
        Assert.Equal(SetupStep.Language, vm.CurrentStep);
        RenderWindow(window, 96.0, "setup-step1-language.png");

        // Step 2: Models
        vm.ContinueFromLanguage();
        _wpf.Pump();
        Assert.Equal(SetupStep.Models, vm.CurrentStep);
        RenderWindow(window, 96.0, "setup-step2-models.png");

        // Step 3: Download (held cleanly at 62% progress)
        vm.LicencesAccepted = true;
        Task downloadTask = vm.ConfirmAndStartDownloadAsync();
        PumpUntil(() => vm.CurrentStep == SetupStep.Download && vm.ProgressFraction > 0.5);
        RenderWindow(window, 96.0, "setup-step3-download.png");

        // Release download gate so Step 3 finishes cleanly, then advance to Step 4 (Listening Test).
        downloadGate.TrySetResult();
        WaitForTaskPumped(downloadTask);

        // Attach a live presenter with a sample bilingual line so Step 4 shows the real preview plate!
        var clock = new CaptionTestClock();
        using var presenter = new CaptionPresenter(new CaptionPresenterOptions { Mode = CaptionMode.Dual, CellsPerLine = 52 }, clock);
        presenter.ApplyFinal(new CaptionFinalUpdate(
            1,
            "Good evening everyone. Tomorrow morning brings clear skies.",
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            "en"));
        presenter.UpdateTranslation(new CaptionTranslationUpdate(
            1,
            "Chào buổi tối mọi người. Sáng mai trời quang đãng.",
            IsFinal: true));
        controller.SetPresenter(presenter);
        controller.SetState(new AppState(5, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));

        vm.ContinueToListeningTest();
        _wpf.Pump();
        Assert.Equal(SetupStep.ListeningTest, vm.CurrentStep);
        RenderWindow(window, 96.0, "setup-step4-listening-test.png");

        // Step 5: Done / Ready
        WaitForTaskPumped(vm.ContinueToDoneAsync());
        _wpf.Pump();
        Assert.Equal(SetupStep.Done, vm.CurrentStep);
        RenderWindow(window, 96.0, "setup-step5-done.png");

        _wpf.CloseTrackedWindows();
    }

    private void GeneratePremiumOverlayModeScreenshots()
    {
        var localizer = new Localizer();
        localizer.SetCulture("vi");
        using var reduced = new ReducedMotionService(new FixedAnimationSource(false), ReducedMotionPreference.On);
        var vm = new CaptionOverlayViewModel(localizer);
        vm.AttachPresenter();
        var view = new CaptionOverlayView(vm, reduced);

        var overlay = new OverlayWindow(new OverlaySettings { Locked = true })
        {
            CaptionContent = view,
            DragHintText = vm.DragHintText,
            DragGripTooltip = vm.MiniControlDragGripText,
            LockButtonLabel = vm.LockButtonText,
            BackgroundModeButtonLabel = vm.MiniControlBackgroundModeText,
            SettingsButtonLabel = vm.MiniControlSettingsText,
        };
        overlay.SetPauseResumeLabels(vm.MiniControlPauseText, vm.MiniControlResumeText);

        _wpf.Track(overlay);
        overlay.ShowOverlay();
        _wpf.Pump();

        // Drive the real CaptionPresenter (42 cells/line) so screenshots prove balanced two-line wrap
        // with zero orphan words and rich Vietnamese diacritics rendered in bundled Be Vietnam Pro.
        var clock = new CaptionTestClock();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Dual,
                CellsPerLine = CaptionMetrics.TargetCharsPerLine,
                TargetLanguage = "vi",
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);
        presenter.ApplyFinal(new CaptionFinalUpdate(
            1,
            "Today we will deploy our language processing model directly on the device.",
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            "en"));
        CaptionPresentationSnapshot snap = presenter.UpdateTranslation(new CaptionTranslationUpdate(
            1,
            "Hôm nay chúng ta sẽ triển khai mô hình xử lý ngôn ngữ trực tiếp trên thiết bị.",
            IsFinal: true)).Snapshot;

        RenderTargetBitmap videoBackdrop = RenderRealisticBrightDarkVideoBackdrop(BackdropWidth, BackdropHeight, dpi: 96.0);

        (OverlayBackgroundMode Mode, double Opacity, string FileName, string Reason)[] modeCaptures =
        [
            (OverlayBackgroundMode.None, 0.72, "overlay-mode-none.png", "P0-G mode 1: None (crisp 1.25 px outline + feathered soft shadow)"),
            (OverlayBackgroundMode.FrostedGlass, 0.72, "overlay-mode-frosted.png", "P0-G mode 2: Frosted glass centered shrink-to-content pill (24/12 padding, 12 px rounded)"),
            (OverlayBackgroundMode.TranslucentDark, 0.68, "overlay-mode-translucent-dark.png", "P0-G mode 3: Translucent dark 68% centered shrink-to-content pill (24/12 padding, 12 px rounded)"),
        ];

        long seqOffset = 0;
        foreach ((OverlayBackgroundMode bgMode, double opacity, string fileName, string reason) in modeCaptures)
        {
            overlay.SetHoverControlsPreview(false);
            overlay.SetLocked(true);
            view.Render(vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.Custom,
                Mode = CaptionMode.Dual,
                BackgroundMode = bgMode,
                PlateOpacity = opacity,
                Outline = true,
                SubtleDropShadow = true,
                FontSize = 28,
            }));
            view.Render(vm.ApplySnapshot(snap with { SequenceNumber = snap.SequenceNumber + (++seqOffset) }));
            _wpf.Pump();
            Thread.Sleep(80);
            _wpf.Pump();

            string path = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
            OverlayCaptureResult result = _wpf.CaptureOverlayOverCustomBackdrop(
                videoBackdrop,
                overlay,
                path,
                composedReason: reason);
            _overlayCaptures[fileName] = result;
            _captureMethodLog.Add($"{fileName}: {result.CaptureMethodSummary}");
        }

        // Mode 4 capture: unlocked hover state revealing slim drag grip + mini controls above centered frosted pill.
        overlay.SetLocked(false);
        overlay.SetHoverControlsPreview(true);
        view.Render(vm.ApplySettings(new CaptionSettings
        {
            VisualStyle = CaptionVisualStyle.Custom,
            Mode = CaptionMode.Dual,
            BackgroundMode = OverlayBackgroundMode.FrostedGlass,
            PlateOpacity = 0.72,
            Outline = true,
            SubtleDropShadow = true,
            FontSize = 28,
        }));
        view.Render(vm.ApplySnapshot(snap with { SequenceNumber = snap.SequenceNumber + (++seqOffset) }));
        _wpf.Pump();
        Thread.Sleep(80);
        _wpf.Pump();

        const string hoverFile = "overlay-hover-controls.png";
        string hoverPath = Path.Combine(UiSmokePaths.ScreenshotsDir, hoverFile);
        OverlayCaptureResult hoverResult = _wpf.CaptureOverlayOverCustomBackdrop(
            videoBackdrop,
            overlay,
            hoverPath,
            composedReason: "P0-G hover-only slim drag handle and mini controls over centered pill");
        _overlayCaptures[hoverFile] = hoverResult;
        _captureMethodLog.Add($"{hoverFile}: {hoverResult.CaptureMethodSummary}");

        overlay.SetHoverControlsPreview(false);
        overlay.SetLocked(true);
        _wpf.CloseTrackedWindows();
    }

    private void GenerateP0hAestheticVariantScreenshots()
    {
        var localizer = new Localizer();
        localizer.SetCulture("vi");
        using var reduced = new ReducedMotionService(new FixedAnimationSource(false), ReducedMotionPreference.On);
        var vm = new CaptionOverlayViewModel(localizer);
        vm.AttachPresenter();
        var view = new CaptionOverlayView(vm, reduced);

        var overlay = new OverlayWindow(new OverlaySettings { Locked = true })
        {
            CaptionContent = view,
            DragHintText = vm.DragHintText,
            DragGripTooltip = vm.MiniControlDragGripText,
            LockButtonLabel = vm.LockButtonText,
            BackgroundModeButtonLabel = vm.MiniControlBackgroundModeText,
            SettingsButtonLabel = vm.MiniControlSettingsText,
        };
        overlay.SetPauseResumeLabels(vm.MiniControlPauseText, vm.MiniControlResumeText);

        _wpf.Track(overlay);
        overlay.ShowOverlay();
        _wpf.Pump();

        // Drive the EXACT SAME realistic EN + VI sample with full Vietnamese diacritics ("ế, ể, ị, ữ, ơ")
        // through the real CaptionPresenter (42 cells/line) for every variant and font capture.
        var clock = new CaptionTestClock();
        using var presenter = new CaptionPresenter(
            new CaptionPresenterOptions
            {
                Mode = CaptionMode.Dual,
                CellsPerLine = CaptionMetrics.TargetCharsPerLine,
                TargetLanguage = "vi",
                MinDisplayDuration = TimeSpan.Zero,
            },
            clock);
        presenter.ApplyFinal(new CaptionFinalUpdate(
            1,
            UiSmokeManifest.P0hComparisonSampleEn,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(2),
            "en"));
        CaptionPresentationSnapshot snap = presenter.UpdateTranslation(new CaptionTranslationUpdate(
            1,
            UiSmokeManifest.P0hComparisonSampleVi,
            IsFinal: true)).Snapshot;

        RenderTargetBitmap darkBackdrop = RenderP0hDarkVideoBackdrop(BackdropWidth, BackdropHeight, dpi: 96.0);
        RenderTargetBitmap lightBackdrop = RenderP0hLightVideoBackdrop(BackdropWidth, BackdropHeight, dpi: 96.0);
        RenderTargetBitmap splitBackdrop = RenderP0hSplitDarkLightBackdrop(BackdropWidth, BackdropHeight, dpi: 96.0);

        long seqOffset = 0;
        var variantBitmaps = new Dictionary<string, RenderTargetBitmap>(StringComparer.Ordinal);

        (CaptionVisualStyle Style, OverlayBackgroundMode BgMode, string Slug, string Label)[] variants =
        [
            (CaptionVisualStyle.Minimal, OverlayBackgroundMode.None, "a", "Variant A — Minimal (Floating)"),
            (CaptionVisualStyle.FrostedGlassPro, OverlayBackgroundMode.FrostedGlass, "b", "Variant B — Frosted Glass Pro"),
            (CaptionVisualStyle.Cinematic, OverlayBackgroundMode.TranslucentDark, "c", "Variant C — Cinematic"),
        ];

        foreach ((CaptionVisualStyle style, OverlayBackgroundMode bgMode, string slug, string label) in variants)
        {
            overlay.SetHoverControlsPreview(false);
            overlay.SetLocked(true);
            view.Render(vm.ApplySettings(new CaptionSettings
            {
                Mode = CaptionMode.Dual,
                VisualStyle = style,
                BackgroundMode = bgMode,
                FontFamily = CaptionSettings.BundledFontFamily,
                PlateOpacity = 0.80,
                Outline = true,
                SubtleDropShadow = true,
                FontSize = 28,
                ReducedMotion = true,
            }));
            view.Render(vm.ApplySnapshot(snap with { SequenceNumber = snap.SequenceNumber + (++seqOffset) }));
            _wpf.Pump();
            Thread.Sleep(60);
            _wpf.Pump();

            // Verify locked click-through stays intact for every variant.
            Assert.True(overlay.IsLocked);
            Assert.True(overlay.AllowsTransparency);

            string darkFile = $"p0h-variant-{slug}-dark.png";
            string darkPath = Path.Combine(UiSmokePaths.ScreenshotsDir, darkFile);
            OverlayCaptureResult darkRes = _wpf.CaptureOverlayOverCustomBackdrop(
                darkBackdrop,
                overlay,
                darkPath,
                composedReason: $"P0-H {label} over dark video scene");
            _overlayCaptures[darkFile] = darkRes;
            _captureMethodLog.Add($"{darkFile}: {darkRes.CaptureMethodSummary}");
            variantBitmaps[darkFile] = _wpf.ComposeOverlayOverBackdropBitmap(darkBackdrop, overlay, 96.0, out _, out _);

            string lightFile = $"p0h-variant-{slug}-light.png";
            string lightPath = Path.Combine(UiSmokePaths.ScreenshotsDir, lightFile);
            OverlayCaptureResult lightRes = _wpf.CaptureOverlayOverCustomBackdrop(
                lightBackdrop,
                overlay,
                lightPath,
                composedReason: $"P0-H {label} over light video scene");
            _overlayCaptures[lightFile] = lightRes;
            _captureMethodLog.Add($"{lightFile}: {lightRes.CaptureMethodSummary}");
            variantBitmaps[lightFile] = _wpf.ComposeOverlayOverBackdropBitmap(lightBackdrop, overlay, 96.0, out _, out _);
        }

        // Bundled OFL font comparison on the exact same split dark+light scene (Variant B Frosted Glass Pro).
        (string FontFamily, string FileName, string DisplayLabel)[] fontComparisons =
        [
            (CaptionSettings.BundledFontFamily, "p0h-font-bevietnampro.png", "Be Vietnam Pro (SIL OFL 1.1)"),
            (CaptionSettings.BundledInterFontFamily, "p0h-font-inter.png", "Inter (SIL OFL 1.1)"),
            (CaptionSettings.BundledNunitoSansFontFamily, "p0h-font-nunitosans.png", "Nunito Sans (SIL OFL 1.1)"),
        ];

        var fontBitmaps = new List<(string Label, RenderTargetBitmap Bitmap)>(fontComparisons.Length);
        foreach ((string fontFamily, string fileName, string displayLabel) in fontComparisons)
        {
            overlay.SetHoverControlsPreview(false);
            overlay.SetLocked(true);
            view.Render(vm.ApplySettings(new CaptionSettings
            {
                Mode = CaptionMode.Dual,
                VisualStyle = CaptionVisualStyle.FrostedGlassPro,
                BackgroundMode = OverlayBackgroundMode.FrostedGlass,
                FontFamily = fontFamily,
                PlateOpacity = 0.80,
                Outline = true,
                SubtleDropShadow = true,
                FontSize = 28,
                ReducedMotion = true,
            }));
            view.Render(vm.ApplySnapshot(snap with { SequenceNumber = snap.SequenceNumber + (++seqOffset) }));
            _wpf.Pump();
            Thread.Sleep(60);
            _wpf.Pump();

            string fontPath = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
            OverlayCaptureResult fontRes = _wpf.CaptureOverlayOverCustomBackdrop(
                splitBackdrop,
                overlay,
                fontPath,
                composedReason: $"P0-H bundled font comparison ({displayLabel}) over split dark/light scene");
            _overlayCaptures[fileName] = fontRes;
            _captureMethodLog.Add($"{fileName}: {fontRes.CaptureMethodSummary}");
            fontBitmaps.Add((displayLabel, _wpf.ComposeOverlayOverBackdropBitmap(splitBackdrop, overlay, 96.0, out _, out _)));
        }

        // Render side-by-side comparison contact sheets so Jack can compare A/B/C and fonts at a glance.
        SaveP0hVariantsComparisonSheet(
            variantBitmaps,
            Path.Combine(UiSmokePaths.ScreenshotsDir, "p0h-variants-comparison.png"));
        _captureMethodLog.Add("p0h-variants-comparison.png: composed-rendertargetbitmap-intentional (P0-H 3x2 side-by-side comparison sheet: Variants A/B/C x Dark/Light)");

        SaveP0hFontsComparisonSheet(
            fontBitmaps,
            Path.Combine(UiSmokePaths.ScreenshotsDir, "p0h-fonts-comparison.png"));
        _captureMethodLog.Add("p0h-fonts-comparison.png: composed-rendertargetbitmap-intentional (P0-H 3-row bundled OFL font comparison sheet over split dark/light scene)");

        _wpf.CloseTrackedWindows();
    }

    private static RenderTargetBitmap RenderP0hDarkVideoBackdrop(int width, int height, double dpi)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            var bg = new LinearGradientBrush(Color.FromRgb(0x0B, 0x0F, 0x18), Color.FromRgb(0x18, 0x20, 0x30), 65);
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));

            var warmGlow = new RadialGradientBrush(Color.FromArgb(0x42, 0xF2, 0xB8, 0x4B), Color.FromArgb(0x00, 0xF2, 0xB8, 0x4B))
            {
                Center = new Point(0.28, 0.34),
                GradientOrigin = new Point(0.28, 0.34),
                RadiusX = 0.42,
                RadiusY = 0.48,
            };
            warmGlow.Freeze();
            dc.DrawRectangle(warmGlow, null, new Rect(0, 0, width, height));

            var coolGlow = new RadialGradientBrush(Color.FromArgb(0x36, 0x62, 0x88, 0xBC), Color.FromArgb(0x00, 0x62, 0x88, 0xBC))
            {
                Center = new Point(0.74, 0.42),
                GradientOrigin = new Point(0.74, 0.42),
                RadiusX = 0.40,
                RadiusY = 0.46,
            };
            coolGlow.Freeze();
            dc.DrawRectangle(coolGlow, null, new Rect(0, 0, width, height));

            // Subtle cinema studio foreground panels behind the caption band.
            var studioBand = new LinearGradientBrush(Color.FromArgb(0xDD, 0x0D, 0x11, 0x1A), Color.FromArgb(0xEE, 0x09, 0x0C, 0x12), 90);
            studioBand.Freeze();
            dc.DrawRoundedRectangle(studioBand, null, new Rect(width * 0.06, height * 0.56, width * 0.88, height * 0.36), 16, 16);

            var bokeh = new SolidColorBrush(Color.FromArgb(0x24, 0xE6, 0xCC, 0xA0));
            bokeh.Freeze();
            dc.DrawEllipse(bokeh, null, new Point(width * 0.22, height * 0.72), 48, 48);
            dc.DrawEllipse(bokeh, null, new Point(width * 0.78, height * 0.70), 62, 62);
        }

        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static RenderTargetBitmap RenderP0hLightVideoBackdrop(int width, int height, double dpi)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            var bg = new LinearGradientBrush(Color.FromRgb(0xEA, 0xEF, 0xF5), Color.FromRgb(0xFF, 0xFF, 0xFF), 75);
            bg.Freeze();
            dc.DrawRectangle(bg, null, new Rect(0, 0, width, height));

            var daylightGlow = new RadialGradientBrush(Color.FromArgb(0xE0, 0xFF, 0xFD, 0xF7), Color.FromArgb(0x00, 0xFF, 0xFD, 0xF7))
            {
                Center = new Point(0.72, 0.26),
                GradientOrigin = new Point(0.72, 0.26),
                RadiusX = 0.52,
                RadiusY = 0.52,
            };
            daylightGlow.Freeze();
            dc.DrawRectangle(daylightGlow, null, new Rect(0, 0, width, height));

            // Bright pure-white studio/slide surface directly behind the caption band to stress-test light legibility.
            var whiteCard = new LinearGradientBrush(Color.FromArgb(0xF6, 0xFC, 0xFD, 0xFF), Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 90);
            whiteCard.Freeze();
            dc.DrawRoundedRectangle(whiteCard, null, new Rect(width * 0.06, height * 0.54, width * 0.88, height * 0.38), 16, 16);

            var subtleAccent = new SolidColorBrush(Color.FromArgb(0x1E, 0x94, 0xA8, 0xC4));
            subtleAccent.Freeze();
            dc.DrawEllipse(subtleAccent, null, new Point(width * 0.18, height * 0.28), 72, 72);
            dc.DrawEllipse(subtleAccent, null, new Point(width * 0.82, height * 0.34), 56, 56);
        }

        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static RenderTargetBitmap RenderP0hSplitDarkLightBackdrop(int width, int height, double dpi)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            double half = width / 2.0;
            var darkLeft = new LinearGradientBrush(Color.FromRgb(0x0C, 0x10, 0x19), Color.FromRgb(0x18, 0x20, 0x30), 90);
            darkLeft.Freeze();
            dc.DrawRectangle(darkLeft, null, new Rect(0, 0, half, height));

            var lightRight = new LinearGradientBrush(Color.FromRgb(0xF3, 0xF6, 0xFA), Color.FromRgb(0xFF, 0xFF, 0xFF), 90);
            lightRight.Freeze();
            dc.DrawRectangle(lightRight, null, new Rect(half, 0, width - half, height));

            var divider = new SolidColorBrush(Color.FromArgb(0x55, 0x8A, 0x93, 0xA4));
            divider.Freeze();
            dc.DrawRectangle(divider, null, new Rect(half - 1, 0, 2, height));
        }

        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void SaveP0hVariantsComparisonSheet(
        IReadOnlyDictionary<string, RenderTargetBitmap> captures,
        string outputPath)
    {
        const int cropX = 120;
        const int cropY = 400;
        const int cropW = 1040;
        const int cropH = 300;

        const int tileW = 820;
        const int tileH = 236;
        const int headerH = 30;
        const int pad = 20;
        const int gapX = 20;
        const int gapY = 18;
        const int titleBarH = 44;

        int sheetW = (pad * 2) + (tileW * 2) + gapX;
        int sheetH = titleBarH + (pad * 2) + (3 * (headerH + tileH)) + (2 * gapY);

        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var bgBrush = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x14));
        bgBrush.Freeze();
        var titleBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xB8, 0x4B));
        titleBrush.Freeze();
        var labelBrush = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEF));
        labelBrush.Freeze();
        var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), 1);
        borderPen.Freeze();

        (string DarkKey, string LightKey, string RowLabel)[] rows =
        [
            ("p0h-variant-a-dark.png", "p0h-variant-a-light.png", "Variant A — Tối giản / Minimal (Floating)"),
            ("p0h-variant-b-dark.png", "p0h-variant-b-light.png", "Variant B — Kính mờ cao cấp / Frosted Glass Pro"),
            ("p0h-variant-c-dark.png", "p0h-variant-c-light.png", "Variant C — Điện ảnh / Cinematic"),
        ];

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, sheetW, sheetH));

            var title = new FormattedText(
                "SubFloat P0-H Overlay Variants — Same EN+VI Sample (Be Vietnam Pro) · Dark vs Light",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                18,
                titleBrush,
                1.0);
            dc.DrawText(title, new Point(pad, 14));

            for (int r = 0; r < rows.Length; r++)
            {
                double rowY = titleBarH + pad + (r * (headerH + tileH + gapY));
                string[] keys = [rows[r].DarkKey, rows[r].LightKey];
                string[] sceneNames = ["Dark Scene", "Light Scene"];

                for (int c = 0; c < 2; c++)
                {
                    double tileX = pad + (c * (tileW + gapX));
                    var label = new FormattedText(
                        $"{rows[r].RowLabel} · {sceneNames[c]}",
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        typeface,
                        13,
                        labelBrush,
                        1.0);
                    dc.DrawText(label, new Point(tileX, rowY + 4));

                    var cropped = new CroppedBitmap(captures[keys[c]], new Int32Rect(cropX, cropY, cropW, cropH));
                    cropped.Freeze();
                    var dstRect = new Rect(tileX, rowY + headerH, tileW, tileH);
                    dc.DrawImage(cropped, dstRect);
                    dc.DrawRectangle(null, borderPen, dstRect);
                }
            }
        }

        var sheet = new RenderTargetBitmap(sheetW, sheetH, 96.0, 96.0, PixelFormats.Pbgra32);
        sheet.Render(visual);
        sheet.Freeze();
        SaveBitmapPng(sheet, outputPath);
    }

    private static void SaveP0hFontsComparisonSheet(
        IReadOnlyList<(string Label, RenderTargetBitmap Bitmap)> fontCaptures,
        string outputPath)
    {
        const int cropX = 120;
        const int cropY = 400;
        const int cropW = 1040;
        const int cropH = 300;

        const int tileW = 1040;
        const int tileH = 300;
        const int headerH = 30;
        const int pad = 20;
        const int gapY = 18;
        const int titleBarH = 44;

        int sheetW = (pad * 2) + tileW;
        int sheetH = titleBarH + (pad * 2) + (fontCaptures.Count * (headerH + tileH)) + ((fontCaptures.Count - 1) * gapY);

        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
        var bgBrush = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x14));
        bgBrush.Freeze();
        var titleBrush = new SolidColorBrush(Color.FromRgb(0xF2, 0xB8, 0x4B));
        titleBrush.Freeze();
        var labelBrush = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEF));
        labelBrush.Freeze();
        var borderPen = new Pen(new SolidColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF)), 1);
        borderPen.Freeze();

        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(bgBrush, null, new Rect(0, 0, sheetW, sheetH));

            var title = new FormattedText(
                "SubFloat P0-H Bundled SIL OFL Fonts — Same Split Dark/Light Scene (Variant B Frosted Glass Pro)",
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                18,
                titleBrush,
                1.0);
            dc.DrawText(title, new Point(pad, 14));

            for (int i = 0; i < fontCaptures.Count; i++)
            {
                double rowY = titleBarH + pad + (i * (headerH + tileH + gapY));
                var label = new FormattedText(
                    $"Font {i + 1}: {fontCaptures[i].Label}",
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    typeface,
                    14,
                    labelBrush,
                    1.0);
                dc.DrawText(label, new Point(pad, rowY + 4));

                var cropped = new CroppedBitmap(fontCaptures[i].Bitmap, new Int32Rect(cropX, cropY, cropW, cropH));
                cropped.Freeze();
                var dstRect = new Rect(pad, rowY + headerH, tileW, tileH);
                dc.DrawImage(cropped, dstRect);
                dc.DrawRectangle(null, borderPen, dstRect);
            }
        }

        var sheet = new RenderTargetBitmap(sheetW, sheetH, 96.0, 96.0, PixelFormats.Pbgra32);
        sheet.Render(visual);
        sheet.Freeze();
        SaveBitmapPng(sheet, outputPath);
    }

    private static void SaveBitmapPng(BitmapSource bitmap, string outputPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using FileStream stream = File.Create(outputPath);
        encoder.Save(stream);
    }

    /// <summary>
    /// Renders a 100% synthetic cinematic bright+dark split video scene (zero brands/logos):
    /// moody dark studio interior on the left transitioning to a bright sunlit window/horizon on the right,
    /// so the centered subtitle pill visibly proves crisp legibility across both dark and bright video regions.
    /// </summary>
    private static RenderTargetBitmap RenderRealisticBrightDarkVideoBackdrop(int width, int height, double dpi)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            // Left-to-right cinematic base lighting: deep charcoal-slate studio on left -> bright sunlit sky on right.
            var baseGradient = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.2),
                EndPoint = new Point(1, 0.8),
            };
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x11, 0x16, 0x22), 0.00));
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x1E, 0x28, 0x3A), 0.36));
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0x6D, 0x82, 0x99), 0.56));
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xD8, 0xE3, 0xEE), 0.76));
            baseGradient.GradientStops.Add(new GradientStop(Color.FromRgb(0xF6, 0xF8, 0xFB), 1.00));
            baseGradient.Freeze();
            dc.DrawRectangle(baseGradient, null, new Rect(0, 0, width, height));

            // Soft sunlit studio glow on the upper-right bright side.
            var sunGlow = new RadialGradientBrush(Color.FromArgb(0xD8, 0xFF, 0xFB, 0xF0), Color.FromArgb(0x00, 0xFF, 0xFB, 0xF0))
            {
                Center = new Point(0.80, 0.24),
                GradientOrigin = new Point(0.80, 0.24),
                RadiusX = 0.42,
                RadiusY = 0.50,
            };
            sunGlow.Freeze();
            dc.DrawRectangle(sunGlow, null, new Rect(0, 0, width, height));

            // Atmospheric dark bokeh / depth panel on left (simulates studio monitor / dark foreground).
            var leftPanel = new LinearGradientBrush(Color.FromArgb(0xCC, 0x0C, 0x10, 0x18), Color.FromArgb(0x55, 0x1A, 0x22, 0x33), 90);
            leftPanel.Freeze();
            dc.DrawRoundedRectangle(leftPanel, null, new Rect(width * 0.05, height * 0.12, width * 0.36, height * 0.46), 16, 16);

            // Bright architectural light-box / sunlit desk surface on right bottom directly behind right half of captions.
            var rightBrightBand = new LinearGradientBrush(Color.FromArgb(0xEA, 0xF4, 0xF7, 0xFA), Color.FromArgb(0xD8, 0xE4, 0xEC, 0xF5), 90);
            rightBrightBand.Freeze();
            dc.DrawRoundedRectangle(rightBrightBand, null, new Rect(width * 0.52, height * 0.54, width * 0.43, height * 0.38), 14, 14);

            // Deep dark foreground table / jacket silhouette on left bottom directly behind left half of captions.
            var leftDarkBand = new LinearGradientBrush(Color.FromArgb(0xEE, 0x0D, 0x11, 0x1A), Color.FromArgb(0xD8, 0x16, 0x1E, 0x2C), 90);
            leftDarkBand.Freeze();
            dc.DrawRoundedRectangle(leftDarkBand, null, new Rect(width * 0.05, height * 0.56, width * 0.44, height * 0.36), 14, 14);

            // Subtle horizon accent line and soft studio bokeh circles for natural video-frame texture.
            var bokehWarm = new SolidColorBrush(Color.FromArgb(0x28, 0xF5, 0xD2, 0x98));
            bokehWarm.Freeze();
            dc.DrawEllipse(bokehWarm, null, new Point(width * 0.72, height * 0.34), 68, 68);
            dc.DrawEllipse(bokehWarm, null, new Point(width * 0.62, height * 0.20), 40, 40);

            var bokehCool = new SolidColorBrush(Color.FromArgb(0x26, 0x7A, 0xA2, 0xD4));
            bokehCool.Freeze();
            dc.DrawEllipse(bokehCool, null, new Point(width * 0.24, height * 0.36), 54, 54);

            // Subtle cinematic vignette on outer top corners only (keeps bottom bright+dark split crisp).
            var topShade = new LinearGradientBrush(Color.FromArgb(0x55, 0x08, 0x0B, 0x12), Color.FromArgb(0x00, 0x08, 0x0B, 0x12), 90);
            topShade.Freeze();
            dc.DrawRectangle(topShade, null, new Rect(0, 0, width, height * 0.20));
        }

        var bitmap = new RenderTargetBitmap(width, height, dpi, dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void GenerateOverlayModesDemoGif()
    {
        const int frameW = 960;
        const int frameH = 380;

        var localizer = new Localizer();
        localizer.SetCulture("vi");
        using var reduced = new ReducedMotionService(new FixedAnimationSource(false), ReducedMotionPreference.On);
        var vm = new CaptionOverlayViewModel(localizer);
        vm.AttachPresenter();
        var view = new CaptionOverlayView(vm, reduced);

        RenderTargetBitmap gifBackdrop = RenderRealisticBrightDarkVideoBackdrop(frameW, frameH, dpi: 96.0);
        var overlay = new OverlayWindow(new OverlaySettings { Locked = true })
        {
            CaptionContent = view,
            CaptionWidthDips = 820,
            DragHintText = vm.DragHintText,
            DragGripTooltip = vm.MiniControlDragGripText,
            LockButtonLabel = vm.LockButtonText,
            BackgroundModeButtonLabel = vm.MiniControlBackgroundModeText,
            SettingsButtonLabel = vm.MiniControlSettingsText,
        };
        overlay.SetPauseResumeLabels(vm.MiniControlPauseText, vm.MiniControlResumeText);

        _wpf.Track(overlay);
        overlay.ShowOverlay();
        _wpf.Pump();

        const string s1a = "Today we will deploy";
        const string s1b = "Today we will deploy our language";
        const string s1c = "Today we will deploy our language";
        const string s2a = "processing model directly on the device.";
        const string s3a = "Balanced lines keep captions easy to read.";
        const string t1Provisional = "Hôm nay chúng ta triển khai mô hình";
        const string t1Final = "Hôm nay chúng ta sẽ triển khai mô hình";
        const string t2Final = "xử lý ngôn ngữ trực tiếp trên thiết bị.";
        const string t3Final = "Chia dòng cân đối giúp đọc phụ đề thật dễ.";

        long seq = 1;
        List<(BitmapSource Frame, ushort DelayCentiseconds)> frames = [];

        void CaptureFrame(
            OverlayBackgroundMode bgMode,
            double opacity,
            bool hoverControls,
            CaptionLine[] source,
            CaptionLine[] translation,
            ushort delayCs)
        {
            overlay.SetLocked(!hoverControls);
            overlay.SetHoverControlsPreview(hoverControls);
            view.Render(vm.ApplySettings(new CaptionSettings
            {
                VisualStyle = CaptionVisualStyle.Custom,
                Mode = CaptionMode.Dual,
                BackgroundMode = bgMode,
                PlateOpacity = opacity,
                Outline = true,
                SubtleDropShadow = true,
                FontSize = 26,
            }));
            view.Render(vm.ApplySnapshot(BuildSnapshot(seq++, CaptionMode.Dual, source, translation, CaptionPillState.Hidden)));
            _wpf.Pump();

            RenderTargetBitmap frame = _wpf.ComposeOverlayOverBackdropBitmap(
                gifBackdrop,
                overlay,
                dpi: 96.0,
                out _,
                out _);
            frames.Add((frame, delayCs));
        }

        // 1. Word-by-word append entrance on TranslucentDark (68%).
        CaptureFrame(OverlayBackgroundMode.TranslucentDark, 0.68, false, [MakeLineWithTail(1, s1a, 13), CaptionLine.Empty], [CaptionLine.Empty, CaptionLine.Empty], 35);
        CaptureFrame(OverlayBackgroundMode.TranslucentDark, 0.68, false, [MakeLineWithTail(1, s1b, 24), CaptionLine.Empty], [MakeLine(101, "Hôm nay chúng ta triển khai"), CaptionLine.Empty], 35);
        CaptureFrame(OverlayBackgroundMode.TranslucentDark, 0.68, false, [MakeLine(1, s1c), CaptionLine.Empty], [MakeLine(101, t1Provisional), CaptionLine.Empty], 45);

        // 2. Provisional -> final VI replacement in place.
        CaptureFrame(OverlayBackgroundMode.TranslucentDark, 0.68, false, [MakeLine(1, s1c), MakeLineWithTail(2, "processing model directly", 16)], [MakeLine(101, t1Final), CaptionLine.Empty], 45);
        CaptureFrame(OverlayBackgroundMode.TranslucentDark, 0.68, false, [MakeLine(1, s1c), MakeLine(2, s2a)], [MakeLine(101, t1Final), MakeLine(102, t2Final)], 65);

        // 3. Committed line 2 promotes smoothly up to line 1 as line 3 arrives.
        CaptureFrame(OverlayBackgroundMode.TranslucentDark, 0.68, false, [MakeLine(2, s2a), MakeLineWithTail(3, "Balanced lines keep captions", 19)], [MakeLine(102, t2Final), MakeLine(103, "Chia dòng cân đối giúp")], 45);
        CaptureFrame(OverlayBackgroundMode.TranslucentDark, 0.68, false, [MakeLine(2, s2a), MakeLine(3, s3a)], [MakeLine(102, t2Final), MakeLine(103, t3Final)], 75);

        // 4. Mode showcase: Frosted Glass (Kính mờ, 12 px rounded centered pill).
        CaptureFrame(OverlayBackgroundMode.FrostedGlass, 0.72, false, [MakeLine(1, s1c), MakeLine(2, s2a)], [MakeLine(101, t1Final), MakeLine(102, t2Final)], 95);
        CaptureFrame(OverlayBackgroundMode.FrostedGlass, 0.72, false, [MakeLine(2, s2a), MakeLine(3, s3a)], [MakeLine(102, t2Final), MakeLine(103, t3Final)], 95);

        // 5. Mode showcase: No background (Không nền - 1.25 px outline + feathered soft shadow).
        CaptureFrame(OverlayBackgroundMode.None, 0.72, false, [MakeLine(1, s1c), MakeLine(2, s2a)], [MakeLine(101, t1Final), MakeLine(102, t2Final)], 95);
        CaptureFrame(OverlayBackgroundMode.None, 0.72, false, [MakeLine(2, s2a), MakeLine(3, s3a)], [MakeLine(102, t2Final), MakeLine(103, t3Final)], 95);

        // 6. Unlocked hover state revealing slim drag handle + mini controls.
        CaptureFrame(OverlayBackgroundMode.FrostedGlass, 0.72, true, [MakeLine(2, s2a), MakeLine(3, s3a)], [MakeLine(102, t2Final), MakeLine(103, t3Final)], 110);

        GifAnimationWriter.WriteAnimatedGif(UiSmokePaths.OverlayModesDemoGifFile, frames);
        overlay.SetHoverControlsPreview(false);
        overlay.SetLocked(true);
        _wpf.CloseTrackedWindows();
    }

    private void GenerateReadmeAnimationFrames()
    {
        const int frameW = 1080;
        const int frameH = 420;

        var localizer = new Localizer();
        localizer.SetCulture("vi");
        using var reduced = new ReducedMotionService(new FixedAnimationSource(false), ReducedMotionPreference.On);
        var vm = new CaptionOverlayViewModel(localizer);
        vm.AttachPresenter();
        var view = new CaptionOverlayView(vm, reduced);

        var backdrop = new ProceduralBackdropWindow(DemoBackdropKind.Dark, frameW, frameH)
        {
            Left = 40,
            Top = 40,
        };
        var overlay = new OverlayWindow(new OverlaySettings { Locked = true })
        {
            CaptionContent = view,
            CaptionWidthDips = 920,
        };

        _wpf.Track(backdrop);
        _wpf.Track(overlay);
        backdrop.Show();
        overlay.ShowOverlay();
        _wpf.Pump();

        // 60 frames at 10 fps = 6.0 s timeline of synthetic bilingual live captions progressing smoothly.
        for (int i = 0; i < UiSmokeManifest.AnimationFrameCount; i++)
        {
            CaptionPresentationSnapshot snap = BuildAnimationFrameSnapshot(i);
            view.Render(vm.ApplySnapshot(snap));
            _wpf.Pump();

            string framePath = Path.Combine(UiSmokePaths.FramesDir, UiSmokeManifest.FrameFileName(i));
            _wpf.CaptureOverlayOverBackdrop(
                backdrop,
                overlay,
                DemoBackdropKind.Dark,
                framePath,
                dpi: 96.0,
                preferComposedOnly: true,
                composedReason: "deterministic 10 fps README animation sequence");
        }

        _wpf.CloseTrackedWindows();
    }

    private static CaptionPresentationSnapshot BuildAnimationFrameSnapshot(int frameIndex)
    {
        // Synthetic original sentences (weather + kitchen scenes), 0 brands, 0 real media.
        const string s1 = "Good evening everyone. Tomorrow morning brings clear skies";
        const string s2 = "across the northern valley, with light afternoon rain near the coast.";
        const string s3 = "Before starting the soup, rinse the fresh carrots and slice the ginger.";
        const string t1 = "Chào buổi tối mọi người. Sáng mai trời quang đãng";
        const string t2 = "khắp vùng thung lũng phía bắc, chiều có mưa nhẹ gần bờ biển.";
        const string t3 = "Trước khi nấu súp, rửa sạch cà rốt tươi và thái gừng thành sợi mỏng.";

        if (frameIndex < 5)
        {
            return BuildSnapshot(
                frameIndex + 1,
                CaptionMode.Dual,
                [CaptionLine.Empty, CaptionLine.Empty],
                [CaptionLine.Empty, CaptionLine.Empty],
                new CaptionPillState(CaptionPillKind.Listening, IsVisible: true));
        }

        if (frameIndex < 16)
        {
            string[] words = s1.Split(' ');
            int shown = Math.Clamp(((frameIndex - 5) * words.Length / 10) + 2, 2, words.Length);
            int committed = Math.Max(1, shown - 2);
            string full = string.Join(' ', words, 0, shown);
            int commitLen = string.Join(' ', words, 0, committed).Length;

            string trShown = frameIndex >= 11 ? t1[..Math.Min(t1.Length, (frameIndex - 10) * 10)] : string.Empty;
            return BuildSnapshot(
                frameIndex + 1,
                CaptionMode.Dual,
                [MakeLineWithTail(1, full, commitLen), CaptionLine.Empty],
                [string.IsNullOrEmpty(trShown) ? CaptionLine.Empty : MakeLine(101, trShown), CaptionLine.Empty],
                CaptionPillState.Hidden);
        }

        if (frameIndex < 36)
        {
            string[] words = s2.Split(' ');
            int shown = Math.Clamp(((frameIndex - 16) * words.Length / 16) + 2, 2, words.Length);
            int committed = frameIndex >= 32 ? shown : Math.Max(1, shown - 2);
            string full = string.Join(' ', words, 0, shown);
            int commitLen = committed == shown ? full.Length : string.Join(' ', words, 0, committed).Length;

            string trLine2 = frameIndex >= 22
                ? t2[..Math.Min(t2.Length, (frameIndex - 21) * 5)]
                : string.Empty;

            return BuildSnapshot(
                frameIndex + 1,
                CaptionMode.Dual,
                [MakeLine(1, s1), MakeLineWithTail(2, full, commitLen)],
                [MakeLine(101, t1), string.IsNullOrEmpty(trLine2) ? CaptionLine.Empty : MakeLine(102, trLine2)],
                CaptionPillState.Hidden);
        }

        // Frames 36..59: Line 2 promoted to Line 1, new sentence arrives on Line 2 and settles cleanly.
        {
            string[] words = s3.Split(' ');
            int shown = Math.Clamp(((frameIndex - 36) * words.Length / 16) + 2, 2, words.Length);
            int committed = frameIndex >= 52 ? shown : Math.Max(1, shown - 2);
            string full = string.Join(' ', words, 0, shown);
            int commitLen = committed == shown ? full.Length : string.Join(' ', words, 0, committed).Length;

            string trLine2 = frameIndex >= 42
                ? t3[..Math.Min(t3.Length, (frameIndex - 41) * 6)]
                : string.Empty;

            return BuildSnapshot(
                frameIndex + 1,
                CaptionMode.Dual,
                [MakeLine(2, s2), MakeLineWithTail(3, full, commitLen)],
                [MakeLine(102, t2), string.IsNullOrEmpty(trLine2) ? CaptionLine.Empty : MakeLine(103, trLine2)],
                CaptionPillState.Hidden);
        }
    }

    private void RenderHistoryView(HistoryViewModel vm, string fileName, Action afterLoad)
    {
        var view = new HistoryView(vm);
        var hostWindow = CreateStandaloneHostWindow(view, 920, 680);
        try
        {
            afterLoad();
            _wpf.Pump();
            RenderWindow(hostWindow, 96.0, fileName);
        }
        finally
        {
            _wpf.CloseTrackedWindows();
        }
    }

    private Window CreateStandaloneHostWindow(UIElement content, double width, double height)
    {
        // RenderWindow captures window.Content, so the themed page background must live on the content root itself
        // (a bare UserControl is transparent and would render dark-theme text over a white PNG).
        var themedRoot = new Border { Child = content };
        themedRoot.SetResourceReference(Border.BackgroundProperty, DesignTokenKeys.Brushes.Background);
        themedRoot.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, DesignTokenKeys.Brushes.Foreground);

        var window = new Window
        {
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Width = width,
            Height = height,
            Left = 60,
            Top = 40,
            Content = themedRoot,
        };
        window.SetResourceReference(Control.BackgroundProperty, DesignTokenKeys.Brushes.Background);
        window.SetResourceReference(Control.ForegroundProperty, DesignTokenKeys.Brushes.Foreground);
        _wpf.Track(window);
        window.Show();
        _wpf.Pump();
        return window;
    }

    private void CaptureAndLog(ProceduralBackdropWindow backdrop, OverlayWindow overlay, DemoBackdropKind kind, string fileName)
    {
        string path = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
        OverlayCaptureResult result = _wpf.CaptureOverlayOverBackdrop(backdrop, overlay, kind, path);
        _captureMethodLog.Add($"{fileName}: {result.CaptureMethodSummary}");
    }

    private static void RenderWindow(Window window, double dpi, string fileName)
    {
        string path = Path.Combine(UiSmokePaths.ScreenshotsDir, fileName);
        FrameworkElement target = window.Content as FrameworkElement ?? window;
        UiSmokeWpfHost.RenderVisualToPng(target, dpi, path, out _, out _);
    }

    private void PumpPageLoad(ShellViewModel shellVm)
    {
        _wpf.Pump();
        if (shellVm.ActivePageContent is FrameworkElement fe && fe.DataContext is HistoryViewModel histVm)
        {
            WaitForTaskPumped(histVm.PendingLoadTask);
        }

        _wpf.Pump();
        Thread.Sleep(40);
        _wpf.Pump();
    }

    private void WaitForTaskPumped(Task task)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), "Timed out waiting for async view-model load.");
            _wpf.Pump();
            Thread.Sleep(10);
        }

        task.GetAwaiter().GetResult();
        _wpf.Pump();
    }

    private void PumpUntil(Func<bool> predicate)
    {
        var sw = Stopwatch.StartNew();
        while (!predicate())
        {
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), "Timed out waiting for UI condition.");
            _wpf.Pump();
            Thread.Sleep(15);
        }

        _wpf.Pump();
    }

    private void WriteCaptureMethodReport()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# SubFloat LC-40 UI Smoke Capture Method Report");
        sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"GeneratedUtc: {DateTimeOffset.UtcNow:O}"));
        sb.AppendLine($"OS: {Environment.OSVersion.VersionString}");
        sb.AppendLine();
        sb.AppendLine("## 1. Live Overlay-over-backdrop captures (desktop BitBlt + outside-backdrop purity check attempted first)");
        foreach (string entry in _captureMethodLog)
        {
            sb.AppendLine("- " + entry);
        }

        sb.AppendLine();
        sb.AppendLine("## 2. Captures intentionally rendered via RenderTargetBitmap composition (not desktop BitBlt)");
        sb.AppendLine("- scale-overlay-vi-200.png: composed RenderTargetBitmap at 192 DPI (200% scaling cannot be changed live on hosted Windows runners).");
        sb.AppendLine("- Forced-outline contrast probe (plateOpacity=0.25 over #FFFFFF): composed RenderTargetBitmap for isolated pixel contrast verification.");
        sb.AppendLine("- README animation sequence (frames/frame_000.png..frame_059.png, 60 frames @ 10 fps): composed RenderTargetBitmap over ProceduralBackdropRenderer for deterministic frame pacing.");
        sb.AppendLine("- P0-G premium overlay captures (overlay-mode-none.png, overlay-mode-frosted.png, overlay-mode-translucent-dark.png, overlay-hover-controls.png) and overlay-modes-demo.gif (12 frames, GIF89a): composed RenderTargetBitmap over synthetic cinematic bright+dark video backdrop for deterministic visual, centered shrink-to-content pill, and pairwise pixel-diff verification.");
        sb.AppendLine("- P0-H aesthetic variant & bundled font comparison suite (p0h-variant-{a,b,c}-{dark,light}.png, p0h-font-{bevietnampro,inter,nunitosans}.png, p0h-variants-comparison.png, p0h-fonts-comparison.png): composed RenderTargetBitmap over identical synthetic dark, light, and 50/50 split backdrops using the same full-diacritic EN+VI sample.");
        sb.AppendLine();
        sb.AppendLine("## 3. Main Window, History, Setup, High-Contrast, and Tray menu captures");
        sb.AppendLine("- MainWindow pages (Dark/Light 100%, 150%/200% Vietnamese scaling, High-Contrast Dark/Light), Overview states, History states, and Setup steps 1-5: RenderTargetBitmap on real laid-out WPF Window visual trees.");
        sb.AppendLine("- tray-menu-dark.png and state-tray-hotkey-conflict.png: composed StackPanel of production SubFloat.TrayMenuItem elements styled with TrayMenuResources.xaml inside SubFloat.Border.Popover (matches SubFloat.TrayContextMenu tokens; not a live shell NotifyIcon right-click popup).");
        File.WriteAllText(UiSmokePaths.CaptureMethodFile, sb.ToString());
    }

    internal static CaptionPresentationSnapshot CreateSampleSnapshot(long seq, CaptionMode mode, string source, string translation) =>
        BuildSnapshot(
            seq,
            mode,
            [MakeLine(1, source), CaptionLine.Empty],
            [MakeLine(2, translation), CaptionLine.Empty],
            CaptionPillState.Hidden);

    internal static CaptionPresentationSnapshot BuildSnapshot(
        long seq,
        CaptionMode mode,
        CaptionLine[] sourceLines,
        CaptionLine[] translationLines,
        CaptionPillState pill) =>
        new(
            SourceLines: [.. sourceLines],
            TranslationLines: [.. translationLines],
            Mode: mode,
            Pill: pill,
            IsOverlayVisible: true,
            IsSameLanguageActive: false,
            SourceTransition: CaptionTrackTransition.None,
            TranslationTransition: CaptionTrackTransition.None,
            SourceScrollDelta: 0,
            TranslationScrollDelta: 0,
            SequenceNumber: seq,
            ExpiresAtUtc: null);

    internal static CaptionLine MakeLine(long id, string text) =>
        new(id, text, new CaptionTextSpan(0, text.Length), default, text.Length, id);

    internal static CaptionLine MakeLineWithTail(long id, string text, int committedLength)
    {
        int clamped = Math.Clamp(committedLength, 0, text.Length);
        int tailLen = text.Length - clamped;
        return new CaptionLine(
            id,
            text,
            new CaptionTextSpan(0, clamped),
            tailLen > 0 ? new CaptionTextSpan(clamped, tailLen) : default,
            text.Length,
            id);
    }

    private sealed class FixedAnimationSource(bool enabled) : ISystemAnimationSource
    {
        public bool AnimationsEnabled { get; } = enabled;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }

    private sealed class DummyTrayCommandTarget : ITrayCommandTarget
    {
        public Task StartAsync() => Task.CompletedTask;

        public Task PauseAsync() => Task.CompletedTask;

        public Task ResumeAsync() => Task.CompletedTask;

        public Task ToggleOverlayAsync() => Task.CompletedTask;

        public Task ToggleLockAsync() => Task.CompletedTask;

        public Task SetModeAsync(CaptionMode mode) => Task.CompletedTask;

        public Task SetAudioSourceAsync(AudioSourceKind source) => Task.CompletedTask;

        public Task SetSourceLanguageAsync(string languageCode) => Task.CompletedTask;

        public Task SetTargetLanguageAsync(string languageCode) => Task.CompletedTask;

        public Task<AppSettings> GetSettingsAsync() => Task.FromResult(new AppSettings());
    }

    private sealed class DummyAppShell : IAppShell
    {
        public event EventHandler? ActivationRequested
        {
            add { }
            remove { }
        }

        public void RequestExit(int exitCode = ShellExitCodes.Ok)
        {
        }
    }

    private sealed class SupportedProcessCapture : IProcessCaptureAvailability
    {
        public bool IsSupported => true;
    }
}
