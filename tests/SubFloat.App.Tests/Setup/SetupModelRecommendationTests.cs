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
    // The GPU probe has not run yet on a first run: the machine decodes on the CPU until it passes.
    [InlineData(16, GpuProbeResult.Unknown, "whisper-base")]
    [InlineData(64, GpuProbeResult.Unknown, "whisper-base")]
    [InlineData(16, GpuProbeResult.Passed, "whisper-small-q5_1")]
    [InlineData(32, GpuProbeResult.Passed, "whisper-small-q5_1")]
    public void First_run_selects_and_badges_the_model_the_machine_can_run(long memoryGiB, GpuProbeResult gpu, string expected)
    {
        using var vm = Create(new HardwareProfile(memoryGiB * GiB - 200L * 1024 * 1024, gpu), AutoDetect());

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
        using var installed = Create(new HardwareProfile(8 * GiB, GpuProbeResult.Failed), AutoDetect(), transfer);
        Assert.Equal("whisper-small-q5_1", installed.SelectedSpeechModelId);
        Assert.Equal("whisper-tiny", Assert.Single(installed.SpeechOptions, option => option.IsRecommended).Id);

        var chosen = new AppSettings();
        chosen.Asr.ModelId = "whisper-large-v3-turbo-q5";
        using var explicitChoice = Create(new HardwareProfile(8 * GiB, GpuProbeResult.Failed), chosen);
        Assert.Equal("whisper-large-v3-turbo-q5", explicitChoice.SelectedSpeechModelId);
    }

    [Fact]
    public void English_source_recommends_and_selects_the_streaming_model_on_a_cpu()
    {
        var settings = new AppSettings();
        settings.Languages.Source = "en";
        using var vm = Create(new HardwareProfile(16 * GiB, GpuProbeResult.Unknown), settings);

        Assert.Equal(AsrModelAdvisor.StreamingEnglish, vm.SelectedSpeechModelId);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, Assert.Single(vm.SpeechOptions, option => option.IsRecommended).Id);
    }

    [Fact]
    public void English_source_with_a_verified_gpu_keeps_the_accurate_english_only_whisper_model()
    {
        var settings = new AppSettings();
        settings.Languages.Source = "en";
        using var vm = Create(new HardwareProfile(32 * GiB, GpuProbeResult.Passed), settings);

        Assert.Equal("whisper-small.en-q5_1", vm.SelectedSpeechModelId);
        Assert.Contains(vm.SpeechOptions, option => option.Id == AsrModelAdvisor.StreamingEnglish);
    }

    [Fact]
    public void Changing_the_source_language_follows_the_recommendation_until_the_user_picks_a_model()
    {
        using var vm = Create(new HardwareProfile(16 * GiB, GpuProbeResult.Unknown), AutoDetect());
        Assert.Equal("whisper-base", vm.SelectedSpeechModelId);

        vm.SelectedSourceLanguage = "en";
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, vm.SelectedSpeechModelId);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, Assert.Single(vm.SpeechOptions, option => option.IsRecommended).Id);

        vm.SelectedSourceLanguage = "vi";
        Assert.Equal("whisper-base", vm.SelectedSpeechModelId);
        Assert.Equal("whisper-base", Assert.Single(vm.SpeechOptions, option => option.IsRecommended).Id);

        vm.SelectSpeechModel("whisper-tiny");
        vm.SelectedSourceLanguage = "en";
        Assert.Equal("whisper-tiny", vm.SelectedSpeechModelId);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, Assert.Single(vm.SpeechOptions, option => option.IsRecommended).Id);
    }

    [Fact]
    public void A_configured_model_is_not_replaced_when_the_source_language_changes()
    {
        var transfer = new FakeModelTransferService();
        transfer.SetState("whisper-small-q5_1", ModelInstallState.Verified);
        using var vm = Create(new HardwareProfile(16 * GiB, GpuProbeResult.Unknown), transfer: transfer);

        vm.SelectedSourceLanguage = "en";

        Assert.Equal("whisper-small-q5_1", vm.SelectedSpeechModelId);
    }

    [Theory]
    [InlineData(8, GpuProbeResult.Unknown)]
    [InlineData(16, GpuProbeResult.Unknown)]
    [InlineData(16, GpuProbeResult.Failed)]
    [InlineData(64, GpuProbeResult.Unknown)]
    public void A_fresh_install_preselects_english_and_the_streaming_model_on_a_cpu(long memoryGiB, GpuProbeResult gpu)
    {
        // Settings Missing: the defaults, auto-detect never chosen by anyone.
        using var vm = Create(new HardwareProfile(memoryGiB * GiB - 200L * 1024 * 1024, gpu));

        Assert.Equal("en", vm.SelectedSourceLanguage);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, vm.SelectedSpeechModelId);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, Assert.Single(vm.SpeechOptions, option => option.IsRecommended).Id);

        // The translation pack and online punctuation pack the default path needs are part of the same plan. From 8 GB
        // (an 8 GB laptop reports a little less) the offline pack is the Standard one, and Local is selected by default.
        vm.ContinueFromLanguage();
        Assert.True(vm.IsOfflineTranslationSelected);
        Assert.False(vm.IsMiniMaxSelected);
        Assert.Equal(OfflineTranslationModelAdvisor.StandardPack, Assert.Single(vm.RequiredTranslationPacks).Id);
        Assert.Contains(vm.LicenceEntries, entry => entry.ModelId == AsrModelAdvisor.StreamingEnglish);
        Assert.Contains(vm.LicenceEntries, entry => entry.ModelId == AsrModelAdvisor.OnlinePunctuationEnglish);
        Assert.Contains(vm.LicenceEntries, entry => entry.ModelId == OfflineTranslationModelAdvisor.StandardPack);
        Assert.DoesNotContain(vm.LicenceEntries, entry => entry.ModelId == OfflineTranslationModelAdvisor.LightPack);
    }

    [Fact]
    public void On_8gb_or_more_even_minimax_offline_fallback_selects_standard_pack()
    {
        var secrets = new InMemorySecretStore();
        secrets.Set(SecretNames.MiniMaxApiKey, new Secret("fallback-test-key"));
        using var vm = new SetupViewModel(
            ModelCatalog.LoadDefault(),
            new FakeModelTransferService(),
            new FakeShellController(),
            new Localizer(),
            new FakeModelLinkOpener(),
            new InlineUiDispatcher(),
            new ManualTimeProvider(),
            hardware: new HardwareProfile(16 * GiB, GpuProbeResult.Unknown),
            secrets: secrets);

        vm.ContinueFromLanguage();
        vm.SelectMiniMaxTranslation();
        vm.DownloadOfflineFallback = true;

        Assert.Equal(OfflineTranslationModelAdvisor.StandardPack, Assert.Single(vm.RequiredTranslationPacks).Id);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(6)]
    public void Under_8gb_the_plan_uses_the_light_offline_pack(long memoryGiB)
    {
        using var vm = Create(new HardwareProfile(memoryGiB * GiB, GpuProbeResult.Unknown));

        vm.ContinueFromLanguage();
        Assert.Equal(OfflineTranslationModelAdvisor.LightPack, Assert.Single(vm.RequiredTranslationPacks).Id);
        Assert.Contains(vm.LicenceEntries, entry => entry.ModelId == OfflineTranslationModelAdvisor.LightPack);
        Assert.DoesNotContain(vm.LicenceEntries, entry => entry.ModelId == OfflineTranslationModelAdvisor.StandardPack);
    }

    [Fact]
    public void Sub_8gb_machine_with_local_translation_auto_picks_light_streaming_model()
    {
        using var vm = Create(new HardwareProfile(4 * GiB, GpuProbeResult.Unknown));

        Assert.Equal("en", vm.SelectedSourceLanguage);
        Assert.Equal(AsrModelAdvisor.StreamingEnglishLight, vm.SelectedSpeechModelId);
        Assert.Equal(AsrModelAdvisor.StreamingEnglishLight, Assert.Single(vm.SpeechOptions, option => option.IsRecommended).Id);

        // Turning off translation removes local Opus-MT RAM pressure -> recommends Giga again.
        vm.IncludeTranslation = false;
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, vm.SelectedSpeechModelId);
    }

    [Fact]
    public void A_chosen_auto_detect_is_kept()
    {
        using var vm = Create(new HardwareProfile(16 * GiB, GpuProbeResult.Unknown), AutoDetect());

        Assert.Equal(LanguageSettings.AutoDetect, vm.SelectedSourceLanguage);
        Assert.Equal("whisper-base", vm.SelectedSpeechModelId);
    }

    private static AppSettings AutoDetect()
    {
        var settings = new AppSettings();
        settings.Languages.SourceExplicit = true;
        return settings;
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
