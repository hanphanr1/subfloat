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
    // A machine whose GPU probe has not passed yet decodes on the CPU: never the small model (field report: 16 GiB,
    // CPU-only laptop got whisper-small-q5_1 because the probe had not run before the recommendation).
    [InlineData(16, GpuProbeResult.Unknown, false, "whisper-base")]
    [InlineData(64, GpuProbeResult.Unknown, false, "whisper-base")]
    // A verified GPU with 16 GiB or more keeps the accurate default.
    [InlineData(16, GpuProbeResult.Passed, false, "whisper-small-q5_1")]
    // In between, the fast base model.
    [InlineData(12, GpuProbeResult.Passed, false, "whisper-base")]
    public void Recommends_a_model_the_machine_can_run_in_real_time(
        long memoryGiB, GpuProbeResult gpu, bool cpuOnly, string expected)
    {
        // Installed memory is reported a little short (firmware and GPU reservations).
        long reported = Math.Max(0, memoryGiB * GiB - 300L * 1024 * 1024);
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, new HardwareProfile(reported, gpu, cpuOnly)));
    }

    [Theory]
    [InlineData(4, GpuProbeResult.Unknown, false, "whisper-tiny.en-q5_1")]
    [InlineData(16, GpuProbeResult.Failed, false, "whisper-base.en-q5_1")]
    [InlineData(16, GpuProbeResult.Unknown, false, "whisper-base.en-q5_1")]
    [InlineData(32, GpuProbeResult.Passed, true, "whisper-base.en-q5_1")]
    [InlineData(16, GpuProbeResult.Passed, false, "whisper-small.en-q5_1")]
    public void English_source_prefers_the_english_only_model_of_the_same_size(
        long memoryGiB, GpuProbeResult gpu, bool cpuOnly, string expected)
    {
        long reported = Math.Max(0, memoryGiB * GiB - 300L * 1024 * 1024);
        var profile = new HardwareProfile(reported, gpu, cpuOnly);
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, profile, "en"));
        Assert.Equal(expected, AsrModelAdvisor.Recommend(Catalog, profile, "EN-us"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("auto")]
    [InlineData("vi")]
    [InlineData("ja")]
    public void Other_or_unknown_sources_never_get_an_english_only_model(string? source)
    {
        var profile = new HardwareProfile(16 * GiB, GpuProbeResult.Unknown);
        Assert.Equal("whisper-base", AsrModelAdvisor.Recommend(Catalog, profile, source));
    }

    [Fact]
    public void Cpu_decoding_never_gets_a_small_model_whatever_the_memory()
    {
        foreach (GpuProbeResult gpu in new[] { GpuProbeResult.Unknown, GpuProbeResult.Failed })
        {
            foreach (string? source in new[] { null, "en", "vi" })
            {
                for (long gib = 0; gib <= 128; gib += 4)
                {
                    string? id = AsrModelAdvisor.Recommend(Catalog, new HardwareProfile(gib * GiB, gpu), source);
                    Assert.NotNull(id);
                    Assert.DoesNotContain("small", id, StringComparison.Ordinal);
                }
            }
        }
    }

    [Theory]
    [InlineData("whisper-tiny.en-q5_1", true)]
    [InlineData("whisper-base.en-q5_1", true)]
    [InlineData("whisper-small.en-q5_1", true)]
    [InlineData("whisper-base", false)]
    [InlineData("whisper-small-q5_1", false)]
    public void Recognises_english_only_models(string id, bool expected)
        => Assert.Equal(expected, AsrModelAdvisor.IsEnglishOnly(id));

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

    [Theory]
    // English source: the English-only model of the next size down, installed first.
    [InlineData("whisper-small-q5_1", new string[0], false, "whisper-base.en-q5_1")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-tiny.en-q5_1" }, false, "whisper-tiny.en-q5_1")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-base" }, true, "whisper-base")]
    [InlineData("whisper-small-q5_1", new[] { "whisper-base", "whisper-tiny.en-q5_1" }, true, "whisper-tiny.en-q5_1")]
    [InlineData("whisper-small.en-q5_1", new string[0], false, "whisper-base.en-q5_1")]
    [InlineData("whisper-base.en-q5_1", new string[0], false, "whisper-tiny.en-q5_1")]
    [InlineData("whisper-tiny.en-q5_1", new string[0], false, null)]
    public void English_source_steps_down_to_english_only_models(
        string current, string[] installed, bool installedOnly, string? expected) =>
        Assert.Equal(expected, AsrModelAdvisor.Faster(Catalog, current, installed.Contains, installedOnly, "en"));

    [Theory]
    [InlineData(null)]
    [InlineData("vi")]
    public void Other_sources_never_step_down_to_an_english_only_model(string? source)
    {
        string[] everything = [.. Catalog.GetByRole(ModelRole.Asr).Select(static e => e.Id)];
        Assert.Equal("whisper-base", AsrModelAdvisor.Faster(Catalog, "whisper-small-q5_1", everything.Contains, true, source));
        Assert.Equal("whisper-tiny", AsrModelAdvisor.Faster(Catalog, "whisper-base", everything.Contains, false, source));
        Assert.Null(AsrModelAdvisor.Faster(Catalog, "whisper-tiny", everything.Contains, false, source));
    }
}
