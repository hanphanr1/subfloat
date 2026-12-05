using System.Runtime.InteropServices;
using SubFloat.Audio.Windows;
using SubFloat.Core.Audio;
using Xunit;

namespace SubFloat.App.Tests.Audio;

public sealed class LoopbackAudioSourceTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Frames_are_converted_from_48khz_stereo_float32_to_16khz_mono_20ms_frames()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        byte[] packet1 = SyntheticAudioPackets.Sine(format, durationMs: 100, frequencyHz: 1_000, amplitude: 0.5f, startFrame: 0);
        byte[] packet2 = SyntheticAudioPackets.Sine(format, durationMs: 100, frequencyHz: 1_000, amplitude: 0.5f, startFrame: 4_800);
        clock.AdvanceMs(100);
        client.Push(packet1);
        clock.AdvanceMs(100);
        client.Push(packet2);

        Assert.True(await moveTask.WaitAsync(TestTimeout, token));
        List<float> collected = [];
        long expectedStart = 0;

        Assert.Equal(AudioFormat.Caption, enumerator.Current.Format);
        Assert.Equal(AudioFormat.CaptionFrameSize, enumerator.Current.FrameCount);
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        collected.AddRange(enumerator.Current.Samples.ToArray());
        expectedStart += enumerator.Current.FrameCount;

        // 200 ms = 3,200 samples; minus 48-sample filter delay = 3,152 -> 9 full 20 ms frames before drain.
        for (int i = 1; i < 9; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(AudioFormat.Caption, enumerator.Current.Format);
            Assert.Equal(AudioFormat.CaptionFrameSize, enumerator.Current.FrameCount);
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            collected.AddRange(enumerator.Current.Samples.ToArray());
            expectedStart += enumerator.Current.FrameCount;
        }

        // Steady-state interior preserves 1 kHz tone within ±0.5 dB.
        var interior = collected.ToArray().AsSpan(320, collected.Count - 640);
        double dbError = 20.0 * Math.Log10(SyntheticAudioPackets.Rms(interior) / (0.5f / MathF.Sqrt(2f)));
        Assert.InRange(dbError, -0.5, 0.5);
        Assert.Equal(WindowsAudioSourceState.Running, source.State);
        Assert.Equal("speakers-1", source.ActiveDeviceId);
    }

    [Fact]
    public async Task Gaps_between_packets_become_silence_of_the_right_length()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        byte[] tone1 = SyntheticAudioPackets.Sine(format, durationMs: 100, frequencyHz: 1_000, amplitude: 0.6f);
        byte[] tone2 = SyntheticAudioPackets.Sine(format, durationMs: 100, frequencyHz: 1_000, amplitude: 0.6f);

        // [0..100 ms]: first 100 ms tone burst.
        clock.AdvanceMs(100);
        client.Push(tone1);

        List<float> allSamples = [];
        long expectedStart = 0;
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        allSamples.AddRange(enumerator.Current.Samples.ToArray());
        expectedStart += enumerator.Current.FrameCount;

        for (int i = 1; i < 4; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            allSamples.AddRange(enumerator.Current.Samples.ToArray());
            expectedStart += enumerator.Current.FrameCount;
        }

        // [100..600 ms]: 500 ms silence gap (no packets from loopback).
        clock.AdvanceMs(500);

        // [600..700 ms]: second 100 ms tone burst arrives at t = 700 ms.
        clock.AdvanceMs(100);
        client.Push(tone2);

        // Drain through the end of tone2: 100 ms tone1 + 500 ms silence + 100 ms tone2 = 700 ms (35 frames = 11,200 samples).
        // Advance past silence threshold so tone2's 3 ms resampler tail also drains into the 35th frame.
        clock.AdvanceMs(140);

        while (allSamples.Count < 11_200)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            allSamples.AddRange(enumerator.Current.Samples.ToArray());
            expectedStart += enumerator.Current.FrameCount;
        }

        float[] timeline = allSamples.ToArray();
        // Tone 1 interior [20..80 ms] = samples [320..1,280) is loud.
        Assert.True(SyntheticAudioPackets.Rms(timeline.AsSpan(320, 960)) > 0.35f);

        // Silence gap [120..580 ms] = samples [1,920..9,280) is pure silence.
        Assert.Equal(0f, SyntheticAudioPackets.Peak(timeline.AsSpan(1_920, 7_360)));

        // Find the longest contiguous silent run between tone 1 and tone 2 (threshold 1e-4).
        int longestSilentRun = 0;
        int currentRun = 0;
        for (int i = 1_400; i < 10_000; i++)
        {
            if (MathF.Abs(timeline[i]) <= 1e-4f)
            {
                currentRun++;
                if (currentRun > longestSilentRun)
                {
                    longestSilentRun = currentRun;
                }
            }
            else
            {
                currentRun = 0;
            }
        }

        // 500 ms at 16 kHz = 8,000 samples (allow ±64 samples = ±4 ms for FIR filter skirts at both edges).
        Assert.InRange(longestSilentRun, 7_936, 8_064);

        // Tone 2 interior [620..680 ms] = samples [9,920..10,880) is loud again.
        Assert.True(SyntheticAudioPackets.Rms(timeline.AsSpan(9_920, 960)) > 0.35f);
        Assert.True(source.SynthesizedSilenceFrames >= 20);
    }

    [Fact]
    public async Task Continuous_silence_from_startup_synthesises_20ms_zero_frames()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        // Default grace is 120 ms; advancing 320 ms yields 200 ms (10 frames) of silence.
        clock.AdvanceMs(320);

        Assert.True(await moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(0, enumerator.Current.StartSample);
        Assert.Equal(0f, SyntheticAudioPackets.Peak(enumerator.Current.Samples.Span));

        long expectedStart = 320;
        for (int i = 1; i < 10; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            Assert.Equal(AudioFormat.CaptionFrameSize, enumerator.Current.FrameCount);
            Assert.Equal(0f, SyntheticAudioPackets.Peak(enumerator.Current.Samples.Span));
            expectedStart += 320;
        }

        Assert.Equal(10, source.SynthesizedSilenceFrames);
    }

    [Fact]
    public async Task Continuous_100ms_packets_produce_zero_spurious_silence()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 100, frequencyHz: 1_000, amplitude: 0.4f);
        int receivedFrames = 0;

        for (int p = 0; p < 6; p++)
        {
            clock.AdvanceMs(100);
            client.Push(packet);

            int framesThisPacket = p == 0 ? 4 : 5;
            for (int f = 0; f < framesThisPacket; f++)
            {
                bool moved = p == 0 && f == 0
                    ? await firstMove.WaitAsync(TestTimeout, token)
                    : await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token);
                Assert.True(moved);
                receivedFrames++;
            }
        }

        Assert.Equal(29, receivedFrames);
        Assert.Equal(0, source.SynthesizedSilenceFrames);
    }

    [Fact]
    public async Task Huge_clock_jump_caps_synthesised_silence_at_MaxGapSynthesis()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        var options = new WindowsAudioSourceOptions
        {
            SilenceThreshold = TimeSpan.FromMilliseconds(100),
            MaxGapSynthesis = TimeSpan.FromSeconds(1),
        };
        await using var source = new LoopbackAudioSource(backend, timeProvider: clock, options: options);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        // Simulate a 1-hour system sleep/wake jump.
        clock.Jump(TimeSpan.FromHours(1));

        int frames = 0;
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        frames++;

        // 1 second cap = 50 frames of 20 ms.
        for (int i = 1; i < 50; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            frames++;
        }

        // Next MoveNextAsync must wait (no runaway backlog past the 1 s cap).
        var waitingMove = enumerator.MoveNextAsync().AsTask();
        Assert.False(waitingMove.IsCompleted);
        Assert.Equal(50, frames);
        Assert.Equal(50, source.SynthesizedSilenceFrames);

        // Complete the pending MoveNextAsync cleanly before disposing the async enumerator.
        runCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingMove.WaitAsync(TestTimeout, token));
    }

    [Fact]
    public async Task Default_device_switch_restarts_capture_without_losing_ordering()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var formatA = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        var formatB = new CaptureWaveFormat(44_100, 1, CaptureSampleEncoding.Pcm16);
        backend.AddEndpoint("speakers-a", "Speakers A", AudioDeviceFlow.Render, formatA, isDefault: true);
        backend.AddEndpoint("headset-b", "Headset B", AudioDeviceFlow.Render, formatB, isDefault: false);

        List<WindowsAudioSourceState> states = [];
        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        source.StateChanged += states.Add;
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var clientA = backend.LatestClient!;
        await clientA.Started.WaitAsync(TestTimeout, token);

        // Quiet tone (amplitude 0.2) on device A (100 ms = 1,600 samples when flushed).
        byte[] packetA = SyntheticAudioPackets.Sine(formatA, durationMs: 100, frequencyHz: 1_000, amplitude: 0.2f);
        clock.AdvanceMs(100);
        clientA.Push(packetA);

        List<float> allSamples = [];
        long expectedStart = 0;

        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        allSamples.AddRange(enumerator.Current.Samples.ToArray());
        expectedStart += enumerator.Current.FrameCount;

        for (int i = 1; i < 4; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            allSamples.AddRange(enumerator.Current.Samples.ToArray());
            expectedStart += enumerator.Current.FrameCount;
        }

        // Switch default render device from A to B while enumerator awaits next frame.
        var switchMove = enumerator.MoveNextAsync().AsTask();
        backend.SetDefault(AudioDeviceFlow.Render, "headset-b");
        backend.LatestNotificationSource!.RaiseDefaultDeviceChanged(AudioDeviceFlow.Render, "headset-b");

        // Flush of device A completes the 5th frame (samples [1,280..1,600)) strictly before device B audio!
        Assert.True(await switchMove.WaitAsync(TestTimeout, token));
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        allSamples.AddRange(enumerator.Current.Samples.ToArray());
        expectedStart += enumerator.Current.FrameCount;

        // Next MoveNextAsync triggers opening device B (or it is already opened during the switch step).
        var nextMove = enumerator.MoveNextAsync().AsTask();
        var clientB = await WaitForSecondClientAsync(backend, token);
        await clientB.Started.WaitAsync(TestTimeout, token);

        Assert.True(clientA.IsDisposed);
        Assert.Equal("headset-b", clientB.DeviceId);
        Assert.Equal("headset-b", source.ActiveDeviceId);
        Assert.Equal(1, source.DeviceSwitchCount);

        // Loud tone (amplitude 0.8) on device B (100 ms).
        byte[] packetB = SyntheticAudioPackets.Sine(formatB, durationMs: 100, frequencyHz: 1_000, amplitude: 0.8f);
        clock.AdvanceMs(100);
        clientB.Push(packetB);

        Assert.True(await nextMove.WaitAsync(TestTimeout, token));
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        allSamples.AddRange(enumerator.Current.Samples.ToArray());
        expectedStart += enumerator.Current.FrameCount;

        for (int i = 1; i < 4; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            allSamples.AddRange(enumerator.Current.Samples.ToArray());
            expectedStart += enumerator.Current.FrameCount;
        }

        float[] timeline = allSamples.ToArray();
        // Device A interior [20..80 ms] has ~0.2 amplitude RMS (~0.141).
        float rmsA = SyntheticAudioPackets.Rms(timeline.AsSpan(320, 960));
        // Device B interior [120..180 ms] has ~0.8 amplitude RMS (~0.566).
        float rmsB = SyntheticAudioPackets.Rms(timeline.AsSpan(1_920, 960));

        Assert.InRange(rmsA, 0.11f, 0.18f);
        Assert.InRange(rmsB, 0.48f, 0.65f);
        Assert.Contains(WindowsAudioSourceState.SwitchingDevice, states);
        Assert.Equal(WindowsAudioSourceState.Running, source.State);
    }

    [Fact]
    public async Task Capture_flow_default_change_is_ignored_by_loopback()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);
        backend.AddEndpoint("mic-1", "Mic 1", AudioDeviceFlow.Capture, format, isDefault: true);
        backend.AddEndpoint("mic-2", "Mic 2", AudioDeviceFlow.Capture, format, isDefault: false);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        backend.LatestNotificationSource!.RaiseDefaultDeviceChanged(AudioDeviceFlow.Capture, "mic-2");
        clock.AdvanceMs(100);
        client.Push(SyntheticAudioPackets.Sine(format, durationMs: 100));

        Assert.True(await moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(0, source.DeviceSwitchCount);
        Assert.Single(backend.CreatedClients);
        Assert.False(client.IsDisposed);
    }

    [Fact]
    public async Task Device_removal_without_fallback_transitions_to_NoDevice_and_throws_AudioDeviceRemovedException()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        List<WindowsAudioSourceState> states = [];
        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        source.StateChanged += states.Add;
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        var notifications = backend.LatestNotificationSource!;
        await client.Started.WaitAsync(TestTimeout, token);

        backend.RemoveEndpoint("speakers-1");
        notifications.RaiseDeviceRemoved("speakers-1");

        var error = await Assert.ThrowsAsync<AudioDeviceRemovedException>(() => moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(WindowsAudioErrorKind.DeviceRemoved, error.ErrorKind);
        Assert.Equal(WindowsAudioSourceState.NoDevice, source.State);
        Assert.Contains(WindowsAudioSourceState.NoDevice, states);
        Assert.Null(source.ActiveDeviceId);
        Assert.True(client.IsDisposed);
        Assert.True(notifications.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Default_device_cleared_transitions_to_NoDevice_and_throws_AudioDeviceRemovedException()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        backend.SetDefault(AudioDeviceFlow.Render, null);
        backend.LatestNotificationSource!.RaiseDefaultDeviceChanged(AudioDeviceFlow.Render, null);

        await Assert.ThrowsAsync<AudioDeviceRemovedException>(() => moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(WindowsAudioSourceState.NoDevice, source.State);
        Assert.True(client.IsDisposed);
    }

    [Fact]
    public async Task Capture_invalidated_switches_seamlessly_when_fallback_default_exists()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("usb-1", "USB DAC", AudioDeviceFlow.Render, format, isDefault: true);
        backend.AddEndpoint("speakers-2", "Speakers", AudioDeviceFlow.Render, format, isDefault: false);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client1 = backend.LatestClient!;
        await client1.Started.WaitAsync(TestTimeout, token);

        // USB DAC invalidated while speakers-2 becomes the new default.
        backend.RemoveEndpoint("usb-1");
        backend.SetDefault(AudioDeviceFlow.Render, "speakers-2");
        client1.RaiseStopped(new COMException("Device invalidated", WindowsAudioErrorMapper.AudclntEDeviceInvalidated));

        var client2 = await WaitForSecondClientAsync(backend, token);
        await client2.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(100);
        client2.Push(SyntheticAudioPackets.Sine(format, durationMs: 100));

        Assert.True(await moveTask.WaitAsync(TestTimeout, token));
        Assert.True(client1.IsDisposed);
        Assert.Equal("speakers-2", source.ActiveDeviceId);
        Assert.Equal(1, source.DeviceSwitchCount);
        Assert.Equal(WindowsAudioSourceState.Running, source.State);
    }

    [Fact]
    public async Task Initial_open_with_no_device_transitions_to_NoDevice_and_throws_AudioNoDeviceException()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);

        var error = await Assert.ThrowsAsync<AudioNoDeviceException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        Assert.Equal(WindowsAudioErrorKind.NoDevice, error.ErrorKind);
        Assert.Equal(WindowsAudioSourceState.NoDevice, source.State);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Access_denied_transitions_to_AccessDenied_and_throws_AudioAccessDeniedException()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend
        {
            OpenException = new COMException("Access denied", WindowsAudioErrorMapper.EAccessDenied),
        };

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);

        var error = await Assert.ThrowsAsync<AudioAccessDeniedException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        Assert.Equal(WindowsAudioErrorKind.AccessDenied, error.ErrorKind);
        Assert.Equal(WindowsAudioSourceState.AccessDenied, source.State);
    }

    [Fact]
    public async Task Capture_callback_never_blocks_or_allocates_per_packet_under_overflow()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        var options = new WindowsAudioSourceOptions
        {
            PacketQueueCapacity = 8,
            SynthesizeSilence = false,
        };
        await using var source = new LoopbackAudioSource(backend, timeProvider: clock, options: options);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        // One 20 ms chunk at 48 kHz stereo float32 = 7,680 bytes (fits inside one pooled chunk).
        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 20, frequencyHz: 1_000, amplitude: 0.5f);

        // Push two 20 ms packets so the resampler clears its 3 ms filter delay and yields a full 20 ms frame,
        // pausing the enumerator at yield return while we saturate the bounded queue synchronously.
        client.Push(packet);
        client.Push(packet);
        Assert.True(await moveTask.WaitAsync(TestTimeout, token));

        // Consumer is now paused between MoveNextAsync calls; push 200 packets synchronously.
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 200; i++)
        {
            client.Push(packet);
        }

        long after = GC.GetAllocatedBytesForCurrentThread();

        Assert.Equal(0, after - before);
        Assert.True(source.DroppedPackets >= 190);
    }

    [Fact]
    public async Task Silent_flag_packet_replaces_stale_driver_bytes_with_zero_silence()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        // Non-zero bytes flagged as AUDCLNT_BUFFERFLAGS_SILENT must output exact silence.
        byte[] noisyBytes = SyntheticAudioPackets.Sine(format, durationMs: 100, amplitude: 0.9f);
        clock.AdvanceMs(100);
        client.Push(noisyBytes, isSilent: true);

        Assert.True(await moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(0f, SyntheticAudioPackets.Peak(enumerator.Current.Samples.Span));
    }

    [Fact]
    public async Task Cancellation_stops_capture_releases_resources_and_allows_clean_restart()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);

        using (var runCts = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            await using var first = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);
            var moveTask = first.MoveNextAsync().AsTask();
            var client1 = backend.LatestClient!;
            var notifications1 = backend.LatestNotificationSource!;
            await client1.Started.WaitAsync(TestTimeout, token);

            runCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask.WaitAsync(TestTimeout, token));

            Assert.True(client1.IsDisposed);
            Assert.True(notifications1.IsDisposed);
            Assert.Equal(0, clock.ActiveTimers);
            Assert.Equal(WindowsAudioSourceState.Idle, source.State);
        }

        // Second enumeration starts cleanly on a fresh capture client.
        await using var second = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var secondMove = second.MoveNextAsync().AsTask();
        var client2 = await WaitForSecondClientAsync(backend, token);
        await client2.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(100);
        client2.Push(SyntheticAudioPackets.Sine(format, durationMs: 100));

        Assert.True(await secondMove.WaitAsync(TestTimeout, token));
        Assert.Equal(WindowsAudioSourceState.Running, source.State);
    }

    [Fact]
    public async Task Concurrent_enumerations_are_rejected()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var first = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var moveTask = first.MoveNextAsync().AsTask();
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        await using var second = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));

        // Clean exit for first enumerator.
        clock.AdvanceMs(200);
        Assert.True(await moveTask.WaitAsync(TestTimeout, token));
    }

    [Fact]
    public async Task DisposeAsync_cancels_active_stream_and_is_idempotent()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        var source = new LoopbackAudioSource(backend, timeProvider: clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        var notifications = backend.LatestNotificationSource!;
        await client.Started.WaitAsync(TestTimeout, token);

        await source.DisposeAsync();
        await source.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(WindowsAudioSourceState.Disposed, source.State);
        Assert.True(client.IsDisposed);
        Assert.True(notifications.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });
    }

    private static async Task<FakeCaptureClient> WaitForSecondClientAsync(
        FakeCaptureBackend backend,
        CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TestTimeout);
        while (backend.CreatedClients.Count < 2)
        {
            await Task.Delay(5, timeoutCts.Token);
        }

        return backend.CreatedClients[1];
    }
}
