namespace SubFloat.Audio.Windows;

/// <summary>Audio endpoint direction on Windows Core Audio (WASAPI).</summary>
public enum AudioDeviceFlow
{
    /// <summary>Playback endpoint captured via WASAPI loopback.</summary>
    Render,

    /// <summary>Microphone or line-in recording endpoint.</summary>
    Capture,
}

/// <summary>Managed snapshot of an active Windows Core Audio endpoint; holds no COM references.</summary>
public sealed record AudioDeviceInfo(
    string Id,
    string Name,
    AudioDeviceFlow Flow,
    bool IsDefault);
