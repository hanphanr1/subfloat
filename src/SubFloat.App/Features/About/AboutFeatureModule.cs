using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.About;

/// <summary>
/// Feature module registering the About &amp; Licences page and its lazy-loaded notice services.
/// Performs zero disk I/O, zero WPF creation, and zero network calls during startup.
/// </summary>
public sealed partial class AboutFeatureModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton(static _ => ModelCatalog.LoadDefault());
        services.TryAddSingleton<IThirdPartyNoticesProvider>(
            static _ => new FileThirdPartyNoticesProvider(AppContext.BaseDirectory, searchParentDirectories: false));
        services.TryAddSingleton<IAboutLinkOpener, AboutShellLinkOpener>();

        services.AddTransient(sp => new AboutViewModel(
            context.Version,
            sp.GetRequiredService<ModelCatalog>(),
            sp.GetRequiredService<IThirdPartyNoticesProvider>(),
            sp.GetRequiredService<Localizer>(),
            sp.GetRequiredService<IAboutLinkOpener>()));

        RegisterViewFactory(services);
        services.TryAddSingleton<IAboutViewFactory, HeadlessAboutViewFactory>();
        services.AddSingleton<INavPage, AboutNavPage>();
    }

    partial void RegisterViewFactory(IServiceCollection services);

    private sealed class HeadlessAboutViewFactory(IServiceProvider services) : IAboutViewFactory
    {
        public object CreateView() => services.GetRequiredService<AboutViewModel>();
    }
}
