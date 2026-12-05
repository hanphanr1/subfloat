namespace SubFloat.Audio.Windows.Process;

/// <summary>
/// Thrown when per-application process loopback capture is started on an OS build older than
/// Windows 10 version 2004 (build 19041), on a non-Windows platform, or when the Windows audio
/// engine rejects process-loopback activation as unsupported.
/// </summary>
public sealed class ProcessLoopbackUnsupportedException : WindowsAudioException
{
    public ProcessLoopbackUnsupportedException(
        ProcessLoopbackCapability capability,
        string? fixText = null,
        Exception? innerException = null)
        : base(
            WindowsAudioErrorKind.DeviceFailure,
            capability?.UnsupportedReason
                ?? $"Per-application audio capture requires Windows 10 version 2004 (build {ProcessLoopbackCapabilities.MinimumSupportedBuild}) or later.",
            innerException)
    {
        ArgumentNullException.ThrowIfNull(capability);
        Capability = capability;
        FixText = string.IsNullOrWhiteSpace(fixText)
            ? ProcessLoopbackCapabilities.UnsupportedFixText
            : fixText;
    }

    public ProcessLoopbackCapability Capability { get; }

    /// <summary>Actionable fallback guidance for users on older Windows builds.</summary>
    public string FixText { get; }
}

/// <summary>
/// Thrown when per-application process loopback capture cannot attach to an elevated (administrator)
/// or protected target process from a standard-privilege SubFloat instance.
/// </summary>
public sealed class ElevatedProcessCaptureException : WindowsAudioException
{
    public const string DefaultFixText =
        "Switch the audio source to System audio to capture elevated applications, or restart the target application without administrator privileges.";

    public ElevatedProcessCaptureException(
        int processId,
        string? processName = null,
        string? message = null,
        string? fixText = null,
        Exception? innerException = null,
        int? hResult = null)
        : base(
            WindowsAudioErrorKind.AccessDenied,
            string.IsNullOrWhiteSpace(message)
                ? BuildDefaultMessage(processId, processName)
                : message,
            innerException,
            hResult ?? WindowsAudioErrorMapper.EAccessDenied)
    {
        ProcessId = processId;
        ProcessName = string.IsNullOrWhiteSpace(processName) ? null : processName.Trim();
        FixText = string.IsNullOrWhiteSpace(fixText) ? DefaultFixText : fixText;
    }

    public int ProcessId { get; }

    public string? ProcessName { get; }

    /// <summary>Actionable user-facing recovery guidance for elevated target capture errors.</summary>
    public string FixText { get; }

    private static string BuildDefaultMessage(int processId, string? processName)
    {
        string target = string.IsNullOrWhiteSpace(processName)
            ? $"PID {processId}"
            : $"'{processName.Trim()}' (PID {processId})";
        return $"Cannot capture audio from {target} because the target process requires elevated permissions.";
    }
}
