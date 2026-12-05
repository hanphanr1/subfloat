namespace SubFloat.Audio.Windows;

/// <summary>Enumerates active Windows Core Audio playback and recording devices without retaining COM wrappers.</summary>
public sealed class WindowsAudioDeviceEnumerator : IWindowsAudioDeviceEnumerator
{
    private readonly IAudioCaptureBackend backend;

    public WindowsAudioDeviceEnumerator()
        : this(NaudioCaptureBackend.Instance)
    {
    }

    internal WindowsAudioDeviceEnumerator(IAudioCaptureBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        this.backend = backend;
    }

    public IReadOnlyList<AudioDeviceInfo> EnumerateDevices(AudioDeviceFlow flow) =>
        throw new NotImplementedException();

    public AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow) =>
        throw new NotImplementedException();

    public AudioDeviceInfo? GetDevice(string deviceId) =>
        throw new NotImplementedException();
}
