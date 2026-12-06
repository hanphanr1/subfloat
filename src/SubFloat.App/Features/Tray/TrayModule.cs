using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Hotkeys;
using SubFloat.App.Hosting;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.Tray;

/// <summary>Checks Windows per-application loopback capture support (Windows 10 2004+).</summary>
internal sealed class WindowsProcessCaptureAvailability : IProcessCaptureAvailability
{
    public bool IsSupported => ProcessLoopbackCapabilities.Current.IsSupported;
}

/// <summary>
/// Registers system-tray services through <see cref="IFeatureModule"/> discovery.
/// Creates no tray icon or Win32 resources during DI construction or <c>--self-test</c>.
/// </summary>
internal sealed class TrayModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.AddSingleton<ITrayNavigationService>(sp => new TrayNavigationService(
            sp.GetService<ILogger<TrayNavigationService>>()));
        services.AddSingleton<IProcessCaptureAvailability, WindowsProcessCaptureAvailability>();
        services.AddSingleton<ITaskbarThemeSource, WindowsTaskbarThemeSource>();
        services.AddSingleton<ITrayCommandTarget>(sp => new AppControllerTrayCommandTarget(
            sp.GetRequiredService<AppController>()));
        services.AddSingleton(sp => new TrayController(
            sp.GetRequiredService<Localizer>(),
            sp.GetRequiredService<ITrayCommandTarget>(),
            sp.GetRequiredService<IAppShell>(),
            sp.GetRequiredService<ITrayNavigationService>(),
            sp.GetRequiredService<IProcessCaptureAvailability>(),
            sp.GetRequiredService<AppController>(),
            sp.GetService<IGlobalHotkeyService>(),
            initialSettings: null,
            sp.GetService<ILogger<TrayController>>()));
        services.AddHostedService<TrayHostService>();
    }
}
