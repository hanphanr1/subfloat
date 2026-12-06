using System.Diagnostics;
using SubFloat.Audio.Windows.Process;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>Queries the live Windows OS build for WASAPI per-application process loopback support.</summary>
public sealed class WindowsAudioCapabilityProvider : IAudioCapabilityProvider
{
    public ProcessLoopbackCapability GetProcessLoopbackCapability() =>
        ProcessLoopbackCapabilities.Current;
}

/// <summary>Opens Windows Sound or Microphone Privacy settings via shell URI (no elevation, never throws).</summary>
public sealed class WindowsSystemSettingsLauncher : ISystemSettingsLauncher
{
    public bool TryOpenSoundSettings() => TryLaunch("ms-settings:sound");

    public bool TryOpenMicrophonePrivacySettings() => TryLaunch("ms-settings:privacy-microphone");

    private static bool TryLaunch(string settingsUri)
    {
        try
        {
            using Process? proc = Process.Start(new ProcessStartInfo(settingsUri) { UseShellExecute = true });
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
