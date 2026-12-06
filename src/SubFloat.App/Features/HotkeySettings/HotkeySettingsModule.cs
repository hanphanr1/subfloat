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
/// View models are constructed directly by the page factory (never registered as transient <see cref="IDisposable"/>
/// in the root <see cref="IServiceProvider"/>) so closed pages are collected immediately (SPEC §4.9 RAM-light).
/// </summary>
internal sealed partial class HotkeySettingsModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        RegisterViewFactory(services);
        services.TryAddSingleton<IHotkeySettingsViewFactory, HeadlessHotkeySettingsViewFactory>();
        services.AddSingleton<INavPage, HotkeySettingsNavPage>();
        services.AddSingleton<IHostedService>(sp => new HotkeyTrayNavigationHostedService(
            sp.GetService<ITrayNavigationService>(),
            sp.GetService<IMainWindowService>()));
    }

    internal static HotkeySettingsViewModel CreateViewModel(IServiceProvider sp) => new(
        sp.GetRequiredService<IShellController>(),
        sp.GetRequiredService<IGlobalHotkeyService>(),
        sp.GetRequiredService<Localizer>(),
        sp.GetRequiredService<IUiDispatcher>());

    partial void RegisterViewFactory(IServiceCollection services);

    private sealed class HeadlessHotkeySettingsViewFactory(IServiceProvider services) : IHotkeySettingsViewFactory
    {
        public object CreateView() => CreateViewModel(services);
    }
}
