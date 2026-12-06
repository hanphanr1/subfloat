using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SubFloat.App.Hosting;

namespace SubFloat.App.Features.CaptionPreferences;

/// <summary>Registers the Captions settings navigation page and caption font catalog provider.</summary>
internal sealed class CaptionSettingsModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton<IFontCatalogProvider, WpfFontCatalogProvider>();
        services.AddSingleton<INavPage, CaptionSettingsNavPage>();
    }
}
