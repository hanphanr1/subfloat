using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Hosting;
using SubFloat.Core.History;

namespace SubFloat.App.Features.History;

/// <summary>
/// Registers the History navigation page, store repository, save-file dialog seam, and tray "History" route.
/// Registration only: zero disk I/O, zero WPF objects, and <see cref="HistoryViewModel"/> is never registered
/// on the root container (constructed per navigation by <see cref="HistoryNavPage"/> and disposed on leave).
/// </summary>
internal sealed class HistoryModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.TryAddSingleton<IHistoryRepository>(sp => new HistoryStoreRepository(
            new HistoryStore(context.Paths.HistoryDirectory, sp.GetRequiredService<TimeProvider>())));
        services.TryAddSingleton<IHistoryExportFileDialog, WpfHistoryExportFileDialog>();
        services.AddSingleton<INavPage, HistoryNavPage>();
        services.AddSingleton<IHostedService, HistoryTrayNavigation>();
    }
}
