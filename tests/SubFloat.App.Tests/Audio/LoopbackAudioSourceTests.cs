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

    [Theory]
    [InlineData(-100)]
    [InlineData(100)]
    [InlineData(-1000)]
    [InlineData(1000)]
    public async Task Continuous_audio_under_clock_drift_for_30_minutes_produces_zero_spurious_silence(int driftPpm)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        // 16 kHz mono float32 exercises the exact WindowsAudioSourceBase clock/silence engine over 30 simulated minutes.
        var format = new CaptureWaveFormat(16_000, 1, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        // 40 ms packets (2 caption frames each) over 1,800 simulated seconds = 45,000 packets.
        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 40, frequencyHz: 1_000, amplitude: 0.5f);
        double intervalScale = 1.0 - (driftPpm * 1e-6);
        long packetNominalTicks = TimeSpan.FromMilliseconds(40).Ticks;
        long qpcBase = TimeSpan.FromSeconds(10).Ticks;
        double accumulatedTicks = 0;
        long previousWholeTicks = 0;

        const int totalPackets = 45_000;
        for (int p = 0; p < totalPackets; p++)
        {
            accumulatedTicks += packetNominalTicks * intervalScale;
            long wholeTicks = (long)Math.Round(accumulatedTicks);
            long deltaTicks = wholeTicks - previousWholeTicks;
            previousWholeTicks = wholeTicks;

            clock.Advance(TimeSpan.FromTicks(deltaTicks));
            long captureStartTicks = qpcBase + wholeTicks - packetNominalTicks;
            client.Push(packet, AudioPacketFlags.None, captureStartTicks);

            for (int f = 0; f < 2; f++)
            {
                bool moved = p == 0 && f == 0
                    ? await moveTask.WaitAsync(TestTimeout, token)
                    : await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token);
                Assert.True(moved);
            }
        }

        Assert.Equal(0, source.SynthesizedSilenceFrames);
        runCts.Cancel();
    }

    [Fact]
    public async Task Continuous_48khz_audio_under_negative_1000_ppm_drift_produces_zero_spurious_silence()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        // 150 simulated seconds at -1000 ppm (150 ms total drift > 120 ms SilenceThreshold) with 48 kHz resampler delay.
        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 40, frequencyHz: 1_000, amplitude: 0.5f);
        long packetNominalTicks = TimeSpan.FromMilliseconds(40).Ticks;
        double intervalScale = 1.001; // device 1000 ppm slower than QPC
        double accumulatedTicks = 0;
        long previousWholeTicks = 0;

        for (int p = 0; p < 3_750; p++)
        {
            accumulatedTicks += packetNominalTicks * intervalScale;
            long wholeTicks = (long)Math.Round(accumulatedTicks);
            long deltaTicks = wholeTicks - previousWholeTicks;
            previousWholeTicks = wholeTicks;

            clock.Advance(TimeSpan.FromTicks(deltaTicks));
            client.Push(packet);

            // First 40 ms packet outputs 640 - 48 = 592 samples (1 frame); every subsequent packet outputs 640 (2 frames).
            int expectedFrames = p == 0 ? 1 : 2;
            for (int f = 0; f < expectedFrames; f++)
            {
                bool moved = p == 0 && f == 0
                    ? await moveTask.WaitAsync(TestTimeout, token)
                    : await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token);
                Assert.True(moved);
            }
        }

        Assert.Equal(0, source.SynthesizedSilenceFrames);
        runCts.Cancel();
    }

    [Fact]
    public async Task Continuous_audio_with_seeded_5ms_callback_jitter_produces_zero_spurious_silence()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        byte[] packet = SyntheticAudioPackets.Sine(format, durationMs: 40, frequencyHz: 1_000, amplitude: 0.5f);
        var rng = new Random(20261206);
        long packetNominalTicks = TimeSpan.FromMilliseconds(40).Ticks;
        long previousDeliveredTicks = 0;

        // 120 simulated seconds (3,000 packets) with ±5 ms delivery jitter and -200 ppm slow clock.
        for (int p = 1; p <= 3_000; p++)
        {
            long idealTicks = (long)Math.Round(p * packetNominalTicks * 1.0002);
            long jitterTicks = (long)Math.Round((rng.NextDouble() * 10.0 - 5.0) * TimeSpan.TicksPerMillisecond);
            long deliveredTicks = Math.Max(previousDeliveredTicks + TimeSpan.TicksPerMillisecond, idealTicks + jitterTicks);
            long deltaTicks = deliveredTicks - previousDeliveredTicks;
            previousDeliveredTicks = deliveredTicks;

            clock.Advance(TimeSpan.FromTicks(deltaTicks));
            client.Push(packet);

            int expectedFrames = p == 1 ? 1 : 2;
            for (int f = 0; f < expectedFrames; f++)
            {
                bool moved = p == 1 && f == 0
                    ? await moveTask.WaitAsync(TestTimeout, token)
                    : await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token);
                Assert.True(moved);
            }
        }

        Assert.Equal(0, source.SynthesizedSilenceFrames);
        runCts.Cancel();
    }

    [Fact]
    public async Task Capture_thread_stall_followed_by_buffered_burst_does_not_double_count_silence()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        long qpcBase = TimeSpan.FromSeconds(100).Ticks;
        byte[] tone100 = SyntheticAudioPackets.Sine(format, durationMs: 100, frequencyHz: 1_000, amplitude: 0.6f);
        byte[] burst50 = SyntheticAudioPackets.Sine(format, durationMs: 50, frequencyHz: 1_000, amplitude: 0.6f);

        // [0..100 ms]: normal packet captured at qpcBase, delivered at t = 100 ms.
        clock.AdvanceMs(100);
        client.Push(tone100, AudioPacketFlags.None, qpcBase);

        List<float> allSamples = [];
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        allSamples.AddRange(enumerator.Current.Samples.ToArray());
        for (int i = 1; i < 4; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            allSamples.AddRange(enumerator.Current.Samples.ToArray());
        }

        // [100..250 ms]: 150 ms capture-thread stall. 50 ms [100..150 ms] is lost (discontinuity),
        // while the 100 ms WASAPI buffer holds [150..250 ms] and delivers it as a burst at t = 250 ms.
        var stallMove = enumerator.MoveNextAsync().AsTask();
        clock.AdvanceMs(150);

        // At t = 250 ms (> 100 ms + 120 ms grace), the silence timer deterministically drains tone1's tail frame.
        Assert.True(await stallMove.WaitAsync(TestTimeout, token));
        allSamples.AddRange(enumerator.Current.Samples.ToArray());

        client.Push(burst50, AudioPacketFlags.DataDiscontinuity, qpcBase + TimeSpan.FromMilliseconds(150).Ticks);
        client.Push(burst50, AudioPacketFlags.None, qpcBase + TimeSpan.FromMilliseconds(200).Ticks);

        // Advance 140 ms (t = 390 ms; target = 390 - 120 = 270 ms = 4,320 samples -> 13 full frames = 4,160 samples)
        // so burst 2's 3 ms resampler tail drains cleanly into the 13th frame without adding phantom inflation.
        clock.AdvanceMs(140);

        // Total real timeline up to end of burst 2 is 250 ms = 4,000 samples (13 frames = 4,160 samples).
        while (allSamples.Count < 4_160)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            allSamples.AddRange(enumerator.Current.Samples.ToArray());
        }

        // Verify no +70 ms inflation: a 14th frame (which would cover [260..280 ms)) must not be queued yet.
        var extraMove = enumerator.MoveNextAsync().AsTask();
        try
        {
            Assert.False(extraMove.IsCompleted);

            float[] timeline = allSamples.ToArray();
            // Real loss is 50 ms (800 samples). Without capture-time alignment this inflated by +70 ms (>= 6 silence frames).
            Assert.InRange(source.SynthesizedSilenceFrames, 1, 3);

            // Burst audio [170..230 ms] = samples [2,720..3,680) must be loud (aligned at real capture time, not shifted past 250 ms).
            Assert.True(SyntheticAudioPackets.Rms(timeline.AsSpan(2_720, 960)) > 0.30f);
        }
        finally
        {
            runCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => extraMove.WaitAsync(TestTimeout, token));
        }
    }

    [Fact]
    public async Task Opening_session_does_not_capture_caller_SynchronizationContext()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        SynchronizationContext? previous = SynchronizationContext.Current;
        var customContext = new SynchronizationContext();
        SynchronizationContext.SetSynchronizationContext(customContext);
        try
        {
            await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

            var moveTask = enumerator.MoveNextAsync().AsTask();
            try
            {
                // Caller's SynchronizationContext must remain intact after MoveNextAsync returns.
                Assert.Same(customContext, SynchronizationContext.Current);
                // Backend open & notification creation must have observed a null SynchronizationContext.
                Assert.NotEmpty(backend.ObservedOpenContexts);
                Assert.All(backend.ObservedOpenContexts, ctx => Assert.Null(ctx));
                Assert.NotEmpty(backend.ObservedNotificationContexts);
                Assert.All(backend.ObservedNotificationContexts, ctx => Assert.Null(ctx));
            }
            finally
            {
                runCts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask.WaitAsync(TestTimeout, token));
            }
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task Default_device_switch_retries_transient_open_failure_with_backoff_and_recovers()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-a", "Speakers A", AudioDeviceFlow.Render, format, isDefault: true);
        backend.AddEndpoint("bt-headset", "Bluetooth Headset", AudioDeviceFlow.Render, format, isDefault: false);

        var options = new WindowsAudioSourceOptions
        {
            MaxConsecutiveSwitchRetries = 3,
            SwitchRetryDelay = TimeSpan.FromMilliseconds(250),
        };

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock, options: options);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var clientA = backend.LatestClient!;
        await clientA.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(100);
        clientA.Push(SyntheticAudioPackets.Sine(format, durationMs: 100, amplitude: 0.3f));
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        for (int i = 1; i < 4; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
        }

        // Enqueue 2 transient open failures while the Bluetooth profile finishes initialising.
        backend.EnqueueOpenFailure(new COMException("Device in use", WindowsAudioErrorMapper.AudclntEDeviceInUse));
        backend.EnqueueOpenFailure(new AudioNoDeviceException("Endpoint initialising"));

        var switchMove = enumerator.MoveNextAsync().AsTask();
        backend.SetDefault(AudioDeviceFlow.Render, "bt-headset");
        backend.LatestNotificationSource!.RaiseDefaultDeviceChanged(AudioDeviceFlow.Render, "bt-headset");

        // Flushed tail frame from speakers-a yields first.
        Assert.True(await switchMove.WaitAsync(TestTimeout, token));

        // Next MoveNextAsync enters the switch retry loop (attempt 1 fails -> waits 250 ms -> attempt 2 fails -> waits 250 ms -> attempt 3 succeeds).
        var recoverMove = enumerator.MoveNextAsync().AsTask();

        using var retryWaitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        retryWaitCts.CancelAfter(TestTimeout);
        while (backend.CreatedClients.Count < 2)
        {
            clock.AdvanceMs(250);
            await Task.Delay(5, retryWaitCts.Token);
        }

        var clientB = backend.CreatedClients[1];
        await clientB.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(100);
        clientB.Push(SyntheticAudioPackets.Sine(format, durationMs: 100, amplitude: 0.7f));
        Assert.True(await recoverMove.WaitAsync(TestTimeout, token));

        Assert.Equal("bt-headset", source.ActiveDeviceId);
        Assert.Equal(WindowsAudioSourceState.Running, source.State);
        Assert.Equal(1, source.DeviceSwitchCount);
        runCts.Cancel();
    }

    [Fact]
    public async Task Default_device_switch_transitions_to_NoDevice_after_exhausting_retries()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-a", "Speakers A", AudioDeviceFlow.Render, format, isDefault: true);
        backend.AddEndpoint("bt-headset", "Bluetooth Headset", AudioDeviceFlow.Render, format, isDefault: false);

        var options = new WindowsAudioSourceOptions
        {
            MaxConsecutiveSwitchRetries = 2,
            SwitchRetryDelay = TimeSpan.FromMilliseconds(250),
        };

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock, options: options);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        // Initial attempt + 2 retries = 3 consecutive failures.
        backend.EnqueueOpenFailure(new COMException("Device in use", WindowsAudioErrorMapper.AudclntEDeviceInUse));
        backend.EnqueueOpenFailure(new COMException("Device in use", WindowsAudioErrorMapper.AudclntEDeviceInUse));
        backend.EnqueueOpenFailure(new COMException("Device in use", WindowsAudioErrorMapper.AudclntEDeviceInUse));

        backend.SetDefault(AudioDeviceFlow.Render, "bt-headset");
        backend.LatestNotificationSource!.RaiseDefaultDeviceChanged(AudioDeviceFlow.Render, "bt-headset");

        using var retryWaitCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        retryWaitCts.CancelAfter(TestTimeout);
        while (!moveTask.IsCompleted)
        {
            clock.AdvanceMs(250);
            await Task.Delay(5, retryWaitCts.Token);
        }

        await Assert.ThrowsAsync<AudioDeviceRemovedException>(() => moveTask);
        Assert.Equal(WindowsAudioSourceState.NoDevice, source.State);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task DisposeAsync_during_device_switch_never_emits_non_Disposed_state_or_leaks_client()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-a", "Speakers A", AudioDeviceFlow.Render, format, isDefault: true);
        backend.AddEndpoint("headset-b", "Headset B", AudioDeviceFlow.Render, format, isDefault: false);

        var stateGate = new Lock();
        List<WindowsAudioSourceState> states = [];
        var source = new LoopbackAudioSource(backend, timeProvider: clock);
        source.StateChanged += next =>
        {
            lock (stateGate)
            {
                states.Add(next);
            }
        };

        int opens = 0;
        Task? concurrentDispose = null;
        backend.OnOpening = _ =>
        {
            if (Interlocked.Increment(ref opens) == 2)
            {
                // Deterministically race DisposeAsync right while the switch is opening the new COM device.
                concurrentDispose = source.DisposeAsync().AsTask();
            }
        };

        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var moveTask = enumerator.MoveNextAsync().AsTask();
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        backend.SetDefault(AudioDeviceFlow.Render, "headset-b");
        backend.LatestNotificationSource!.RaiseDefaultDeviceChanged(AudioDeviceFlow.Render, "headset-b");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask.WaitAsync(TestTimeout, token));
        if (concurrentDispose is not null)
        {
            await concurrentDispose.WaitAsync(TestTimeout, token);
        }

        Assert.Equal(WindowsAudioSourceState.Disposed, source.State);
        int disposedIndex = states.IndexOf(WindowsAudioSourceState.Disposed);
        Assert.True(disposedIndex >= 0, "Expected Disposed state to be observed.");
        Assert.Equal(states.Count - 1, disposedIndex);
        Assert.All(backend.CreatedClients, client => Assert.True(client.IsDisposed));
        Assert.All(backend.CreatedNotificationSources, n => Assert.True(n.IsDisposed));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task DisposeAsync_returns_within_DisposeTimeout_when_capture_client_hangs()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        using var disposeBlocker = new ManualResetEventSlim(false);
        var options = new WindowsAudioSourceOptions
        {
            DisposeTimeout = TimeSpan.FromMilliseconds(200),
        };

        var source = new LoopbackAudioSource(backend, timeProvider: clock, options: options);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var moveTask = enumerator.MoveNextAsync().AsTask();
        var client = backend.LatestClient!;
        var notifications = backend.LatestNotificationSource!;
        await client.Started.WaitAsync(TestTimeout, token);

        client.DisposeBlocker = disposeBlocker;
        try
        {
            Task disposeTask = source.DisposeAsync().AsTask();
            // Advance fake clock past DisposeTimeout so bounded teardown completes without hanging caller.
            clock.AdvanceMs(250);
            await disposeTask.WaitAsync(TestTimeout, token);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask.WaitAsync(TestTimeout, token));
            Assert.Equal(WindowsAudioSourceState.Disposed, source.State);
            Assert.True(notifications.IsDisposed);
            Assert.Equal(0, clock.ActiveTimers);
        }
        finally
        {
            disposeBlocker.Set();
        }
    }

    [Fact]
    public async Task Throwing_StateChanged_subscriber_does_not_break_capture_or_disposal()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("speakers-1", "Speakers", AudioDeviceFlow.Render, format, isDefault: true);

        List<WindowsAudioSourceState> secondSubscriberStates = [];
        var source = new LoopbackAudioSource(backend, timeProvider: clock);
        source.StateChanged += _ => throw new InvalidOperationException("UI subscriber error");
        source.StateChanged += secondSubscriberStates.Add;

        await using (var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token))
        {
            var moveTask = enumerator.MoveNextAsync().AsTask();
            var client = backend.LatestClient!;
            await client.Started.WaitAsync(TestTimeout, token);

            clock.AdvanceMs(100);
            client.Push(SyntheticAudioPackets.Sine(format, durationMs: 100));
            Assert.True(await moveTask.WaitAsync(TestTimeout, token));
        }

        await source.DisposeAsync();
        Assert.Equal(WindowsAudioSourceState.Disposed, source.State);
        Assert.Contains(WindowsAudioSourceState.Running, secondSubscriberStates);
        Assert.Contains(WindowsAudioSourceState.Disposed, secondSubscriberStates);
        Assert.True(backend.LatestClient!.IsDisposed);
    }

    [Fact]
    public async Task Removal_fallback_drains_queued_packets_before_flushing_and_switching()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeCaptureBackend();
        var format = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32);
        backend.AddEndpoint("usb-1", "USB DAC", AudioDeviceFlow.Render, format, isDefault: true);
        backend.AddEndpoint("speakers-2", "Speakers", AudioDeviceFlow.Render, format, isDefault: false);

        await using var source = new LoopbackAudioSource(backend, timeProvider: clock);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        var client1 = backend.LatestClient!;
        await client1.Started.WaitAsync(TestTimeout, token);

        // Push a 100 ms tone, consume 1 frame so enumerator pauses, then queue a second 100 ms tone + invalidate.
        clock.AdvanceMs(100);
        client1.Push(SyntheticAudioPackets.Sine(format, durationMs: 100, amplitude: 0.5f));
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));

        // Queue another 100 ms packet right before removal fallback triggers.
        clock.AdvanceMs(100);
        client1.Push(SyntheticAudioPackets.Sine(format, durationMs: 100, amplitude: 0.5f));
        backend.RemoveEndpoint("usb-1");
        backend.SetDefault(AudioDeviceFlow.Render, "speakers-2");
        client1.RaiseStopped(new COMException("Invalidated", WindowsAudioErrorMapper.AudclntEDeviceInvalidated));

        // All 10 frames (200 ms = 3,200 samples) from usb-1 must be delivered before switching to speakers-2.
        List<float> samples = [.. enumerator.Current.Samples.ToArray()];
        for (int i = 1; i < 10; i++)
        {
            Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            samples.AddRange(enumerator.Current.Samples.ToArray());
        }

        Assert.Equal(3_200, samples.Count);
        // Second 100 ms packet interior [120..180 ms] = samples [1,920..2,880) must contain the queued tone.
        Assert.True(SyntheticAudioPackets.Rms(samples.ToArray().AsSpan(1_920, 960)) > 0.30f);
        runCts.Cancel();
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
