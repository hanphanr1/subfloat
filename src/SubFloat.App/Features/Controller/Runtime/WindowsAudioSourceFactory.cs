using System.IO;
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
public sealed class WindowsAudioSourceFactory(TimeProvider time, string? demoFile = null) : IAudioSourceFactory
{
    /// <summary>The demo clip shipped next to the app (added with the app assets; missing until then).</summary>
    public static string BuiltInDemoFile => Path.Combine(AppContext.BaseDirectory, "Assets", "Demo", "demo.wav");

    private readonly TimeProvider time = time ?? throw new ArgumentNullException(nameof(time));

    public IAudioSource Create(AudioSettings audio)
    {
        ArgumentNullException.ThrowIfNull(audio);
        if (demoFile is not null)
        {
            return new FileAudioSource(demoFile, time);
        }

        switch (audio.Source)
        {
            case AudioSourceKind.Microphone:
                return new MicrophoneAudioSource(AudioRouting.DeviceIdFor(audio), time);
            case AudioSourceKind.Application when audio.ProcessId is > 0 and int processId:
                ProcessAudioSourceCreationResult created = ProcessAudioSource.TryCreate(processId, audio.ProcessName, time);
                return created.Source ?? throw new ControllerIssueException(
                    AppIssueCode.AppCaptureUnsupported, "Single-app capture is not supported on this Windows build.");
            case AudioSourceKind.Application:
                throw new ControllerIssueException(AppIssueCode.SourceEnded, "No app is selected for capture.");
            default:
                // System audio follows the default output device; the stored device id belongs to the microphone.
                return new LoopbackAudioSource(deviceId: null, time);
        }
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
}
