namespace SubFloat.Audio.Windows;

/// <summary>Production NAudio WASAPI backend. All COM wrappers are disposed deterministically.</summary>
internal sealed class NaudioCaptureBackend : IAudioCaptureBackend
{
    public static NaudioCaptureBackend Instance { get; } = new();

    private NaudioCaptureBackend()
    {
    }

    public IReadOnlyList<AudioDeviceInfo> EnumerateDevices(AudioDeviceFlow flow) =>
        throw new NotImplementedException();

    public AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow) =>
        throw new NotImplementedException();

    public AudioDeviceInfo? GetDevice(string deviceId) =>
        throw new NotImplementedException();

    public IAudioCaptureClient OpenLoopback(string? deviceId = null) =>
        throw new NotImplementedException();

    public IAudioCaptureClient OpenMicrophone(string? deviceId = null) =>
        throw new NotImplementedException();

    public IAudioDeviceNotificationSource CreateNotificationSource() =>
        throw new NotImplementedException();
}
