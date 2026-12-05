namespace SubFloat.Audio.Windows;

/// <summary>Enumerates active Windows Core Audio render and capture endpoints.</summary>
public interface IWindowsAudioDeviceEnumerator
{
    IReadOnlyList<AudioDeviceInfo> EnumerateDevices(AudioDeviceFlow flow);

    AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow);

    AudioDeviceInfo? GetDevice(string deviceId);
}

/// <summary>Packet-level flags reported by Windows WASAPI capture buffers.</summary>
[Flags]
internal enum AudioPacketFlags
{
    None = 0,
    Silent = 1 << 0,
    DataDiscontinuity = 1 << 1,
    TimestampError = 1 << 2,
}

/// <summary>
/// Synchronous packet delivery callback from a capture client. The <paramref name="data"/> span aliases a
/// producer-owned buffer and is only valid until the callback returns. <paramref name="captureTimestampTicks"/>
/// is the WASAPI QPC capture start timestamp in 100-ns ticks (0 when unavailable).
/// </summary>
internal delegate void AudioPacketHandler(
    ReadOnlySpan<byte> data,
    AudioPacketFlags flags = AudioPacketFlags.None,
    long captureTimestampTicks = 0);

/// <summary>Thin testable interface over a single WASAPI capture stream (loopback or microphone).</summary>
internal interface IAudioCaptureClient : IDisposable
{
    string DeviceId { get; }

    CaptureWaveFormat Format { get; }

    event AudioPacketHandler? DataAvailable;

    event Action<Exception?>? CaptureStopped;

    void StartCapture();

    void StopCapture();
}

/// <summary>Thin testable interface over Windows Core Audio endpoint change notifications.</summary>
internal interface IAudioDeviceNotificationSource : IDisposable
{
    event Action<AudioDeviceFlow, string?>? DefaultDeviceChanged;

    event Action<string>? DeviceRemoved;

    event Action<string, bool>? DeviceAvailabilityChanged;
}

/// <summary>Factory and endpoint query surface isolating COM/NAudio calls behind testable interfaces.</summary>
internal interface IAudioCaptureBackend
{
    IReadOnlyList<AudioDeviceInfo> EnumerateDevices(AudioDeviceFlow flow);

    AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow);

    AudioDeviceInfo? GetDevice(string deviceId);

    IAudioCaptureClient OpenLoopback(string? deviceId = null);

    IAudioCaptureClient OpenMicrophone(string? deviceId = null);

    IAudioDeviceNotificationSource CreateNotificationSource();
}
