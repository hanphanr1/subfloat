using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Shell;

/// <summary>
/// Full DI container verification for LC-34 modules (<c>ShellModule</c>, <c>OverviewModule</c>,
/// <c>CaptionSettingsModule</c>) alongside <c>ControllerModule</c>: zero circular dependencies,
/// ordered navigation discovery, lazy zero-window startup, and clean shutdown.
/// </summary>
public sealed class ShellModuleWindowsTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task App_host_discovers_overview_and_captions_in_order_without_creating_window()
    {
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(_temp.Path, _temp.Combine("data")),
            "0.0.0-test");

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        AppHost host = AppHost.Build(context, modules, s => s.AddHeadlessShellServices(context.Version));

        NavPageCatalog catalog = host.Services.GetRequiredService<NavPageCatalog>();
        IMainWindowService mainWindow = host.Services.GetRequiredService<IMainWindowService>();

        string[] pageIds = [.. catalog.Pages.Select(p => p.Id)];
        Assert.Equal(["overview", "captions"], pageIds);
        Assert.False(mainWindow.IsOpen);

        await host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.False(mainWindow.IsOpen);

        Assert.True(await host.StopAsync(Bound));
    }
}
