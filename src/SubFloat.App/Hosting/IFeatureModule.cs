using Microsoft.Extensions.DependencyInjection;

namespace SubFloat.App.Hosting;

/// <summary>
/// One per feature folder (SPEC §4.8): registers the feature's services and, if it has one, its <see cref="INavPage"/>.
/// Modules are top-level classes with a parameterless constructor; <see cref="FeatureModuleDiscovery"/> finds them by
/// reflection, so adding a feature never edits a shared file.
/// </summary>
/// <remarks>
/// <see cref="ConfigureServices"/> only registers types. It must not load models, open devices, start timers or touch the
/// network: everything heavy is created on demand (SPEC §4.9 RAM-light, AC20).
/// </remarks>
public interface IFeatureModule
{
    void ConfigureServices(IServiceCollection services, AppLaunchContext context);
}
