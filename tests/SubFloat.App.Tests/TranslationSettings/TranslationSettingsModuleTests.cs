using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.TranslationPreferences;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.App.Tests.Shell;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.TranslationPreferences;

public sealed class TranslationSettingsModuleTests
{
    [Fact]
    public void Nav_page_has_the_contract_the_shell_and_fix_routing_expect()
    {
        var page = new TranslationSettingsNavPage(
            new FakeShellController(),
            new Localizer(),
            new InMemorySecretStore(),
            new ScriptedConnectionTester(),
            new InlineUiDispatcher(),
            TimeProvider.System);

        Assert.Equal("translation", page.Id);
        Assert.Equal(40, page.Order);
        Assert.Equal("Translation", page.TitleArea);
        Assert.Equal("Nav_Title", page.TitleKey);
        Assert.Equal("translation", page.Icon);
        Assert.Equal(page.Id, RemoteEndpointPolicy.PageIdForFix(Features.Controller.AppFixAction.OpenTranslationSettings));
        Assert.Equal(page.Id, RemoteEndpointPolicy.PageIdForFix(Features.Controller.AppFixAction.TestConnection));

        var localizer = new Localizer();
        foreach (string culture in new[] { "vi", "en" })
        {
            localizer.SetCulture(culture);
            Assert.False(string.IsNullOrWhiteSpace(localizer[page.TitleArea, page.TitleKey]));
        }
    }

    [Fact]
    public async Task Tray_settings_item_opens_the_translation_page_until_stopped()
    {
        var navigation = new TrayNavigationService();
        var window = new RecordingMainWindowService();
        var service = new TranslationTrayNavigation(navigation, window);
        Assert.False(navigation.CanNavigate(TrayNavigationTarget.Settings));

        await service.StartAsync(TestContext.Current.CancellationToken);

        Assert.True(navigation.CanNavigate(TrayNavigationTarget.Settings));
        Assert.False(navigation.CanNavigate(TrayNavigationTarget.History));
        Assert.True(navigation.RequestNavigation(TrayNavigationTarget.Settings));
        Assert.Equal(["translation"], window.Shown);

        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.False(navigation.CanNavigate(TrayNavigationTarget.Settings));
    }

    [Fact]
    public void Module_registers_the_page_the_tester_and_the_tray_route_without_creating_them()
    {
        var services = new ServiceCollection();
        var context = new AppLaunchContext(
            CommandLineOptions.Default,
            AppPaths.Resolve(AppContext.BaseDirectory, dataDirOverride: Path.GetTempPath()),
            "0.0.0-test");

        new TranslationSettingsModule().ConfigureServices(services, context);

        Assert.Contains(services, d => d.ServiceType == typeof(INavPage) && d.ImplementationType == typeof(TranslationSettingsNavPage));
        Assert.Contains(services, d => d.ServiceType == typeof(ITranslationConnectionTester));
        Assert.Contains(services, d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService)
            && d.ImplementationType == typeof(TranslationTrayNavigation));

        // The disposable view model is built per navigation by the page, never resolved (and kept) by the root provider.
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(TranslationSettingsViewModel)
            || d.ImplementationType == typeof(TranslationSettingsViewModel));
        Assert.All(services, d => Assert.False(
            typeof(IDisposable).IsAssignableFrom(d.ImplementationType) && d.Lifetime == ServiceLifetime.Transient,
            $"{d.ServiceType.Name} is a transient IDisposable."));
    }
}
