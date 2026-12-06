using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Features.ModelManager;
using SubFloat.App.Features.Setup;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.ModelManager;

public sealed class ModelManagerModuleTests
{
    [Fact]
    public void NavPage_exposes_expected_id_order_icon_and_localized_title()
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");

        var navPage = new ModelManagerNavPage(
            ModelCatalog.LoadDefault(),
            new FakeModelTransferService(),
            new FakeShellController(),
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider());

        Assert.Equal("models", navPage.Id);
        Assert.Equal(50, navPage.Order);
        Assert.Equal("models", navPage.Icon);
        Assert.Equal("ModelManager", navPage.TitleArea);
        Assert.Equal("Nav_Title", navPage.TitleKey);
        Assert.Equal("Models", localizer[navPage.TitleArea, navPage.TitleKey]);

        localizer.SetCulture("vi");
        Assert.Equal("Mô hình", localizer[navPage.TitleArea, navPage.TitleKey]);
    }

    [Fact]
    public async Task FeatureModuleDiscovery_wires_ModelManager_and_Setup_into_AppHost_without_creating_windows()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "subfloat-lc37-host-" + Guid.NewGuid().ToString("N"));
        try
        {
            var context = new AppLaunchContext(
                new CommandLineOptions(ShellCommand.SelfTest, tempDir, Demo: false, DemoSource: null, []),
                AppPaths.Resolve(tempDir, dataDirOverride: tempDir),
                "0.1.0");

            IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(Program).Assembly);
            await using AppHost host = AppHost.Build(
                context,
                modules,
                s => s.AddHeadlessShellServices(context.Version));

            NavPageCatalog navCatalog = host.Services.GetRequiredService<NavPageCatalog>();
            Assert.Contains(navCatalog.Pages, p => p.Id == "models" && p.Order == 50);

            ISetupWindowService setupWindow = host.Services.GetRequiredService<ISetupWindowService>();
            Assert.False(setupWindow.IsOpen);

            // RAM-light rule: IDisposable page/window VMs must never be registered as AddTransient on the root DI container.
            Assert.Null(host.Services.GetService<ModelManagerViewModel>());
            Assert.Null(host.Services.GetService<SetupViewModel>());

            // Start and stop headless host to verify SetupHostedService registers and unregisters TrayNavigationTarget.Setup via real DI.
            ITrayNavigationService trayNav = host.Services.GetRequiredService<ITrayNavigationService>();
            await host.StartAsync(TestContext.Current.CancellationToken);
            Assert.True(trayNav.CanNavigate(TrayNavigationTarget.Setup));
            Assert.False(setupWindow.IsOpen);

            bool cleanStop = await host.StopAsync(AppHost.DefaultShutdownTimeout);
            Assert.True(cleanStop);
            Assert.False(trayNav.CanNavigate(TrayNavigationTarget.Setup));
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (IOException)
            {
                // Best effort temp cleanup.
            }
        }
    }
}
