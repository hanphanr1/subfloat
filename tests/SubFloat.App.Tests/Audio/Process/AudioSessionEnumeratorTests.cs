using SubFloat.Audio.Windows.Process;
using Xunit;

namespace SubFloat.App.Tests.Audio.Process;

public sealed class AudioSessionEnumeratorTests
{
    [Fact]
    public void Maps_fake_sessions_with_pid_name_window_title_and_deterministic_sort()
    {
        var provider = new FakeProcessAudioSessionProvider();
        provider.AddRawSession(300, AudioSessionActivityState.Inactive, sessionDisplayName: "Idle Player");
        provider.AddRawSession(200, AudioSessionActivityState.Active, sessionDisplayName: "Session B");
        provider.AddRawSession(100, AudioSessionActivityState.Active, sessionDisplayName: "Session A");

        provider.SetProcessMetadata(300, "zplayer.exe", "Late Night Stream");
        provider.SetProcessMetadata(200, "beta-browser", "Video Lesson - Tab 2");
        provider.SetProcessMetadata(100, "alpha-player.exe", "Lecture 01");

        var enumerator = new WindowsAudioSessionEnumerator(provider, currentProcessId: 9999);

        IReadOnlyList<AudioSessionInfo> sessions = enumerator.EnumerateSessions();

        Assert.Equal(3, sessions.Count);

        // Active sessions first, sorted by ProcessName (case-insensitive).
        Assert.Equal(100, sessions[0].ProcessId);
        Assert.Equal("alpha-player", sessions[0].ProcessName);
        Assert.Equal("Lecture 01", sessions[0].WindowTitle);
        Assert.Equal("Lecture 01", sessions[0].DisplayName);
        Assert.True(sessions[0].IsActive);
        Assert.False(sessions[0].IsElevated);

        Assert.Equal(200, sessions[1].ProcessId);
        Assert.Equal("beta-browser", sessions[1].ProcessName);
        Assert.Equal("Video Lesson - Tab 2", sessions[1].WindowTitle);
        Assert.True(sessions[1].IsActive);

        // Inactive sessions after active ones.
        Assert.Equal(300, sessions[2].ProcessId);
        Assert.Equal("zplayer", sessions[2].ProcessName);
        Assert.Equal("Late Night Stream", sessions[2].WindowTitle);
        Assert.False(sessions[2].IsActive);
    }

    [Fact]
    public void Own_process_is_strictly_excluded_from_picker()
    {
        const int ownPid = 7777;
        var provider = new FakeProcessAudioSessionProvider();
        provider.AddRawSession(ownPid, AudioSessionActivityState.Active, sessionDisplayName: "SubFloat");
        provider.AddRawSession(ownPid, AudioSessionActivityState.Inactive, sessionDisplayName: "SubFloat Secondary");
        provider.AddRawSession(4242, AudioSessionActivityState.Active, sessionDisplayName: "Media Player");

        provider.SetProcessMetadata(ownPid, "SubFloat", "SubFloat");
        provider.SetProcessMetadata(4242, "media-player", "Documentary");

        var enumerator = new WindowsAudioSessionEnumerator(provider, currentProcessId: ownPid);

        IReadOnlyList<AudioSessionInfo> sessions = enumerator.EnumerateSessions();

        AudioSessionInfo only = Assert.Single(sessions);
        Assert.Equal(4242, only.ProcessId);
        Assert.DoesNotContain(sessions, s => s.ProcessId == ownPid);
        // Must not even open a process handle for our own PID.
        Assert.Equal(0, provider.GetMetadataQueryCount(ownPid));
    }

    [Fact]
    public void System_sounds_pid_zero_expired_and_exited_processes_are_excluded()
    {
        var provider = new FakeProcessAudioSessionProvider();
        provider.AddRawSession(0, AudioSessionActivityState.Active, sessionDisplayName: "System Sounds", isSystemSounds: true);
        provider.AddRawSession(-5, AudioSessionActivityState.Active);
        provider.AddRawSession(101, AudioSessionActivityState.Active, sessionDisplayName: "System", isSystemSounds: true);
        provider.AddRawSession(102, AudioSessionActivityState.Expired, sessionDisplayName: "Old App");
        provider.AddRawSession(103, AudioSessionActivityState.Active, sessionDisplayName: "Already Dead");
        provider.AddRawSession(104, AudioSessionActivityState.Active, sessionDisplayName: "Live App");

        provider.SetProcessMetadata(101, "audiodg", "");
        provider.SetProcessMetadata(102, "expired-app", "Expired Window");
        provider.SetProcessMetadata(103, null, null, exists: false);
        provider.SetProcessMetadata(104, "live-app", "Live Window");

        var enumerator = new WindowsAudioSessionEnumerator(provider, currentProcessId: 9999);

        IReadOnlyList<AudioSessionInfo> sessions = enumerator.EnumerateSessions();

        AudioSessionInfo only = Assert.Single(sessions);
        Assert.Equal(104, only.ProcessId);
        Assert.Equal("live-app", only.ProcessName);
        Assert.Equal(0, provider.GetMetadataQueryCount(101));
        Assert.Equal(0, provider.GetMetadataQueryCount(102));
    }

    [Fact]
    public void Duplicate_sessions_for_same_process_are_merged_and_queried_once()
    {
        var provider = new FakeProcessAudioSessionProvider();
        provider.AddRawSession(555, AudioSessionActivityState.Inactive, sessionDisplayName: "@%SystemRoot%\\System32\\AudioSrv.Dll,-202");
        provider.AddRawSession(555, AudioSessionActivityState.Active, sessionDisplayName: "Podcast Channel");
        provider.AddRawSession(555, AudioSessionActivityState.Inactive, sessionDisplayName: "");

        provider.SetProcessMetadata(555, "podcast-app", "");

        var enumerator = new WindowsAudioSessionEnumerator(provider, currentProcessId: 9999);

        IReadOnlyList<AudioSessionInfo> sessions = enumerator.EnumerateSessions();

        AudioSessionInfo merged = Assert.Single(sessions);
        Assert.Equal(555, merged.ProcessId);
        Assert.Equal("podcast-app", merged.ProcessName);
        // Falls back to non-resource session display name when main window title is empty.
        Assert.Equal("Podcast Channel", merged.WindowTitle);
        Assert.True(merged.IsActive);
        Assert.Equal(1, provider.GetMetadataQueryCount(555));
    }

    [Fact]
    public void Windows_resource_session_names_are_ignored_and_display_name_falls_back_to_process_name()
    {
        var provider = new FakeProcessAudioSessionProvider();
        provider.AddRawSession(601, AudioSessionActivityState.Active, sessionDisplayName: "@%SystemRoot%\\System32\\AudioSrv.Dll,-202");
        provider.SetProcessMetadata(601, "radio-client", "   ");

        var enumerator = new WindowsAudioSessionEnumerator(provider, currentProcessId: 9999);

        AudioSessionInfo session = Assert.Single(enumerator.EnumerateSessions());
        Assert.Equal("radio-client", session.ProcessName);
        Assert.Equal(string.Empty, session.WindowTitle);
        Assert.Equal("radio-client", session.DisplayName);
    }

    [Fact]
    public void Elevated_or_access_denied_process_is_surfaced_safely_with_elevated_flag()
    {
        var provider = new FakeProcessAudioSessionProvider();
        provider.AddRawSession(808, AudioSessionActivityState.Active, sessionDisplayName: "Admin Studio");
        provider.SetProcessMetadata(
            808,
            processName: null,
            windowTitle: null,
            exists: true,
            isElevated: true,
            accessDenied: true);

        provider.AddRawSession(809, AudioSessionActivityState.Active, sessionDisplayName: "@%SystemRoot%\\res.dll,-1");
        provider.SetProcessMetadata(
            809,
            processName: null,
            windowTitle: null,
            exists: true,
            isElevated: true,
            accessDenied: true);

        var enumerator = new WindowsAudioSessionEnumerator(provider, currentProcessId: 9999);

        IReadOnlyList<AudioSessionInfo> sessions = enumerator.EnumerateSessions();

        Assert.Equal(2, sessions.Count);
        Assert.All(sessions, s => Assert.True(s.IsElevated));

        AudioSessionInfo named = Assert.Single(sessions, s => s.ProcessId == 808);
        Assert.Equal("Admin Studio", named.ProcessName);

        AudioSessionInfo unnamed = Assert.Single(sessions, s => s.ProcessId == 809);
        Assert.Equal("Process 809", unnamed.ProcessName);
        Assert.Equal(string.Empty, unnamed.WindowTitle);
    }

    [Fact]
    public void FindSession_matches_pid_with_name_guard_and_falls_back_to_process_name()
    {
        var provider = new FakeProcessAudioSessionProvider();
        provider.AddRawSession(100, AudioSessionActivityState.Inactive);
        provider.AddRawSession(200, AudioSessionActivityState.Active);
        provider.AddRawSession(300, AudioSessionActivityState.Active);

        provider.SetProcessMetadata(100, "viewer", "Old Tab");
        provider.SetProcessMetadata(200, "viewer", "Active Tab");
        provider.SetProcessMetadata(300, "other-app", "Recycled Pid App");

        var enumerator = new WindowsAudioSessionEnumerator(provider, currentProcessId: 9999);

        // Exact PID + matching name wins even if inactive.
        AudioSessionInfo? byPid = enumerator.FindSession(preferredProcessId: 100, preferredProcessName: "viewer");
        Assert.NotNull(byPid);
        Assert.Equal(100, byPid.ProcessId);

        // Recycled PID with a different process name must not match the wrong app; falls back to active name match.
        AudioSessionInfo? recycled = enumerator.FindSession(preferredProcessId: 300, preferredProcessName: "viewer.exe");
        Assert.NotNull(recycled);
        Assert.Equal(200, recycled.ProcessId);

        // Name-only match picks the active instance.
        AudioSessionInfo? byName = enumerator.FindSession(preferredProcessId: null, preferredProcessName: "VIEWER");
        Assert.NotNull(byName);
        Assert.Equal(200, byName.ProcessId);

        // Unknown target returns null.
        Assert.Null(enumerator.FindSession(preferredProcessId: 999, preferredProcessName: "missing"));
    }

    [Fact]
    public void AudioSessionInfo_contract_is_icon_free()
    {
        var properties = typeof(AudioSessionInfo).GetProperties();
        Assert.DoesNotContain(properties, p => p.Name.Contains("Icon", StringComparison.OrdinalIgnoreCase));
    }
}
