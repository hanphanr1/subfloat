using SubFloat.Engines.Compute;
using Whisper.net.LibraryLoader;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

public sealed class WhisperVulkanProbeWorkerTests
{
    [Fact]
    public void Unsupported_platform_returns_exit_code_10()
    {
        var backend = new FakeVulkanProbeBackend { IsPlatformSupported = false };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.UnsupportedPlatform, exitCode);
    }

    [Fact]
    public void Missing_vulkan_runtime_returns_exit_code_11()
    {
        var backend = new FakeVulkanProbeBackend { IsVulkanRuntimePresent = false };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.RuntimeMissing, exitCode);
    }

    [Fact]
    public void Preloaded_cpu_runtime_returns_native_conflict()
    {
        var backend = new FakeVulkanProbeBackend { LoadedLibrary = RuntimeLibrary.Cpu };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.NativeRuntimeConflict, exitCode);
    }

    [Fact]
    public void Failed_configure_before_first_load_returns_native_conflict()
    {
        var backend = new FakeVulkanProbeBackend { ConfigureResult = false };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.NativeRuntimeConflict, exitCode);
    }

    [Fact]
    public void Dll_load_exception_returns_library_load_failed()
    {
        var backend = new FakeVulkanProbeBackend
        {
            LoadRuntimeInfoHandler = () => throw new DllNotFoundException("vulkan-1.dll"),
        };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.LibraryLoadFailed, exitCode);
    }

    [Fact]
    public void Silent_fallback_to_cpu_library_returns_library_load_failed()
    {
        var backend = new FakeVulkanProbeBackend();
        backend.LoadRuntimeInfoHandler = () =>
        {
            backend.LoadedLibrary = RuntimeLibrary.Cpu;
            return "AVX2 = 1";
        };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.LibraryLoadFailed, exitCode);
    }

    [Fact]
    public void No_hardware_vulkan_device_returns_no_gpu_device()
    {
        var backend = new FakeVulkanProbeBackend
        {
            CheckVulkanDeviceHandler = () => new VulkanDeviceCheckResult(HasHardwareGpu: false, DeviceName: null),
        };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.NoGpuDevice, exitCode);
    }

    [Fact]
    public void Clean_vulkan_probe_returns_zero_configures_vulkan_only_and_emits_summary()
    {
        var backend = new FakeVulkanProbeBackend();
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.Success, exitCode);
        Assert.Equal([RuntimeLibrary.Vulkan], backend.ConfiguredOrder);
        Assert.Contains($"{GpuProbeOptions.SuccessLinePrefix}Vulkan (Synthetic Vulkan Adapter)", output.ToString(), StringComparison.Ordinal);
    }
}
