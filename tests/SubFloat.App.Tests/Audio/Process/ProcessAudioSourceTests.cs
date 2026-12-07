using System.Runtime.InteropServices;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using Xunit;

namespace SubFloat.App.Tests.Audio.Process;

public sealed class ProcessAudioSourceTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void Constructor_rejects_non_positive_process_id()
    {
        var backend = new FakeProcessLoopbackBackend();
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProcessAudioSource(backend, targetProcessId: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProcessAudioSource(backend, targetProcessId: -1));
    }

    [Fact]
    public async Task Frames_are_converted_from_44100hz_stereo_float32_to_16khz_mono_20ms_frames()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            CaptureFormat = new CaptureWaveFormat(44_100, 2, CaptureSampleEncoding.IeeeFloat32),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        Assert.Equal(ProcessAudioSourceState.Running, source.State);

        byte[] packet1 = SyntheticAudioPackets.Sine(backend.CaptureFormat, durationMs: 100, frequencyHz: 1_000, amplitude: 0.5f, startFrame: 0);
        byte[] packet2 = SyntheticAudioPackets.Sine(backend.CaptureFormat, durationMs: 100, frequencyHz: 1_000, amplitude: 0.5f, startFrame: 4_410);
        clock.AdvanceMs(100);
        client.Push(packet1);
        clock.AdvanceMs(100);
        client.Push(packet2);

        List<float> collected = [];
        long expectedStart = 0;

        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(AudioFormat.Caption, enumerator.Current.Format);
        Assert.Equal(AudioFormat.CaptionFrameSize, enumerator.Current.FrameCount);
        Assert.Equal(expectedStart, enumerator.Current.StartSample);
        collected.AddRange(enumerator.Current.Samples.ToArray());
        expectedStart += enumerator.Current.FrameCount;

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
    }

    [Fact]
    public async Task Target_process_exit_drains_remaining_audio_transitions_to_SourceEnded_and_disposes_handles()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            CaptureFormat = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32),
        };

        List<ProcessAudioSourceState> states = [];
        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        source.StateChanged += states.Add;

        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        // Push 100 ms of audio (1,600 output samples = 5 full 20 ms frames once flushed on exit).
        byte[] packet = SyntheticAudioPackets.Sine(backend.CaptureFormat, durationMs: 100, frequencyHz: 1_000, amplitude: 0.5f);
        clock.AdvanceMs(100);
        client.Push(packet);

        // Signal target process exit immediately after the packet.
        monitor.RaiseExited();

        List<float[]> frames = [];
        long expectedStart = 0;

        bool moved = await firstMove.WaitAsync(TestTimeout, token);
        while (moved)
        {
            Assert.Equal(AudioFormat.Caption, enumerator.Current.Format);
            Assert.Equal(AudioFormat.CaptionFrameSize, enumerator.Current.FrameCount);
            Assert.Equal(expectedStart, enumerator.Current.StartSample);
            frames.Add(enumerator.Current.Samples.ToArray());
            expectedStart += enumerator.Current.FrameCount;
            moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token);
        }

        // All 100 ms of audio drained (at least 5 frames).
        Assert.True(frames.Count >= 5, $"Expected at least 5 drained frames, got {frames.Count}.");
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.Contains(ProcessAudioSourceState.Running, states);
        Assert.Equal(ProcessAudioSourceState.SourceEnded, states[^1]);

        // Deterministic resource cleanup: no handle, client, or timer leaks.
        Assert.True(client.IsDisposed);
        Assert.True(monitor.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Target_process_exit_during_silence_completes_cleanly_as_SourceEnded()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        clock.AdvanceMs(300);
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(0f, SyntheticAudioPackets.Peak(enumerator.Current.Samples.Span));

        monitor.RaiseExited();

        // Drain any already-synthesized silence frames until clean completion.
        while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token))
        {
        }

        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.True(client.IsDisposed);
        Assert.True(monitor.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Already_exited_target_process_ends_immediately_as_SourceEnded_without_opening_capture()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            WatchAttachStatus = ProcessWatchAttachStatus.AlreadyExited,
        };

        List<ProcessAudioSourceState> states = [];
        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "gone-app", clock);
        source.StateChanged += states.Add;

        int frameCount = 0;
        await foreach (var _ in source.ReadFramesAsync(token))
        {
            frameCount++;
        }

        Assert.Equal(0, frameCount);
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.Equal([ProcessAudioSourceState.SourceEnded], states);
        Assert.Equal(0, backend.OpenCalls);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Target_process_exiting_just_before_open_completes_as_SourceEnded_and_disposes_monitor()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            MonitorStartsExited = true,
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "short-lived", clock);

        int frameCount = 0;
        await foreach (var _ in source.ReadFramesAsync(token))
        {
            frameCount++;
        }

        Assert.Equal(0, frameCount);
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.Equal(0, backend.OpenCalls);
        Assert.All(backend.CreatedMonitors, m => Assert.True(m.IsDisposed));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task CaptureStopped_after_target_exit_is_treated_as_SourceEnded_not_Error()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        monitor.RaiseExited();
        client.RaiseStopped(new COMException("Invalidated", WindowsAudioErrorMapper.AudclntEDeviceInvalidated));

        Assert.False(await moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.True(client.IsDisposed);
        Assert.True(monitor.IsDisposed);
    }

    [Fact]
    public async Task Target_process_exit_drives_CaptionPipeline_to_SourceEnded()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            CaptureFormat = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        var transcriber = new FakeTranscriber(
            clock,
            _ => new FakeTranscription(new TranscriptionResult(string.Empty, "en"), TimeSpan.Zero));
        await using var pipeline = new CaptionPipeline(transcriber, clock);

        var endedSignal = new TaskCompletionSource<CaptionPipelineStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.StateChanged += state =>
        {
            if (state.Status == CaptionPipelineStatus.SourceEnded)
            {
                endedSignal.TrySetResult(state.Status);
            }
        };

        await pipeline.StartAsync(source, title: "media-player");
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        backend.LatestMonitor!.RaiseExited();

        CaptionPipelineStatus status = await endedSignal.Task.WaitAsync(TestTimeout, token);
        Assert.Equal(CaptionPipelineStatus.SourceEnded, status);
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
    }

    [Fact]
    public async Task Older_os_build_transitions_to_Unsupported_and_throws_typed_exception_with_fix_text()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            Capability = ProcessLoopbackCapabilities.Check(new Version(10, 0, 18363, 0), isWindows: true),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);

        var ex = await Assert.ThrowsAsync<ProcessLoopbackUnsupportedException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        Assert.Equal(ProcessAudioSourceState.Unsupported, source.State);
        Assert.Equal(ProcessLoopbackSupportStatus.Unsupported, ex.Capability.Status);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.False(string.IsNullOrWhiteSpace(ex.FixText));
        Assert.DoesNotContain("20348", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("20348", ex.FixText, StringComparison.Ordinal);
        Assert.Equal(0, backend.WatchAttachCalls);
        Assert.Equal(0, backend.OpenCalls);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Theory]
    [InlineData(unchecked((int)0x80004001))] // E_NOTIMPL
    [InlineData(unchecked((int)0x80070032))] // HRESULT_FROM_WIN32(ERROR_NOT_SUPPORTED)
    [InlineData(unchecked((int)0x80070057))] // E_INVALIDARG
    [InlineData(unchecked((int)0x88890008))] // AUDCLNT_E_UNSUPPORTED_FORMAT
    public async Task Runtime_activation_unsupported_hresult_maps_to_Unsupported_state_and_typed_exception(int hResult)
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            Capability = ProcessLoopbackCapabilities.Check(new Version(10, 0, 19045, 0), isWindows: true),
            OpenException = new COMException("Process loopback activation unsupported", hResult),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);

        var ex = await Assert.ThrowsAsync<ProcessLoopbackUnsupportedException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        Assert.Equal(ProcessAudioSourceState.Unsupported, source.State);
        Assert.Equal(ProcessLoopbackSupportStatus.Unsupported, ex.Capability.Status);
        Assert.Equal(new Version(10, 0, 19045, 0), ex.Capability.DetectedOsVersion);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.False(string.IsNullOrWhiteSpace(ex.FixText));
        Assert.DoesNotContain("20348", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, backend.WatchAttachCalls);
        Assert.Equal(1, backend.OpenCalls);
        Assert.All(backend.CreatedMonitors, m => Assert.True(m.IsDisposed));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Elevated_target_denied_at_watch_attach_throws_typed_error_with_fix_text_and_no_handle_leak()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            WatchAttachStatus = ProcessWatchAttachStatus.AccessDenied,
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 5050, "admin-app", clock);

        var ex = await Assert.ThrowsAsync<ElevatedProcessCaptureException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        Assert.Equal(ProcessAudioSourceState.ElevatedTarget, source.State);
        Assert.Equal(WindowsAudioErrorKind.AccessDenied, ex.ErrorKind);
        Assert.Equal(5050, ex.ProcessId);
        Assert.Equal("admin-app", ex.ProcessName);
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.False(string.IsNullOrWhiteSpace(ex.FixText));
        Assert.Contains("System audio", ex.FixText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, backend.OpenCalls);
        Assert.Empty(backend.CreatedMonitors);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Elevated_target_denied_by_wasapi_open_throws_typed_error_with_fix_text_and_disposes_monitor()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            OpenException = new COMException("Access denied", WindowsAudioErrorMapper.EAccessDenied),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 6060, "elevated-player", clock);

        var ex = await Assert.ThrowsAsync<ElevatedProcessCaptureException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        Assert.Equal(ProcessAudioSourceState.ElevatedTarget, source.State);
        Assert.Equal(6060, ex.ProcessId);
        Assert.Equal("elevated-player", ex.ProcessName);
        Assert.False(string.IsNullOrWhiteSpace(ex.FixText));
        Assert.All(backend.CreatedMonitors, m => Assert.True(m.IsDisposed));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task OpenProcessLoopbackAsync_clears_SynchronizationContext()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();
        var customContext = new RecordingSyncContext();

        SynchronizationContext? previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(customContext);
        try
        {
            await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);

            var moveTask = enumerator.MoveNextAsync().AsTask();
            await WaitUntilAsync(() => backend.LatestClient is not null, token);
            await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

            runCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask.WaitAsync(TestTimeout, token));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        Assert.NotEmpty(backend.ObservedOpenContexts);
        Assert.All(backend.ObservedOpenContexts, ctx => Assert.Null(ctx));
    }

    [Fact]
    public async Task Disposed_state_is_strictly_terminal_and_bounds_wedged_client_teardown()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();
        using var disposeBlocker = new ManualResetEventSlim(initialState: false);

        var options = new WindowsAudioSourceOptions
        {
            DisposeTimeout = TimeSpan.FromMilliseconds(200),
        };
        var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock, options);

        List<ProcessAudioSourceState> states = [];
        source.StateChanged += states.Add;

        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var moveTask = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        client.DisposeBlocker = disposeBlocker;

        try
        {
            var disposeTask = source.DisposeAsync().AsTask();
            Assert.Equal(ProcessAudioSourceState.Disposed, source.State);

            // Firing exit or stop after disposal must never mutate terminal Disposed state.
            monitor.RaiseExited();
            client.RaiseStopped(new InvalidOperationException("Late error"));

            // Advance fake clock past DisposeTimeout so bounded DisposeAsync returns without hanging.
            clock.AdvanceMs(250);
            await disposeTask.WaitAsync(TestTimeout, token);

            // Idempotent second disposal completes immediately.
            await source.DisposeAsync().AsTask().WaitAsync(TestTimeout, token);

            Assert.Equal(ProcessAudioSourceState.Disposed, source.State);
            Assert.Equal(ProcessAudioSourceState.Disposed, states[^1]);
            Assert.True(monitor.IsDisposed);
            Assert.Equal(0, clock.ActiveTimers);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => moveTask.WaitAsync(TestTimeout, token));
            Assert.Equal(ProcessAudioSourceState.Disposed, source.State);
        }
        finally
        {
            disposeBlocker.Set();
        }
    }

    [Fact]
    public async Task Cancellation_while_opening_disposes_monitor_and_never_leaks_handles()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var openGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new FakeProcessLoopbackBackend
        {
            OpenGate = openGate,
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "slow-open", clock);
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        Task readTask = Task.Run(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(runCts.Token))
            {
            }
        }, token);

        await WaitUntilAsync(() => backend.OpenCalls == 1, token);
        runCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => readTask.WaitAsync(TestTimeout, token));
        Assert.Equal(ProcessAudioSourceState.Idle, source.State);
        Assert.All(backend.CreatedMonitors, m => Assert.True(m.IsDisposed));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Bounded_packet_queue_drops_oldest_packets_without_blocking_capture_callback()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            CaptureFormat = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32),
        };
        var options = new WindowsAudioSourceOptions
        {
            PacketQueueCapacity = 4,
            SynthesizeSilence = false,
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "burst-app", clock, options);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        byte[] chunk = SyntheticAudioPackets.Sine(backend.CaptureFormat, durationMs: 20, frequencyHz: 1_000, amplitude: 0.4f);
        for (int i = 0; i < 12; i++)
        {
            clock.AdvanceMs(20);
            client.Push(chunk);
        }

        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.True(source.DroppedPackets >= 1, $"Expected dropped packets when exceeding capacity 4, got {source.DroppedPackets}.");
    }

    [Fact]
    public async Task Huge_clock_jump_caps_synthesised_silence_at_MaxGapSynthesis()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();
        var options = new WindowsAudioSourceOptions
        {
            SilenceThreshold = TimeSpan.FromMilliseconds(100),
            MaxGapSynthesis = TimeSpan.FromSeconds(1),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock, options);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        clock.Jump(TimeSpan.FromHours(1));

        // Wait for the capped silence synthesis tick to yield its first frame before ending the process.
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(0f, SyntheticAudioPackets.Peak(enumerator.Current.Samples.Span));
        backend.LatestMonitor!.RaiseExited();

        int count = 1;
        while (await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token))
        {
            count++;
        }

        // Capped at 1 second = 50 frames (20 ms each).
        Assert.InRange(count, 1, 50);
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
    }

    [Fact]
    public async Task Elevated_target_denied_mid_capture_throws_typed_error_with_fix_text_and_disposes_resources()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();

        await using var source = new ProcessAudioSource(backend, targetProcessId: 6061, "elevated-mid", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        client.RaiseStopped(new COMException("Access denied", WindowsAudioErrorMapper.EAccessDenied));

        var ex = await Assert.ThrowsAsync<ElevatedProcessCaptureException>(() => moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(ProcessAudioSourceState.ElevatedTarget, source.State);
        Assert.Equal(6061, ex.ProcessId);
        Assert.Equal("elevated-mid", ex.ProcessName);
        Assert.False(string.IsNullOrWhiteSpace(ex.FixText));
        Assert.True(client.IsDisposed);
        Assert.True(monitor.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Unexpected_capture_stop_while_target_is_alive_transitions_to_Error_and_disposes_resources()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();

        await using var source = new ProcessAudioSource(backend, targetProcessId: 7070, "live-app", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        client.RaiseStopped(new COMException("Service stopped", WindowsAudioErrorMapper.AudclntEServiceNotRunning));

        await Assert.ThrowsAsync<WindowsAudioException>(() => moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(ProcessAudioSourceState.Error, source.State);
        Assert.True(client.IsDisposed);
        Assert.True(monitor.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Open_failure_after_target_exits_mid_open_completes_as_SourceEnded()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            OpenException = new COMException("Invalid arg", WindowsAudioErrorMapper.EInvalidArg),
        };
        backend.OnOpening = _ => backend.LatestMonitor?.RaiseExited();

        await using var source = new ProcessAudioSource(backend, targetProcessId: 8080, "exiting-app", clock);

        int count = 0;
        await foreach (var _ in source.ReadFramesAsync(token))
        {
            count++;
        }

        Assert.Equal(0, count);
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.All(backend.CreatedMonitors, m => Assert.True(m.IsDisposed));
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Silent_flag_replaces_garbage_payload_with_zero_samples_including_pcm8()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            CaptureFormat = new CaptureWaveFormat(16_000, 1, CaptureSampleEncoding.Pcm8),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "pcm8-app", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        // Non-zero garbage bytes with Silent flag must decode to exact 0.0f (0x80 unsigned PCM8 midpoint).
        byte[] garbage = new byte[320];
        Array.Fill(garbage, (byte)0xFF);
        clock.AdvanceMs(20);
        client.Push(garbage, AudioPacketFlags.Silent);

        Assert.True(await firstMove.WaitAsync(TestTimeout, token));
        Assert.Equal(0f, SyntheticAudioPackets.Peak(enumerator.Current.Samples.Span));
    }

    [Fact]
    public async Task Capture_callback_allocates_zero_bytes_per_packet_after_warmup()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            CaptureFormat = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32),
        };
        var options = new WindowsAudioSourceOptions
        {
            PacketQueueCapacity = 32,
            SynthesizeSilence = false,
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "alloc-check", clock, options);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        await client.Started.WaitAsync(TestTimeout, token);

        byte[] packet = SyntheticAudioPackets.Sine(backend.CaptureFormat, durationMs: 20, frequencyHz: 1_000, amplitude: 0.3f);

        // Warm up JIT / channel writer (40 ms clears the resampler's 48-sample FIR delay to emit a full 20 ms frame).
        clock.AdvanceMs(20);
        client.Push(packet);
        clock.AdvanceMs(20);
        client.Push(packet);
        Assert.True(await firstMove.WaitAsync(TestTimeout, token));

        // Measure only the WASAPI capture callback (ManualAudioClock.Advance uses LINQ internally).
        long allocated = 0;
        for (int i = 0; i < 20; i++)
        {
            clock.AdvanceMs(20);
            long before = GC.GetAllocatedBytesForCurrentThread();
            client.Push(packet);
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }

        Assert.Equal(0, allocated);
    }

    [Fact]
    public async Task Source_can_be_restarted_after_cancellation_and_rejects_reads_after_disposal()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();

        var source = new ProcessAudioSource(backend, targetProcessId: 4242, "restart-app", clock);

        using (var cts1 = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            await using var enum1 = source.ReadFramesAsync(cts1.Token).GetAsyncEnumerator(cts1.Token);
            var move1 = enum1.MoveNextAsync().AsTask();
            await WaitUntilAsync(() => backend.OpenCalls == 1 && backend.LatestClient is not null, token);
            await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

            cts1.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move1.WaitAsync(TestTimeout, token));
        }

        Assert.Equal(ProcessAudioSourceState.Idle, source.State);
        Assert.All(backend.CreatedClients, c => Assert.True(c.IsDisposed));
        Assert.All(backend.CreatedMonitors, m => Assert.True(m.IsDisposed));

        // Second run succeeds cleanly and ends on exit.
        await using (var enum2 = source.ReadFramesAsync(token).GetAsyncEnumerator(token))
        {
            var move2 = enum2.MoveNextAsync().AsTask();
            await WaitUntilAsync(() => backend.OpenCalls == 2 && backend.CreatedClients.Count == 2, token);
            await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);
            Assert.Equal(ProcessAudioSourceState.Running, source.State);

            backend.LatestMonitor!.RaiseExited();
            Assert.False(await move2.WaitAsync(TestTimeout, token));
        }

        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        await source.DisposeAsync();
        Assert.Equal(ProcessAudioSourceState.Disposed, source.State);

        await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });
    }

    [Fact]
    public async Task Concurrent_reader_is_rejected_and_StateChanged_exceptions_do_not_break_cleanup()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        source.StateChanged += _ => throw new InvalidOperationException("Subscriber boom");

        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);
        var moveTask = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        await backend.LatestClient!.Started.WaitAsync(TestTimeout, token);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in source.ReadFramesAsync(token))
            {
            }
        });

        backend.LatestMonitor!.RaiseExited();
        Assert.False(await moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.True(backend.LatestClient!.IsDisposed);
        Assert.True(backend.LatestMonitor!.IsDisposed);
    }

    [Fact]
    public async Task CaptureStopped_arriving_before_exit_callback_fires_transitions_to_SourceEnded_via_sync_probe()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend
        {
            CaptureFormat = new CaptureWaveFormat(48_000, 2, CaptureSampleEncoding.IeeeFloat32),
        };

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        byte[] packet = SyntheticAudioPackets.Sine(backend.CaptureFormat, durationMs: 100, frequencyHz: 1_000, amplitude: 0.5f);
        clock.AdvanceMs(100);
        client.Push(packet);

        // Simulate target exit on the OS kernel handle before the ThreadPool wait callback fires,
        // while NAudio's RecordingStopped (AUDCLNT_E_DEVICE_INVALIDATED) arrives first.
        monitor.MarkExitedWithoutCallback();
        client.RaiseStopped(new COMException("Invalidated", WindowsAudioErrorMapper.AudclntEDeviceInvalidated));

        int frameCount = 0;
        bool moved = await firstMove.WaitAsync(TestTimeout, token);
        while (moved)
        {
            frameCount++;
            moved = await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token);
        }

        Assert.True(frameCount >= 5, $"Expected buffered tail frames to drain cleanly, got {frameCount}.");
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.True(client.IsDisposed);
        Assert.True(monitor.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task CaptureStopped_when_target_exits_during_teardown_rechecks_HasExited_and_transitions_to_SourceEnded()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var backend = new FakeProcessLoopbackBackend();

        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock);
        await using var enumerator = source.ReadFramesAsync(token).GetAsyncEnumerator(token);

        var moveTask = enumerator.MoveNextAsync().AsTask();
        await WaitUntilAsync(() => backend.LatestClient is not null, token);
        var client = backend.LatestClient!;
        var monitor = backend.LatestMonitor!;
        await client.Started.WaitAsync(TestTimeout, token);

        // First HasExited check (ahead of the stopped branch) observes false; subsequent re-check
        // inside the stopped branch observes true (target process finished exiting during stop teardown).
        int probeCount = 0;
        monitor.ExitProbeOverride = () => Interlocked.Increment(ref probeCount) >= 2;

        client.RaiseStopped(new COMException("Invalidated", WindowsAudioErrorMapper.AudclntEDeviceInvalidated));

        Assert.False(await moveTask.WaitAsync(TestTimeout, token));
        Assert.Equal(ProcessAudioSourceState.SourceEnded, source.State);
        Assert.True(client.IsDisposed);
        Assert.True(monitor.IsDisposed);
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Process_loopback_reports_raw_format_discontinuities_and_overflow_gap_synthesis()
    {
        var token = TestContext.Current.CancellationToken;
        var clock = new ManualAudioClock();
        var rawFormat = new CaptureWaveFormat(44_100, 2, CaptureSampleEncoding.IeeeFloat32, 0x3);
        var backend = new FakeProcessLoopbackBackend { CaptureFormat = rawFormat };
        var options = new WindowsAudioSourceOptions
        {
            PacketQueueCapacity = 4,
            SilenceThreshold = TimeSpan.FromMilliseconds(250),
        };

        List<CaptureDiagnosticsEvent> diagnostics = [];
        await using var source = new ProcessAudioSource(backend, targetProcessId: 4242, "media-player", clock, options);
        source.DiagnosticsUpdated += diagnostics.Add;

        using (var runCts = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            await using var enumerator = source.ReadFramesAsync(runCts.Token).GetAsyncEnumerator(runCts.Token);
            var firstMove = enumerator.MoveNextAsync().AsTask();
            await WaitUntilAsync(() => backend.LatestClient is not null, token);
            var client = backend.LatestClient!;
            await client.Started.WaitAsync(TestTimeout, token);

            Assert.Equal(rawFormat, source.RawFormat);
            Assert.Contains(diagnostics, d => d.Kind == CaptureDiagnosticsKind.SessionOpened && d.RawFormat == rawFormat);

            byte[] chunk20ms = SyntheticAudioPackets.Sine(rawFormat, durationMs: 20, frequencyHz: 1_000, amplitude: 0.5f);
            clock.AdvanceMs(20);
            client.Push(chunk20ms, AudioPacketFlags.DataDiscontinuity);
            clock.AdvanceMs(20);
            client.Push(chunk20ms);
            Assert.True(await firstMove.WaitAsync(TestTimeout, token));
            Assert.Equal(1, source.DiscontinuityPackets);

            // Overflow capacity 4 while consumer pauses -> drops 3 chunks (60 ms < 250 ms threshold).
            for (int i = 0; i < 7; i++)
            {
                clock.AdvanceMs(20);
                client.Push(chunk20ms);
            }

            Assert.Equal(3, source.DroppedPackets);
            for (int i = 0; i < 6; i++)
            {
                Assert.True(await enumerator.MoveNextAsync().AsTask().WaitAsync(TestTimeout, token));
            }

            Assert.True(source.SynthesizedSilenceFrames >= 1);
            runCts.Cancel();
        }

        Assert.Null(source.RawFormat);
        Assert.Contains(diagnostics, d =>
            d.Kind == CaptureDiagnosticsKind.SessionStopped
            && d.RawFormat == rawFormat
            && d.DiscontinuityPackets == 1
            && d.DroppedPackets == 3);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + TestTimeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException("Timed out waiting for test condition.");
            }

            await Task.Delay(5, cancellationToken);
        }
    }

    private sealed class RecordingSyncContext : SynchronizationContext
    {
    }
}
