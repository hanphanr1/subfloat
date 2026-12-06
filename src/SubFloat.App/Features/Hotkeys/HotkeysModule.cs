using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Hosting;

namespace SubFloat.App.Features.Hotkeys;

/// <summary>
/// Registers global hotkey services through <see cref="IFeatureModule"/> discovery.
/// Construction is lazy and creates no Win32 window until the WPF shell starts.
/// </summary>
internal sealed class HotkeysModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.AddSingleton<IHotkeyBackend>(_ => new Win32HotkeyBackend());
        services.AddSingleton<IGlobalHotkeyService>(sp => new GlobalHotkeyService(
            sp.GetRequiredService<IHotkeyBackend>(),
            ownsBackend: false,
            sp.GetService<ILogger<GlobalHotkeyService>>()));
        services.AddSingleton<IHotkeyCommandTarget>(sp => new AppControllerHotkeyTarget(
            sp.GetRequiredService<AppController>()));
        services.AddSingleton(sp => new HotkeyCommandDispatcher(
            sp.GetRequiredService<IGlobalHotkeyService>(),
            sp.GetRequiredService<IHotkeyCommandTarget>(),
            sp.GetService<ILogger<HotkeyCommandDispatcher>>()));
        services.AddHostedService<HotkeysHostedService>();
    }
}
