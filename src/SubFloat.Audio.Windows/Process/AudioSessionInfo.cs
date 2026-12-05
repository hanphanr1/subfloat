namespace SubFloat.Audio.Windows.Process;

/// <summary>
/// Icon-free managed snapshot of a Windows application audio session suitable for the session picker.
/// Holds no COM references, Win32 handles, or GDI icon resources.
/// </summary>
public sealed record AudioSessionInfo(
    int ProcessId,
    string ProcessName,
    string WindowTitle,
    bool IsActive,
    bool IsElevated = false)
{
    /// <summary>Best human-readable label for picker display (window title when present, otherwise process name).</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(WindowTitle) ? ProcessName : WindowTitle;
}

/// <summary>Enumerates active and inactive Windows application audio sessions for the application picker.</summary>
public interface IAudioSessionEnumerator
{
    IReadOnlyList<AudioSessionInfo> EnumerateSessions();

    AudioSessionInfo? FindSession(int? preferredProcessId, string? preferredProcessName);
}
