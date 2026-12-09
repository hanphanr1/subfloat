using SubFloat.App.Features.Controller;
using SubFloat.Core.Audio;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>Every row of the SPEC §5.3 state table, reached through the controller with fakes.</summary>
public sealed class AppControllerStateTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Local_realtime_session_does_not_show_an_offline_minimax_nudge_hint()
    {
        var secrets = new InMemorySecretStore();
        await using var rig = new ControllerRig(secrets: secrets);
        await rig.StartListeningAsync();
        Assert.False(rig.Controller.State.OfflineTranslation);
        Assert.False(rig.Controller.State.ShowsOfflineHint);

        secrets.Set(SecretNames.MiniMaxApiKey, new Secret("online-key"));
        await rig.Controller.RefreshOnlineKeyAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.False(rig.Controller.State.OfflineTranslation);
        Assert.False(rig.Controller.State.ShowsOfflineHint);

        secrets.Remove(SecretNames.MiniMaxApiKey);
        await rig.Controller.RefreshOnlineKeyAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.False(rig.Controller.State.ShowsOfflineHint);

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.False(rig.Controller.State.OfflineTranslation);
    }

    [Theory]
    [InlineData(OfflineTranslationTier.Auto, true, false, null)]
    [InlineData(OfflineTranslationTier.Auto, false, true, null)]
    [InlineData(OfflineTranslationTier.Auto, false, false, OfflineTranslationModelAdvisor.StandardPack)]
    [InlineData(OfflineTranslationTier.Light, true, false, OfflineTranslationModelAdvisor.LightPack)]
    [InlineData(OfflineTranslationTier.Standard, false, true, null)]
    public async Task On_16_gb_the_standard_pack_is_used_when_installed_and_light_otherwise(
        OfflineTranslationTier tier, bool standardReady, bool lightReady, string? missingPack)
    {
        await using var rig = new ControllerRig(offlineTier: tier);
        rig.Models.Set(OfflineTranslationModelAdvisor.StandardPack, standardReady ? ModelReadiness.Ready : ModelReadiness.Missing);
        rig.Models.Set(OfflineTranslationModelAdvisor.LightPack, lightReady ? ModelReadiness.Ready : ModelReadiness.Missing);

        await rig.StartListeningAsync();

        if (missingPack is null)
        {
            Assert.Null(rig.Controller.State.TranslationIssue);
            Assert.Equal(TranslatorKind.Local, rig.Pipeline.Options.Translator);
        }
        else
        {
            Assert.Equal(AppIssue.For(AppIssueCode.TranslationModelMissing, missingPack), rig.Controller.State.TranslationIssue);
            Assert.Null(rig.Pipeline.Options.Translator);
        }
    }

    [Fact]
    public async Task No_speech_model_means_setup_required_with_the_setup_fix()
    {
        await using var rig = new ControllerRig(modelsReady: false);

        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);

        AppState state = rig.Controller.State;
        Assert.Equal(AppStatus.SetupRequired, state.Status);
        Assert.Equal(AppIssue.For(AppIssueCode.ModelMissing, "whisper-small-q5_1"), state.Issue);
        Assert.Equal(AppFixAction.OpenSetup, state.Issue!.Fix);
        Assert.False(state.OverlayShown);
        Assert.Empty(rig.Transcribers.Loads);
        Assert.Empty(rig.Pipelines.Created);
    }

    [Fact]
    public async Task Models_present_means_off_until_started()
    {
        await using var rig = new ControllerRig();

        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
        Assert.Null(rig.Controller.State.Issue);
        Assert.Empty(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Download_then_loading_then_listening()
    {
        await using var rig = new ControllerRig(modelsReady: false);
        var speech = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pack = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Models.Holds["whisper-small-q5_1"] = speech;
        rig.Models.Holds["opus-mt-en-vi"] = pack;
        rig.Transcribers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        AppState downloading = await rig.WaitForAsync(s => s.Download is { IsVerifying: true });
        Assert.Equal(AppStatus.Downloading, downloading.Status);
        Assert.Equal("whisper-small-q5_1", downloading.Download!.ModelId);
        Assert.Equal(2, downloading.Download.Count);
        Assert.False(downloading.OverlayShown);

        speech.SetResult();
        AppState loading = await rig.WaitForAsync(s => s.Status == AppStatus.Loading);
        Assert.True(loading.OverlayShown);

        rig.Transcribers.Hold.SetResult();
        AppState captions = await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal(AppIssueCode.TranslationModelMissing, captions.TranslationIssue!.Code);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening));
        await rig.WaitForAsync(s => s.Status == AppStatus.Listening);

        // The pack finishes in the background: translation switches on without reloading the speech model.
        pack.SetResult();
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && s.Download is null && s.TranslationIssue is null);
        Assert.Equal(["whisper-small-q5_1", "opus-mt-en-vi"], rig.Models.Downloads);
        Assert.Single(rig.Transcribers.Loads);
        List<AppStatus> seen = [.. rig.Statuses()];
        int download = seen.IndexOf(AppStatus.Downloading);
        int load = seen.IndexOf(AppStatus.Loading);
        int listen = seen.IndexOf(AppStatus.Listening);
        Assert.True(download >= 0 && download < load && load < listen, string.Join(",", seen));
    }

    [Fact]
    public async Task Translation_pack_downloads_in_the_background_and_translation_switches_on()
    {
        await using var rig = new ControllerRig();
        rig.Models.Set("opus-mt-en-vi", ModelReadiness.Missing);
        rig.Models.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await rig.StartListeningAsync();
        Assert.Equal(AppIssue.For(AppIssueCode.TranslationModelMissing, "opus-mt-en-vi"), rig.Controller.State.TranslationIssue);
        Assert.Null(rig.Pipeline.Options.Translator);
        Assert.Empty(rig.Translators.Loads);

        Assert.True(await rig.Controller.ExecuteFixAsync(AppFixAction.DownloadModel).WaitAsync(ControllerRig.Bound, Token));
        AppState during = await rig.WaitForAsync(s => s.Download is not null);
        Assert.Equal(AppStatus.Silence, during.Status);

        rig.Models.Hold.SetResult();
        await rig.WaitForAsync(s => s.Download is null && s.TranslationIssue is null && s.Status == AppStatus.Silence);
        Assert.Equal(TranslatorKind.Local, rig.Pipeline.Options.Translator);
        Assert.Single(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Listening_and_silence_follow_the_pipeline()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening));
        Assert.Equal(AppStatus.Listening, rig.Controller.State.Status);
        Assert.True(rig.Controller.State.OverlayShown);

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Silence));
        Assert.Equal(AppStatus.Silence, rig.Controller.State.Status);
    }

    [Fact]
    public async Task Pause_and_resume()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Paused, rig.Controller.State.Status);
        Assert.Equal(0, rig.Transcribers.Releases);

        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Silence, rig.Controller.State.Status);
        Assert.Equal(1, rig.Pipeline.Resumes);
    }

    [Fact]
    public async Task Slow_keeps_captions_and_suggests_a_smaller_installed_model()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));

        AppState slow = rig.Controller.State;
        Assert.Equal(AppStatus.Slow, slow.Status);
        Assert.True(slow.OverlayShown);
        Assert.Equal(new AppIssue(AppIssueCode.SlowDecoding, AppFixAction.UseSmallerModel, "whisper-base"), slow.Issue);
    }

    [Fact]
    public async Task Slow_hint_fix_switches_to_the_smaller_model_in_one_command()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));

        Assert.True(await rig.Controller.ExecuteFixAsync(AppFixAction.UseSmallerModel).WaitAsync(ControllerRig.Bound, Token));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);

        Assert.Equal(["whisper-small-q5_1", "whisper-base"], rig.Transcribers.Loads);
        Assert.Equal(1, rig.Transcribers.Releases);
        Assert.Equal("whisper-base", rig.Settings.Current.Asr.ModelId);
    }

    [Fact]
    public async Task Slow_hint_offers_a_download_when_no_smaller_model_is_installed()
    {
        await using var rig = new ControllerRig();
        rig.Models.Set("whisper-base", ModelReadiness.Missing);
        rig.Models.Set("whisper-tiny", ModelReadiness.Missing);
        await rig.StartListeningAsync();

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));

        Assert.Equal("whisper-base", rig.Controller.State.Issue!.ModelId);
    }

    [Fact]
    public async Task Local_translation_failure_shows_source_only_with_a_badge()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, TranslationIssue: TranslationUnavailableReason.ProviderError));

        AppState state = rig.Controller.State;
        Assert.Equal(AppStatus.Listening, state.Status);
        Assert.Null(state.Issue);
        Assert.Equal(AppIssue.For(AppIssueCode.TranslationFailed), state.TranslationIssue);

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening));
        Assert.Null(rig.Controller.State.TranslationIssue);
    }

    [Fact]
    public async Task Rejected_translation_points_to_the_translation_settings()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, TranslationIssue: TranslationUnavailableReason.InvalidOutput));

        Assert.Equal(new AppIssue(AppIssueCode.TranslationRejected, AppFixAction.OpenTranslationSettings), rig.Controller.State.TranslationIssue);
    }

    [Fact]
    public async Task Remote_endpoint_failure_offers_a_connection_test()
    {
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.Endpoint.BaseUrl = "http://127.0.0.1:18080/v1";
        settings.Translation.Endpoint.Model = "local-model";
        settings.Translation.ConsentGiven = true;
        await using var rig = new ControllerRig(settings);
        await rig.StartListeningAsync();
        Assert.Equal([TranslatorKind.Remote], rig.Translators.Loads);

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, TranslationIssue: TranslationUnavailableReason.Timeout));

        Assert.Equal(new AppIssue(AppIssueCode.EndpointUnreachable, AppFixAction.TestConnection), rig.Controller.State.TranslationIssue);
    }

    [Fact]
    public async Task Translator_that_cannot_load_leaves_source_captions_running()
    {
        await using var rig = new ControllerRig();
        rig.Translators.Failure = new InvalidOperationException("native library missing");

        await rig.StartListeningAsync();

        AppState state = rig.Controller.State;
        Assert.Equal(AppStatus.Silence, state.Status);
        Assert.Equal(AppIssue.For(AppIssueCode.TranslationFailed), state.TranslationIssue);
        Assert.Null(rig.Pipeline.Options.Translator);
    }

    [Fact]
    public async Task Same_source_and_target_language_loads_no_translator()
    {
        var settings = new AppSettings();
        settings.Languages.Source = "vi";
        settings.Languages.Target = "vi";
        await using var rig = new ControllerRig(settings);

        await rig.StartListeningAsync();

        Assert.Empty(rig.Translators.Loads);
        Assert.Null(rig.Controller.State.TranslationIssue);
    }

    [Fact]
    public async Task Device_lost_during_capture_is_an_error_with_the_choose_source_fix()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Sources.Created[^1].End(new DeviceGoneException());

        AppState error = await rig.WaitForAsync(s => s.Status == AppStatus.Error);
        Assert.Equal(new AppIssue(AppIssueCode.AudioDeviceLost, AppFixAction.ChooseAudioSource), error.Issue);
        Assert.True(error.OverlayShown);
    }

    [Fact]
    public async Task Choosing_another_source_after_device_loss_recovers_without_reloading()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        rig.Sources.Created[^1].End(new DeviceGoneException());
        await rig.WaitForAsync(s => s.Status == AppStatus.Error);

        await rig.Controller.UpdateSettingsAsync(s => s.Audio.Source = AudioSourceKind.Microphone).WaitAsync(ControllerRig.Bound, Token);

        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && s.Issue is null);
        Assert.Equal(1, rig.Pipeline.Swaps);
        Assert.Single(rig.Transcribers.Loads);
        Assert.True(rig.Sources.Created[0].Disposed);
    }

    [Fact]
    public async Task Blocked_microphone_points_to_privacy_settings()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Sources.Created[^1].End(new DeviceBlockedException());

        AppState error = await rig.WaitForAsync(s => s.Status == AppStatus.Error);
        Assert.Equal(AppFixAction.OpenPrivacySettings, error.Issue!.Fix);
    }

    [Fact]
    public async Task No_device_when_starting_is_an_error_and_releases_the_model()
    {
        await using var rig = new ControllerRig();
        rig.Sources.CreateFailure = new DeviceGoneException();

        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(new AppIssue(AppIssueCode.AudioDeviceLost, AppFixAction.ChooseAudioSource), rig.Controller.State.Issue);
        Assert.Equal(AppStatus.Error, rig.Controller.State.Status);
        Assert.Equal(1, rig.Transcribers.Releases);
        Assert.Equal(1, rig.Translators.Releases);
        Assert.Empty(rig.Pipelines.Created);
    }

    [Fact]
    public async Task Choosing_a_source_after_a_failed_start_starts_captions()
    {
        await using var rig = new ControllerRig();
        rig.Sources.CreateFailure = new DeviceGoneException();
        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Error, rig.Controller.State.Status);

        rig.Sources.CreateFailure = null;
        await rig.Controller.UpdateSettingsAsync(s => s.Audio.Source = AudioSourceKind.Microphone).WaitAsync(ControllerRig.Bound, Token);

        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal(AudioSourceKind.Microphone, rig.Sources.Created[^1].Settings.Source);
    }

    [Fact]
    public async Task Malformed_wave_file_maps_to_file_unreadable()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Sources.Created[^1].End(new WavFormatException("Invalid RIFF/WAVE header."));

        AppState error = await rig.WaitForAsync(s => s.Status == AppStatus.Error);
        Assert.Equal(new AppIssue(AppIssueCode.FileUnreadable, AppFixAction.ChooseAudioSource), error.Issue);
    }

    [Fact]
    public async Task Source_end_shows_a_notice_and_no_error()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.SourceEnded));

        Assert.Equal(AppStatus.Silence, rig.Controller.State.Status);
        Assert.Equal(AppIssueCode.SourceEnded, rig.Controller.State.Issue!.Code);
    }

    [Theory]
    [InlineData(CaptionPipelineError.TranscriptionFailed, AppIssueCode.TranscriptionFailed, AppFixAction.Retry)]
    [InlineData(CaptionPipelineError.HistoryFailed, AppIssueCode.HistoryUnavailable, AppFixAction.OpenHistorySettings)]
    public async Task Pipeline_errors_map_to_issues_with_fixes(CaptionPipelineError error, AppIssueCode code, AppFixAction fix)
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Error, error));

        Assert.Equal(AppStatus.Error, rig.Controller.State.Status);
        Assert.Equal(new AppIssue(code, fix), rig.Controller.State.Issue);
    }

    [Fact]
    public async Task Corrupt_model_offers_a_fresh_download_which_then_starts_captions()
    {
        await using var rig = new ControllerRig();
        rig.Transcribers.Failure = new ControllerIssueException(AppIssueCode.ModelCorrupt, "bad file");

        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(new AppIssue(AppIssueCode.ModelCorrupt, AppFixAction.RedownloadModel, "whisper-small-q5_1"), rig.Controller.State.Issue);

        rig.Transcribers.Failure = null;
        Assert.True(await rig.Controller.ExecuteFixAsync(AppFixAction.RedownloadModel).WaitAsync(ControllerRig.Bound, Token));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);

        Assert.Equal(["whisper-small-q5_1"], rig.Models.Deletes);
        Assert.Equal(["whisper-small-q5_1"], rig.Models.Downloads);
    }

    [Fact]
    public async Task Model_corrupt_on_disk_is_detected_before_loading()
    {
        await using var rig = new ControllerRig();
        rig.Models.Set("whisper-small-q5_1", ModelReadiness.Corrupt);

        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(AppIssueCode.ModelCorrupt, rig.Controller.State.Issue!.Code);
        Assert.Empty(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Unexpected_load_failure_is_a_retryable_error()
    {
        await using var rig = new ControllerRig();
        rig.Transcribers.Failure = new OutOfMemoryException();

        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(new AppIssue(AppIssueCode.ModelLoadFailed, AppFixAction.Retry, "whisper-small-q5_1"), rig.Controller.State.Issue);

        rig.Transcribers.Failure = null;
        Assert.True(await rig.Controller.ExecuteFixAsync(AppFixAction.Retry).WaitAsync(ControllerRig.Bound, Token));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
    }

    [Theory]
    [InlineData(ModelDownloadErrorKind.DiskFull, AppStatus.Error, AppIssueCode.DiskFull, AppFixAction.FreeDiskSpace)]
    [InlineData(ModelDownloadErrorKind.InsufficientDiskSpace, AppStatus.Error, AppIssueCode.DiskFull, AppFixAction.FreeDiskSpace)]
    [InlineData(ModelDownloadErrorKind.HashMismatch, AppStatus.Error, AppIssueCode.DownloadFailed, AppFixAction.RetryDownload)]
    [InlineData(ModelDownloadErrorKind.NetworkError, AppStatus.Error, AppIssueCode.DownloadFailed, AppFixAction.RetryDownload)]
    [InlineData(ModelDownloadErrorKind.LicenceNotAccepted, AppStatus.SetupRequired, AppIssueCode.ModelMissing, AppFixAction.OpenSetup)]
    public async Task Download_failures_become_designed_states(ModelDownloadErrorKind kind, AppStatus status, AppIssueCode code, AppFixAction fix)
    {
        await using var rig = new ControllerRig(modelsReady: false);
        rig.Models.Failures["whisper-small-q5_1"] = new ModelDownloadException(kind, "whisper-small-q5_1", "failed");

        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);

        AppState state = await rig.WaitForAsync(s => s.Status == status && s.Download is null);
        Assert.Equal(new AppIssue(code, fix, "whisper-small-q5_1"), state.Issue);
        Assert.Empty(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Download_waits_for_the_licence_to_be_accepted()
    {
        var settings = new AppSettings();
        await using var rig = new ControllerRig(settings, modelsReady: false);
        await rig.Controller.UpdateSettingsAsync(s => s.LicenceAcceptances.Clear()).WaitAsync(ControllerRig.Bound, Token);

        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.SetupRequired, rig.Controller.State.Status);
        Assert.Empty(rig.Models.Downloads);

        await rig.Controller.AcceptLicencesAsync(["whisper-small-q5_1", "opus-mt-en-vi"]).WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        // Listening starts once speech is ready; the pack keeps downloading, so wait for the whole batch to finish.
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && s.Download is null &&
            rig.Models.GetReadiness("opus-mt-en-vi") == ModelReadiness.Ready);
        Assert.Equal(["whisper-small-q5_1", "opus-mt-en-vi"], rig.Models.Downloads);
        Assert.Contains(rig.Settings.Current.LicenceAcceptances, a => a.ModelId == "whisper-small-q5_1");
    }

    [Fact]
    public async Task Cancelling_the_speech_download_returns_to_setup()
    {
        await using var rig = new ControllerRig(modelsReady: false);
        rig.Models.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Downloading);

        await rig.Controller.CancelDownloadAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(AppStatus.SetupRequired, rig.Controller.State.Status);
        Assert.Null(rig.Controller.State.Download);
        Assert.Empty(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Gpu_probe_result_from_loading_is_persisted()
    {
        await using var rig = new ControllerRig();
        rig.Transcribers.Probe = new GpuProbeRecord { Result = GpuProbeResult.Failed, RuntimeFingerprint = "fp-1" };

        await rig.StartListeningAsync();

        Assert.Equal(GpuProbeResult.Failed, rig.Settings.Current.Compute.GpuProbe.Result);
        Assert.Equal("fp-1", rig.Settings.Current.Compute.GpuProbe.RuntimeFingerprint);
    }

    [Theory]
    [InlineData(ModelDownloadErrorKind.NetworkError, AppIssueCode.DownloadFailed)]
    [InlineData(ModelDownloadErrorKind.DiskFull, AppIssueCode.DiskFull)]
    public async Task A_failed_pack_download_retried_successfully_switches_translation_on(ModelDownloadErrorKind kind, AppIssueCode badge)
    {
        await using var rig = new ControllerRig();
        rig.Models.Set("opus-mt-en-vi", ModelReadiness.Missing);
        rig.Models.Failures["opus-mt-en-vi"] = new ModelDownloadException(kind, "opus-mt-en-vi", "failed");
        await rig.StartListeningAsync();
        Assert.Equal(AppIssueCode.TranslationModelMissing, rig.Controller.State.TranslationIssue?.Code);

        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        AppState failed = await rig.WaitForAsync(s => s.Download is null && s.TranslationIssue?.Code == badge);
        Assert.Equal(AppStatus.Silence, failed.Status);
        Assert.Empty(rig.Translators.Loads);

        rig.Models.Failures.Clear();
        Assert.True(await rig.Controller.ExecuteFixAsync(AppIssue.FixFor(badge) == AppFixAction.RetryDownload
            ? AppFixAction.RetryDownload : AppFixAction.DownloadModel).WaitAsync(ControllerRig.Bound, Token));

        await rig.WaitForAsync(s => s.Download is null && s.TranslationIssue is null && s.Status == AppStatus.Silence);
        Assert.Equal([TranslatorKind.Local], rig.Translators.Loads);
        Assert.Equal(TranslatorKind.Local, rig.Pipeline.Options.Translator);
        Assert.Equal(2, rig.Pipelines.Created.Count);
        Assert.Single(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task A_progress_report_after_cancel_does_not_bring_the_download_back()
    {
        await using var rig = new ControllerRig(modelsReady: false);
        rig.Models.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Download is { Phase: ModelDownloadPhase.Verifying });

        await rig.Controller.CancelDownloadAsync().WaitAsync(ControllerRig.Bound, Token);
        rig.Models.LastProgress!.Report(new ModelDownloadProgress("whisper-small-q5_1", ModelDownloadPhase.Downloading, 70, 100, 10, null));

        Assert.Null(rig.Controller.State.Download);
        Assert.Equal(AppStatus.SetupRequired, rig.Controller.State.Status);
    }

    [Fact]
    public async Task A_progress_report_after_the_download_finished_does_not_bring_it_back()
    {
        await using var rig = new ControllerRig(modelsReady: false);
        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        // Translation on means the pack finished too (the job ended before the rebuild).
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && s.Download is null && s.TranslationIssue is null);
        Assert.Equal(["whisper-small-q5_1", "opus-mt-en-vi"], rig.Models.Downloads);

        rig.Models.LastProgress!.Report(new ModelDownloadProgress("opus-mt-en-vi", ModelDownloadPhase.Downloading, 70, 100, 10, null));

        Assert.Null(rig.Controller.State.Download);
    }

    [Fact]
    public async Task Pause_during_an_error_keeps_the_error_and_its_fix()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        rig.Sources.Created[^1].End(new DeviceGoneException());
        AppState error = await rig.WaitForAsync(s => s.Status == AppStatus.Error);

        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.TogglePauseAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(AppStatus.Error, rig.Controller.State.Status);
        Assert.Equal(error.Issue, rig.Controller.State.Issue);
        Assert.Equal(0, rig.Pipeline.Pauses);
    }
}
