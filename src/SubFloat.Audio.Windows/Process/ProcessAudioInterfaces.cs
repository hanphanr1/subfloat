namespace SubFloat.Audio.Windows.Process;

/// <summary>Managed projection of NAudio's <c>AudioSessionState</c>.</summary>
internal enum AudioSessionActivityState
{
    Inactive,
    Active,
    Expired,
}

/// <summary>Raw audio session metadata extracted from a Core Audio render endpoint before filtering or enrichment.</summary>
internal sealed record RawAudioSession(
    int ProcessId,
    string? SessionDisplayName,
    AudioSessionActivityState State,
    bool IsSystemSounds);

/// <summary>OS process metadata snapshot collected without retaining any native process handle.</summary>
internal sealed record ProcessMetadata(
    int ProcessId,
    bool Exists,
    string? ProcessName,
    string? WindowTitle,
    bool IsElevated,
    bool AccessDenied);

/// <summary>Isolates COM audio-session enumeration and Win32 process metadata queries behind a testable seam.</summary>
internal interface IProcessAudioSessionProvider
{
    IReadOnlyList<RawAudioSession> EnumerateRawSessions();

    ProcessMetadata QueryProcessMetadata(int processId);
}

/// <summary>Outcome of attempting to attach an event-driven OS exit watcher to a target process.</summary>
internal enum ProcessWatchAttachStatus
{
    /// <summary>Watcher attached to a live target process; <see cref="ProcessWatchAttachResult.Monitor"/> must be disposed.</summary>
    Attached,

    /// <summary>Target process does not exist or has already exited; no native handle was retained.</summary>
    AlreadyExited,

    /// <summary>OS denied access to the target process (elevated or protected process); no native handle was retained.</summary>
    AccessDenied,
}

internal readonly record struct ProcessWatchAttachResult(
    ProcessWatchAttachStatus Status,
    IProcessExitMonitor? Monitor)
{
    public static ProcessWatchAttachResult Attached(IProcessExitMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        return new ProcessWatchAttachResult(ProcessWatchAttachStatus.Attached, monitor);
    }

    public static ProcessWatchAttachResult AlreadyExited() =>
        new(ProcessWatchAttachStatus.AlreadyExited, null);

    public static ProcessWatchAttachResult AccessDenied() =>
        new(ProcessWatchAttachStatus.AccessDenied, null);
}

/// <summary>Event-driven monitor over a single target process exit handle; must be disposed to release its handle.</summary>
internal interface IProcessExitMonitor : IDisposable
{
    bool HasExited { get; }

    event Action? ProcessExited;
}

/// <summary>Factory and OS capability/process-watch surface isolating COM/Win32 calls for <see cref="ProcessAudioSource"/>.</summary>
internal interface IProcessLoopbackBackend
{
    ProcessLoopbackCapability GetCapability();

    ProcessWatchAttachResult TryWatchProcessExit(int processId);

    Task<IAudioCaptureClient> OpenProcessLoopbackAsync(int processId, CancellationToken cancellationToken);
}
