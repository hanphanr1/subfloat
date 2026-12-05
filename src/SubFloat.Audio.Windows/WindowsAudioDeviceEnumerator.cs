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
        backend.EnumerateDevices(flow);

    public AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow) =>
        backend.GetDefaultDevice(flow);

    public AudioDeviceInfo? GetDevice(string deviceId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        return backend.GetDevice(deviceId);
    }
}
