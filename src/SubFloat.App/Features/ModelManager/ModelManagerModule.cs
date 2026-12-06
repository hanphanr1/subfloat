using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Setup;
using SubFloat.App.Features.Shell;
using SubFloat.App.Hosting;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.ModelManager;

/// <summary>
/// Registers the Model Manager page (<see cref="ModelManagerNavPage"/>, Order 50) and shared transfer/link services.
/// Registration only: no UI elements or network connections are created until opened (SPEC §4.9, AC20).
/// </summary>
internal sealed class ModelManagerModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton<IModelTransferService>(sp => new RuntimeModelTransferService(
            sp.GetRequiredService<ModelStore>(),
            sp.GetRequiredService<IModelInventory>()));
        services.TryAddSingleton<IModelLinkOpener, ShellModelLinkOpener>();

        services.AddSingleton<INavPage>(sp => new ModelManagerNavPage(
            sp.GetRequiredService<ModelCatalog>(),
            sp.GetRequiredService<IModelTransferService>(),
            sp.GetRequiredService<IShellController>(),
            sp.GetRequiredService<Localizer>(),
            sp.GetRequiredService<IModelLinkOpener>(),
            sp.GetRequiredService<IUiDispatcher>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetService<ISetupWindowService>()));
    }
}
