using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;

namespace SubFloat.App.Features.AudioPreferences;

internal sealed partial class AudioSettingsModule
{
    partial void RegisterWindowsServices(IServiceCollection services)
    {
        services.TryAddSingleton<IWindowsAudioDeviceEnumerator, WindowsAudioDeviceEnumerator>();
        services.TryAddSingleton<IAudioSessionEnumerator, WindowsAudioSessionEnumerator>();
        services.TryAddSingleton<IAudioCapabilityProvider, WindowsAudioCapabilityProvider>();
        services.TryAddSingleton<ISystemSettingsLauncher, WindowsSystemSettingsLauncher>();
        services.AddSingleton<IAudioSettingsViewFactory, WpfAudioSettingsViewFactory>();
    }

    private sealed class WpfAudioSettingsViewFactory(IServiceProvider services) : IAudioSettingsViewFactory
    {
        public object CreateView() => new AudioSettingsView(services.GetRequiredService<AudioSettingsViewModel>());
    }
}
