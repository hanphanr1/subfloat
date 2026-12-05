namespace SubFloat.Audio.Windows;

/// <summary>Captures Windows microphone audio via WASAPI and outputs 16 kHz mono float32 frames.</summary>
public sealed class MicrophoneAudioSource : WindowsAudioSourceBase
{
    public MicrophoneAudioSource(
        string? deviceId = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null)
        : this(NaudioCaptureBackend.Instance, deviceId, timeProvider, options)
    {
    }

    internal MicrophoneAudioSource(
        IAudioCaptureBackend backend,
        string? deviceId = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null)
        : base(backend, AudioDeviceFlow.Capture, deviceId, timeProvider, options)
    {
    }
}
