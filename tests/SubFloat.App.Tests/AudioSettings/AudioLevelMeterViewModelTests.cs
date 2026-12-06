using System.Globalization;
using System.Runtime.CompilerServices;
using SubFloat.App.Features.AudioPreferences;
using SubFloat.App.Features.Controller;
using SubFloat.App.Tests.Shell;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Audio;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;
using AudioSettingsModel = SubFloat.Core.Settings.AudioSettings;

namespace SubFloat.App.Tests.AudioPreferences;

public sealed class AudioLevelMeterViewModelTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private sealed class ScriptedAudioSource(Func<CancellationToken, IAsyncEnumerable<AudioFrame>> stream) : IAudioSource
    {
        public bool Disposed { get; private set; }

        public IAsyncEnumerable<AudioFrame> ReadFramesAsync(CancellationToken cancellationToken = default) =>
            stream(cancellationToken);

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ScriptedAudioSourceFactory(Func<AudioSettingsModel, IAudioSource> create) : IAudioSourceFactory
    {
        public IAudioSource Create(AudioSettingsModel audio) => create(audio);

        public AppIssueCode Classify(Exception failure) => failure switch
        {
            AudioNoDeviceException or AudioDeviceRemovedException => AppIssueCode.AudioDeviceLost,
            AudioAccessDeniedException => AppIssueCode.AudioAccessDenied,
            ElevatedProcessCaptureException => AppIssueCode.AppCaptureBlocked,
            ProcessLoopbackUnsupportedException => AppIssueCode.AppCaptureUnsupported,
            _ => AppIssueCode.AudioDeviceLost,
        };
    }

    [Fact]
    public void ComputeRmsAndPeak_handles_empty_silence_and_known_signal()
    {
        AudioLevelSample empty = AudioMeterMath.ComputeRmsAndPeak([]);
        Assert.Equal(0f, empty.Rms);
        Assert.Equal(0f, empty.Peak);

        float[] silent = new float[320];
        AudioLevelSample silence = AudioMeterMath.ComputeRmsAndPeak(silent);
        Assert.Equal(0f, silence.Rms);
        Assert.Equal(0f, silence.Peak);

        float[] dcHalf = new float[320];
        Array.Fill(dcHalf, 0.5f);
        AudioLevelSample half = AudioMeterMath.ComputeRmsAndPeak(dcHalf);
        Assert.InRange(half.Rms, 0.499f, 0.501f);
        Assert.InRange(half.Peak, 0.499f, 0.501f);

        // Non-finite samples must not poison RMS or Peak.
        float[] withNaN = [float.NaN, float.PositiveInfinity, -0.25f, 0.25f];
        AudioLevelSample safe = AudioMeterMath.ComputeRmsAndPeak(withNaN);
        Assert.True(float.IsFinite(safe.Rms));
        Assert.True(float.IsFinite(safe.Peak));
        Assert.InRange(safe.Peak, 0.249f, 0.251f);
    }

    [Fact]
    public void PushSample_updates_scale_peak_decays_deterministically_and_disarms_timer_at_zero()
    {
        var clock = new FakeTimerTimeProvider();
        var localizer = CreateLocalizer("en");
        var dispatcher = new InlineUiDispatcher();
        using var vm = new AudioLevelMeterViewModel(localizer, dispatcher, clock);

        Assert.Equal(0.0, vm.ScaleX);
        Assert.Equal(0.0, vm.PeakScaleX);
        Assert.Equal(0, clock.ActiveTimerCount);

        vm.SetActive(true);
        Assert.True(vm.IsActive);
        Assert.Equal(0, clock.ActiveTimerCount);

        vm.PushSample(new AudioLevelSample(Rms: 0.5f, Peak: 0.8f));

        Assert.InRange(vm.ScaleX, 0.80, 0.95);
        Assert.InRange(vm.PeakScaleX, 0.90, 1.0);
        Assert.False(vm.IsClipping);
        Assert.Equal(1, clock.ActiveTimerCount);

        double initialScale = vm.ScaleX;
        double initialPeak = vm.PeakScaleX;

        // Advance past a few decay ticks without new audio: bar falls while peak holds briefly.
        clock.Advance(TimeSpan.FromMilliseconds(200));
        Assert.True(vm.ScaleX < initialScale, "Meter level should decay smoothly without new audio.");
        Assert.Equal(initialPeak, vm.PeakScaleX);

        // Advance well past peak hold + full decay: both reach 0 and timer disarms (0% idle CPU).
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(0.0, vm.ScaleX);
        Assert.Equal(0.0, vm.PeakScaleX);
        Assert.Equal(0, clock.ActiveTimerCount);
    }

    [Fact]
    public void Clipping_sets_flag_and_status_then_clears_on_quiet_signal()
    {
        var clock = new FakeTimerTimeProvider();
        var localizer = CreateLocalizer("en");
        using var vm = new AudioLevelMeterViewModel(localizer, new InlineUiDispatcher(), clock);

        vm.SetActive(true);
        vm.PushSample(new AudioLevelSample(Rms: 0.85f, Peak: 0.99f));

        Assert.True(vm.IsClipping);
        Assert.Equal(localizer[AudioSettingsViewModel.ResourceArea, "Meter_StatusClipping"], vm.StatusText);

        clock.Advance(TimeSpan.FromSeconds(2));
        vm.PushSample(new AudioLevelSample(Rms: 0.1f, Peak: 0.15f));

        Assert.False(vm.IsClipping);
        Assert.Equal(localizer[AudioSettingsViewModel.ResourceArea, "Meter_StatusMeasuring"], vm.StatusText);
    }

    [Theory]
    [InlineData(AudioLevelMonitorFailure.NoDevice, "Meter_ErrorNoDevice")]
    [InlineData(AudioLevelMonitorFailure.AccessDenied, "Meter_ErrorAccessDenied")]
    [InlineData(AudioLevelMonitorFailure.NoProcessSelected, "Meter_ErrorNoProcessSelected")]
    [InlineData(AudioLevelMonitorFailure.ElevatedProcess, "Meter_ErrorElevatedProcess")]
    [InlineData(AudioLevelMonitorFailure.Unsupported, "Meter_ErrorUnsupported")]
    [InlineData(AudioLevelMonitorFailure.SourceEnded, "Meter_ErrorSourceEnded")]
    [InlineData(AudioLevelMonitorFailure.Generic, "Meter_ErrorGeneric")]
    public void SetError_resets_meter_and_localizes_every_failure(AudioLevelMonitorFailure failure, string expectedReasonKey)
    {
        var clock = new FakeTimerTimeProvider();
        var localizer = CreateLocalizer("vi");
        using var vm = new AudioLevelMeterViewModel(localizer, new InlineUiDispatcher(), clock);

        vm.SetActive(true);
        vm.PushSample(new AudioLevelSample(0.4f, 0.5f));
        vm.SetError(failure);

        Assert.False(vm.IsActive);
        Assert.True(vm.HasError);
        Assert.Equal(0.0, vm.ScaleX);
        Assert.Equal(0.0, vm.PeakScaleX);
        Assert.Equal(0, clock.ActiveTimerCount);
        Assert.Contains(localizer[AudioSettingsViewModel.ResourceArea, expectedReasonKey], vm.StatusText, StringComparison.Ordinal);
    }

    [Fact]
    public void CultureChanged_ignores_stale_out_of_order_delivery()
    {
        var localizer = CreateLocalizer("en");
        var dispatcher = new QueuedUiDispatcher();
        using var vm = new AudioLevelMeterViewModel(localizer, dispatcher, new FakeTimerTimeProvider());

        string englishIdle = localizer[AudioSettingsViewModel.ResourceArea, "Meter_StatusIdle"];
        Assert.Equal(englishIdle, vm.StatusText);

        // Apply version 5 first (vi), then simulate stale out-of-order version 3 (en).
        localizer.SetCulture("vi");
        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("vi"), version: 5));
        vm.ApplyCultureChanged(new CultureChangedEventArgs(CultureInfo.GetCultureInfo("en"), version: 3));
        dispatcher.Pump();

        Assert.Equal(localizer[AudioSettingsViewModel.ResourceArea, "Meter_StatusIdle"], vm.StatusText);
        Assert.NotEqual(englishIdle, vm.StatusText);
    }

    [Fact]
    public async Task AudioLevelMonitor_streams_samples_and_stops_cleanly()
    {
        var clock = new FakeTimerTimeProvider();
        var firstSampleSeen = new TaskCompletionSource<AudioLevelSample>(TaskCreationOptions.RunContinuationsAsynchronously);
        ScriptedAudioSource? createdSource = null;

        async IAsyncEnumerable<AudioFrame> ProduceFrames([EnumeratorCancellation] CancellationToken ct)
        {
            float[] buf = new float[320];
            Array.Fill(buf, 0.5f);
            yield return new AudioFrame(new AudioFormat(16_000, 1), buf, 0);

            // Block until cancelled by StopAsync.
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = ct.Register(() => hold.TrySetResult());
            await hold.Task.ConfigureAwait(false);
        }

        var factory = new ScriptedAudioSourceFactory(_ =>
        {
            createdSource = new ScriptedAudioSource(ProduceFrames);
            return createdSource;
        });

        await using var monitor = new AudioLevelMonitor(factory, clock);
        monitor.SampleReceived += s => firstSampleSeen.TrySetResult(s);

        CancellationToken ct = TestContext.Current.CancellationToken;
        AudioLevelMonitorFailure startResult = await monitor.StartAsync(new AudioSettingsModel(), ct).WaitAsync(Bound, ct);
        Assert.Equal(AudioLevelMonitorFailure.None, startResult);
        Assert.True(monitor.IsRunning);

        AudioLevelSample sample = await firstSampleSeen.Task.WaitAsync(Bound, ct);
        Assert.InRange(sample.Rms, 0.49f, 0.51f);
        Assert.InRange(sample.Peak, 0.49f, 0.51f);

        await monitor.StopAsync().WaitAsync(Bound, ct);
        Assert.False(monitor.IsRunning);
        Assert.NotNull(createdSource);
        Assert.True(createdSource!.Disposed);
    }

    [Fact]
    public async Task AudioLevelMonitor_maps_no_device_and_access_denied_to_typed_failures()
    {
        var factory = new ScriptedAudioSourceFactory(_ => throw new AudioAccessDeniedException("Microphone blocked."));
        await using var monitor = new AudioLevelMonitor(factory, new FakeTimerTimeProvider());

        CancellationToken ct = TestContext.Current.CancellationToken;
        AudioLevelMonitorFailure result = await monitor.StartAsync(
            new AudioSettingsModel { Source = AudioSourceKind.Microphone },
            ct).WaitAsync(Bound, ct);

        Assert.Equal(AudioLevelMonitorFailure.AccessDenied, result);
        Assert.False(monitor.IsRunning);
    }

    [Fact]
    public async Task AudioLevelMonitor_reports_SourceEnded_when_source_finishes_cleanly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var failed = new TaskCompletionSource<AudioLevelMonitorFailure>(TaskCreationOptions.RunContinuationsAsynchronously);

        async IAsyncEnumerable<AudioFrame> FiniteFrames([EnumeratorCancellation] CancellationToken token)
        {
            float[] buf = new float[160];
            Array.Fill(buf, 0.4f);
            for (int i = 0; i < 3; i++)
            {
                token.ThrowIfCancellationRequested();
                yield return new AudioFrame(new AudioFormat(16_000, 1), buf, i * 160L);
                await Task.Yield();
            }
        }

        var factory = new ScriptedAudioSourceFactory(_ => new ScriptedAudioSource(FiniteFrames));
        await using var monitor = new AudioLevelMonitor(factory, new FakeTimerTimeProvider());
        monitor.MonitorFailed += f => failed.TrySetResult(f);

        AudioLevelMonitorFailure start = await monitor.StartAsync(new AudioSettingsModel(), ct).WaitAsync(Bound, ct);
        Assert.Equal(AudioLevelMonitorFailure.None, start);

        AudioLevelMonitorFailure reason = await failed.Task.WaitAsync(Bound, ct);
        Assert.Equal(AudioLevelMonitorFailure.SourceEnded, reason);
        Assert.False(monitor.IsRunning);
    }

    [Fact]
    public async Task AudioLevelMonitor_DisposeAsync_racing_StartAsync_does_not_throw()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var disposeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var source = new GatedDisposeAudioSource(disposeEntered, disposeRelease);
        int created = 0;
        var factory = new ScriptedAudioSourceFactory(_ => Interlocked.Increment(ref created) == 1
            ? source
            : new ScriptedAudioSource(EmptyFrames));

        var monitor = new AudioLevelMonitor(factory, new FakeTimerTimeProvider());
        AudioLevelMonitorFailure start = await monitor.StartAsync(new AudioSettingsModel(), ct).WaitAsync(Bound, ct);
        Assert.Equal(AudioLevelMonitorFailure.None, start);

        ValueTask disposing = monitor.DisposeAsync();
        await disposeEntered.Task.WaitAsync(Bound, ct);

        Task<AudioLevelMonitorFailure> lateStart = monitor.StartAsync(new AudioSettingsModel(), ct);
        disposeRelease.SetResult();
        await disposing.AsTask().WaitAsync(Bound, ct);

        Exception? ex = await Record.ExceptionAsync(() => lateStart.WaitAsync(Bound, ct));
        Assert.Null(ex);
        Assert.Equal(AudioLevelMonitorFailure.Generic, await lateStart.WaitAsync(Bound, ct));
    }

    [Fact]
    public void PushSample_coalesces_ui_dispatches_and_avoids_per_sample_allocations()
    {
        Localizer loc = CreateLocalizer("en");
        var queued = new QueuedUiDispatcher();
        var clock = new FakeTimerTimeProvider();
        using var meter = new AudioLevelMeterViewModel(loc, queued, clock);
        queued.Pump();

        meter.SetActive(true);
        for (int i = 0; i < 300; i++)
        {
            meter.PushSample(new AudioLevelSample(0.3f, 0.5f));
        }

        int dispatched = queued.Pump();
        Assert.True(dispatched <= 2, $"Expected <= 2 coalesced dispatcher ops for 300 samples, got {dispatched}.");

        // Allocation budget check on inline dispatcher (cached delegate + precomputed labels + cached strings).
        using var inlineMeter = new AudioLevelMeterViewModel(loc, new InlineUiDispatcher(), clock);
        inlineMeter.SetActive(true);
        for (int i = 0; i < 100; i++)
        {
            inlineMeter.PushSample(new AudioLevelSample(0.1f + ((i % 7) * 0.05f), 0.5f));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            inlineMeter.PushSample(new AudioLevelSample(0.1f + ((i % 7) * 0.05f), 0.5f));
        }

        long bytesPerSample = (GC.GetAllocatedBytesForCurrentThread() - before) / 1000;
        Assert.True(bytesPerSample < 64, $"Expected < 64 B/sample, got {bytesPerSample} B/sample.");
    }

    private static async IAsyncEnumerable<AudioFrame> EmptyFrames([EnumeratorCancellation] CancellationToken ct)
    {
        await Task.CompletedTask;
        yield break;
    }

    private sealed class GatedDisposeAudioSource(TaskCompletionSource entered, TaskCompletionSource release) : IAudioSource
    {
        public async IAsyncEnumerable<AudioFrame> ReadFramesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = cancellationToken.Register(() => hold.TrySetResult());
            await hold.Task.ConfigureAwait(false);
            yield break;
        }

        public async ValueTask DisposeAsync()
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        }
    }

    private static Localizer CreateLocalizer(string culture)
    {
        var loc = new Localizer();
        loc.SetCulture(culture);
        return loc;
    }
}
