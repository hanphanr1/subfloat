using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Shell;

/// <summary>
/// Full DI container verification for LC-34 modules (<c>ShellModule</c>, <c>OverviewModule</c>,
/// <c>CaptionSettingsModule</c>) alongside other feature modules (<c>ControllerModule</c>, <c>AboutFeatureModule</c>, etc.):
/// zero circular dependencies, ordered navigation discovery, lazy zero-window startup, and clean shutdown.
/// </summary>
public sealed class ShellModuleWindowsTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public async Task App_host_discovers_overview_and_captions_in_order_and_sorts_all_pages_without_creating_window()
    {
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(_temp.Path, _temp.Combine("data")),
            "0.0.0-test");

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        AppHost host = AppHost.Build(context, modules, s => s.AddHeadlessShellServices(context.Version));

        NavPageCatalog catalog = host.Services.GetRequiredService<NavPageCatalog>();
        IMainWindowService mainWindow = host.Services.GetRequiredService<IMainWindowService>();
        IShellNavigator navigator = host.Services.GetRequiredService<IShellNavigator>();

        Assert.True(navigator.CanNavigate("overview"));
        Assert.True(navigator.CanNavigate("captions"));
        Assert.False(navigator.CanNavigate("nonexistent-page"));

        List<string> pageIds = [.. catalog.Pages.Select(p => p.Id)];
        int overviewIndex = pageIds.IndexOf("overview");
        int captionsIndex = pageIds.IndexOf("captions");

        Assert.True(overviewIndex >= 0, "Expected 'overview' navigation page to be registered.");
        Assert.True(captionsIndex >= 0, "Expected 'captions' navigation page to be registered.");
        Assert.True(overviewIndex < captionsIndex, "Expected 'overview' (Order 10) before 'captions' (Order 20).");

        // Verify the entire discovered catalog is strictly sorted by (Order, Id).
        for (int i = 1; i < catalog.Pages.Count; i++)
        {
            INavPage prev = catalog.Pages[i - 1];
            INavPage curr = catalog.Pages[i];
            int orderCompare = prev.Order.CompareTo(curr.Order);
            Assert.True(
                orderCompare < 0 || (orderCompare == 0 && StringComparer.OrdinalIgnoreCase.Compare(prev.Id, curr.Id) < 0),
                $"Navigation pages out of order: '{prev.Id}' ({prev.Order}) before '{curr.Id}' ({curr.Order}).");
        }

        Assert.False(mainWindow.IsOpen);

        await host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.False(mainWindow.IsOpen);

        Assert.True(await host.StopAsync(Bound));
    }

    [Fact]
    public async Task Wpf_app_shutdown_hook_dispose_is_safe_from_thread_pool_and_idempotent()
    {
        var hook = new WpfAppShutdownHook();
        await Task.Run(() => hook.Dispose(), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        await Task.Run(() => hook.Dispose(), TestContext.Current.CancellationToken)
            .WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.False(hook.IsAttached);
    }
}
