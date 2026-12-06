using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Hosting;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.TranslationPreferences;

/// <summary>
/// Registers the Translation page, the engine-backed connection tester and the tray "Settings" route. Registration
/// only: no network, no secret I/O and no WPF objects until the user opens the page or clicks "Test connection".
/// </summary>
internal sealed class TranslationSettingsModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton<ITranslationConnectionTester>(sp => new EngineConnectionTester(
            sp.GetService<ISecretStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<INavPage, TranslationSettingsNavPage>();
        services.AddSingleton<IHostedService, TranslationTrayNavigation>();
    }
}
