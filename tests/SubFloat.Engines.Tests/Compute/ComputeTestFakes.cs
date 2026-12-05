using SubFloat.Engines.Compute;
using Whisper.net.LibraryLoader;

namespace SubFloat.Engines.Tests.Compute;

internal sealed class FakeGpuProbeProcessRunner : IGpuProbeProcessRunner
{
    private readonly Func<GpuProbeProcessStartInfo, CancellationToken, Task<GpuProbeProcessResult>> _handler;

    public FakeGpuProbeProcessRunner(Func<GpuProbeProcessStartInfo, CancellationToken, Task<GpuProbeProcessResult>> handler)
    {
        _handler = handler;
    }

    public int CallCount { get; private set; }

    public GpuProbeProcessStartInfo? LastStartInfo { get; private set; }

    public Task<GpuProbeProcessResult> RunAsync(GpuProbeProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        CallCount++;
        LastStartInfo = startInfo;
        return _handler(startInfo, cancellationToken);
    }
}

internal sealed class FakeGpuProbe : IGpuProbe
{
    private readonly Func<CancellationToken, Task<GpuProbeOutcome>> _handler;

    public FakeGpuProbe(Func<CancellationToken, Task<GpuProbeOutcome>> handler)
    {
        _handler = handler;
    }

    public int CallCount { get; private set; }

    public Task<GpuProbeOutcome> RunAsync(CancellationToken cancellationToken = default)
    {
        CallCount++;
        return _handler(cancellationToken);
    }
}

internal sealed class FakeRuntimeFingerprintProvider(string fingerprint) : IRuntimeFingerprintProvider
{
    public string CurrentFingerprint { get; set; } = fingerprint;

    public string GetFingerprint() => CurrentFingerprint;
}

internal sealed class FakeGpuEnvironment(bool isPlatformSupported = true, bool isVulkanRuntimePresent = true) : IGpuEnvironment
{
    public bool IsPlatformSupported { get; set; } = isPlatformSupported;

    public bool IsVulkanRuntimePresent { get; set; } = isVulkanRuntimePresent;
}

internal sealed class FakeWhisperRuntimeControl : IWhisperRuntimeControl
{
    public RuntimeLibrary? LoadedLibrary { get; set; }

    public IReadOnlyList<RuntimeLibrary>? ConfiguredOrder { get; private set; }

    public int ConfigureCallCount { get; private set; }

    public bool ForceConfigureFailure { get; set; }

    public bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order)
    {
        ConfigureCallCount++;
        if (LoadedLibrary is not null || ForceConfigureFailure)
        {
            return false;
        }

        ConfiguredOrder = [.. order];
        return true;
    }
}

internal sealed class FakeVulkanProbeBackend : IWhisperVulkanProbeBackend
{
    public bool IsPlatformSupported { get; set; } = true;

    public bool IsVulkanRuntimePresent { get; set; } = true;

    public RuntimeLibrary? LoadedLibrary { get; set; }

    public bool ConfigureResult { get; set; } = true;

    public IReadOnlyList<RuntimeLibrary>? ConfiguredOrder { get; private set; }

    public Func<string>? LoadRuntimeInfoHandler { get; set; }

    public Func<VulkanDeviceCheckResult>? CheckVulkanDeviceHandler { get; set; }

    public bool ConfigureBeforeFirstLoad(IReadOnlyList<RuntimeLibrary> order)
    {
        ConfiguredOrder = [.. order];
        return ConfigureResult;
    }

    public string LoadAndGetRuntimeInfo()
    {
        if (LoadRuntimeInfoHandler is not null)
        {
            return LoadRuntimeInfoHandler();
        }

        LoadedLibrary = RuntimeLibrary.Vulkan;
        return "VULKAN = 1 | AVX2 = 1";
    }

    public VulkanDeviceCheckResult CheckVulkanDevice()
    {
        if (CheckVulkanDeviceHandler is not null)
        {
            return CheckVulkanDeviceHandler();
        }

        return new VulkanDeviceCheckResult(HasHardwareGpu: true, DeviceName: "Synthetic Vulkan Adapter");
    }
}
