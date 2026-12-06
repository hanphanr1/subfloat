using SubFloat.Core.Catalog;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.Core.Tests.Catalog;

public sealed class AsrModelAdvisorTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly ModelCatalog Catalog = ModelCatalog.LoadDefault();

    [Theory]
    // Low memory always gets the lightest model, GPU or not.
    [InlineData(4, GpuProbeResult.Unknown, false, "whisper-tiny")]
    [InlineData(8, GpuProbeResult.Passed, false, "whisper-tiny")]
    [InlineData(8, GpuProbeResult.Failed, false, "whisper-tiny")]
    [InlineData(0, GpuProbeResult.Passed, false, "whisper-tiny")]
    // CPU-only decoding (no Vulkan, or CPU forced) gets the fast base model even with plenty of memory.
    [InlineData(16, GpuProbeResult.Failed, false, "whisper-base")]
    [InlineData(32, GpuProbeResult.Passed, true, "whisper-base")]
    // A GPU (or a machine not probed yet) with 16 GiB or more keeps the accurate default.
    [InlineData(16, GpuProbeResult.Passed, false, "whisper-small-q5_1")]
    [InlineData(64, GpuProbeResult.Unknown, false, "whisper-small-q5_1")]
    // In between, the fast base model.
    [InlineData(12, GpuProbeResult.Passed, false, "whisper-base")]
    public void Recommends_a_model_the_machine_can_run_in_real_time(
        long memoryGiB, GpuProbeResult gpu, bool cpuOnly, string expected)
    {
        // Installed memory is reported a little short (firmware and GPU reservations).
        long reported = Math.Max(0, memoryGiB * GiB - 300L * 1024 * 1024);
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, new HardwareProfile(reported, gpu, cpuOnly)));
    }

    [Fact]
    public void Detect_reads_the_probe_and_forced_cpu_mode()
    {
        var compute = new ComputeSettings { Mode = ComputeMode.Cpu, GpuProbe = new GpuProbeRecord { Result = GpuProbeResult.Passed } };
        var profile = HardwareProfile.Detect(compute);
        Assert.True(profile.CpuOnly);
        Assert.Equal(GpuProbeResult.Passed, profile.Gpu);
        Assert.True(profile.TotalMemoryBytes > 0);
        Assert.Equal(GpuProbeResult.Unknown, HardwareProfile.Detect(null).Gpu);
    }

    [Theory]
    [InlineData("whisper-small-q5_1", new[] { "whisper-base", "whisper-tiny" }, true, "whisper-base")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-tiny" }, true, "whisper-tiny")]
    [InlineData("whisper-small-q5_1", new string[0], true, null)]
    [InlineData("whisper-small-q5_1", new string[0], false, "whisper-base")]
    [InlineData("whisper-base", new[] { "whisper-small-q5_1" }, true, null)]
    [InlineData("whisper-base", new string[0], false, "whisper-tiny")]
    [InlineData("whisper-tiny", new[] { "whisper-base" }, false, null)]
    public void Faster_steps_down_the_ladder_preferring_installed_models(
        string current, string[] installed, bool installedOnly, string? expected) =>
        Assert.Equal(expected, AsrModelAdvisor.Faster(Catalog, current, installed.Contains, installedOnly));
}
