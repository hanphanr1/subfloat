namespace SubFloat.Audio.Windows;

/// <summary>Captures Windows system playback audio via WASAPI loopback and outputs 16 kHz mono float32 frames.</summary>
public sealed class LoopbackAudioSource : WindowsAudioSourceBase
{
    public LoopbackAudioSource(
        string? deviceId = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null)
        : this(NaudioCaptureBackend.Instance, deviceId, timeProvider, options)
    {
    }

    internal LoopbackAudioSource(
        IAudioCaptureBackend backend,
        string? deviceId = null,
        TimeProvider? timeProvider = null,
        WindowsAudioSourceOptions? options = null)
        : base(backend, AudioDeviceFlow.Render, deviceId, timeProvider, options)
    {
    }
}
