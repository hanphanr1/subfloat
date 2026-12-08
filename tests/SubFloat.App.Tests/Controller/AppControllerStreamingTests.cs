using SubFloat.App.Features.Controller;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Catalog;
using SubFloat.Core.Metrics;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>
/// LC-P0B-3: the chosen streaming model captions English and gives way to Whisper for other sources or a failed load; a
/// chosen Whisper model is never overridden.
/// </summary>
public sealed class AppControllerStreamingTests
{
    private const string Streaming = AsrModelAdvisor.StreamingEnglish;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_chosen_pack_streams_an_english_source()
    {
        await using var rig = new ControllerRig(Streams());

        await rig.StartListeningAsync();

        Assert.Equal([Streaming], rig.Transcribers.Loads);
        Assert.Equal(Streaming, rig.Settings.Current.Asr.ModelId);
    }

    [Theory]
    [InlineData("whisper-small-q5_1")]
    [InlineData("whisper-small.en-q5_1")]
    [InlineData("whisper-large-v3-turbo-q5")]
    public async Task A_chosen_whisper_model_is_kept_for_english_with_the_pack_installed(string chosen)
    {
        var settings = English();
        settings.Asr.ModelId = chosen;
        await using var rig = new ControllerRig(settings);

        await rig.StartListeningAsync();

        Assert.Equal([chosen], rig.Transcribers.Loads);
    }

    [Theory]
    [InlineData("vi")]
    [InlineData(LanguageSettings.AutoDetect)]
    public async Task Other_sources_keep_the_configured_whisper_model(string source)
    {
        var settings = new AppSettings();
        settings.Languages.Source = source;
        await using var rig = new ControllerRig(settings);

        await rig.StartListeningAsync();

        Assert.Equal(["whisper-small-q5_1"], rig.Transcribers.Loads);
    }

    [Fact]
    public async Task A_chosen_pack_that_is_missing_is_the_model_to_download()
    {
        await using var rig = new ControllerRig(Streams());
        rig.Models.Set(Streaming, ModelReadiness.Missing);
        rig.Models.Set(AsrModelAdvisor.StreamingEnglishLight, ModelReadiness.Missing);

        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);
        AppState setup = await rig.WaitForAsync(s => s.Status == AppStatus.SetupRequired);
        Assert.Equal(Streaming, setup.Issue!.ModelId);

        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal(Streaming, rig.Models.Downloads[0]);
        Assert.Equal([Streaming], rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Missing_giga_with_installed_light_runs_light_without_entering_setup_required()
    {
        await using var rig = new ControllerRig(Streams());
        rig.Models.Set(Streaming, ModelReadiness.Missing);
        rig.Models.Set(AsrModelAdvisor.StreamingEnglishLight, ModelReadiness.Ready);

        await rig.StartListeningAsync();

        Assert.Equal([AsrModelAdvisor.StreamingEnglishLight], rig.Transcribers.Loads);
        Assert.Null(rig.Controller.State.Issue);
    }

    [Fact]
    public async Task A_pack_that_fails_to_load_falls_back_to_installed_whisper_for_the_rest_of_the_run()
    {
        await using var rig = new ControllerRig(Streams());
        rig.Transcribers.FailingModels.Add(Streaming);

        await rig.StartListeningAsync();
        Assert.Equal([Streaming, "whisper-base.en-q5_1"], rig.Transcribers.Loads);
        Assert.Null(rig.Controller.State.Issue);

        // Stopping and starting again does not retry the failing pack.
        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.StartListeningAsync();
        Assert.Equal([Streaming, "whisper-base.en-q5_1", "whisper-base.en-q5_1"], rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Downloading_a_failed_pack_again_downloads_the_pack_not_whisper()
    {
        await using var rig = new ControllerRig(Streams(), modelsReady: false);
        rig.Models.Set(Streaming, ModelReadiness.Ready);
        rig.Transcribers.FailingModels.Add(Streaming);
        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Error);

        rig.Transcribers.FailingModels.Clear();
        await rig.Controller.ExecuteFixAsync(AppFixAction.RedownloadModel).WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);

        Assert.Equal([Streaming], rig.Models.Deletes);
        Assert.Equal(Streaming, rig.Models.Downloads[0]);
        Assert.Equal([Streaming, Streaming], rig.Transcribers.Loads);
    }

    [Fact]
    public async Task A_configured_pack_that_fails_without_whisper_installed_shows_the_error_and_retry_offers_whisper()
    {
        await using var rig = new ControllerRig(Streams(), modelsReady: false);
        rig.Models.Set(Streaming, ModelReadiness.Ready);
        rig.Transcribers.FailingModels.Add(Streaming);

        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);
        AppState failed = await rig.WaitForAsync(s => s.Status == AppStatus.Error);
        Assert.Equal(AppIssueCode.ModelLoadFailed, failed.Issue!.Code);
        Assert.Equal(Streaming, failed.Issue.ModelId);

        await rig.Controller.ExecuteFixAsync(AppFixAction.Retry).WaitAsync(ControllerRig.Bound, Token);
        AppState setup = await rig.WaitForAsync(s => s.Status == AppStatus.SetupRequired);
        Assert.Equal("whisper-base.en-q5_1", setup.Issue!.ModelId);
        Assert.Equal([Streaming], rig.Transcribers.Loads);
    }

    [Fact]
    public async Task A_configured_pack_with_another_source_runs_or_downloads_whisper_for_it()
    {
        var settings = new AppSettings();
        settings.Asr.ModelId = Streaming;
        settings.Languages.Source = "vi";
        await using var rig = new ControllerRig(settings, modelsReady: false);
        rig.Models.Set(Streaming, ModelReadiness.Ready);

        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, Token);
        AppState setup = await rig.WaitForAsync(s => s.Status == AppStatus.SetupRequired);
        Assert.Equal("whisper-base", setup.Issue!.ModelId);

        await rig.Controller.DownloadModelsAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal("whisper-base", rig.Models.Downloads[0]);
        Assert.Equal(["whisper-base"], rig.Transcribers.Loads);
        Assert.Equal(Streaming, rig.Settings.Current.Asr.ModelId);
    }

    [Fact]
    public async Task Switching_the_source_language_swaps_the_speech_model()
    {
        await using var rig = new ControllerRig(Streams());
        await rig.StartListeningAsync();

        await rig.Controller.UpdateSettingsAsync(s => s.Languages.Source = "vi").WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 2);
        Assert.Equal([Streaming, "whisper-base"], rig.Transcribers.Loads);
        Assert.Equal(1, rig.Transcribers.Releases);

        await rig.Controller.UpdateSettingsAsync(s => s.Languages.Source = "en").WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 3);
        Assert.Equal([Streaming, "whisper-base", Streaming], rig.Transcribers.Loads);
        Assert.Equal(2, rig.Transcribers.Releases);
        Assert.Equal(Streaming, rig.Settings.Current.Asr.ModelId);
    }

    [Fact]
    public async Task A_streaming_session_never_switches_models_when_slow()
    {
        await using var rig = new ControllerRig(Streams());
        await rig.StartListeningAsync();

        rig.Pipeline.Metrics = new CaptionPipelineMetrics(
            new LatencySnapshot(0, LatencyStageSnapshot.Empty, LatencyStageSnapshot.Empty, LatencyStageSnapshot.Empty, LatencyStageSnapshot.Empty, 0, 0, 0),
            ProcessedAudioFrames: 1_000,
            DroppedAudioFrames: 0,
            DroppedFinalSegments: 0,
            DroppedNotices: 0,
            new CaptionDecodeStats(8, TimeSpan.FromSeconds(9.6), TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(1), 1.2));
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal([Streaming], rig.Transcribers.Loads);
        Assert.Equal(AppStatus.Slow, rig.Controller.State.Status);
        Assert.Equal(Streaming, rig.Settings.Current.Asr.ModelId);
    }

    [Theory]
    [InlineData(0, 2, 1)]
    [InlineData(0, 4, 2)]
    [InlineData(0, 8, 2)]
    [InlineData(1, 8, 1)]
    [InlineData(2, 2, 2)]
    [InlineData(3, 2, 3)]
    [InlineData(4, 2, 4)]
    [InlineData(-1, 4, 2)]
    [InlineData(9, 4, 2)]
    public void Streaming_thread_resolution_honours_explicit_override_and_uses_auto_otherwise(
        int configuredThreads,
        int physicalCores,
        int expected)
    {
        Assert.Equal(expected, SubFloat.App.Features.Controller.Runtime.WhisperTranscriberFactory.ResolveStreamingThreads(configuredThreads, physicalCores));
    }

    private static AppSettings Streams()
    {
        var settings = English();
        settings.Asr.ModelId = Streaming;
        return settings;
    }

    private static AppSettings English()
    {
        var settings = new AppSettings();
        settings.Languages.Source = "en";
        return settings;
    }
}
