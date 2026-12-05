using SubFloat.Engines.Compute;
using Whisper.net.LibraryLoader;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

/// <summary>
/// Real-GPU smoke tests. Excluded on headless VPS and hosted CI runners via <c>Category!=Gpu</c>;
/// run manually on a Windows PC with a Vulkan-capable GPU.
/// </summary>
public sealed class GpuProbeRealSmokeTests
{
    [Fact]
    [Trait("Category", "Gpu")]
    public void Real_vulkan_probe_worker_succeeds_on_vulkan_gpu_hardware()
    {
        using var output = new StringWriter();
        int exitCode = WhisperVulkanProbeWorker.Run(output);

        Assert.Equal(GpuProbeExitCodes.Success, exitCode);
        Assert.Equal(RuntimeLibrary.Vulkan, WhisperRuntimeControl.Default.LoadedLibrary);
        Assert.Contains(GpuProbeOptions.SuccessLinePrefix, output.ToString(), StringComparison.Ordinal);
    }
}
