namespace SubFloat.Audio.Windows.Process;

/// <summary>Lifecycle and target state of a Windows per-application <see cref="ProcessAudioSource"/>.</summary>
public enum ProcessAudioSourceState
{
    /// <summary>Created or stopped; no capture client, process handle, or timer is active.</summary>
    Idle,

    /// <summary>Actively capturing audio from the target process tree (including child processes).</summary>
    Running,

    /// <summary>The target process exited; remaining audio was drained and the stream ended cleanly.</summary>
    SourceEnded,

    /// <summary>The host OS build or audio engine does not support process loopback capture (requires Windows 10 version 2004 / build 19041+).</summary>
    Unsupported,

    /// <summary>Capture was refused because the target process runs with elevated/protected permissions.</summary>
    ElevatedTarget,

    /// <summary>An unexpected WASAPI or format failure stopped capture.</summary>
    Error,

    /// <summary>Disposed; strictly terminal and cannot be started again.</summary>
    Disposed,
}

/// <summary>Typed creation outcome returned by <see cref="ProcessAudioSource.TryCreate(int, string?, TimeProvider?, WindowsAudioSourceOptions?)"/>.</summary>
public enum ProcessAudioSourceCreationStatus
{
    /// <summary>The OS build supports process loopback and a <see cref="ProcessAudioSource"/> was created.</summary>
    Created,

    /// <summary>The OS build does not support process loopback; inspect <see cref="ProcessAudioSourceCreationResult.Capability"/>.</summary>
    Unsupported,
}

/// <summary>Typed result for creating a <see cref="ProcessAudioSource"/> with upfront OS build capability gating.</summary>
public sealed record ProcessAudioSourceCreationResult(
    ProcessAudioSourceCreationStatus Status,
    ProcessAudioSource? Source,
    ProcessLoopbackCapability Capability)
{
    public bool IsSupported => Status == ProcessAudioSourceCreationStatus.Created;
}
