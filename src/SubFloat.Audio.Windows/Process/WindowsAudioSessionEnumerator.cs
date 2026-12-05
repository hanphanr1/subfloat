namespace SubFloat.Audio.Windows.Process;

/// <summary>
/// Enumerates Windows application audio sessions as icon-free <see cref="AudioSessionInfo"/> snapshots.
/// Excludes our own process, system sounds, expired sessions, and already-exited processes, deduplicating
/// multiple sessions belonging to the same PID before querying OS process metadata.
/// </summary>
public sealed class WindowsAudioSessionEnumerator : IAudioSessionEnumerator
{
    private readonly IProcessAudioSessionProvider provider;
    private readonly int currentProcessId;

    public WindowsAudioSessionEnumerator()
        : this(NaudioProcessLoopbackBackend.Instance, Environment.ProcessId)
    {
    }

    internal WindowsAudioSessionEnumerator(IProcessAudioSessionProvider provider, int currentProcessId)
    {
        ArgumentNullException.ThrowIfNull(provider);
        this.provider = provider;
        this.currentProcessId = currentProcessId;
    }

    public IReadOnlyList<AudioSessionInfo> EnumerateSessions()
    {
        IReadOnlyList<RawAudioSession> rawSessions = provider.EnumerateRawSessions();
        if (rawSessions.Count == 0)
        {
            return [];
        }

        // Deduplicate by PID before querying process metadata so each live PID is queried at most once.
        var grouped = new Dictionary<int, SessionAggregate>();
        for (int i = 0; i < rawSessions.Count; i++)
        {
            RawAudioSession raw = rawSessions[i];
            if (raw.ProcessId <= 0
                || raw.ProcessId == currentProcessId
                || raw.IsSystemSounds
                || raw.State == AudioSessionActivityState.Expired)
            {
                continue;
            }

            bool isActive = raw.State == AudioSessionActivityState.Active;
            string? cleanSessionName = CleanSessionDisplayName(raw.SessionDisplayName);

            if (grouped.TryGetValue(raw.ProcessId, out SessionAggregate existing))
            {
                grouped[raw.ProcessId] = new SessionAggregate(
                    IsActive: existing.IsActive || isActive,
                    SessionDisplayName: existing.SessionDisplayName ?? cleanSessionName);
            }
            else
            {
                grouped[raw.ProcessId] = new SessionAggregate(isActive, cleanSessionName);
            }
        }

        if (grouped.Count == 0)
        {
            return [];
        }

        var results = new List<AudioSessionInfo>(grouped.Count);
        foreach ((int pid, SessionAggregate aggregate) in grouped)
        {
            ProcessMetadata metadata = provider.QueryProcessMetadata(pid);
            if (!metadata.Exists)
            {
                continue;
            }

            string processName = ResolveProcessName(pid, metadata.ProcessName, aggregate.SessionDisplayName);
            string windowTitle = ResolveWindowTitle(metadata.WindowTitle, aggregate.SessionDisplayName, processName);
            bool isElevated = metadata.IsElevated || metadata.AccessDenied;

            results.Add(new AudioSessionInfo(
                pid,
                processName,
                windowTitle,
                aggregate.IsActive,
                isElevated));
        }

        results.Sort(CompareSessions);
        return results;
    }

    public AudioSessionInfo? FindSession(int? preferredProcessId, string? preferredProcessName) =>
        FindSession(EnumerateSessions(), preferredProcessId, preferredProcessName);

    /// <summary>
    /// Matches a previously selected target against an enumerated session list: checks exact PID first
    /// (guarded by process name when provided to avoid recycled-PID mismatches), then falls back to
    /// case-insensitive process-name matching preferring active sessions.
    /// </summary>
    public static AudioSessionInfo? FindSession(
        IReadOnlyList<AudioSessionInfo> sessions,
        int? preferredProcessId,
        string? preferredProcessName)
    {
        ArgumentNullException.ThrowIfNull(sessions);

        string? normalizedPreferredName = NormalizeProcessName(preferredProcessName);

        if (preferredProcessId is > 0)
        {
            for (int i = 0; i < sessions.Count; i++)
            {
                AudioSessionInfo candidate = sessions[i];
                if (candidate.ProcessId != preferredProcessId.Value)
                {
                    continue;
                }

                if (normalizedPreferredName is null
                    || string.Equals(candidate.ProcessName, normalizedPreferredName, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }

        if (normalizedPreferredName is null)
        {
            return null;
        }

        AudioSessionInfo? inactiveFallback = null;
        for (int i = 0; i < sessions.Count; i++)
        {
            AudioSessionInfo candidate = sessions[i];
            if (!string.Equals(candidate.ProcessName, normalizedPreferredName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (candidate.IsActive)
            {
                return candidate;
            }

            inactiveFallback ??= candidate;
        }

        return inactiveFallback;
    }

    private static string ResolveProcessName(int pid, string? metadataProcessName, string? sessionDisplayName)
    {
        string? normalized = NormalizeProcessName(metadataProcessName);
        if (normalized is not null)
        {
            return normalized;
        }

        if (!string.IsNullOrWhiteSpace(sessionDisplayName))
        {
            return sessionDisplayName;
        }

        return $"Process {pid}";
    }

    private static string ResolveWindowTitle(
        string? metadataWindowTitle,
        string? sessionDisplayName,
        string processName)
    {
        if (!string.IsNullOrWhiteSpace(metadataWindowTitle))
        {
            return metadataWindowTitle.Trim();
        }

        if (!string.IsNullOrWhiteSpace(sessionDisplayName)
            && !string.Equals(sessionDisplayName, processName, StringComparison.OrdinalIgnoreCase))
        {
            return sessionDisplayName;
        }

        return string.Empty;
    }

    private static string? CleanSessionDisplayName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        string trimmed = rawName.Trim();
        // Windows Core Audio frequently reports indirect MUI resource strings such as
        // "@%SystemRoot%\System32\AudioSrv.Dll,-202"; never expose raw resource paths in the picker.
        if (trimmed.StartsWith('@'))
        {
            return null;
        }

        return trimmed;
    }

    private static string? NormalizeProcessName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return null;
        }

        string trimmed = rawName.Trim();
        if (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
        {
            trimmed = trimmed[..^4].TrimEnd();
        }

        return trimmed.Length == 0 ? null : trimmed;
    }

    private static int CompareSessions(AudioSessionInfo left, AudioSessionInfo right)
    {
        int activeComparison = right.IsActive.CompareTo(left.IsActive);
        if (activeComparison != 0)
        {
            return activeComparison;
        }

        int nameComparison = StringComparer.OrdinalIgnoreCase.Compare(left.ProcessName, right.ProcessName);
        if (nameComparison != 0)
        {
            return nameComparison;
        }

        int titleComparison = StringComparer.OrdinalIgnoreCase.Compare(left.WindowTitle, right.WindowTitle);
        if (titleComparison != 0)
        {
            return titleComparison;
        }

        return left.ProcessId.CompareTo(right.ProcessId);
    }

    private readonly record struct SessionAggregate(bool IsActive, string? SessionDisplayName);
}
