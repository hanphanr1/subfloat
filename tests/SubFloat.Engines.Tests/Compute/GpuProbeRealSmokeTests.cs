using SubFloat.Engines.Compute;
using Whisper.net.LibraryLoader;
using Xunit;

namespace SubFloat.Engines.Tests.Compute;

/// <summary>
/// Real-GPU smoke tests. Excluded on headless VPS and hosted CI runners via <c>Category!=Gpu</c>;
/// run manually on a Windows PC with a Vulkan-capable GPU using <c>--filter Category=Gpu</c> so no
/// earlier CPU Whisper integration test pre-loads a non-Vulkan native library into the test host.
/// Set <c>SUBFLOAT_GPU_PROBE_EXE</c> to the published <c>SubFloat.exe</c> path to exercise full
/// child-process isolation through <see cref="GpuProbe"/> and <see cref="ProcessGpuProbeRunner"/>.
/// </summary>
public sealed class GpuProbeRealSmokeTests
{
    [Fact]
    [Trait("Category", "Gpu")]
    public async Task Real_vulkan_probe_succeeds_on_vulkan_gpu_hardware()
    {
        string? probeExecutable = Environment.GetEnvironmentVariable("SUBFLOAT_GPU_PROBE_EXE");
        if (!string.IsNullOrWhiteSpace(probeExecutable))
        {
            var probe = new GpuProbe(
                new ProcessGpuProbeRunner(),
                new GpuProbeOptions { ExecutablePath = probeExecutable },
                TimeProvider.System);

            GpuProbeOutcome outcome = await probe.RunAsync(TestContext.Current.CancellationToken);
            Assert.True(outcome.Passed, $"Child GPU probe failed: {outcome.Kind} (exit={outcome.ExitCode}) - {outcome.Detail}");
            return;
        }

        // Isolated single-category invocation (--filter Category=Gpu): exercise the worker directly.
        using var output = new StringWriter();
        int exitCode = WhisperVulkanProbeWorker.Run(output);

        Assert.Equal(GpuProbeExitCodes.Success, exitCode);
        Assert.Equal(RuntimeLibrary.Vulkan, WhisperRuntimeControl.Default.LoadedLibrary);
        Assert.Contains(GpuProbeOptions.SuccessLinePrefix, output.ToString(), StringComparison.Ordinal);
    }
}
