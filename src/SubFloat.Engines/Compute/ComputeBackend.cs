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
/// translator gets <c>max(2, logical/2)</c> while generating, and ASR gets at most one thread per physical core of what is
/// left (capped at four for low CPU load). whisper.cpp slows down when two decode threads share one core's SMT siblings,
/// so a 4-core/8-thread CPU decodes with four threads and a 4-core/4-thread CPU with four (two while translating).
/// </summary>
public static class ComputeThreadBudget
{
    private const int MaxAsrCpuThreads = 4;

    /// <summary>Budget for this machine: <see cref="CpuTopology.PhysicalCoreCount"/> physical cores.</summary>
    public static ComputeThreadAllocation ForThisMachine(bool translatorActive, bool asrUsesGpu)
        => Calculate(CpuTopology.LogicalProcessorCount, CpuTopology.PhysicalCoreCount, translatorActive, asrUsesGpu);

    /// <summary>Budget when only the logical processor count is known: assumes two hardware threads per core.</summary>
    public static ComputeThreadAllocation Calculate(int processorCount, bool translatorActive, bool asrUsesGpu)
        => Calculate(processorCount, CpuTopology.EstimatePhysicalCores(processorCount), translatorActive, asrUsesGpu);

    public static ComputeThreadAllocation Calculate(int processorCount, int physicalCores, bool translatorActive, bool asrUsesGpu)
    {
        int logical = Math.Max(1, processorCount);
        int cores = Math.Clamp(physicalCores, 1, logical);
        int translatorThreads = Math.Clamp(Math.Max(2, logical / 2), 1, logical);

        int asrThreads;
        if (asrUsesGpu)
        {
            asrThreads = 1;
        }
        else
        {
            int available = translatorActive ? logical - translatorThreads : logical;
            asrThreads = Math.Clamp(Math.Min(cores, available), 1, MaxAsrCpuThreads);
        }

        return new ComputeThreadAllocation(asrThreads, translatorThreads);
    }
}
