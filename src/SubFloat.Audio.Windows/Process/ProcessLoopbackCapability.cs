namespace SubFloat.Audio.Windows.Process;

/// <summary>Support status for Windows WASAPI per-application process loopback capture.</summary>
public enum ProcessLoopbackSupportStatus
{
    /// <summary>The OS build supports WASAPI process loopback capture (Windows 10 build 20348 or later).</summary>
    Supported,

    /// <summary>The OS build does not support WASAPI process loopback capture.</summary>
    Unsupported,
}

/// <summary>Typed OS capability check result for Windows per-application audio capture.</summary>
public sealed record ProcessLoopbackCapability(
    ProcessLoopbackSupportStatus Status,
    Version? DetectedOsVersion,
    int MinimumSupportedBuild,
    string? UnsupportedReason)
{
    /// <summary>True when WASAPI process loopback capture is supported on the evaluated OS build.</summary>
    public bool IsSupported => Status == ProcessLoopbackSupportStatus.Supported;
}

/// <summary>Evaluates OS build support for Windows process loopback capture.</summary>
public static class ProcessLoopbackCapabilities
{
    /// <summary>
    /// Minimum Windows 10 build that supports <c>AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK</c>
    /// (Windows 10 build 20348 / Windows Server 2022 / Windows 11 21H2+).
    /// </summary>
    public const int MinimumSupportedBuild = 20348;

    /// <summary>Actionable fallback guidance surfaced when process loopback is unavailable.</summary>
    public const string UnsupportedFixText =
        "Switch the audio source to System audio capture, or upgrade to Windows 10 build 20348 / Windows 11 or later.";

    /// <summary>Capability evaluated against the current operating system.</summary>
    public static ProcessLoopbackCapability Current =>
        Check(Environment.OSVersion.Version, OperatingSystem.IsWindows());

    /// <summary>Evaluates process loopback capability for an explicit OS version and platform flag.</summary>
    public static ProcessLoopbackCapability Check(Version? osVersion, bool isWindows = true)
    {
        if (!isWindows)
        {
            return new ProcessLoopbackCapability(
                ProcessLoopbackSupportStatus.Unsupported,
                osVersion,
                MinimumSupportedBuild,
                $"Per-application audio capture requires Windows 10 build {MinimumSupportedBuild} or later.");
        }

        if (osVersion is null)
        {
            return new ProcessLoopbackCapability(
                ProcessLoopbackSupportStatus.Unsupported,
                null,
                MinimumSupportedBuild,
                $"Per-application audio capture requires Windows 10 build {MinimumSupportedBuild} or later (OS version could not be determined).");
        }

        bool supported = osVersion.Major > 10
            || (osVersion.Major == 10 && (osVersion.Minor > 0 || osVersion.Build >= MinimumSupportedBuild));

        if (supported)
        {
            return new ProcessLoopbackCapability(
                ProcessLoopbackSupportStatus.Supported,
                osVersion,
                MinimumSupportedBuild,
                UnsupportedReason: null);
        }

        return new ProcessLoopbackCapability(
            ProcessLoopbackSupportStatus.Unsupported,
            osVersion,
            MinimumSupportedBuild,
            $"Per-application audio capture requires Windows 10 build {MinimumSupportedBuild} or later (detected Windows {osVersion}).");
    }
}
