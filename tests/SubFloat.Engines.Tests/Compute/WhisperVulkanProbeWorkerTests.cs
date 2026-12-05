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
    public void Null_output_writer_throws_argument_null()
    {
        var backend = new FakeVulkanProbeBackend();

        Assert.Throws<ArgumentNullException>(() => WhisperVulkanProbeWorker.Run(backend, null!));
    }

    [Fact]
    public void Missing_vulkan_driver_dll_checked_before_whisper_load_returns_driver_missing()
    {
        var backend = new FakeVulkanProbeBackend
        {
            CheckVulkanDeviceHandler = () => throw new DllNotFoundException("vulkan-1.dll"),
            LoadRuntimeInfoHandler = () => throw new InvalidOperationException("Whisper load must not run when vulkan-1.dll is missing."),
        };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.VulkanDriverMissing, exitCode);
        Assert.Equal([nameof(IWhisperVulkanProbeBackend.CheckVulkanDevice)], backend.CallLog);
        Assert.Contains("No Vulkan graphics driver is installed", GpuProbeExitCodes.Describe(exitCode), StringComparison.Ordinal);
    }

    [Fact]
    public void Zero_ggml_vulkan_devices_returns_no_gpu_device()
    {
        var backend = new FakeVulkanProbeBackend
        {
            InitializeVulkanBackendHandler = () => new VulkanBackendInitResult(DeviceCount: 0, Initialized: false, DeviceDescription: null),
        };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.NoGpuDevice, exitCode);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Null_ggml_vulkan_init_returns_library_load_failed()
    {
        var backend = new FakeVulkanProbeBackend
        {
            InitializeVulkanBackendHandler = () => new VulkanBackendInitResult(DeviceCount: 1, Initialized: false, DeviceDescription: null),
        };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.LibraryLoadFailed, exitCode);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Throwing_ggml_vulkan_init_returns_probe_error()
    {
        var backend = new FakeVulkanProbeBackend
        {
            InitializeVulkanBackendHandler = () => throw new InvalidOperationException("pipeline compile failed"),
        };
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.ProbeError, exitCode);
        Assert.Equal(string.Empty, output.ToString());
    }

    [Fact]
    public void Clean_vulkan_probe_returns_zero_configures_vulkan_only_and_emits_summary()
    {
        var backend = new FakeVulkanProbeBackend();
        using var output = new StringWriter();

        int exitCode = WhisperVulkanProbeWorker.Run(backend, output);

        Assert.Equal(GpuProbeExitCodes.Success, exitCode);
        Assert.Equal([RuntimeLibrary.Vulkan], backend.ConfiguredOrder);
        Assert.Equal(
            [
                nameof(IWhisperVulkanProbeBackend.CheckVulkanDevice),
                nameof(IWhisperVulkanProbeBackend.ConfigureBeforeFirstLoad),
                nameof(IWhisperVulkanProbeBackend.LoadAndGetRuntimeInfo),
                nameof(IWhisperVulkanProbeBackend.InitializeVulkanBackend),
            ],
            backend.CallLog);
        Assert.Contains($"{GpuProbeOptions.SuccessLinePrefix}Vulkan (Synthetic GGML Vulkan Device)", output.ToString(), StringComparison.Ordinal);
    }
}
