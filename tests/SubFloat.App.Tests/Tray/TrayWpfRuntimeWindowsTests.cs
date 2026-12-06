using System.Drawing;
using System.IO.Packaging;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SubFloat.App.Design;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Settings;
using Wpf.Ui.Appearance;
using Wpf.Ui.Markup;
using Xunit;

namespace SubFloat.App.Tests.Tray;

/// <summary>
/// Windows STA runtime verification for tray XAML styles, vector-to-ICO rendering across all 12 state × taskbar
/// variants, and headless <see cref="TrayModule"/> lifecycle.
/// </summary>
public sealed class TrayWpfRuntimeWindowsTests : IDisposable
{
    private static readonly TimeSpan StaTimeout = TimeSpan.FromSeconds(20);
    private readonly TestTempDirectory temp = new();

    public void Dispose() => temp.Dispose();

    [Fact]
    public void Tray_menu_styles_load_and_apply_cleanly_with_design_tokens()
    {
        RunOnSta(() =>
        {
            EnsurePackScheme();

            var root = new ResourceDictionary();
            root.MergedDictionaries.Add(new ThemesDictionary { Theme = ApplicationTheme.Dark });
            root.MergedDictionaries.Add(new ControlsDictionary());
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Tokens.Dark.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Typography.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Layout.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Motion.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Icons.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Design/Controls.xaml") });
            root.MergedDictionaries.Add(new ResourceDictionary { Source = ThemeManager.GetPackUri("Features/Tray/TrayMenuResources.xaml") });

            Style contextStyle = Assert.IsType<Style>(root["SubFloat.TrayContextMenu"]);
            Style itemStyle = Assert.IsType<Style>(root["SubFloat.TrayMenuItem"]);
            Style separatorStyle = Assert.IsType<Style>(root["SubFloat.Separator"]);

            var menu = new ContextMenu { Resources = root, Style = contextStyle };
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
}
