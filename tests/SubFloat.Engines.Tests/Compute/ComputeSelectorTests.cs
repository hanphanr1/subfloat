using SubFloat.Core.Settings;
using SubFloat.Engines.Compute;
using SubFloat.Engines.Tests.Translation.Remote;
using SubFloat.Engines.Transcription;
using Whisper.net.LibraryLoader;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

public sealed class ComputeSelectorTests
{
    private const string FingerprintA = "v1:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string FingerprintB = "v1:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Theory]
    [InlineData(GpuProbeResult.Unknown, FingerprintA)]
    [InlineData(GpuProbeResult.Passed, FingerprintA)]
    [InlineData(GpuProbeResult.Passed, FingerprintB)]
    [InlineData(GpuProbeResult.Failed, FingerprintA)]
    [InlineData(GpuProbeResult.Failed, FingerprintB)]
    [InlineData(GpuProbeResult.Passed, null)]
    public async Task Cpu_mode_always_selects_cpu_and_never_runs_probe(
        GpuProbeResult probeResult,
        string? storedFingerprint)
    {
        var probe = new FakeGpuProbe(_ => throw new InvalidOperationException("Probe must not run in CPU mode."));
        var selector = CreateSelector(probe, FingerprintA);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Cpu,
            GpuProbe = new GpuProbeRecord
            {
                Result = probeResult,
                RuntimeFingerprint = storedFingerprint,
            },
        };

        ComputeSelection eval = selector.Evaluate(settings);
        Assert.Equal(ComputeBackend.Cpu, eval.EffectiveBackend);
        Assert.False(eval.UseGpu);
        Assert.False(eval.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.UserSelectedCpu, eval.Reason);
        Assert.Equal(WhisperComputePolicy.CpuRuntimeOrder, eval.WhisperRuntimeOrder);
        Assert.False(string.IsNullOrWhiteSpace(eval.UserReason));

        ComputeSelection selected = await selector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ComputeBackend.Cpu, selected.EffectiveBackend);
        Assert.False(selected.UseGpu);
        Assert.Equal(ComputeSelectionReason.UserSelectedCpu, selected.Reason);
        Assert.Equal(0, probe.CallCount);
    }

    [Theory]
    [InlineData(ComputeMode.Auto)]
    [InlineData(ComputeMode.Gpu)]
    public async Task Matching_passed_probe_selects_vulkan_without_reprobing(ComputeMode mode)
    {
        var probe = new FakeGpuProbe(_ => throw new InvalidOperationException("Probe should not run when cached pass matches."));
        var selector = CreateSelector(probe, FingerprintA);
        var settings = new ComputeSettings
        {
            Mode = mode,
            GpuProbe = new GpuProbeRecord
            {
                Result = GpuProbeResult.Passed,
                RuntimeFingerprint = FingerprintA,
                Detail = "Vulkan verified.",
            },
        };

        ComputeSelection eval = selector.Evaluate(settings);
        Assert.Equal(ComputeBackend.Vulkan, eval.EffectiveBackend);
        Assert.True(eval.UseGpu);
        Assert.False(eval.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.GpuVerified, eval.Reason);
        Assert.Equal(WhisperComputePolicy.VulkanRuntimeOrder, eval.WhisperRuntimeOrder);

        ComputeSelection selected = await selector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ComputeBackend.Vulkan, selected.EffectiveBackend);
        Assert.True(selected.UseGpu);
        Assert.Equal(ComputeSelectionReason.GpuVerified, selected.Reason);
        Assert.Equal(0, probe.CallCount);
        Assert.Null(selected.UpdatedProbeRecord);
    }

    [Theory]
    [InlineData(ComputeMode.Auto)]
    [InlineData(ComputeMode.Gpu)]
    public async Task Matching_failed_probe_falls_back_to_cpu_without_reprobing_and_never_enables_gpu(ComputeMode mode)
    {
        var probe = new FakeGpuProbe(_ => throw new InvalidOperationException("Probe should not run for matching failed fingerprint."));
        var selector = CreateSelector(probe, FingerprintA);
        var settings = new ComputeSettings
        {
            Mode = mode,
            GpuProbe = new GpuProbeRecord
            {
                Result = GpuProbeResult.Failed,
                RuntimeFingerprint = FingerprintA,
                Detail = "No compatible Vulkan GPU device was found.",
            },
        };

        ComputeSelection eval = selector.Evaluate(settings);
        Assert.Equal(ComputeBackend.Cpu, eval.EffectiveBackend);
        Assert.False(eval.UseGpu);
        Assert.False(eval.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.ProbeFailed, eval.Reason);
        Assert.Equal(WhisperComputePolicy.CpuRuntimeOrder, eval.WhisperRuntimeOrder);
        Assert.Contains("No compatible Vulkan GPU device", eval.UserReason, StringComparison.Ordinal);

        ComputeSelection selected = await selector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ComputeBackend.Cpu, selected.EffectiveBackend);
        Assert.False(selected.UseGpu);
        Assert.Equal(0, probe.CallCount);
    }

    [Theory]
    [InlineData(ComputeMode.Auto)]
    [InlineData(ComputeMode.Gpu)]
    public async Task Unknown_probe_evaluates_to_cpu_needs_probe_and_runs_probe_in_select_async(ComputeMode mode)
    {
        var time = new FakeTimeProvider();
        var probe = new FakeGpuProbe(_ => Task.FromResult(new GpuProbeOutcome(
            GpuProbeOutcomeKind.Passed,
            GpuProbeExitCodes.Success,
            "Vulkan GPU verified (Adapter X).",
            time.GetUtcNow(),
            TimeSpan.FromMilliseconds(120))));

        var selector = CreateSelector(probe, FingerprintA, timeProvider: time);
        var settings = new ComputeSettings
        {
            Mode = mode,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Unknown },
        };

        ComputeSelection eval = selector.Evaluate(settings);
        Assert.Equal(ComputeBackend.Cpu, eval.EffectiveBackend);
        Assert.False(eval.UseGpu);
        Assert.True(eval.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.ProbeRequired, eval.Reason);

        ComputeSelection selected = await selector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, probe.CallCount);
        Assert.Equal(ComputeBackend.Vulkan, selected.EffectiveBackend);
        Assert.True(selected.UseGpu);
        Assert.False(selected.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.GpuVerified, selected.Reason);
        Assert.NotNull(selected.UpdatedProbeRecord);
        Assert.Equal(GpuProbeResult.Passed, selected.UpdatedProbeRecord.Result);
        Assert.Equal(FingerprintA, selected.UpdatedProbeRecord.RuntimeFingerprint);
        Assert.Equal(time.GetUtcNow(), selected.UpdatedProbeRecord.ProbedAt);
    }

    [Theory]
    [InlineData(ComputeMode.Auto, GpuProbeOutcomeKind.Failed, GpuProbeExitCodes.NoGpuDevice, ComputeSelectionReason.ProbeFailed)]
    [InlineData(ComputeMode.Auto, GpuProbeOutcomeKind.TimedOut, null, ComputeSelectionReason.ProbeTimedOut)]
    [InlineData(ComputeMode.Auto, GpuProbeOutcomeKind.Crashed, -1073741819, ComputeSelectionReason.ProbeCrashed)]
    [InlineData(ComputeMode.Gpu, GpuProbeOutcomeKind.Failed, GpuProbeExitCodes.LibraryLoadFailed, ComputeSelectionReason.ProbeFailed)]
    [InlineData(ComputeMode.Gpu, GpuProbeOutcomeKind.TimedOut, null, ComputeSelectionReason.ProbeTimedOut)]
    [InlineData(ComputeMode.Gpu, GpuProbeOutcomeKind.Crashed, 139, ComputeSelectionReason.ProbeCrashed)]
    public async Task Failed_timed_out_or_crashed_probe_never_leaves_gpu_enabled(
        ComputeMode mode,
        GpuProbeOutcomeKind outcomeKind,
        int? exitCode,
        ComputeSelectionReason expectedReason)
    {
        var time = new FakeTimeProvider();
        var probe = new FakeGpuProbe(_ => Task.FromResult(new GpuProbeOutcome(
            outcomeKind,
            exitCode,
            $"Simulated {outcomeKind} detail.",
            time.GetUtcNow(),
            TimeSpan.FromSeconds(1))));

        var selector = CreateSelector(probe, FingerprintA, timeProvider: time);
        var settings = new ComputeSettings
        {
            Mode = mode,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Unknown },
        };

        ComputeSelection selected = await selector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, probe.CallCount);
        Assert.Equal(ComputeBackend.Cpu, selected.EffectiveBackend);
        Assert.False(selected.UseGpu);
        Assert.Equal(expectedReason, selected.Reason);
        Assert.Equal(WhisperComputePolicy.CpuRuntimeOrder, selected.WhisperRuntimeOrder);
        Assert.Contains($"Simulated {outcomeKind} detail.", selected.UserReason, StringComparison.Ordinal);
        Assert.NotNull(selected.UpdatedProbeRecord);
        Assert.Equal(GpuProbeResult.Failed, selected.UpdatedProbeRecord.Result);
        Assert.Equal(FingerprintA, selected.UpdatedProbeRecord.RuntimeFingerprint);

        // Applying the record guarantees subsequent evaluations stay on CPU without re-probing.
        selected.ApplyProbeRecord(settings);
        Assert.Equal(GpuProbeResult.Failed, settings.GpuProbe.Result);
        Assert.Equal(FingerprintA, settings.GpuProbe.RuntimeFingerprint);

        ComputeSelection subsequent = await selector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, probe.CallCount);
        Assert.False(subsequent.UseGpu);
        Assert.Equal(ComputeBackend.Cpu, subsequent.EffectiveBackend);
    }

    [Theory]
    [InlineData(ComputeMode.Auto, GpuProbeResult.Passed)]
    [InlineData(ComputeMode.Auto, GpuProbeResult.Failed)]
    [InlineData(ComputeMode.Gpu, GpuProbeResult.Passed)]
    [InlineData(ComputeMode.Gpu, GpuProbeResult.Failed)]
    public async Task Fingerprint_change_invalidates_stored_probe_and_reprobes(
        ComputeMode mode,
        GpuProbeResult priorResult)
    {
        var time = new FakeTimeProvider();
        var fingerprints = new FakeRuntimeFingerprintProvider(FingerprintB);
        var probe = new FakeGpuProbe(_ => Task.FromResult(new GpuProbeOutcome(
            GpuProbeOutcomeKind.Failed,
            GpuProbeExitCodes.NoGpuDevice,
            "No compatible Vulkan GPU device was found.",
            time.GetUtcNow(),
            TimeSpan.FromMilliseconds(50))));

        var selector = CreateSelector(probe, fingerprints, timeProvider: time);
        var settings = new ComputeSettings
        {
            Mode = mode,
            GpuProbe = new GpuProbeRecord
            {
                Result = priorResult,
                RuntimeFingerprint = FingerprintA,
                Detail = "Old driver result.",
            },
        };

        ComputeSelection eval = selector.Evaluate(settings);
        Assert.Equal(ComputeBackend.Cpu, eval.EffectiveBackend);
        Assert.False(eval.UseGpu);
        Assert.True(eval.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.ProbeInvalidated, eval.Reason);

        ComputeSelection selected = await selector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(1, probe.CallCount);
        Assert.Equal(ComputeBackend.Cpu, selected.EffectiveBackend);
        Assert.False(selected.UseGpu);
        Assert.NotNull(selected.UpdatedProbeRecord);
        Assert.Equal(GpuProbeResult.Failed, selected.UpdatedProbeRecord.Result);
        Assert.Equal(FingerprintB, selected.UpdatedProbeRecord.RuntimeFingerprint);
    }

    [Fact]
    public async Task Passed_probe_with_missing_or_blank_fingerprint_is_invalidated_and_never_enables_gpu()
    {
        var probe = new FakeGpuProbe(_ => throw new InvalidOperationException("Evaluate must not call probe."));
        var selector = CreateSelector(probe, FingerprintA);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Auto,
            GpuProbe = new GpuProbeRecord
            {
                Result = GpuProbeResult.Passed,
                RuntimeFingerprint = "   ",
            },
        };

        ComputeSelection eval = selector.Evaluate(settings);
        Assert.False(eval.UseGpu);
        Assert.True(eval.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.ProbeInvalidated, eval.Reason);
    }

    [Theory]
    [InlineData(ComputeMode.Auto)]
    [InlineData(ComputeMode.Gpu)]
    public async Task Unsupported_platform_or_missing_vulkan_runtime_falls_back_to_cpu_without_probing(ComputeMode mode)
    {
        var probe = new FakeGpuProbe(_ => throw new InvalidOperationException("Probe must not run when environment lacks Vulkan."));
        var settings = new ComputeSettings
        {
            Mode = mode,
            GpuProbe = new GpuProbeRecord
            {
                Result = GpuProbeResult.Passed,
                RuntimeFingerprint = FingerprintA,
            },
        };

        var unsupportedSelector = CreateSelector(
            probe,
            FingerprintA,
            environment: new FakeGpuEnvironment(isPlatformSupported: false, isVulkanRuntimePresent: true));

        ComputeSelection unsupported = await unsupportedSelector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(unsupported.UseGpu);
        Assert.False(unsupported.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.PlatformUnsupported, unsupported.Reason);
        Assert.Equal(0, probe.CallCount);

        var missingRuntimeSelector = CreateSelector(
            probe,
            FingerprintA,
            environment: new FakeGpuEnvironment(isPlatformSupported: true, isVulkanRuntimePresent: false));

        ComputeSelection missingRuntime = await missingRuntimeSelector.SelectAsync(settings, cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(missingRuntime.UseGpu);
        Assert.False(missingRuntime.NeedsProbe);
        Assert.Equal(ComputeSelectionReason.VulkanRuntimeMissing, missingRuntime.Reason);
        Assert.Equal(0, probe.CallCount);
    }

    [Fact]
    public async Task ForceReprobe_re_evaluates_matching_failed_record_and_can_recover()
    {
        var time = new FakeTimeProvider();
        var probe = new FakeGpuProbe(_ => Task.FromResult(new GpuProbeOutcome(
            GpuProbeOutcomeKind.Passed,
            GpuProbeExitCodes.Success,
            "Vulkan GPU verified.",
            time.GetUtcNow(),
            TimeSpan.FromMilliseconds(90))));

        var selector = CreateSelector(probe, FingerprintA, timeProvider: time);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Gpu,
            GpuProbe = new GpuProbeRecord
            {
                Result = GpuProbeResult.Failed,
                RuntimeFingerprint = FingerprintA,
                Detail = "Previous failure.",
            },
        };

        ComputeSelection selected = await selector.SelectAsync(
            settings,
            forceReprobe: true,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, probe.CallCount);
        Assert.True(selected.UseGpu);
        Assert.Equal(ComputeBackend.Vulkan, selected.EffectiveBackend);
        Assert.Equal(GpuProbeResult.Passed, selected.UpdatedProbeRecord!.Result);
    }

    [Fact]
    public async Task ForceReprobe_failure_after_prior_pass_revokes_gpu_and_persists_failed()
    {
        var time = new FakeTimeProvider();
        var probe = new FakeGpuProbe(_ => Task.FromResult(new GpuProbeOutcome(
            GpuProbeOutcomeKind.Crashed,
            -1073741819,
            GpuProbeExitCodes.FormatCrashDetail(-1073741819),
            time.GetUtcNow(),
            TimeSpan.FromMilliseconds(40))));

        var selector = CreateSelector(probe, FingerprintA, timeProvider: time);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Gpu,
            GpuProbe = new GpuProbeRecord
            {
                Result = GpuProbeResult.Passed,
                RuntimeFingerprint = FingerprintA,
                Detail = "Previously passed.",
            },
        };

        ComputeSelection selected = await selector.SelectAsync(
            settings,
            forceReprobe: true,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(1, probe.CallCount);
        Assert.False(selected.UseGpu);
        Assert.Equal(ComputeBackend.Cpu, selected.EffectiveBackend);
        Assert.Equal(ComputeSelectionReason.ProbeCrashed, selected.Reason);
        Assert.NotNull(selected.UpdatedProbeRecord);
        Assert.Equal(GpuProbeResult.Failed, selected.UpdatedProbeRecord.Result);

        selected.ApplyProbeRecord(settings);
        Assert.False(selector.Evaluate(settings).UseGpu);
    }

    [Fact]
    public async Task Caller_cancellation_propagates_and_does_not_enable_gpu()
    {
        using var cts = new CancellationTokenSource();
        var probe = new FakeGpuProbe(ct => Task.FromCanceled<GpuProbeOutcome>(ct));
        var selector = CreateSelector(probe, FingerprintA);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Auto,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Unknown },
        };

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => selector.SelectAsync(settings, cancellationToken: cts.Token));
        Assert.Equal(GpuProbeResult.Unknown, settings.GpuProbe.Result);
    }

    [Fact]
    public void Invalid_enum_values_fail_closed_to_cpu()
    {
        var probe = new FakeGpuProbe(_ => throw new InvalidOperationException("Must not probe invalid mode."));
        var selector = CreateSelector(probe, FingerprintA);

        var badMode = new ComputeSettings
        {
            Mode = (ComputeMode)999,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed, RuntimeFingerprint = FingerprintA },
        };

        ComputeSelection badModeSelection = selector.Evaluate(badMode);
        Assert.False(badModeSelection.UseGpu);
        Assert.Equal(ComputeBackend.Cpu, badModeSelection.EffectiveBackend);

        var badProbe = new ComputeSettings
        {
            Mode = ComputeMode.Gpu,
            GpuProbe = new GpuProbeRecord { Result = (GpuProbeResult)999, RuntimeFingerprint = FingerprintA },
        };

        ComputeSelection badProbeSelection = selector.Evaluate(badProbe);
        Assert.False(badProbeSelection.UseGpu);
        Assert.True(badProbeSelection.NeedsProbe);
    }

    [Fact]
    public void ApplyToWhisper_configures_vulkan_order_before_first_load_when_gpu_verified()
    {
        var runtimeControl = new FakeWhisperRuntimeControl { LoadedLibrary = null };
        var selector = CreateSelector(new FakeGpuProbe(_ => throw new InvalidOperationException()), FingerprintA, runtimeControl: runtimeControl);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Auto,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed, RuntimeFingerprint = FingerprintA },
        };

        ComputeSelection selection = selector.Evaluate(settings);
        WhisperComputeBinding binding = selector.BindWhisperOptions(
            selection,
            new WhisperTranscriberOptions { ModelPath = "tiny.bin" });

        Assert.True(binding.Selection.UseGpu);
        Assert.False(binding.Selection.RequiresProcessRestart);
        Assert.True(binding.Options.UseGpu);
        Assert.Equal(WhisperComputePolicy.VulkanRuntimeOrder, binding.Options.RuntimeLibraryOrder);
        Assert.Equal(WhisperComputePolicy.VulkanRuntimeOrder, runtimeControl.ConfiguredOrder);
        Assert.Equal("tiny.bin", binding.Options.ModelPath);
    }

    [Fact]
    public void ApplyToWhisper_falls_back_to_cpu_with_restart_flag_when_cpu_library_already_loaded()
    {
        var runtimeControl = new FakeWhisperRuntimeControl { LoadedLibrary = RuntimeLibrary.Cpu };
        var selector = CreateSelector(new FakeGpuProbe(_ => throw new InvalidOperationException()), FingerprintA, runtimeControl: runtimeControl);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Gpu,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed, RuntimeFingerprint = FingerprintA },
        };

        ComputeSelection selection = selector.Evaluate(settings);
        WhisperComputeBinding binding = selector.BindWhisperOptions(
            selection,
            new WhisperTranscriberOptions { ModelPath = "tiny.bin", UseGpu = true });

        Assert.False(binding.Selection.UseGpu);
        Assert.True(binding.Selection.RequiresProcessRestart);
        Assert.Equal(ComputeSelectionReason.NativeRuntimeAlreadyLoaded, binding.Selection.Reason);
        Assert.False(binding.Options.UseGpu);
        Assert.Equal(WhisperComputePolicy.CpuRuntimeOrder, binding.Options.RuntimeLibraryOrder);
        Assert.Contains("restart", binding.Selection.UserReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApplyToWhisper_keeps_vulkan_when_vulkan_library_is_already_loaded()
    {
        var runtimeControl = new FakeWhisperRuntimeControl { LoadedLibrary = RuntimeLibrary.Vulkan };
        var selector = CreateSelector(new FakeGpuProbe(_ => throw new InvalidOperationException()), FingerprintA, runtimeControl: runtimeControl);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Gpu,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed, RuntimeFingerprint = FingerprintA },
        };

        ComputeSelection selection = selector.Evaluate(settings);
        WhisperComputeBinding binding = selector.BindWhisperOptions(selection, new WhisperTranscriberOptions());

        Assert.True(binding.Selection.UseGpu);
        Assert.False(binding.Selection.RequiresProcessRestart);
        Assert.True(binding.Options.UseGpu);
        Assert.Equal(WhisperComputePolicy.VulkanRuntimeOrder, binding.Options.RuntimeLibraryOrder);
    }

    [Fact]
    public void ApplyToWhisper_forces_cpu_options_when_selection_is_cpu()
    {
        var runtimeControl = new FakeWhisperRuntimeControl { LoadedLibrary = null };
        var selector = CreateSelector(new FakeGpuProbe(_ => throw new InvalidOperationException()), FingerprintA, runtimeControl: runtimeControl);
        var settings = new ComputeSettings { Mode = ComputeMode.Cpu };

        ComputeSelection selection = selector.Evaluate(settings);
        WhisperComputeBinding binding = selector.BindWhisperOptions(
            selection,
            new WhisperTranscriberOptions { UseGpu = true });

        Assert.False(binding.Selection.UseGpu);
        Assert.False(binding.Options.UseGpu);
        Assert.Equal(WhisperComputePolicy.CpuRuntimeOrder, binding.Options.RuntimeLibraryOrder);
        Assert.Equal(WhisperComputePolicy.CpuRuntimeOrder, runtimeControl.ConfiguredOrder);
    }

    [Theory]
    [InlineData(RuntimeLibrary.Cpu)]
    [InlineData(RuntimeLibrary.CpuNoAvx)]
    [InlineData(null)]
    public void ReconcileAfterLoad_demotes_to_cpu_and_records_failed_when_vulkan_did_not_load(RuntimeLibrary? actualLoaded)
    {
        var time = new FakeTimeProvider();
        var runtimeControl = new FakeWhisperRuntimeControl { LoadedLibrary = null };
        var selector = CreateSelector(new FakeGpuProbe(_ => throw new InvalidOperationException()), FingerprintA, runtimeControl: runtimeControl, timeProvider: time);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Auto,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed, RuntimeFingerprint = FingerprintA },
        };

        ComputeSelection selection = selector.Evaluate(settings);
        WhisperComputeBinding binding = selector.BindWhisperOptions(
            selection,
            new WhisperTranscriberOptions { Threads = 1, ModelPath = "tiny.bin" });

        // Simulate Whisper.net silently falling back to CPU (or failing to load Vulkan) during first factory init.
        runtimeControl.LoadedLibrary = actualLoaded;

        WhisperComputeBinding reconciled = selector.ReconcileAfterLoad(binding, translatorActive: false, processorCount: 8);

        Assert.False(reconciled.Selection.UseGpu);
        Assert.Equal(ComputeBackend.Cpu, reconciled.Selection.EffectiveBackend);
        Assert.Equal(ComputeSelectionReason.ProbeFailed, reconciled.Selection.Reason);
        Assert.Contains("Vulkan runtime failed to load; using CPU", reconciled.Selection.UserReason, StringComparison.Ordinal);
        Assert.False(reconciled.Options.UseGpu);
        Assert.Equal(WhisperComputePolicy.CpuRuntimeOrder, reconciled.Options.RuntimeLibraryOrder);
        Assert.Equal(ComputeThreadBudget.Calculate(8, translatorActive: false, asrUsesGpu: false).AsrThreads, reconciled.Options.Threads);
        Assert.NotNull(reconciled.Selection.UpdatedProbeRecord);
        Assert.Equal(GpuProbeResult.Failed, reconciled.Selection.UpdatedProbeRecord.Result);
        Assert.Equal(FingerprintA, reconciled.Selection.UpdatedProbeRecord.RuntimeFingerprint);
        Assert.Equal(time.GetUtcNow(), reconciled.Selection.UpdatedProbeRecord.ProbedAt);

        reconciled.Selection.ApplyProbeRecord(settings);
        Assert.False(selector.Evaluate(settings).UseGpu);
    }

    [Fact]
    public void ReconcileAfterLoad_keeps_vulkan_binding_when_vulkan_actually_loaded()
    {
        var runtimeControl = new FakeWhisperRuntimeControl { LoadedLibrary = null };
        var selector = CreateSelector(new FakeGpuProbe(_ => throw new InvalidOperationException()), FingerprintA, runtimeControl: runtimeControl);
        var settings = new ComputeSettings
        {
            Mode = ComputeMode.Auto,
            GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed, RuntimeFingerprint = FingerprintA },
        };

        WhisperComputeBinding binding = selector.BindWhisperOptions(
            selector.Evaluate(settings),
            new WhisperTranscriberOptions { Threads = 1 });

        runtimeControl.LoadedLibrary = RuntimeLibrary.Vulkan;

        WhisperComputeBinding reconciled = selector.ReconcileAfterLoad(binding, translatorActive: false, processorCount: 8);

        Assert.Same(binding, reconciled);
        Assert.True(reconciled.Selection.UseGpu);
        Assert.Equal(1, reconciled.Options.Threads);
    }

    [Theory]
    [InlineData(1, false, false, 1, 1)]
    [InlineData(2, false, false, 1, 2)]
    [InlineData(4, false, false, 2, 2)]
    [InlineData(4, true, false, 2, 2)]
    [InlineData(8, true, false, 4, 4)]
    [InlineData(16, true, false, 4, 8)]
    [InlineData(8, true, true, 1, 4)]
    public void Thread_budget_splits_cores_per_spec(
        int processorCount,
        bool translatorActive,
        bool asrUsesGpu,
        int expectedAsrThreads,
        int expectedTranslatorThreads)
    {
        ComputeThreadAllocation allocation = ComputeThreadBudget.Calculate(processorCount, translatorActive, asrUsesGpu);
        Assert.Equal(expectedAsrThreads, allocation.AsrThreads);
        Assert.Equal(expectedTranslatorThreads, allocation.TranslatorThreads);
    }

    [Theory]
    [InlineData(8, 4, true, false, 4, 4)]
    [InlineData(8, 4, false, false, 4, 4)]
    [InlineData(4, 4, false, false, 4, 2)]
    [InlineData(4, 4, true, false, 2, 2)]
    [InlineData(4, 2, false, false, 2, 2)]
    [InlineData(16, 8, true, false, 4, 8)]
    [InlineData(12, 6, false, false, 4, 6)]
    [InlineData(2, 1, true, false, 1, 2)]
    [InlineData(8, 16, false, false, 4, 4)]
    [InlineData(8, 4, true, true, 1, 4)]
    public void Thread_budget_uses_one_asr_thread_per_physical_core(
        int processorCount,
        int physicalCores,
        bool translatorActive,
        bool asrUsesGpu,
        int expectedAsrThreads,
        int expectedTranslatorThreads)
    {
        ComputeThreadAllocation allocation =
            ComputeThreadBudget.Calculate(processorCount, physicalCores, translatorActive, asrUsesGpu);
        Assert.Equal(expectedAsrThreads, allocation.AsrThreads);
        Assert.Equal(expectedTranslatorThreads, allocation.TranslatorThreads);
    }

    private static ComputeSelector CreateSelector(
        IGpuProbe probe,
        string fingerprint,
        FakeGpuEnvironment? environment = null,
        FakeWhisperRuntimeControl? runtimeControl = null,
        TimeProvider? timeProvider = null)
        => CreateSelector(probe, new FakeRuntimeFingerprintProvider(fingerprint), environment, runtimeControl, timeProvider);

    private static ComputeSelector CreateSelector(
        IGpuProbe probe,
        IRuntimeFingerprintProvider fingerprintProvider,
        FakeGpuEnvironment? environment = null,
        FakeWhisperRuntimeControl? runtimeControl = null,
        TimeProvider? timeProvider = null)
        => new(
            probe,
            fingerprintProvider,
            environment ?? new FakeGpuEnvironment(),
            runtimeControl ?? new FakeWhisperRuntimeControl(),
            timeProvider ?? new FakeTimeProvider());
}
