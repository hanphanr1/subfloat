using System.IO;
using Microsoft.Extensions.Logging;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using SubFloat.Core.Audio;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;

namespace SubFloat.App.Features.Controller.Runtime;

/// <summary>
/// System audio (loopback), microphone and single-app capture from the audio settings; with <c>--demo</c>, a WAV file
/// played at real-time pace instead. Sources are created closed: devices open on the first read.
/// </summary>
public sealed class WindowsAudioSourceFactory : IAudioSourceFactory
{
    /// <summary>The demo clip shipped next to the app (added with the app assets; missing until then).</summary>
    public static string BuiltInDemoFile => Path.Combine(AppContext.BaseDirectory, "Assets", "Demo", "demo.wav");

    private readonly TimeProvider time;
    private readonly string? demoFile;
    private readonly string? dumpAsrWavPath;
    private readonly ILogger<WindowsAudioSourceFactory>? logger;
    private int dumpRunSequence;

    public WindowsAudioSourceFactory(
        TimeProvider time,
        string? demoFile = null,
        string? dumpAsrWavPath = null,
        ILogger<WindowsAudioSourceFactory>? logger = null)
    {
        this.time = time ?? throw new ArgumentNullException(nameof(time));
        this.demoFile = demoFile;
        this.dumpAsrWavPath = string.IsNullOrWhiteSpace(dumpAsrWavPath) ? null : dumpAsrWavPath;
        this.logger = logger;

        if (this.dumpAsrWavPath is not null)
        {
            this.logger?.LogWarning(
                "Diagnostic --dump-asr-wav is active (capped at 10 min); captured audio is being written to disk.");
        }
    }

    public IAudioSource Create(AudioSettings audio)
    {
        ArgumentNullException.ThrowIfNull(audio);

        IAudioSource inner = CreateInner(audio);
        if (dumpAsrWavPath is null)
        {
            return inner;
        }

        int runNumber = Interlocked.Increment(ref dumpRunSequence);
        return new WavTapAudioSource(
            inner,
            dumpAsrWavPath,
            onWarning: logger is null ? null : message => logger.LogWarning("{Message}", message),
            startSequence: runNumber);
    }

    public AppIssueCode Classify(Exception failure) => failure switch
    {
        ControllerIssueException typed => typed.Code,
        ProcessLoopbackUnsupportedException => AppIssueCode.AppCaptureUnsupported,
        ElevatedProcessCaptureException => AppIssueCode.AppCaptureBlocked,
        AudioAccessDeniedException => AppIssueCode.AudioAccessDenied,
        AudioNoDeviceException or AudioDeviceRemovedException or AudioFormatNotSupportedException => AppIssueCode.AudioDeviceLost,
        _ => AudioFailures.Classify(failure),
    };

    internal static string FormatDumpPath(string basePath, int runNumber) =>
        WavTapAudioSource.FormatSuffixedPath(basePath, runNumber);

    private IAudioSource CreateInner(AudioSettings audio)
    {
        if (demoFile is not null)
        {
            return new FileAudioSource(demoFile, time);
        }

        switch (audio.Source)
        {
            case AudioSourceKind.Microphone:
                {
                    var mic = new MicrophoneAudioSource(AudioRouting.DeviceIdFor(audio), time);
                    AttachDiagnostics(mic, "microphone");
                    return mic;
                }

            case AudioSourceKind.Application when audio.ProcessId is > 0 and int processId:
                {
                    ProcessAudioSourceCreationResult created = ProcessAudioSource.TryCreate(processId, audio.ProcessName, time);
                    ProcessAudioSource processSource = created.Source ?? throw new ControllerIssueException(
                        AppIssueCode.AppCaptureUnsupported, "Single-app capture is not supported on this Windows build.");
                    AttachDiagnostics(processSource, "process-loopback");
                    return processSource;
                }

            case AudioSourceKind.Application:
                throw new ControllerIssueException(AppIssueCode.SourceEnded, "No app is selected for capture.");

            default:
                {
                    // System audio follows the default output device; the stored device id belongs to the microphone.
                    var loopback = new LoopbackAudioSource(deviceId: null, time);
                    AttachDiagnostics(loopback, "loopback");
                    return loopback;
                }
        }
    }

    private void AttachDiagnostics(WindowsAudioSourceBase source, string kindLabel)
    {
        if (logger is null)
        {
            return;
        }

        source.DiagnosticsUpdated += evt => LogDiagnostics(logger, kindLabel, evt);
    }

    private void AttachDiagnostics(ProcessAudioSource source, string kindLabel)
    {
        if (logger is null)
        {
            return;
        }

        source.DiagnosticsUpdated += evt => LogDiagnostics(logger, kindLabel, evt);
    }

    internal static void LogDiagnostics(ILogger logger, string kindLabel, CaptureDiagnosticsEvent evt)
    {
        string rawSummary = evt.FormatRawSummary();
        switch (evt.Kind)
        {
            case CaptureDiagnosticsKind.SessionOpened:
                logger.LogInformation(
                    "WASAPI {CaptureKind} opened: raw={RawFormat}, polling={UsingPollingFallback}",
                    kindLabel,
                    rawSummary,
                    evt.UsingPollingFallback);
                break;

            case CaptureDiagnosticsKind.DeviceSwitched:
                logger.LogInformation(
                    "WASAPI {CaptureKind} switched device: raw={RawFormat}, switches={DeviceSwitchCount}, dropped={DroppedPackets}, silenceFrames={SynthesizedSilenceFrames}, discontinuities={DiscontinuityPackets}",
                    kindLabel,
                    rawSummary,
                    evt.DeviceSwitchCount,
                    evt.DroppedPackets,
                    evt.SynthesizedSilenceFrames,
                    evt.DiscontinuityPackets);
                break;

            case CaptureDiagnosticsKind.PollingFallbackActivated:
                logger.LogWarning(
                    "WASAPI {CaptureKind} event-sync saw sustained discontinuities; switched to polling sync (40 ms buffer): raw={RawFormat}, discontinuities={DiscontinuityPackets}",
                    kindLabel,
                    rawSummary,
                    evt.DiscontinuityPackets);
                break;

            case CaptureDiagnosticsKind.PollingFallbackFailed:
                logger.LogWarning(
                    "WASAPI {CaptureKind} polling-sync fallback failed; continuing with event-sync capture: raw={RawFormat}, discontinuities={DiscontinuityPackets}",
                    kindLabel,
                    rawSummary,
                    evt.DiscontinuityPackets);
                break;

            case CaptureDiagnosticsKind.SessionStopped:
                logger.LogInformation(
                    "WASAPI {CaptureKind} stopped: raw={RawFormat}, dropped={DroppedPackets}, silenceFrames={SynthesizedSilenceFrames}, discontinuities={DiscontinuityPackets}, discontinuityGapMs={DiscontinuityGapMs}, maxDiscontinuityGapMs={MaxDiscontinuityGapMs}, switches={DeviceSwitchCount}, polling={UsingPollingFallback}",
                    kindLabel,
                    rawSummary,
                    evt.DroppedPackets,
                    evt.SynthesizedSilenceFrames,
                    evt.DiscontinuityPackets,
                    evt.DiscontinuityGapMs,
                    evt.MaxDiscontinuityGapMs,
                    evt.DeviceSwitchCount,
                    evt.UsingPollingFallback);
                break;
        }
    }
}
