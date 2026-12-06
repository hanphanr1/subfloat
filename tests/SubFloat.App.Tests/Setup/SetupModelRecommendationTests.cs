using SubFloat.App.Features.Setup;
using SubFloat.App.Tests.ModelManager;
using SubFloat.Core.Catalog;
using SubFloat.Core.Localization;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Setup;

/// <summary>LC-P0-3: first-run setup sizes the speech model to the machine instead of always picking whisper-small.</summary>
public sealed class SetupModelRecommendationTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(8, GpuProbeResult.Failed, "whisper-tiny")]
    [InlineData(8, GpuProbeResult.Unknown, "whisper-tiny")]
    [InlineData(16, GpuProbeResult.Failed, "whisper-base")]
    [InlineData(16, GpuProbeResult.Passed, "whisper-small-q5_1")]
    [InlineData(32, GpuProbeResult.Passed, "whisper-small-q5_1")]
    public void First_run_selects_and_badges_the_model_the_machine_can_run(long memoryGiB, GpuProbeResult gpu, string expected)
    {
        using var vm = Create(new HardwareProfile(memoryGiB * GiB - 200L * 1024 * 1024, gpu));

        Assert.Equal(expected, vm.SelectedSpeechModelId);
        Assert.Equal(expected, Assert.Single(vm.SpeechOptions, option => option.IsRecommended).Id);
        // The accurate model stays available for machines that can afford it.
        Assert.Contains(vm.SpeechOptions, option => option.Id == "whisper-small-q5_1");
    }

    [Fact]
    public void An_installed_or_chosen_model_is_kept_whatever_the_hardware()
    {
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-small-q5_1", ModelInstallState.Verified);
        using var installed = Create(new HardwareProfile(8 * GiB, GpuProbeResult.Failed), transfer: transfer);
        Assert.Equal("whisper-small-q5_1", installed.SelectedSpeechModelId);
        Assert.Equal("whisper-tiny", Assert.Single(installed.SpeechOptions, option => option.IsRecommended).Id);

        var chosen = new AppSettings();
        chosen.Asr.ModelId = "whisper-large-v3-turbo-q5";
        using var explicitChoice = Create(new HardwareProfile(8 * GiB, GpuProbeResult.Failed), chosen);
        Assert.Equal("whisper-large-v3-turbo-q5", explicitChoice.SelectedSpeechModelId);
    }

    private static SetupViewModel Create(HardwareProfile hardware, AppSettings? settings = null, FakeModelTransferService? transfer = null)
    {
        var localizer = new Localizer();
        localizer.SetCulture("en");
        return new SetupViewModel(
            ModelCatalog.LoadDefault(),
            transfer ?? new FakeModelTransferService(),
            new FakeShellController(settings),
            localizer,
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider(),
            hardware: hardware);
    }
}
