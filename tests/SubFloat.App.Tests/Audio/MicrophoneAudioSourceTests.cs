using System.Runtime.InteropServices;
using SubFloat.Audio.Windows;
using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.App.Tests.Audio;

public sealed class MicrophoneAudioSourceTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Microphone_converts_pcm16_mono_to_16khz_caption_frames()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 1, CaptureSampleEncoding.Pcm16);
        backend.AddEndpoint("mic-1", "USB Microphone", AudioDeviceFlow.Capture, format, isDefault: true);

        await using var source = new MicrophoneAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(80);
        client.Push(SyntheticAudioPackets.Sine(format, durationMs: 80, frequencyHz: 1_000, amplitude: 0.5f, startFrame: 0));
        clock.AdvanceMs(80);
        client.Push(SyntheticAudioPackets.Sine(format, durationMs: 80, frequencyHz: 1_000, amplitude: 0.5f, startFrame: 3_840));

        List<float> samples = [];
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(AudioFormat.Caption, enumerator.Current.Format);
        Assert.Equal(0, enumerator.Current.StartSample);
        samples.AddRange(enumerator.Current.Samples.ToArray());

        for (int i = 1; i < 7; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(i * 320, enumerator.Current.StartSample);
            samples.AddRange(enumerator.Current.Samples.ToArray());
        }

        var interior = samples.ToArray().AsSpan(320, samples.Count - 640);
        double dbError = 20.0 * Math.Log10(SyntheticAudioPackets.Rms(interior) / (0.5f / MathF.Sqrt(2f)));
        Assert.InRange(dbError, -0.5, 0.5);
        Assert.Equal("mic-1", source.ActiveDeviceId);
        Assert.Equal(AudioDeviceFlow.Capture, source.Flow);
    }

    [Fact]
    public async Task Default_microphone_switches_on_capture_default_change_without_losing_ordering()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var formatA = new CaptureWaveFormat(48_000, 1, CaptureSampleEncoding.Pcm16);
        var formatB = new CaptureWaveFormat(44_100, 2, CaptureSampleEncoding.Pcm24);
        backend.AddEndpoint("mic-a", "Built-in Mic", AudioDeviceFlow.Capture, formatA, isDefault: true);
        backend.AddEndpoint("mic-b", "Desk Mic", AudioDeviceFlow.Capture, formatB, isDefault: false);

        await using var source = new MicrophoneAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var clientA = backend.LatestClient!;
        await clientA.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(100);
        clientA.Push(SyntheticAudioPackets.Sine(formatA, durationMs: 100, amplitude: 0.25f));

        long expectedStart = 0;
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        expectedStart += enumerator.Current.FrameCount;

        for (int i = 1; i < 4; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            expectedStart += enumerator.Current.FrameCount;
        }

        var switchMove = enumerator.MoveNextAsync().AsTask();
        backend.SetDefault(AudioDeviceFlow.Capture, "mic-b");
        backend.LatestNotificationSource!.RaiseDefaultDeviceChanged(AudioDeviceFlow.Capture, "mic-b");

        // Remaining flushed tail of mic-a finishes the 5th frame cleanly.
        Assert.True(await switchMove.WaitAsync(TestTimeout, token));
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        expectedStart += enumerator.Current.FrameCount;

        var nextMove = enumerator.MoveNextAsync().AsTask();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TestTimeout);
        while (backend.CreatedClients.Count < 2)
        {
            await Task.Delay(5, timeoutCts.Token);
        }

        var clientB = backend.CreatedClients[1];
        await clientB.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(100);
        clientB.Push(SyntheticAudioPackets.Sine(formatB, durationMs: 100, amplitude: 0.75f));

        Assert.True(await nextMove.WaitAsync(TestTimeout, token));
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        Assert.True(clientA.IsDisposed);
        Assert.Equal("mic-b", source.ActiveDeviceId);
        Assert.Equal(1, source.DeviceSwitchCount);
    }

    [Fact]
    public async Task Pinned_microphone_ignores_default_change_and_transitions_to_NoDevice_when_removed()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 1, CaptureSampleEncoding.Pcm16);
        backend.AddEndpoint("mic-a", "Built-in Mic", AudioDeviceFlow.Capture, format, isDefault: true);
        backend.AddEndpoint("mic-b", "Headset Mic", AudioDeviceFlow.Capture, format, isDefault: false);

        await using var source = new MicrophoneAudioSource(backend, deviceId: "mic-b", timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        var notifications = backend.LatestNotificationSource!;
        await client.Started.WaitAsync(TestTimeout, token);

        // Changing default capture device does not disturb pinned mic-b.
        backend.SetDefault(AudioDeviceFlow.Capture, "mic-a");
        notifications.RaiseDefaultDeviceChanged(AudioDeviceFlow.Capture, "mic-a");

        clock.AdvanceMs(100);
        client.Push(SyntheticAudioPackets.Sine(format, durationMs: 100));
        Assert.True(await moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal("mic-b", source.ActiveDeviceId);
        Assert.Equal(0, source.DeviceSwitchCount);

        // Unplugging pinned mic-b transitions to NoDevice even though mic-a is still active.
        var removalMove = enumerator.MoveNextAsync().AsTask();
        backend.RemoveEndpoint("mic-b");
        notifications.RaiseDeviceAvailabilityChanged("mic-b", isActive: false);

        // Drain the remaining 3 frames already buffered from the 100 ms packet, then hit AudioDeviceRemovedException.
        await Assert.ThrowsAsync<AudioDeviceRemovedException>(async () =>
        {
            if (await removalMove.WaitAsync(TestTimeout, token))
            {
                while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token))
                {
                }
            }
        });

        Assert.Equal(WindowsAudioSourceState.NoDevice, source.State);
        Assert.True(client.IsDisposed);
        Assert.True(notifications.IsDisposed);
    }

    [Fact]
    public async Task Microphone_start_access_denied_transitions_to_AccessDenied_and_disposes_client()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 1, CaptureSampleEncoding.Pcm16);
        backend.AddEndpoint(
            "mic-1",
            "Blocked Mic",
            AudioDeviceFlow.Capture,
            format,
            isDefault: true,
            startException: new UnauthorizedAccessException("Microphone privacy disabled."));

        await using var source = new MicrophoneAudioSource(backend, timeProvider: clock);

        var error = await Assert.ThrowsAsync<AudioAccessDeniedException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        Assert.Equal(WindowsAudioErrorKind.AccessDenied, error.ErrorKind);
        Assert.Equal(WindowsAudioSourceState.AccessDenied, source.State);
        Assert.True(backend.LatestClient!.IsDisposed);
        Assert.True(backend.LatestNotificationSource!.IsDisposed);
    }

    [Fact]
    public void Device_enumerator_lists_endpoints_and_resolves_default_and_by_id()
    {
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("render-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);
        backend.AddEndpoint("render-2", "Monitor HDMI", AudioDeviceFlow.Render, format, isDefault: false);
        backend.AddEndpoint("cap-1", "Desk Mic", AudioDeviceFlow.Capture, format, isDefault: true);

        var enumerator = new WindowsAudioDeviceEnumerator(backend);

        var renderDevices = enumerator.EnumerateDevices(AudioDeviceFlow.Render);
        Assert.Equal(2, renderDevices.Count);
        Assert.Contains(renderDevices, d => d.Id == "render-1" && d.IsDefault);
        Assert.Contains(renderDevices, d => d.Id == "render-2" && !d.IsDefault);

        var defaultRender = enumerator.GetDefaultDevice(AudioDeviceFlow.Render);
        Assert.NotNull(defaultRender);
        Assert.Equal("render-1", defaultRender.Id);
        Assert.True(defaultRender.IsDefault);

        var mic = enumerator.GetDevice("cap-1");
        Assert.NotNull(mic);
        Assert.Equal("Desk Mic", mic.Name);
        Assert.Equal(AudioDeviceFlow.Capture, mic.Flow);

        Assert.Null(enumerator.GetDevice("does-not-exist"));
    }

    [Fact]
    public void Error_mapper_maps_wasapi_hresults_to_typed_exceptions()
    {
        Assert.IsType<AudioAccessDeniedException>(
            WindowsAudioErrorMapper.Map(new COMException("denied", WindowsAudioErrorMapper.EAccessDenied), "open"));
        Assert.IsType<AudioAccessDeniedException>(
            WindowsAudioErrorMapper.Map(new UnauthorizedAccessException("denied"), "open"));
        Assert.IsType<AudioNoDeviceException>(
            WindowsAudioErrorMapper.Map(new COMException("not found", WindowsAudioErrorMapper.ENotFound), "open"));
        Assert.IsType<AudioDeviceRemovedException>(
            WindowsAudioErrorMapper.Map(new COMException("invalidated", WindowsAudioErrorMapper.AudclntEDeviceInvalidated), "capture"));
        Assert.IsType<AudioFormatNotSupportedException>(
            WindowsAudioErrorMapper.Map(new COMException("format", WindowsAudioErrorMapper.AudclntEUnsupportedFormat), "open"));

        var serviceError = WindowsAudioErrorMapper.Map(
            new COMException("stopped", WindowsAudioErrorMapper.AudclntEServiceNotRunning), "open");
        Assert.Equal(WindowsAudioErrorKind.DeviceFailure, serviceError.ErrorKind);
    }
}
