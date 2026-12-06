using System.Globalization;
using SubFloat.App.Design;
using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.App.Infrastructure.Motion;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Shell;

public sealed class ShellViewModelTests
{
    [Fact]
    public void Navigation_lists_every_registered_page_in_order_and_discovers_future_pages()
    {
        var pages = new INavPage[]
        {
            new FakeNavPage("about", 80, "Shell", "Nav_Captions", "about"),
            new FakeNavPage("captions", 20, "Shell", "Nav_Captions", "captions"),
            new FakeNavPage("audio", 30, "Shell", "Nav_Overview", "audio"),
            new FakeNavPage("overview", 10, "Shell", "Nav_Overview", "overview"),
            new FakeNavPage("history", 60, "Shell", "Nav_Overview", "history"),
        };

        var catalog = new NavPageCatalog(pages);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();
        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        Assert.True(vm.HasPages);
        Assert.Equal(["overview", "captions", "audio", "history", "about"], vm.NavigationItems.Select(x => x.Id));
        Assert.All(pages.Cast<FakeNavPage>(), p => Assert.Equal(0, p.CreateCount));
    }

    [Fact]
    public void Selecting_and_switching_pages_creates_lazily_and_disposes_previous_page_content()
    {
        var overview = new FakeNavPage("overview", 10, "Shell", "Nav_Overview", "overview");
        var captions = new FakeNavPage("captions", 20, "Shell", "Nav_Captions", "captions");
        var catalog = new NavPageCatalog([overview, captions]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();

        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        Assert.True(vm.Navigate("overview"));
        Assert.Equal("overview", vm.SelectedItem?.Id);
        Assert.Equal(1, overview.CreateCount);
        Assert.Equal(0, captions.CreateCount);
        DisposablePageContent firstOverview = overview.CreatedContents[0];
        Assert.False(firstOverview.IsDisposed);

        Assert.True(vm.Navigate("captions"));
        Assert.Equal("captions", vm.SelectedItem?.Id);
        Assert.True(firstOverview.IsDisposed);
        Assert.Equal(1, captions.CreateCount);
        DisposablePageContent firstCaptions = captions.CreatedContents[0];
        Assert.False(firstCaptions.IsDisposed);

        // Switching back and forth 50 times must never leak previous instances.
        for (int i = 0; i < 50; i++)
        {
            Assert.True(vm.Navigate(i % 2 == 0 ? "overview" : "captions"));
        }

        int liveCount = overview.CreatedContents.Count(c => !c.IsDisposed)
            + captions.CreatedContents.Count(c => !c.IsDisposed);
        Assert.Equal(1, liveCount);

        vm.Dispose();
        Assert.All(overview.CreatedContents, c => Assert.True(c.IsDisposed));
        Assert.All(captions.CreatedContents, c => Assert.True(c.IsDisposed));
    }

    [Fact]
    public void Empty_navigation_catalog_exposes_empty_state_without_throwing()
    {
        var catalog = new NavPageCatalog([]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();

        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        Assert.False(vm.HasPages);
        Assert.Empty(vm.NavigationItems);
        Assert.Null(vm.SelectedItem);
        Assert.Null(vm.ActivePageContent);
        Assert.False(string.IsNullOrWhiteSpace(vm.EmptyPagesTitle));
        Assert.False(string.IsNullOrWhiteSpace(vm.EmptyPagesDetail));
        Assert.False(vm.Navigate("overview"));
    }

    [Fact]
    public async Task Theme_switch_applies_immediately_and_persists_to_settings()
    {
        var catalog = new NavPageCatalog([new FakeNavPage("overview", 10)]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();

        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        await vm.SelectThemeAsync(ThemePreference.Light);

        Assert.Equal(ThemePreference.Light, vm.SelectedTheme);
        Assert.Equal(ResolvedTheme.Light, theme.CurrentTheme);
        Assert.Contains(ThemePreference.Light, theme.AppliedPreferences);
        AppSettings saved = await controller.GetSettingsAsync();
        Assert.Equal(ThemePreference.Light, saved.Ui.Theme);
    }

    [Fact]
    public async Task Language_switch_updates_localizer_nav_titles_and_persists_to_settings()
    {
        var catalog = new NavPageCatalog([
            new FakeNavPage("overview", 10, "Shell", "Nav_Overview", "overview"),
            new FakeNavPage("captions", 20, "Shell", "Nav_Captions", "captions"),
        ]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();

        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        Assert.Equal("Tổng quan", vm.NavigationItems[0].Title);
        Assert.Equal("Phụ đề", vm.NavigationItems[1].Title);

        await vm.SelectLanguageAsync("en");

        Assert.Equal("en", localizer.CurrentCulture.Name);
        Assert.Equal("Overview", vm.NavigationItems[0].Title);
        Assert.Equal("Captions", vm.NavigationItems[1].Title);
        Assert.Equal("Theme", vm.ThemeLabel);
        AppSettings saved = await controller.GetSettingsAsync();
        Assert.Equal("en", saved.Ui.Language);
    }

    [Fact]
    public void Out_of_order_culture_changed_event_with_lower_or_equal_version_is_ignored()
    {
        var catalog = new NavPageCatalog([
            new FakeNavPage("overview", 10, "Shell", "Nav_Overview", "overview"),
        ]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();

        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        localizer.SetCulture("en"); // version 1
        Assert.Equal(1, vm.AppliedCultureVersion);
        Assert.Equal("Overview", vm.NavigationItems[0].Title);

        // Simulate stale out-of-order delivery with version <= 1 after switching back to vi at version 2.
        localizer.SetCulture("vi"); // version 2
        Assert.Equal(2, vm.AppliedCultureVersion);
        Assert.Equal("Tổng quan", vm.NavigationItems[0].Title);

        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 1));
        Assert.Equal(2, vm.AppliedCultureVersion);
        Assert.Equal("Tổng quan", vm.NavigationItems[0].Title);

        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 2));
        Assert.Equal(2, vm.AppliedCultureVersion);
        Assert.Equal("Tổng quan", vm.NavigationItems[0].Title);
    }

    [Theory]
    [InlineData(TranslationProvider.Local, "", true, false)]
    [InlineData(TranslationProvider.Local, "https://api.example.com/v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "https://api.example.com/v1", false, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://127.0.0.1:11434/v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://127.10.0.1/v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://[::1]/v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://[::ffff:127.0.0.1]:8080/v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://localhost:1234/v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://LOCALHOST/v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://localhost./v1", true, false)]
    [InlineData(TranslationProvider.OpenAiCompatible, "http://192.168.1.10/v1", true, true)]
    [InlineData(TranslationProvider.OpenAiCompatible, "https://api.example.com/v1", true, true)]
    public async Task Remote_endpoint_notice_reflects_consent_and_non_loopback_endpoint_policy(
        TranslationProvider provider,
        string baseUrl,
        bool consentGiven,
        bool expectedNotice)
    {
        var catalog = new NavPageCatalog([new FakeNavPage("overview", 10)]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();

        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        await controller.UpdateSettingsAsync(s =>
        {
            s.Translation.Provider = provider;
            s.Translation.Endpoint.BaseUrl = baseUrl;
            s.Translation.ConsentGiven = consentGiven;
        });

        Assert.Equal(expectedNotice, vm.IsRemoteEndpointActive);
    }

    [Fact]
    public void Main_window_coordinator_creates_window_lazily_hides_on_close_and_disposes_active_content()
    {
        var overview = new FakeNavPage("overview", 10, "Shell", "Nav_Overview");
        var captions = new FakeNavPage("captions", 20, "Shell", "Nav_Captions");
        var catalog = new NavPageCatalog([overview, captions]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var theme = new FakeThemeApplier();
        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        int hostCreations = 0;
        FakeMainWindowHost? createdHost = null;
        var coordinator = new MainWindowCoordinator(
            vm,
            new InlineUiDispatcher(),
            () =>
            {
                hostCreations++;
                createdHost = new FakeMainWindowHost();
                return createdHost;
            });

        // Idle startup: zero window creation.
        Assert.Equal(0, hostCreations);
        Assert.False(coordinator.IsOpen);
        Assert.Equal(0, overview.CreateCount);

        // First Show() creates window lazily and opens default first page.
        coordinator.Show();
        Assert.Equal(1, hostCreations);
        Assert.True(coordinator.IsOpen);
        Assert.Equal("overview", coordinator.ActivePageId);
        Assert.Equal(1, overview.CreateCount);
        Assert.Equal(1, createdHost!.ShowCalls);

        // Second Show("captions") reuses existing window and navigates.
        coordinator.Show("captions");
        Assert.Equal(1, hostCreations);
        Assert.Equal("captions", coordinator.ActivePageId);
        Assert.True(overview.CreatedContents[0].IsDisposed);
        Assert.Equal(1, createdHost.ActivateCalls);

        // User closes window (X): intercepts close, hides to tray, disposes active page content.
        WindowClosingRequest closeRequest = createdHost.SimulateUserClose();
        Assert.True(closeRequest.Cancel);
        Assert.False(coordinator.IsOpen);
        Assert.Equal(1, createdHost.HideCalls);
        Assert.True(captions.CreatedContents[0].IsDisposed);

        // Re-opening after hide rebuilds active page cleanly.
        coordinator.Show();
        Assert.True(coordinator.IsOpen);
        Assert.Equal("captions", coordinator.ActivePageId);
        Assert.Equal(2, captions.CreateCount);
        Assert.False(captions.CreatedContents[1].IsDisposed);

        // App shutdown closes window for real and disposes content.
        coordinator.Shutdown();
        Assert.Equal(1, createdHost.ShutdownCloseCalls);
        Assert.True(createdHost.IsClosed);
        Assert.True(captions.CreatedContents[1].IsDisposed);
    }

    [Fact]
    public void Hundred_show_hide_switch_cycles_leave_only_active_page_alive_and_dispose_once()
    {
        var overview = new FakeNavPage("overview", 10);
        var captions = new FakeNavPage("captions", 20, icon: "captions");
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var shell = new ShellViewModel(new NavPageCatalog([overview, captions]), localizer, controller, new FakeThemeApplier(), new InlineUiDispatcher());
        var coordinator = new MainWindowCoordinator(shell, new InlineUiDispatcher(), () => new FakeMainWindowHost());

        for (int i = 0; i < 100; i++)
        {
            coordinator.Show(i % 2 == 0 ? "overview" : "captions");
            coordinator.Navigate(i % 2 == 0 ? "captions" : "overview");
            coordinator.Hide();
        }

        coordinator.Show("overview");
        int alive = overview.CreatedContents.Concat(captions.CreatedContents).Count(c => !c.IsDisposed);
        Assert.Equal(1, alive);

        coordinator.Dispose();
        Assert.All(overview.CreatedContents.Concat(captions.CreatedContents), c => Assert.Equal(1, c.DisposeCount));
    }

    [Fact]
    public async Task Shell_hosted_service_initializes_lazily_and_shuts_down_on_app_exit_hook()
    {
        var initial = new AppSettings();
        initial.Ui.Language = "en";
        initial.Ui.Theme = ThemePreference.Light;
        initial.Ui.ReducedMotion = ReducedMotionPreference.On;

        var overview = new FakeNavPage("overview", 10, "Shell", "Nav_Overview");
        var catalog = new NavPageCatalog([overview]);
        var localizer = new Localizer();
        var controller = new FakeShellController(initial);
        var theme = new FakeThemeApplier();
        var appShell = new FakeAppShell();
        var shutdownHook = new FakeAppShutdownHook();
        using var reducedMotion = new ReducedMotionService(new AlwaysAnimationsOn());
        using var vm = new ShellViewModel(catalog, localizer, controller, theme, new InlineUiDispatcher());

        int hostCreations = 0;
        FakeMainWindowHost? createdHost = null;
        var coordinator = new MainWindowCoordinator(
            vm,
            new InlineUiDispatcher(),
            () =>
            {
                hostCreations++;
                createdHost = new FakeMainWindowHost();
                return createdHost;
            });

        var hosted = new ShellHostedService(controller, localizer, theme, reducedMotion, appShell, coordinator, shutdownHook);

        await hosted.StartAsync(TestContext.Current.CancellationToken);

        Assert.Equal(1, controller.InitializeCount);
        Assert.Equal("en", localizer.CurrentCulture.Name);
        Assert.Equal(ResolvedTheme.Light, theme.CurrentTheme);
        Assert.True(reducedMotion.IsReduced);
        Assert.Equal(0, hostCreations);
        Assert.False(coordinator.IsOpen);

        appShell.RaiseActivation();
        Assert.Equal(1, hostCreations);
        Assert.True(coordinator.IsOpen);

        // App exit hook fires on UI thread before dispatcher shuts down.
        shutdownHook.RaiseExiting();
        Assert.False(coordinator.IsOpen);
        Assert.True(createdHost!.IsClosed);
        Assert.True(overview.CreatedContents[0].IsDisposed);

        await hosted.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, createdHost.ShutdownCloseCalls);
    }

    [Fact]
    public void Coordinator_dispose_off_ui_thread_skips_wpf_calls_safely()
    {
        var overview = new FakeNavPage("overview", 10);
        var catalog = new NavPageCatalog([overview]);
        var localizer = new Localizer();
        var controller = new FakeShellController();
        var dispatcher = new ThreadAffineUiDispatcher();
        var vm = new ShellViewModel(catalog, localizer, controller, new FakeThemeApplier(), dispatcher);

        FakeMainWindowHost? host = null;
        var coordinator = new MainWindowCoordinator(vm, dispatcher, () => host = new FakeMainWindowHost());
        coordinator.Show("overview");
        Assert.NotNull(host);

        // Disposing from a distinct background thread (like host.StopAsync after WPF dispatcher exit) must not touch the window host off-thread.
        var background = new Thread(coordinator.Dispose);
        background.Start();
        Assert.True(background.Join(TimeSpan.FromSeconds(5)));

        Assert.Equal(0, host!.ShutdownCloseCalls);
        Assert.False(overview.CreatedContents[0].IsDisposed);
    }

    private sealed class AlwaysAnimationsOn : ISystemAnimationSource
    {
        public bool AnimationsEnabled => true;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }
}
