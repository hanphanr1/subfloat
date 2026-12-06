using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.App.Features.Tray;
using SubFloat.App.Hosting;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Localization;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>
/// Registers the Audio settings navigation page (Order 30), audio enumeration services, and tray navigation handler.
/// Registration only: zero COM enumeration or audio streams open until the user visits the page.
/// View models are constructed directly by the page factory (never registered as transient <see cref="IDisposable"/>
/// in the root <see cref="IServiceProvider"/>) so closed pages are collected immediately (SPEC §4.9 RAM-light).
/// </summary>
internal sealed partial class AudioSettingsModule : IFeatureModule
{
    public void ConfigureServices(IServiceCollection services, AppLaunchContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        RegisterWindowsServices(services);

        services.TryAddSingleton<IAudioSettingsViewFactory, HeadlessAudioSettingsViewFactory>();
        services.AddSingleton<INavPage, AudioSettingsNavPage>();
        services.AddSingleton<IHostedService>(sp => new AudioTrayNavigationHostedService(
            sp.GetService<ITrayNavigationService>(),
            sp.GetService<IMainWindowService>()));
    }

    internal static AudioSettingsViewModel CreateViewModel(IServiceProvider sp)
    {
        TimeProvider timeProvider = sp.GetRequiredService<TimeProvider>();
        return new AudioSettingsViewModel(
            sp.GetRequiredService<IShellController>(),
            sp.GetRequiredService<Localizer>(),
            sp.GetRequiredService<IWindowsAudioDeviceEnumerator>(),
            sp.GetRequiredService<IAudioSessionEnumerator>(),
            sp.GetRequiredService<IAudioCapabilityProvider>(),
            new AudioLevelMonitor(sp.GetRequiredService<IAudioSourceFactory>(), timeProvider),
            sp.GetRequiredService<ISystemSettingsLauncher>(),
            sp.GetRequiredService<IUiDispatcher>(),
            timeProvider);
    }

    partial void RegisterWindowsServices(IServiceCollection services);

    private sealed class HeadlessAudioSettingsViewFactory(IServiceProvider services) : IAudioSettingsViewFactory
    {
        public object CreateView() => CreateViewModel(services);
    }
}
