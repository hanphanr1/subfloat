using SubFloat.Core.Settings;
using SubFloat.Engines.Transcription;
using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Compute;

/// <summary>
/// Effective compute backend selected for speech recognition.
/// Kept backend-agnostic so additional GPU backends (for example DirectML in v0.2) can slot in without changing callers.
/// </summary>
public enum ComputeBackend
{
    Cpu,
    Vulkan,
}

/// <summary>Structured reason explaining why a compute backend was selected or fell back to CPU.</summary>
public enum ComputeSelectionReason
{
    /// <summary>GPU acceleration is active after a verified child-process probe.</summary>
    GpuVerified,

    /// <summary>The user explicitly chose CPU-only mode.</summary>
    UserSelectedCpu,

    /// <summary>GPU acceleration is not supported on the current operating system or architecture.</summary>
    PlatformUnsupported,

    /// <summary>Vulkan native runtime libraries were not found in the application directory.</summary>
    VulkanRuntimeMissing,

    /// <summary>No GPU probe has been recorded yet for this environment.</summary>
    ProbeRequired,

    /// <summary>The stored GPU probe belongs to an older runtime or driver fingerprint.</summary>
    ProbeInvalidated,

    /// <summary>The GPU probe child process timed out and was terminated.</summary>
    ProbeTimedOut,

    /// <summary>The GPU probe child process crashed or exited abnormally.</summary>
    ProbeCrashed,

    /// <summary>The GPU probe completed with no usable Vulkan GPU backend.</summary>
    ProbeFailed,

    /// <summary>A non-Vulkan Whisper native library is already loaded in this process; restart required to use GPU.</summary>
    NativeRuntimeAlreadyLoaded,
}

/// <summary>
/// Immutable result of compute backend selection, including Whisper runtime search order and a user-visible explanation.
/// </summary>
public sealed record ComputeSelection(
    ComputeMode RequestedMode,
    ComputeBackend EffectiveBackend,
    ComputeSelectionReason Reason,
    string UserReason,
    bool NeedsProbe,
    bool RequiresProcessRestart,
    IReadOnlyList<RuntimeLibrary> WhisperRuntimeOrder,
    string? RuntimeFingerprint,
    GpuProbeRecord? UpdatedProbeRecord = null)
{
    /// <summary>Whether Whisper should run with GPU acceleration enabled.</summary>
    public bool UseGpu => EffectiveBackend != ComputeBackend.Cpu;

    /// <summary>
    /// Copies <see cref="UpdatedProbeRecord"/> into <paramref name="settings"/> when a new probe result was produced.
    /// </summary>
    public void ApplyProbeRecord(ComputeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (UpdatedProbeRecord is null)
        {
            return;
        }

        settings.GpuProbe = new GpuProbeRecord
        {
            Result = UpdatedProbeRecord.Result,
            RuntimeFingerprint = UpdatedProbeRecord.RuntimeFingerprint,
            ProbedAt = UpdatedProbeRecord.ProbedAt,
            Detail = UpdatedProbeRecord.Detail,
        };
    }
}

/// <summary>Canonical Whisper native library search orders for CPU and verified Vulkan GPU execution.</summary>
public static class WhisperComputePolicy
{
    public static IReadOnlyList<RuntimeLibrary> CpuRuntimeOrder { get; } =
    [
        RuntimeLibrary.Cpu,
        RuntimeLibrary.CpuNoAvx,
    ];

    public static IReadOnlyList<RuntimeLibrary> VulkanRuntimeOrder { get; } =
    [
        RuntimeLibrary.Vulkan,
        RuntimeLibrary.Cpu,
        RuntimeLibrary.CpuNoAvx,
    ];

    /// <summary>
    /// Strict Vulkan-only search order used inside the isolated <c>--probe-gpu</c> child process so Whisper.net
    /// cannot silently fall back to CPU and report a false positive.
    /// </summary>
    public static IReadOnlyList<RuntimeLibrary> VulkanProbeOnlyOrder { get; } =
    [
        RuntimeLibrary.Vulkan,
    ];
}

/// <summary>Paired effective compute selection and ready-to-use <see cref="WhisperTranscriberOptions"/>.</summary>
public sealed record WhisperComputeBinding(
    ComputeSelection Selection,
    WhisperTranscriberOptions Options);

/// <summary>CPU thread allocation split between ASR and local translation.</summary>
public readonly record struct ComputeThreadAllocation(int AsrThreads, int TranslatorThreads);

/// <summary>
/// Splits CPU threads between ASR and local translation per SPEC §4.6:
/// translator gets <c>max(2, cores/2)</c> while generating, and ASR gets the remaining CPU budget (capped for low CPU load).
/// </summary>
public static class ComputeThreadBudget
{
    private const int MaxAsrCpuThreads = 4;

    public static ComputeThreadAllocation Calculate(int processorCount, bool translatorActive, bool asrUsesGpu)
    {
        int cores = Math.Max(1, processorCount);
        int translatorThreads = Math.Clamp(Math.Max(2, cores / 2), 1, cores);

        int asrThreads;
        if (asrUsesGpu)
        {
            asrThreads = 1;
        }
        else if (translatorActive)
        {
            asrThreads = Math.Clamp(Math.Max(1, cores - translatorThreads), 1, MaxAsrCpuThreads);
        }
        else
        {
            asrThreads = Math.Clamp(cores / 2, 1, MaxAsrCpuThreads);
        }

        return new ComputeThreadAllocation(asrThreads, translatorThreads);
    }
}
