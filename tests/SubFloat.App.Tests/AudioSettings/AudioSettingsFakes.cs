using SubFloat.App.Features.AudioPreferences;
using SubFloat.App.Features.Controller;
using SubFloat.App.Features.Shell;
using SubFloat.Audio.Windows;
using SubFloat.Audio.Windows.Process;
using AudioSettingsModel = SubFloat.Core.Settings.AudioSettings;

namespace SubFloat.App.Tests.AudioPreferences;

internal sealed class FakeAudioDeviceEnumerator : IWindowsAudioDeviceEnumerator
{
    public List<AudioDeviceInfo> RenderDevices { get; set; } =
    [
        new("render-default", "Speakers (Test Audio)", AudioDeviceFlow.Render, IsDefault: true),
    ];

    public List<AudioDeviceInfo> CaptureDevices { get; set; } =
    [
        new("mic-default", "USB Microphone", AudioDeviceFlow.Capture, IsDefault: true),
        new("mic-headset", "Headset Microphone", AudioDeviceFlow.Capture, IsDefault: false),
    ];

    public int EnumerateCallCount { get; private set; }

    public IReadOnlyList<AudioDeviceInfo> EnumerateDevices(AudioDeviceFlow flow)
    {
        EnumerateCallCount++;
        return flow == AudioDeviceFlow.Render
            ? [.. RenderDevices]
            : [.. CaptureDevices];
    }

    public AudioDeviceInfo? GetDefaultDevice(AudioDeviceFlow flow)
    {
        List<AudioDeviceInfo> list = flow == AudioDeviceFlow.Render ? RenderDevices : CaptureDevices;
        return list.FirstOrDefault(d => d.IsDefault) ?? list.FirstOrDefault();
    }

    public AudioDeviceInfo? GetDevice(string deviceId) =>
        RenderDevices.Concat(CaptureDevices)
            .FirstOrDefault(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
}

internal sealed class FakeAudioSessionEnumerator : IAudioSessionEnumerator
{
    public List<AudioSessionInfo> Sessions { get; set; } = [];

    public int EnumerateCallCount { get; private set; }

    public IReadOnlyList<AudioSessionInfo> EnumerateSessions()
    {
        EnumerateCallCount++;
        return [.. Sessions];
    }

    public AudioSessionInfo? FindSession(int? preferredProcessId, string? preferredProcessName) =>
        WindowsAudioSessionEnumerator.FindSession(Sessions, preferredProcessId, preferredProcessName);
}

internal sealed class FakeAudioCapabilityProvider(ProcessLoopbackCapability capability) : IAudioCapabilityProvider
{
    public ProcessLoopbackCapability Capability { get; set; } = capability;

    public static FakeAudioCapabilityProvider Supported() =>
        new(ProcessLoopbackCapabilities.Check(new Version(10, 0, 22621, 0), isWindows: true));

    public static FakeAudioCapabilityProvider Unsupported(int build = 18363) =>
        new(ProcessLoopbackCapabilities.Check(new Version(10, 0, build, 0), isWindows: true));

    public ProcessLoopbackCapability GetProcessLoopbackCapability() => Capability;
}

internal sealed class FakeAudioLevelMonitor : IAudioLevelMonitor
{
    public bool IsRunning { get; private set; }

    public int StartCallCount { get; private set; }

    public int StopCallCount { get; private set; }

    public int DisposeCallCount { get; private set; }

    public AudioSettingsModel? LastStartedSettings { get; private set; }

    public AudioLevelMonitorFailure NextStartFailure { get; set; } = AudioLevelMonitorFailure.None;

    public event Action<AudioLevelSample>? SampleReceived;

    public event Action<AudioLevelMonitorFailure>? MonitorFailed;

    public Task<AudioLevelMonitorFailure> StartAsync(AudioSettingsModel settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        StartCallCount++;
        LastStartedSettings = new AudioSettingsModel
        {
            Source = settings.Source,
            DeviceId = settings.DeviceId,
            ProcessId = settings.ProcessId,
            ProcessName = settings.ProcessName,
            IncludeChildren = settings.IncludeChildren,
        };

        if (NextStartFailure != AudioLevelMonitorFailure.None)
        {
            IsRunning = false;
            return Task.FromResult(NextStartFailure);
        }

        IsRunning = true;
        return Task.FromResult(AudioLevelMonitorFailure.None);
    }

    public Task StopAsync()
    {
        StopCallCount++;
        IsRunning = false;
        return Task.CompletedTask;
    }

    public void EmitSample(float rms, float peak) =>
        SampleReceived?.Invoke(new AudioLevelSample(rms, peak));

    public void EmitFailure(AudioLevelMonitorFailure failure)
    {
        IsRunning = false;
        MonitorFailed?.Invoke(failure);
    }

    public ValueTask DisposeAsync()
    {
        DisposeCallCount++;
        IsRunning = false;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeSystemSettingsLauncher : ISystemSettingsLauncher
{
    public int SoundSettingsCalls { get; private set; }

    public int PrivacySettingsCalls { get; private set; }

    public bool Succeeds { get; set; } = true;

    public bool TryOpenSoundSettings()
    {
        SoundSettingsCalls++;
        return Succeeds;
    }

    public bool TryOpenMicrophonePrivacySettings()
    {
        PrivacySettingsCalls++;
        return Succeeds;
    }
}

internal sealed class RecordingMainWindowService : IMainWindowService
{
    public List<string?> ShownPageIds { get; } = [];

    public bool IsOpen { get; private set; }

    public string? ActivePageId { get; private set; }

    public bool CanNavigate(string pageId) => true;

    public bool CanNavigateForFix(AppFixAction fix) => true;

    public bool Navigate(string pageId)
    {
        ActivePageId = pageId;
        return true;
    }

    public bool TryNavigateForFix(AppFixAction fix) => true;

    public void Show(string? pageId = null)
    {
        IsOpen = true;
        ActivePageId = pageId;
        ShownPageIds.Add(pageId);
    }

    public void Hide() => IsOpen = false;
}
