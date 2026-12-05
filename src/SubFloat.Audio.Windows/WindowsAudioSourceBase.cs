using SubFloat.Core.Audio;

namespace SubFloat.Audio.Windows;

/// <summary>Shared base for Windows WASAPI loopback and microphone <see cref="IAudioSource"/> implementations.</summary>
public abstract class WindowsAudioSourceBase : IAudioSource
{
    private protected WindowsAudioSourceBase(
        IAudioCaptureBackend backend,
        AudioDeviceFlow flow,
        string? deviceId,
        TimeProvider? timeProvider,
        WindowsAudioSourceOptions? options)
    {
        ArgumentNullException.ThrowIfNull(backend);
        Options = options ?? new WindowsAudioSourceOptions();
        Options.Validate();
        Backend = backend;
        Flow = flow;
        RequestedDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
        TimeProvider = timeProvider ?? TimeProvider.System;
    }

    private protected IAudioCaptureBackend Backend { get; }

    private protected TimeProvider TimeProvider { get; }

    public AudioDeviceFlow Flow { get; }

    public string? RequestedDeviceId { get; }

    public WindowsAudioSourceOptions Options { get; }

    public virtual string? ActiveDeviceId => null;

    public virtual WindowsAudioSourceState State => WindowsAudioSourceState.Idle;

    public virtual long DroppedPackets => 0;

    public virtual long SynthesizedSilenceFrames => 0;

    public virtual int DeviceSwitchCount => 0;

#pragma warning disable CS0067 // Implemented in the capture engine commit.
    public event Action<WindowsAudioSourceState>? StateChanged;
#pragma warning restore CS0067

    public virtual IAsyncEnumerable<AudioFrame> ReadFramesAsync(CancellationToken cancellationToken = default) =>
        throw new NotImplementedException();

    public virtual ValueTask DisposeAsync() => throw new NotImplementedException();
}
