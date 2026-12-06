using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubFloat.App.Features.Controller;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Audio;
using SubFloat.Core.Settings;
using AudioSettingsModel = SubFloat.Core.Settings.AudioSettings;

namespace SubFloat.App.Features.AudioPreferences;

/// <summary>
/// On-demand audio level monitor backed by <see cref="IAudioSourceFactory"/>.
/// Reads frames on a background task, computes RMS/peak via <see cref="AudioMeterMath.ComputeRmsAndPeak"/> with
/// zero per-frame heap allocations, throttles notifications to ~30 Hz, and releases the source on stop/dispose.
/// </summary>
public sealed class AudioLevelMonitor : IAudioLevelMonitor
{
    private static readonly TimeSpan MinEmitInterval = TimeSpan.FromMilliseconds(33);

    private readonly IAudioSourceFactory _sourceFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    private CancellationTokenSource? _runCts;
    private Task? _pumpTask;
    private IAudioSource? _activeSource;
    private bool _isRunning;
    private bool _disposed;

    public AudioLevelMonitor(
        IAudioSourceFactory sourceFactory,
        TimeProvider? timeProvider = null,
        ILogger<AudioLevelMonitor>? logger = null)
    {
        _sourceFactory = sourceFactory ?? throw new ArgumentNullException(nameof(sourceFactory));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<AudioLevelMonitor>.Instance;
    }

    public bool IsRunning => Volatile.Read(ref _isRunning);

    public event Action<AudioLevelSample>? SampleReceived;

    public event Action<AudioLevelMonitorFailure>? MonitorFailed;

    public async Task<AudioLevelMonitorFailure> StartAsync(AudioSettingsModel settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return AudioLevelMonitorFailure.Generic;
            }

            await StopLockedAsync().ConfigureAwait(false);

            if (settings.Source == AudioSourceKind.Application && settings.ProcessId is not > 0)
            {
                return AudioLevelMonitorFailure.NoProcessSelected;
            }

            IAudioSource source;
            try
            {
                source = _sourceFactory.Create(settings);
            }
            catch (Exception ex)
            {
                AudioLevelMonitorFailure failure = ClassifyFailure(ex);
                _logger.LogWarning("Audio level monitor could not create source: {Failure}.", failure);
                return failure;
            }

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _activeSource = source;
            _runCts = cts;
            Volatile.Write(ref _isRunning, true);
            _pumpTask = Task.Run(() => PumpAsync(source, cts.Token), CancellationToken.None);
            return AudioLevelMonitorFailure.None;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            await StopLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task StopLockedAsync()
    {
        Volatile.Write(ref _isRunning, false);

        CancellationTokenSource? cts = _runCts;
        _runCts = null;
        if (cts is not null)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        Task? pump = _pumpTask;
        _pumpTask = null;
        if (pump is not null)
        {
            try
            {
                await pump.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // Bounded drain so UI navigation never hangs on a stalled audio driver.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Audio level monitor pump ended with an error during stop.");
            }
        }

        IAudioSource? source = _activeSource;
        _activeSource = null;
        if (source is not null)
        {
            try
            {
                await source.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Audio level monitor failed to dispose audio source.");
            }
        }

        cts?.Dispose();
    }

    private async Task PumpAsync(IAudioSource source, CancellationToken cancellationToken)
    {
        long lastEmitTimestamp = 0;
        bool hasEmitted = false;
        float windowMaxRms = 0f;
        float windowMaxPeak = 0f;

        try
        {
            await foreach (AudioFrame frame in source.ReadFramesAsync(cancellationToken).ConfigureAwait(false))
            {
                AudioLevelSample sample = AudioMeterMath.ComputeRmsAndPeak(frame.Samples.Span);
                if (sample.Rms > windowMaxRms)
                {
                    windowMaxRms = sample.Rms;
                }

                if (sample.Peak > windowMaxPeak)
                {
                    windowMaxPeak = sample.Peak;
                }

                long now = _timeProvider.GetTimestamp();
                if (!hasEmitted || _timeProvider.GetElapsedTime(lastEmitTimestamp, now) >= MinEmitInterval)
                {
                    hasEmitted = true;
                    lastEmitTimestamp = now;
                    AudioLevelSample emit = new(windowMaxRms, windowMaxPeak);
                    windowMaxRms = 0f;
                    windowMaxPeak = 0f;
                    RaiseSample(emit);
                }
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                Volatile.Write(ref _isRunning, false);
                RaiseFailure(AudioLevelMonitorFailure.SourceEnded);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Clean stop.
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _isRunning, false);
            AudioLevelMonitorFailure failure = ClassifyFailure(ex);
            _logger.LogWarning("Audio level monitor stopped due to failure: {Failure}.", failure);
            RaiseFailure(failure);
        }
    }

    private void RaiseSample(AudioLevelSample sample)
    {
        try
        {
            SampleReceived?.Invoke(sample);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audio level monitor sample subscriber failed.");
        }
    }

    private void RaiseFailure(AudioLevelMonitorFailure failure)
    {
        try
        {
            MonitorFailed?.Invoke(failure);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Audio level monitor failure subscriber failed.");
        }
    }

    private AudioLevelMonitorFailure ClassifyFailure(Exception ex)
    {
        if (ex is AudioAccessDeniedException)
        {
            return AudioLevelMonitorFailure.AccessDenied;
        }

        if (ex is AudioNoDeviceException or AudioDeviceRemovedException)
        {
            return AudioLevelMonitorFailure.NoDevice;
        }

        if (ex is ElevatedProcessCaptureException)
        {
            return AudioLevelMonitorFailure.ElevatedProcess;
        }

        if (ex is ProcessLoopbackUnsupportedException)
        {
            return AudioLevelMonitorFailure.Unsupported;
        }

        if (ex is ControllerIssueException issue)
        {
            return MapIssue(issue.Code);
        }

        return MapIssue(_sourceFactory.Classify(ex));
    }

    private static AudioLevelMonitorFailure MapIssue(AppIssueCode code) => code switch
    {
        AppIssueCode.AudioAccessDenied => AudioLevelMonitorFailure.AccessDenied,
        AppIssueCode.AudioDeviceLost => AudioLevelMonitorFailure.NoDevice,
        AppIssueCode.AppCaptureBlocked => AudioLevelMonitorFailure.ElevatedProcess,
        AppIssueCode.AppCaptureUnsupported => AudioLevelMonitorFailure.Unsupported,
        AppIssueCode.SourceEnded => AudioLevelMonitorFailure.NoProcessSelected,
        _ => AudioLevelMonitorFailure.Generic,
    };
}
