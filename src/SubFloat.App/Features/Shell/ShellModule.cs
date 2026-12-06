using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Controller;
using SubFloat.App.Hosting;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.Shell;

/// <summary>
/// Registers the main window shell services. Registration only: zero WPF windows are created until
/// <see cref="IMainWindowService.Show"/> is invoked (SPEC §4.9 RAM-light, AC20).
/// </summary>
internal sealed class ShellModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton<IUiDispatcher, WpfUiDispatcher>();
        services.TryAddSingleton<IAppShutdownHook, WpfAppShutdownHook>();
        services.TryAddSingleton<IThemeApplier, WpfThemeApplier>();
        services.TryAddSingleton<IClipboardService, WpfClipboardService>();
        services.TryAddSingleton<IShellController>(sp => new AppControllerAdapter(sp.GetRequiredService<AppController>()));
        services.AddSingleton<ShellNavigationRouter>();
        services.AddSingleton<IShellNavigator>(sp => sp.GetRequiredService<ShellNavigationRouter>());

        // The view model attaches itself to the router on construction, so fix actions are navigable as soon as the
        // shell is resolved (before or without MainWindowCoordinator). The coordinator re-attaches itself on top when
        // created and both detach on dispose (ShellNavigationRouter.Detach only clears the matching target).
        services.AddSingleton(sp => new ShellViewModel(
            sp.GetRequiredService<NavPageCatalog>(),
            sp.GetRequiredService<Localizer>(),
            sp.GetRequiredService<IShellController>(),
            sp.GetRequiredService<IThemeApplier>(),
            sp.GetRequiredService<IUiDispatcher>(),
            WpfContentDisposer.DisposeContent,
            sp.GetRequiredService<ShellNavigationRouter>()));

        services.AddSingleton(sp => new MainWindowCoordinator(
            sp.GetRequiredService<ShellViewModel>(),
            sp.GetRequiredService<IUiDispatcher>(),
            () => new WpfMainWindowHost(new MainWindow(sp.GetRequiredService<ShellViewModel>())),
            sp.GetRequiredService<ShellNavigationRouter>()));

        services.AddSingleton<IMainWindowService>(sp => sp.GetRequiredService<MainWindowCoordinator>());
        services.AddSingleton<IHostedService, ShellHostedService>();
    }
}
