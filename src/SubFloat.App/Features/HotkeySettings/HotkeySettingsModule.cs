using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.HotkeyPreferences;

/// <summary>
/// Registers the Hotkeys settings navigation page (Order 60) and tray navigation handler.
/// Registration only: creates no WPF controls until the user visits the page.
/// </summary>
internal sealed partial class HotkeySettingsModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.AddTransient(sp => new HotkeySettingsViewModel(
            sp.GetRequiredService<IShellController>(),
            sp.GetRequiredService<IGlobalHotkeyService>(),
            sp.GetRequiredService<Localizer>(),
            sp.GetRequiredService<IUiDispatcher>()));

        RegisterViewFactory(services);
        services.TryAddSingleton<IHotkeySettingsViewFactory, HeadlessHotkeySettingsViewFactory>();
        services.AddSingleton<INavPage, HotkeySettingsNavPage>();
        services.AddSingleton<IHostedService>(sp => new HotkeyTrayNavigationHostedService(
            sp.GetService<ITrayNavigationService>(),
            sp.GetService<IMainWindowService>()));
    }

    partial void RegisterViewFactory(IServiceCollection services);

    private sealed class HeadlessHotkeySettingsViewFactory(IServiceProvider services) : IHotkeySettingsViewFactory
    {
        public object CreateView() => services.GetRequiredService<HotkeySettingsViewModel>();
    }
}
