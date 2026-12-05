using System.Runtime.InteropServices;

namespace SubFloat.Audio.Windows.Process;

/// <summary>Support status for Windows WASAPI per-application process loopback capture.</summary>
public enum ProcessLoopbackSupportStatus
{
    /// <summary>The OS build supports WASAPI process loopback capture (Windows 10 version 2004 / build 19041 or later).</summary>
    Supported,

    /// <summary>The OS build or runtime audio stack does not support WASAPI process loopback capture.</summary>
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

/// <summary>Evaluates OS build and runtime activation support for Windows process loopback capture.</summary>
public static class ProcessLoopbackCapabilities
{
    internal const int ENotImpl = unchecked((int)0x80004001);
    internal const int ErrorNotSupportedHResult = unchecked((int)0x80070032);

    /// <summary>
    /// Minimum Windows 10 build that supports per-application WASAPI process loopback
    /// (Windows 10 version 2004, build 19041; matches SPEC §4.7 and NAudio's platform annotation).
    /// </summary>
    public const int MinimumSupportedBuild = 19041;

    /// <summary>Actionable fallback guidance surfaced when process loopback is unavailable.</summary>
    public const string UnsupportedFixText =
        "Switch the audio source to System audio capture, or upgrade to Windows 10 version 2004 (build 19041) or later.";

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
                $"Per-application audio capture requires Windows 10 version 2004 (build {MinimumSupportedBuild}) or later.");
        }

        if (osVersion is null)
        {
            return new ProcessLoopbackCapability(
                ProcessLoopbackSupportStatus.Unsupported,
                null,
                MinimumSupportedBuild,
                $"Per-application audio capture requires Windows 10 version 2004 (build {MinimumSupportedBuild}) or later (OS version could not be determined).");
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
            $"Per-application audio capture requires Windows 10 version 2004 (build {MinimumSupportedBuild}) or later (detected Windows {osVersion}).");
    }

    internal static ProcessLoopbackCapability CreateRuntimeUnsupported(Version? detectedOsVersion, int? hResult = null)
    {
        string versionPart = detectedOsVersion is null ? "this Windows build" : $"Windows {detectedOsVersion}";
        string codePart = hResult.HasValue ? $" (HRESULT 0x{hResult.Value:X8})" : string.Empty;
        return new ProcessLoopbackCapability(
            ProcessLoopbackSupportStatus.Unsupported,
            detectedOsVersion,
            MinimumSupportedBuild,
            $"Per-application audio capture is not supported by the audio engine on {versionPart}{codePart}. Requires Windows 10 version 2004 (build {MinimumSupportedBuild}) or later with process loopback support.");
    }

    internal static bool IsActivationUnsupported(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is ProcessLoopbackUnsupportedException
            or NotImplementedException
            or NotSupportedException
            or PlatformNotSupportedException)
        {
            return true;
        }

        if (exception is COMException com)
        {
            return IsUnsupportedActivationHResult(com.HResult);
        }

        if (exception is WindowsAudioException audioEx
            && audioEx.InnerException is COMException innerCom)
        {
            return IsUnsupportedActivationHResult(innerCom.HResult);
        }

        return false;
    }

    private static bool IsUnsupportedActivationHResult(int hResult) =>
        hResult is ENotImpl
            or ErrorNotSupportedHResult
            or WindowsAudioErrorMapper.EInvalidArg
            or WindowsAudioErrorMapper.AudclntEUnsupportedFormat;
}
