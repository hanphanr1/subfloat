using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SubFloat.App.Hosting;

namespace SubFloat.App.Features.Overview;

/// <summary>Registers the Overview navigation page and default idle latency readout source.</summary>
internal sealed class OverviewModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton<ILatencyReadoutSource, NullLatencyReadoutSource>();
        services.AddSingleton<INavPage, OverviewNavPage>();
    }
}
