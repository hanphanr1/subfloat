using System.Globalization;
using SubFloat.Core.Settings;

namespace SubFloat.Engines.Compute;

/// <summary>
/// Exit-code contract shared between the parent <see cref="GpuProbe"/> runner and the child
/// <c>SubFloat.exe --probe-gpu</c> worker (<see cref="WhisperVulkanProbeWorker"/>).
/// </summary>
public static class GpuProbeExitCodes
{
    public const int Success = 0;
    public const int UnsupportedPlatform = 10;
    public const int RuntimeMissing = 11;
    public const int LibraryLoadFailed = 12;
    public const int NoGpuDevice = 13;
    public const int NativeRuntimeConflict = 14;
    public const int ProbeError = 15;
    public const int VulkanDriverMissing = 16;

    public static bool IsKnownFailureCode(int exitCode)
        => exitCode is UnsupportedPlatform
            or RuntimeMissing
            or LibraryLoadFailed
            or NoGpuDevice
            or NativeRuntimeConflict
            or ProbeError
            or VulkanDriverMissing;

    public static string Describe(int exitCode) => exitCode switch
    {
        Success => "Vulkan GPU verified.",
        UnsupportedPlatform => "GPU acceleration is not supported on this platform.",
        RuntimeMissing => "Vulkan runtime files are missing.",
        LibraryLoadFailed => "Vulkan native runtime could not be loaded.",
        NoGpuDevice => "No compatible Vulkan GPU device was found.",
        NativeRuntimeConflict => "Another Whisper native runtime was already loaded during probe.",
        ProbeError => "The GPU probe encountered an unexpected error.",
        VulkanDriverMissing => "No Vulkan graphics driver is installed.",
        _ => FormatCrashDetail(exitCode),
    };

    public static string FormatCrashDetail(int exitCode)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"GPU probe exited abnormally (exit code {exitCode}, 0x{unchecked((uint)exitCode):X8}).");
}

/// <summary>High-level classification of a single child-process GPU probe run.</summary>
public enum GpuProbeOutcomeKind
{
    Passed,
    Failed,
    Crashed,
    TimedOut,
}

/// <summary>Result returned by <see cref="IGpuProbe.RunAsync"/>.</summary>
public sealed record GpuProbeOutcome(
    GpuProbeOutcomeKind Kind,
    int? ExitCode,
    string Detail,
    DateTimeOffset ProbedAt,
    TimeSpan Duration)
{
    public bool Passed => Kind == GpuProbeOutcomeKind.Passed;

    /// <summary>
    /// Converts this outcome into a persistable <see cref="GpuProbeRecord"/> bound to <paramref name="runtimeFingerprint"/>.
    /// Any non-<see cref="GpuProbeOutcomeKind.Passed"/> outcome is strictly recorded as <see cref="GpuProbeResult.Failed"/>.
    /// </summary>
    public GpuProbeRecord ToRecord(string runtimeFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeFingerprint);
        return new GpuProbeRecord
        {
            Result = Passed ? GpuProbeResult.Passed : GpuProbeResult.Failed,
            RuntimeFingerprint = runtimeFingerprint,
            ProbedAt = ProbedAt,
            Detail = Detail,
        };
    }
}

/// <summary>Configuration for <see cref="GpuProbe"/>.</summary>
public sealed record GpuProbeOptions
{
    public const string ProbeArgument = "--probe-gpu";
    public const string SuccessLinePrefix = "SUBFLOAT_GPU_PROBE_OK:";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Path to the executable invoked with <see cref="Arguments"/> (typically <c>SubFloat.exe</c>).</summary>
    public string? ExecutablePath { get; init; }

    /// <summary>Arguments passed to the child process. Defaults to <c>["--probe-gpu"]</c>.</summary>
    public IReadOnlyList<string>? Arguments { get; init; }

    /// <summary>Optional working directory for the child process.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>Maximum time the child process is allowed to run before being terminated. Defaults to 15 seconds.</summary>
    public TimeSpan Timeout { get; init; } = DefaultTimeout;

    /// <summary>Upper bound on sanitized diagnostic detail text stored in settings.</summary>
    public int MaxDetailLength { get; init; } = 160;

    public void Validate()
    {
        if (Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(Timeout), Timeout, "Probe timeout must be positive.");
        }

        if (MaxDetailLength < 16 || MaxDetailLength > 512)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxDetailLength), MaxDetailLength, "MaxDetailLength must be between 16 and 512.");
        }
    }
}

/// <summary>Process launch specification passed to <see cref="IGpuProbeProcessRunner"/>.</summary>
public sealed record GpuProbeProcessStartInfo(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null);

/// <summary>Bounded output and exit code produced by a child probe process.</summary>
public sealed record GpuProbeProcessResult(
    int ExitCode,
    string? StandardOutput = null,
    string? StandardError = null);

/// <summary>Abstraction over spawning and awaiting the isolated GPU probe child process.</summary>
public interface IGpuProbeProcessRunner
{
    Task<GpuProbeProcessResult> RunAsync(
        GpuProbeProcessStartInfo startInfo,
        CancellationToken cancellationToken);
}

/// <summary>Runs the isolated child-process GPU probe and classifies its exit code, timeout, or crash.</summary>
public interface IGpuProbe
{
    Task<GpuProbeOutcome> RunAsync(CancellationToken cancellationToken = default);
}
