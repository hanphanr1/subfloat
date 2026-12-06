using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.History;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Infrastructure;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.History;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.History;

public sealed class HistoryModuleTests : IDisposable
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);
    private readonly TestTempDirectory _temp = new();

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void Nav_page_matches_shell_order_icon_and_fix_routing_contract()
    {
        var store = new HistoryStore(_temp.Combine("history"));
        var page = new HistoryNavPage(
            new HistoryStoreRepository(store),
            new FakeShellController(),
            new Localizer(),
            new ScriptedExportFileDialog(),
            new RecordingHistoryNavigator(),
            new InlineUiDispatcher(),
            TimeProvider.System);

        Assert.Equal("history", page.Id);
        Assert.Equal(70, page.Order);
        Assert.Equal("History", page.TitleArea);
        Assert.Equal("Nav_Title", page.TitleKey);
        Assert.Equal("history", page.Icon);
        Assert.Equal(page.Id, RemoteEndpointPolicy.PageIdForFix(AppFixAction.OpenHistorySettings));

        var localizer = new Localizer();
        foreach (string culture in new[] { "vi", "en" })
        {
            localizer.SetCulture(culture);
            Assert.False(string.IsNullOrWhiteSpace(localizer[page.TitleArea, page.TitleKey]));
        }
    }

    [Fact]
    public async Task Tray_history_item_opens_history_page_and_unregisters_on_stop_and_dispose()
    {
        var navigation = new TrayNavigationService();
        var window = new RecordingHistoryMainWindowService();
        using var service = new HistoryTrayNavigation(navigation, window);

        Assert.False(navigation.CanNavigate(TrayNavigationTarget.History));

        await service.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(navigation.CanNavigate(TrayNavigationTarget.History));
        Assert.False(navigation.CanNavigate(TrayNavigationTarget.Settings));
        Assert.True(navigation.RequestNavigation(TrayNavigationTarget.History));
        Assert.Equal(["history"], window.Shown);

        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.False(navigation.CanNavigate(TrayNavigationTarget.History));

        // Re-start then dispose directly to verify IDisposable cleanup as well.
        await service.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(navigation.CanNavigate(TrayNavigationTarget.History));
        service.Dispose();
        Assert.False(navigation.CanNavigate(TrayNavigationTarget.History));
    }

    [Fact]
    public void Module_never_registers_disposable_viewmodel_as_transient_on_root_provider()
    {
        var services = new ServiceCollection();
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(_temp.Path, _temp.Combine("data")),
            "0.0.0-test");

        new HistoryModule().ConfigureServices(services, context);

        Assert.Contains(services, d => d.ServiceType == typeof(INavPage) && d.ImplementationType == typeof(HistoryNavPage));
        Assert.Contains(services, d => d.ServiceType == typeof(IHistoryRepository));
        Assert.Contains(services, d => d.ServiceType == typeof(IHistoryExportFileDialog));
        Assert.Contains(services, d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(HistoryTrayNavigation));

        // Critical DI lifetime rule: HistoryViewModel is built per navigation by HistoryNavPage, never tracked by root DI.
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(HistoryViewModel)
            || d.ImplementationType == typeof(HistoryViewModel));
        Assert.All(services, d => Assert.False(
            typeof(IDisposable).IsAssignableFrom(d.ImplementationType) && d.Lifetime == ServiceLifetime.Transient,
            $"{d.ServiceType.Name} is registered as a transient IDisposable."));
    }

    [Fact]
    public async Task Full_module_discovery_registers_history_page_in_order_and_wires_tray_without_root_vm()
    {
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(_temp.Path, _temp.Combine("data")),
            "0.0.0-test");

        IReadOnlyList<IFeatureModule> modules = FeatureModuleDiscovery.Discover(typeof(AppHost).Assembly);
        Assert.Contains(modules, m => m is HistoryModule);

        await using AppHost host = AppHost.Build(
            context,
            modules,
            s => s.AddHeadlessShellServices(context.Version));

        Assert.Null(host.Services.GetService<HistoryViewModel>());

        NavPageCatalog catalog = host.Services.GetRequiredService<NavPageCatalog>();
        INavPage? historyPage = catalog.Find(HistoryNavPage.PageId);
        Assert.NotNull(historyPage);
        Assert.Equal(70, historyPage!.Order);

        List<string> pageIds = [.. catalog.Pages.Select(p => p.Id)];
        int translationIdx = pageIds.IndexOf("translation");
        int historyIdx = pageIds.IndexOf("history");
        int aboutIdx = pageIds.IndexOf("about");
        Assert.True(translationIdx >= 0 && historyIdx > translationIdx, "History (Order 70) must follow Translation (Order 40).");
        Assert.True(aboutIdx > historyIdx, "About (Order 90) must follow History (Order 70).");

        // No history directory created on disk merely by starting the host.
        Assert.False(Directory.Exists(context.Paths.HistoryDirectory));

        ITrayNavigationService trayNav = host.Services.GetRequiredService<ITrayNavigationService>();
        await host.StartAsync(TestContext.Current.CancellationToken).WaitAsync(Bound, TestContext.Current.CancellationToken);

        Assert.True(trayNav.CanNavigate(TrayNavigationTarget.History));
        Assert.True(await host.StopAsync(Bound));
        Assert.False(trayNav.CanNavigate(TrayNavigationTarget.History));
    }

    [Fact]
    public async Task Disposed_viewmodel_is_eligible_for_gc_without_retaining_root_references()
    {
        var controller = new FakeShellController();
        var localizer = new Localizer();
        var clock = new FakeTimerTimeProvider();
        var store = new HistoryStore(_temp.Combine("history"), clock);
        using (HistorySessionWriter writer = store.StartSession("Session for GC", "en", "vi"))
        {
            writer.Append(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3), "Hello world", "en", "Xin chào thế giới", "vi");
        }

        var repository = new HistoryStoreRepository(store);
        var dialog = new ScriptedExportFileDialog();
        var navigator = new RecordingHistoryNavigator();
        var dispatcher = new InlineUiDispatcher();

        // Load a real session and arm the search debounce timer in an isolated state machine (returned via TCS so
        // the caller's Debug awaiter slot never roots the helper's AsyncStateMachineBox), then assert GC collection.
        var done = new TaskCompletionSource<WeakReference>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = CreateLoadArmAndDisposeViewModelAsync(
            done,
            repository,
            controller,
            localizer,
            dialog,
            navigator,
            dispatcher,
            clock);

        WeakReference weak = await done.Task.WaitAsync(Bound, TestContext.Current.CancellationToken);
        Assert.Equal(0, clock.ActiveTimerCount);

        for (int attempt = 0; attempt < 8 && weak.IsAlive; attempt++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        Assert.False(weak.IsAlive, "Disposed HistoryViewModel was still rooted (possible event subscription or timer leak).");
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CreateLoadArmAndDisposeViewModelAsync(
        TaskCompletionSource<WeakReference> done,
        IHistoryRepository repository,
        IShellController controller,
        Localizer localizer,
        IHistoryExportFileDialog dialog,
        IShellNavigator navigator,
        IUiDispatcher dispatcher,
        FakeTimerTimeProvider clock)
    {
        try
        {
            var vm = new HistoryViewModel(repository, controller, localizer, dialog, navigator, dispatcher, clock);
            await vm.LoadAsync();
            Assert.Single(vm.Sessions);
            Assert.Single(vm.Entries);

            vm.SearchQuery = "hello";
            Assert.Equal(1, clock.ActiveTimerCount);

            var weak = new WeakReference(vm);
            vm.Dispose();
            done.TrySetResult(weak);
        }
        catch (Exception ex)
        {
            done.TrySetException(ex);
        }
    }
}
