using System.Diagnostics;
using System.Drawing;
using System.IO.Packaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SubFloat.App.Design;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Controller;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using Xunit;

namespace SubFloat.App.Tests.Tray;

/// <summary>
/// Windows STA runtime verification for tray XAML styles, vector-to-ICO rendering across all 12 state × taskbar
/// variants, production <see cref="TrayHostService"/> lifecycle (Normal priority class, bounded GDI/USER handles,
/// icon removal on stop), and headless <see cref="TrayModule"/> safety.
/// </summary>
public sealed class TrayWpfRuntimeWindowsTests : IDisposable
{
    private const uint GrGdiObjects = 0;
    private const uint GrUserObjects = 1;

    private static readonly TimeSpan StaTimeout = TimeSpan.FromSeconds(25);
    private readonly TestTempDirectory temp = new();

    public void Dispose() => temp.Dispose();

    [Fact]
    public void Tray_menu_styles_load_standalone_and_apply_cleanly_with_design_tokens()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();

            // Production loads TrayMenuResources.xaml directly as a standalone dictionary.
            var standaloneMenuResources = new ResourceDictionary
            {
                Source = ThemeManager.GetPackUri("Features/Tray/TrayMenuResources.xaml"),
            };

            Style contextStyle = Assert.IsType<Style>(standaloneMenuResources["SubFloat.TrayContextMenu"]);
            Style itemStyle = Assert.IsType<Style>(standaloneMenuResources["SubFloat.TrayMenuItem"]);
            Style separatorStyle = Assert.IsType<Style>(standaloneMenuResources["SubFloat.Separator"]);

            var themeRoot = CreateDesignThemeResources();
            var menu = new ContextMenu { Resources = themeRoot, Style = contextStyle };
            var item = new MenuItem { Header = "Tạm dừng", InputGestureText = "Ctrl+Alt+P", IsCheckable = true, IsChecked = true, Style = itemStyle };
            menu.Items.Add(item);
            menu.Items.Add(new Separator { Style = separatorStyle });

            Assert.True(item.ApplyTemplate());
            item.Measure(new System.Windows.Size(280, 60));
            Assert.False(double.IsNaN(item.DesiredSize.Width));
            Assert.False(double.IsNaN(item.DesiredSize.Height));
        });
    }

    [Fact]
    public void Tray_icon_renderer_rasterizes_all_12_variants_to_distinct_valid_icons()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();

            var iconsDict = new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Icons.xaml") };
            using var renderer = new TrayIconRenderer();

            foreach (bool lightTaskbar in new[] { false, true })
            {
                var hashes = new HashSet<string>(StringComparer.Ordinal);
                foreach (TrayIconKind kind in TrayIconCatalog.All)
                {
                    string key = TrayIconCatalog.GetResourceKey(kind, lightTaskbar);
                    DrawingImage drawing = Assert.IsType<DrawingImage>(iconsDict[key]);
                    byte[] icoBytes = TrayIconRenderer.RenderToIcoBytes(drawing);
                    Assert.True(icoBytes.Length > 64);

                    string hash = Convert.ToHexString(SHA256.HashData(icoBytes));
                    Assert.True(hashes.Add(hash), $"Rendered tray icon for {kind} (light={lightTaskbar}) collided with another state.");

                    Icon? icon = renderer.GetIcon(kind, lightTaskbar);
                    Assert.NotNull(icon);
                    Assert.Equal(TrayIconRenderer.IconPixelSize, icon!.Width);
                    Assert.Equal(TrayIconRenderer.IconPixelSize, icon.Height);

                    // Second lookup returns the cached instance.
                    Assert.Same(icon, renderer.GetIcon(kind, lightTaskbar));
                }

                Assert.Equal(TrayIconCatalog.All.Length, hashes.Count);
            }
        });
    }

    [Fact]
    public void Tray_host_service_keeps_normal_priority_bounds_gdi_handles_across_200_flips_and_removes_icon_on_stop()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            ResourceDictionary themeRoot = CreateDesignThemeResources();

            using var process = Process.GetCurrentProcess();
            ProcessPriorityClass priorityBefore = process.PriorityClass;

            var rig = new ControllerRig();
            var localizer = new Localizer();
            using var localized = new LocalizedAppState(localizer, rig.Controller);
            var nav = new TrayNavigationService();
            var shell = new NullAppShell();
            var themeSource = new ToggleableTaskbarThemeSource();
            using var tray = new TrayController(
                localizer,
                new AppControllerTrayCommandTarget(rig.Controller),
                shell,
                nav,
                new SupportedCapture(),
                appController: rig.Controller);

            using var host = new TrayHostService(tray, rig.Controller, localized, themeSource);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            Task startTask = host.StartForTestingAsync(dispatcher, themeRoot, cts.Token);
            PumpUntilCompleted(dispatcher, startTask, TimeSpan.FromSeconds(10));

            Assert.True(host.IsIconCreated);
            // RAM-light startup (SPEC §4.9): TrayMenuResources.xaml and MenuItems stay unloaded until first open.
            Assert.False(host.IsMenuStylesLoaded);
            Assert.Equal(0, host.MenuItemCount);

            // Opening the menu lazily loads the token styles and populates all tray items.
            host.PrepareContextMenuForTesting();
            Assert.True(host.IsMenuStylesLoaded);
            Assert.True(host.MenuItemCount > 0);

            // BLOCKER-1: ForceCreate(enablesEfficiencyMode: false) must NEVER demote process priority to Idle.
            process.Refresh();
            Assert.Equal(priorityBefore, process.PriorityClass);
            Assert.NotEqual(ProcessPriorityClass.Idle, process.PriorityClass);

            // Warm up all 12 cached icon slots, then snapshot GDI/USER/Handle counts.
            AppStatus[] statuses = Enum.GetValues<AppStatus>();
            long version = 10;
            foreach (bool light in new[] { false, true })
            {
                themeSource.SetLight(light);
                foreach (AppStatus status in statuses)
                {
                    tray.ApplyState(new AppState(++version, status, null, null, null, CaptionMode.Dual, true, true));
                    PumpDispatcher(dispatcher);
                }
            }

            uint gdiBefore = GetGuiResources(process.Handle, GrGdiObjects);
            uint userBefore = GetGuiResources(process.Handle, GrUserObjects);
            process.Refresh();
            int handlesBefore = process.HandleCount;

            // 200 state + theme flips must stay flat on GDI/USER/kernel handles (no icon handle leaks).
            for (int i = 0; i < 200; i++)
            {
                AppStatus status = statuses[i % statuses.Length];
                if (i % 17 == 0)
                {
                    themeSource.SetLight((i / 17) % 2 == 1);
                }

                tray.ApplyState(new AppState(++version, status, null, null, null, CaptionMode.Dual, i % 2 == 0, i % 3 == 0));
                PumpDispatcher(dispatcher);
            }

            uint gdiAfter = GetGuiResources(process.Handle, GrGdiObjects);
            uint userAfter = GetGuiResources(process.Handle, GrUserObjects);
            process.Refresh();
            int handlesAfter = process.HandleCount;

            Assert.True(gdiAfter <= gdiBefore + 20, $"GDI object count grew across 200 flips: {gdiBefore} -> {gdiAfter}.");
            Assert.True(userAfter <= userBefore + 20, $"USER object count grew across 200 flips: {userBefore} -> {userAfter}.");
            Assert.True(handlesAfter <= handlesBefore + 50, $"Kernel handle count grew across 200 flips: {handlesBefore} -> {handlesAfter}.");

            Task stopTask = host.StopAsync(cts.Token);
            PumpUntilCompleted(dispatcher, stopTask, TimeSpan.FromSeconds(5));
            Assert.False(host.IsIconCreated);

            // Second stop is idempotent.
            host.StopAsync(cts.Token).GetAwaiter().GetResult();
            Assert.False(host.IsIconCreated);

            rig.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Fact]
    public void Tray_host_service_start_and_stop_from_thread_pool_marshal_cleanly_to_sta_dispatcher()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            ResourceDictionary themeRoot = CreateDesignThemeResources();

            var rig = new ControllerRig();
            var localizer = new Localizer();
            using var localized = new LocalizedAppState(localizer, rig.Controller);
            var nav = new TrayNavigationService();
            var shell = new NullAppShell();
            var themeSource = new ToggleableTaskbarThemeSource();
            using var tray = new TrayController(
                localizer,
                new AppControllerTrayCommandTarget(rig.Controller),
                shell,
                nav,
                new SupportedCapture(),
                appController: rig.Controller);

            using var host = new TrayHostService(tray, rig.Controller, localized, themeSource);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));

            // Reproduce Host.StartAsync entering TrayHostService.StartAsync on a thread-pool thread.
            Task startFromPool = Task.Run(() => host.StartForTestingAsync(dispatcher, themeRoot, cts.Token), cts.Token);
            PumpUntilCompleted(dispatcher, startFromPool, TimeSpan.FromSeconds(10));
            Assert.True(host.IsIconCreated);

            tray.ApplyState(new AppState(10, AppStatus.Listening, null, null, null, CaptionMode.Dual, true, true));
            PumpDispatcher(dispatcher);

            // Reproduce AppHost.StopCoreAsync calling StopAsync on a thread-pool thread.
            Task stopFromPool = Task.Run(() => host.StopAsync(cts.Token), cts.Token);
            PumpUntilCompleted(dispatcher, stopFromPool, TimeSpan.FromSeconds(10));
            Assert.False(host.IsIconCreated);

            rig.DisposeAsync().AsTask().GetAwaiter().GetResult();
        });
    }

    [Fact]
    public async Task Tray_module_resolves_and_starts_headlessly_without_creating_ui_resources()
    {
        var context = new AppLaunchContext(CommandLineOptions.Default, AppPaths.Resolve(temp.Path, temp.Combine("data")), "0.0.0-test");
        AppHost host = AppHost.Build(context, FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly), s => s.AddHeadlessShellServices(context.Version));

        var tray = Assert.IsType<TrayController>(host.Services.GetService(typeof(TrayController)));
        var nav = Assert.IsAssignableFrom<ITrayNavigationService>(host.Services.GetService(typeof(ITrayNavigationService)));
        Assert.NotNull(tray.Menu);
        Assert.NotNull(nav);

        await host.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(await host.StopAsync(StaTimeout));
    }

    private static ResourceDictionary CreateDesignThemeResources()
    {
        var root = new ResourceDictionary();
        root.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
        root.MergedDictionaries.Add(new ControlsDictionary());
        root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Tokens.Dark.xaml") });
        root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Typography.xaml") });
        root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Layout.xaml") });
        root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Motion.xaml") });
        root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Icons.xaml") });
        root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Controls.xaml") });
        return root;
    }

    private static void PumpDispatcher(Dispatcher dispatcher)
    {
        var frame = new DispatcherFrame();
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntilCompleted(Dispatcher dispatcher, Task task, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Assert.True(sw.Elapsed < timeout, "Timed out pumping WPF dispatcher for task completion.");
            PumpDispatcher(dispatcher);
            if (!task.IsCompleted)
            {
                Thread.Sleep(5);
            }
        }

        task.GetAwaiter().GetResult();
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
            }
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

    [DllImport("user32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    private sealed class NullAppShell : IAppShell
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

    private sealed class SupportedCapture : IProcessCaptureAvailability
    {
        public bool IsSupported => true;
    }

    private sealed class ToggleableTaskbarThemeSource : ITaskbarThemeSource
    {
        private bool isLight;

        public event EventHandler? Changed;

        public bool IsLightTaskbar => Volatile.Read(ref isLight);

        public void SetLight(bool light)
        {
            isLight = light;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
        }
    }
}
