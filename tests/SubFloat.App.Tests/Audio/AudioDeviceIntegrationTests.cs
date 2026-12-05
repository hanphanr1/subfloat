using SubFloat.Audio.Windows;
using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.App.Tests.Audio;

/// <summary>
/// Real Windows Core Audio endpoint smoke tests. Each test skips cleanly when the runner exposes no
/// matching active endpoint (for example hosted Windows runners without audio devices).
/// </summary>
[Trait("Category", "AudioDevice")]
public sealed class AudioDeviceIntegrationTests
{
    [Fact]
    public async Task Loopback_opens_and_delivers_frames_when_render_endpoint_exists()
    {
        var enumerator = new WindowsAudioDeviceEnumerator();
        AudioDeviceInfo? defaultRender;
        try
        {
            defaultRender = enumerator.GetDefaultDevice(AudioDeviceFlow.Render);
        }
        catch (WindowsAudioException ex)
        {
            Assert.Skip($"Windows Audio render endpoint query unavailable on this runner: {ex.Message}");
            return;
        }

        if (defaultRender is null)
        {
            Assert.Skip("No active Windows render audio endpoint is available on this machine.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        await using var source = new LoopbackAudioSource();
        try
        {
            await foreach (var frame in source.ReadFramesAsync(timeoutCts.Token))
            {
                Assert.Equal(AudioFormat.Caption, frame.Format);
                Assert.Equal(AudioFormat.CaptionFrameSize, frame.FrameCount);
                Assert.Equal(0, frame.StartSample);
                return;
            }
        }
        catch (AudioNoDeviceException ex)
        {
            Assert.Skip($"Render endpoint disappeared before capture opened: {ex.Message}");
        }

        Assert.Fail("LoopbackAudioSource completed without yielding any audio frames.");
    }

    [Fact]
    public async Task Microphone_opens_and_delivers_frames_when_capture_endpoint_exists()
    {
        var enumerator = new WindowsAudioDeviceEnumerator();
        AudioDeviceInfo? defaultCapture;
        try
        {
            defaultCapture = enumerator.GetDefaultDevice(AudioDeviceFlow.Capture);
        }
        catch (WindowsAudioException ex)
        {
            Assert.Skip($"Windows Audio capture endpoint query unavailable on this runner: {ex.Message}");
            return;
        }

        if (defaultCapture is null)
        {
            Assert.Skip("No active Windows capture audio endpoint is available on this machine.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));

        await using var source = new MicrophoneAudioSource();
        try
        {
            await foreach (var frame in source.ReadFramesAsync(timeoutCts.Token))
            {
                Assert.Equal(AudioFormat.Caption, frame.Format);
                Assert.Equal(AudioFormat.CaptionFrameSize, frame.FrameCount);
                Assert.Equal(0, frame.StartSample);
                return;
            }
        }
        catch (AudioNoDeviceException ex)
        {
            Assert.Skip($"Capture endpoint disappeared before capture opened: {ex.Message}");
        }
        catch (AudioAccessDeniedException ex)
        {
            Assert.Skip($"Microphone privacy permission denied on this runner: {ex.Message}");
        }

        Assert.Fail("MicrophoneAudioSource completed without yielding any audio frames.");
    }

    [Fact]
    public void Device_enumerator_lists_endpoints_without_error()
    {
        var enumerator = new WindowsAudioDeviceEnumerator();
        IReadOnlyList<AudioDeviceInfo> render;
        IReadOnlyList<AudioDeviceInfo> capture;
        try
        {
            render = enumerator.EnumerateDevices(AudioDeviceFlow.Render);
            capture = enumerator.EnumerateDevices(AudioDeviceFlow.Capture);
        }
        catch (WindowsAudioException ex)
        {
            Assert.Skip($"Windows Audio enumeration unavailable on this runner: {ex.Message}");
            return;
        }

        Assert.All(render, device =>
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Id));
            Assert.Equal(AudioDeviceFlow.Render, device.Flow);
        });
        Assert.All(capture, device =>
        {
            Assert.False(string.IsNullOrWhiteSpace(device.Id));
            Assert.Equal(AudioDeviceFlow.Capture, device.Flow);
        });
    }
}
