using System.Diagnostics;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.App.Tests.Audio.Process;

/// <summary>
/// Real Windows Core Audio session and process-loopback smoke tests. Each test skips cleanly when
/// the host OS build is unsupported or exposes no active render endpoint (for example hosted CI
/// runners without audio devices).
/// </summary>
[Trait("Category", "AudioDevice")]
public sealed class ProcessAudioDeviceIntegrationTests
{
    [Fact]
    public void Session_enumerator_lists_sessions_and_excludes_current_process()
    {
        var enumerator = new WindowsAudioSessionEnumerator();
        IReadOnlyList<AudioSessionInfo> sessions;
        try
        {
            sessions = enumerator.EnumerateSessions();
        }
        catch (WindowsAudioException ex) when (IsAudioServiceOrEndpointUnavailable(ex))
        {
            Assert.Skip($"Windows Audio session enumeration unavailable on this runner: {ex.Message}");
            return;
        }

        int ownPid = Environment.ProcessId;
        Assert.DoesNotContain(sessions, session => session.ProcessId == ownPid);
        Assert.All(sessions, session =>
        {
            Assert.True(session.ProcessId > 0);
            Assert.False(string.IsNullOrWhiteSpace(session.ProcessName));
        });
    }

    [Fact]
    public async Task Process_loopback_opens_delivers_frames_and_transitions_to_SourceEnded_on_exit()
    {
        ProcessLoopbackCapability capability = ProcessLoopbackCapabilities.Current;
        if (!capability.IsSupported)
        {
            Assert.Skip($"Process loopback unsupported on this runner: {capability.UnsupportedReason}");
            return;
        }

        var deviceEnumerator = new WindowsAudioDeviceEnumerator();
        AudioDeviceInfo? defaultRender;
        try
        {
            defaultRender = deviceEnumerator.GetDefaultDevice(AudioDeviceFlow.Render);
        }
        catch (WindowsAudioException ex) when (IsAudioServiceOrEndpointUnavailable(ex))
        {
            Assert.Skip($"Windows Audio render endpoint query unavailable on this runner: {ex.Message}");
            return;
        }

        if (defaultRender is null)
        {
            Assert.Skip("No active Windows render audio endpoint is available on this machine.");
            return;
        }

        using var child = System.Diagnostics.Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = "/c more",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        });

        if (child is null)
        {
            Assert.Skip("Could not start a dummy child process for process loopback smoke test.");
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            await using var source = new ProcessAudioSource(child.Id, child.ProcessName);
            await using var enumerator = source.ReadFramesAsync(timeoutCts.Token).GetAsyncEnumerator(timeoutCts.Token);

            bool receivedFirstFrame;
            try
            {
                receivedFirstFrame = await enumerator.MoveNextAsync();
            }
            catch (WindowsAudioException ex) when (IsAudioServiceOrEndpointUnavailable(ex))
            {
                Assert.Skip($"Process loopback audio service or endpoint unavailable on this runner: {ex.Message}");
                return;
            }

            Assert.True(receivedFirstFrame, "ProcessAudioSource completed before target process exited.");
            Assert.Equal(AudioFormat.Caption, enumerator.Current.Format);
            Assert.Equal(AudioFormat.CaptionFrameSize, enumerator.Current.FrameCount);
            Assert.Equal(0, enumerator.Current.StartSample);

            // Terminate the child process cleanly and verify ProcessAudioSource transitions to SourceEnded.
            child.StandardInput.Close();
            if (!child.WaitForExit(1_000))
            {
                child.Kill(entireProcessTree: true);
            }

            while (await enumerator.MoveNextAsync())
            {
            }

            Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        }
        finally
        {
            try
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
    }

    private static bool IsAudioServiceOrEndpointUnavailable(WindowsAudioException exception) =>
        exception is AudioNoDeviceException
        || exception.HResult is WindowsAudioErrorMapper.ENotFound
            or WindowsAudioErrorMapper.AudclntEServiceNotRunning
            or WindowsAudioErrorMapper.AudclntEEndpointCreateFailed
            or WindowsAudioErrorMapper.AudclntEDeviceInvalidated;
}
