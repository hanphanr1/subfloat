using SubFloat.Core.Settings;
using SubFloat.Engines.Transcription;
using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Compute;

/// <summary>
/// Selects CPU vs Vulkan GPU compute for Whisper based on user setting (<see cref="ComputeMode"/>),
/// host environment, stored <see cref="GpuProbeRecord"/>, and current runtime/driver fingerprint.
/// <para>
/// Safety invariant: GPU is enabled only after a passing child-process probe matching the current runtime
/// fingerprint. A failed, timed-out, crashed, missing, or stale probe always falls back to CPU with a
/// clear user-visible reason.
/// </para>
/// </summary>
public sealed class ComputeSelector
{
    private readonly IGpuProbe _probe;
    private readonly IRuntimeFingerprintProvider _fingerprintProvider;
    private readonly IGpuEnvironment _environment;
    private readonly IWhisperRuntimeControl _runtimeControl;
    private readonly TimeProvider _timeProvider;

    public ComputeSelector(
        IGpuProbe? probe = null,
        IRuntimeFingerprintProvider? fingerprintProvider = null,
        IGpuEnvironment? environment = null,
        IWhisperRuntimeControl? runtimeControl = null,
        TimeProvider? timeProvider = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        _probe = probe ?? new GpuProbe(timeProvider: _timeProvider);
        _fingerprintProvider = fingerprintProvider ?? new RuntimeFingerprintProvider();
        _environment = environment ?? new DefaultGpuEnvironment();
        _runtimeControl = runtimeControl ?? WhisperRuntimeControl.Default;
    }

    /// <summary>
    /// Evaluates compute selection synchronously against the stored probe record without spawning a child process.
    /// When a probe is missing or invalidated, returns CPU with <see cref="ComputeSelection.NeedsProbe"/> set to
    /// <see langword="true"/> so callers can invoke <see cref="SelectAsync"/>.
    /// </summary>
    public ComputeSelection Evaluate(ComputeSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        ComputeMode mode = settings.Mode;
        if (!Enum.IsDefined(mode))
        {
            return CpuSelection(
                ComputeMode.Cpu,
                ComputeSelectionReason.UserSelectedCpu,
                "Using CPU (unknown compute mode fell back to CPU).",
                needsProbe: false,
                fingerprint: null);
        }

        if (mode == ComputeMode.Cpu)
        {
            return CpuSelection(
                mode,
                ComputeSelectionReason.UserSelectedCpu,
                "Using CPU (selected in settings).",
                needsProbe: false,
                fingerprint: null);
        }

        if (!_environment.IsPlatformSupported)
        {
            return CpuSelection(
                mode,
                ComputeSelectionReason.PlatformUnsupported,
                FormatFallbackMessage(mode, "GPU acceleration is only supported on Windows x64."),
                needsProbe: false,
                fingerprint: null);
        }

        if (!_environment.IsVulkanRuntimePresent)
        {
            return CpuSelection(
                mode,
                ComputeSelectionReason.VulkanRuntimeMissing,
                FormatFallbackMessage(mode, "Vulkan runtime files are not installed in this build."),
                needsProbe: false,
                fingerprint: null);
        }

        string currentFingerprint = _fingerprintProvider.GetFingerprint();
        if (string.IsNullOrWhiteSpace(currentFingerprint))
        {
            return CpuSelection(
                mode,
                ComputeSelectionReason.ProbeFailed,
                FormatFallbackMessage(mode, "Runtime fingerprint could not be determined."),
                needsProbe: false,
                fingerprint: null);
        }

        GpuProbeRecord? record = settings.GpuProbe;
        GpuProbeResult storedResult = record is not null && Enum.IsDefined(record.Result)
            ? record.Result
            : GpuProbeResult.Unknown;

        if (record is null || storedResult == GpuProbeResult.Unknown)
        {
            return CpuSelection(
                mode,
                ComputeSelectionReason.ProbeRequired,
                FormatFallbackMessage(mode, "GPU probe has not run yet."),
                needsProbe: true,
                fingerprint: currentFingerprint);
        }

        bool fingerprintMatches = !string.IsNullOrWhiteSpace(record.RuntimeFingerprint)
            && string.Equals(record.RuntimeFingerprint, currentFingerprint, StringComparison.Ordinal);

        if (!fingerprintMatches)
        {
            return CpuSelection(
                mode,
                ComputeSelectionReason.ProbeInvalidated,
                FormatFallbackMessage(mode, "Runtime or graphics driver changed; GPU probe must run again."),
                needsProbe: true,
                fingerprint: currentFingerprint);
        }

        if (storedResult == GpuProbeResult.Passed)
        {
            return new ComputeSelection(
                RequestedMode: mode,
                EffectiveBackend: ComputeBackend.Vulkan,
                Reason: ComputeSelectionReason.GpuVerified,
                UserReason: FormatVulkanVerifiedMessage(record.Detail),
                NeedsProbe: false,
                RequiresProcessRestart: false,
                WhisperRuntimeOrder: WhisperComputePolicy.VulkanRuntimeOrder,
                RuntimeFingerprint: currentFingerprint);
        }

        string storedDetail = string.IsNullOrWhiteSpace(record.Detail)
            ? "the previous GPU probe failed."
            : record.Detail;

        return CpuSelection(
            mode,
            ComputeSelectionReason.ProbeFailed,
            FormatFallbackMessage(mode, storedDetail),
            needsProbe: false,
            fingerprint: currentFingerprint);
    }

    /// <summary>
    /// Evaluates compute selection and runs the out-of-process GPU probe when needed (or when
    /// <paramref name="forceReprobe"/> is <see langword="true"/> for a non-CPU mode on a Vulkan-capable host).
    /// Returns a <see cref="ComputeSelection"/> whose <see cref="ComputeSelection.UpdatedProbeRecord"/> can be
    /// persisted back into <see cref="ComputeSettings"/>.
    /// </summary>
    public async Task<ComputeSelection> SelectAsync(
        ComputeSettings settings,
        bool forceReprobe = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        ComputeSelection evaluated = Evaluate(settings);
        bool canProbe = evaluated.RequestedMode != ComputeMode.Cpu
            && evaluated.Reason is not ComputeSelectionReason.PlatformUnsupported
            and not ComputeSelectionReason.VulkanRuntimeMissing
            && !string.IsNullOrWhiteSpace(evaluated.RuntimeFingerprint);

        if (!evaluated.NeedsProbe && !(forceReprobe && canProbe))
        {
            return evaluated;
        }

        string currentFingerprint = evaluated.RuntimeFingerprint!;
        GpuProbeOutcome outcome = await _probe.RunAsync(cancellationToken).ConfigureAwait(false);
        GpuProbeRecord updatedRecord = outcome.ToRecord(currentFingerprint);

        if (outcome.Passed)
        {
            return new ComputeSelection(
                RequestedMode: evaluated.RequestedMode,
                EffectiveBackend: ComputeBackend.Vulkan,
                Reason: ComputeSelectionReason.GpuVerified,
                UserReason: FormatVulkanVerifiedMessage(outcome.Detail),
                NeedsProbe: false,
                RequiresProcessRestart: false,
                WhisperRuntimeOrder: WhisperComputePolicy.VulkanRuntimeOrder,
                RuntimeFingerprint: currentFingerprint,
                UpdatedProbeRecord: updatedRecord);
        }

        ComputeSelectionReason reason = outcome.Kind switch
        {
            GpuProbeOutcomeKind.TimedOut => ComputeSelectionReason.ProbeTimedOut,
            GpuProbeOutcomeKind.Crashed => ComputeSelectionReason.ProbeCrashed,
            _ => ComputeSelectionReason.ProbeFailed,
        };

        return CpuSelection(
            evaluated.RequestedMode,
            reason,
            FormatFallbackMessage(evaluated.RequestedMode, outcome.Detail),
            needsProbe: false,
            fingerprint: currentFingerprint,
            updatedProbeRecord: updatedRecord);
    }

    /// <summary>
    /// Wires a <see cref="ComputeSelection"/> to <see cref="WhisperTranscriberOptions"/> and
    /// <see cref="IWhisperRuntimeControl"/> while respecting the process-wide CPU-first native load invariant.
    /// If a CPU native library is already loaded in this process, falls back to CPU and flags
    /// <see cref="ComputeSelection.RequiresProcessRestart"/>.
    /// </summary>
    public WhisperComputeBinding BindWhisperOptions(
        ComputeSelection selection,
        WhisperTranscriberOptions? baseOptions = null)
    {
        ArgumentNullException.ThrowIfNull(selection);
        WhisperTranscriberOptions options = baseOptions ?? new WhisperTranscriberOptions();

        if (!selection.UseGpu)
        {
            if (_runtimeControl.LoadedLibrary is null)
            {
                _runtimeControl.ConfigureBeforeFirstLoad(WhisperComputePolicy.CpuRuntimeOrder);
            }

            WhisperTranscriberOptions cpuOptions = options with
            {
                UseGpu = false,
                RuntimeLibraryOrder = WhisperComputePolicy.CpuRuntimeOrder,
            };

            return new WhisperComputeBinding(selection, cpuOptions);
        }

        RuntimeLibrary? loaded = _runtimeControl.LoadedLibrary;
        if (loaded == RuntimeLibrary.Vulkan)
        {
            WhisperTranscriberOptions gpuOptions = options with
            {
                UseGpu = true,
                RuntimeLibraryOrder = WhisperComputePolicy.VulkanRuntimeOrder,
            };

            return new WhisperComputeBinding(selection, gpuOptions);
        }

        if (loaded is null)
        {
            bool configured = _runtimeControl.ConfigureBeforeFirstLoad(WhisperComputePolicy.VulkanRuntimeOrder);
            if (configured || _runtimeControl.LoadedLibrary == RuntimeLibrary.Vulkan)
            {
                WhisperTranscriberOptions gpuOptions = options with
                {
                    UseGpu = true,
                    RuntimeLibraryOrder = WhisperComputePolicy.VulkanRuntimeOrder,
                };

                return new WhisperComputeBinding(selection, gpuOptions);
            }
        }

        ComputeSelection restartFallback = selection with
        {
            EffectiveBackend = ComputeBackend.Cpu,
            Reason = ComputeSelectionReason.NativeRuntimeAlreadyLoaded,
            UserReason = "Whisper CPU runtime is already loaded in this session; restart SubFloat to enable Vulkan GPU.",
            NeedsProbe = false,
            RequiresProcessRestart = true,
            WhisperRuntimeOrder = WhisperComputePolicy.CpuRuntimeOrder,
        };

        WhisperTranscriberOptions fallbackOptions = options with
        {
            UseGpu = false,
            RuntimeLibraryOrder = WhisperComputePolicy.CpuRuntimeOrder,
        };

        return new WhisperComputeBinding(restartFallback, fallbackOptions);
    }

    /// <summary>
    /// Reconciles a Vulkan <see cref="WhisperComputeBinding"/> against the library Whisper.net actually loaded
    /// after the first factory load. If Vulkan silently fell back to CPU (or failed to load), returns a CPU binding
    /// with the CPU thread budget and a <see cref="GpuProbeResult.Failed"/> record ready to persist.
    /// </summary>
    public WhisperComputeBinding ReconcileAfterLoad(
        WhisperComputeBinding binding,
        bool translatorActive = false,
        int? processorCount = null)
    {
        ArgumentNullException.ThrowIfNull(binding);
        if (!binding.Selection.UseGpu || _runtimeControl.LoadedLibrary == RuntimeLibrary.Vulkan)
        {
            return binding;
        }

        const string FailureMessage = "Vulkan runtime failed to load; using CPU.";
        string? fingerprint = !string.IsNullOrWhiteSpace(binding.Selection.RuntimeFingerprint)
            ? binding.Selection.RuntimeFingerprint
            : _fingerprintProvider.GetFingerprint();

        GpuProbeRecord? failedRecord = !string.IsNullOrWhiteSpace(fingerprint)
            ? new GpuProbeRecord
            {
                Result = GpuProbeResult.Failed,
                RuntimeFingerprint = fingerprint,
                ProbedAt = _timeProvider.GetUtcNow(),
                Detail = FailureMessage,
            }
            : null;

        ComputeSelection reconciledSelection = CpuSelection(
            binding.Selection.RequestedMode,
            ComputeSelectionReason.ProbeFailed,
            FailureMessage,
            needsProbe: false,
            fingerprint: fingerprint,
            updatedProbeRecord: failedRecord);

        ComputeThreadAllocation cpuBudget = processorCount is { } logical
            ? ComputeThreadBudget.Calculate(logical, translatorActive, asrUsesGpu: false)
            : ComputeThreadBudget.ForThisMachine(translatorActive, asrUsesGpu: false);

        WhisperTranscriberOptions reconciledOptions = binding.Options with
        {
            UseGpu = false,
            RuntimeLibraryOrder = WhisperComputePolicy.CpuRuntimeOrder,
            Threads = cpuBudget.AsrThreads,
        };

        return new WhisperComputeBinding(reconciledSelection, reconciledOptions);
    }

    private static string FormatVulkanVerifiedMessage(string? detail)
        => string.IsNullOrWhiteSpace(detail)
            ? "Using Vulkan GPU (experimental)."
            : $"Using Vulkan GPU (experimental): {detail}";

    private static ComputeSelection CpuSelection(
        ComputeMode mode,
        ComputeSelectionReason reason,
        string userReason,
        bool needsProbe,
        string? fingerprint,
        GpuProbeRecord? updatedProbeRecord = null)
        => new(
            RequestedMode: mode,
            EffectiveBackend: ComputeBackend.Cpu,
            Reason: reason,
            UserReason: userReason,
            NeedsProbe: needsProbe,
            RequiresProcessRestart: false,
            WhisperRuntimeOrder: WhisperComputePolicy.CpuRuntimeOrder,
            RuntimeFingerprint: fingerprint,
            UpdatedProbeRecord: updatedProbeRecord);

    private static string FormatFallbackMessage(ComputeMode mode, string detail)
    {
        string cleanDetail = string.IsNullOrWhiteSpace(detail)
            ? "GPU verification did not pass."
            : detail.Trim();

        return mode == ComputeMode.Gpu
            ? $"GPU mode fell back to CPU: {cleanDetail}"
            : $"Using CPU: {cleanDetail}";
    }
}
