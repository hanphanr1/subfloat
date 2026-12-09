using SubFloat.App.Features.Controller;
using SubFloat.Core.Settings;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>Commands: idempotent, serialised, settings applied without restart, resources released.</summary>
public sealed class AppControllerCommandTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Start_is_idempotent_even_when_called_concurrently()
    {
        await using var rig = new ControllerRig();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => rig.Controller.StartAsync())).WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Single(rig.Transcribers.Loads);
        Assert.Single(rig.Translators.Loads);
        Assert.Single(rig.Pipelines.Created);
        Assert.Equal(1, rig.Pipeline.Starts);
    }

    [Fact]
    public async Task Stop_releases_every_resource_and_is_idempotent()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        FakePipeline pipeline = rig.Pipeline;

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
        Assert.False(rig.Controller.State.OverlayShown);
        Assert.Equal(1, pipeline.Stops);
        Assert.True(pipeline.Disposed);
        Assert.True(rig.Sources.Created[0].Disposed);
        Assert.Equal(1, rig.Transcribers.Releases);
        Assert.Equal(1, rig.Translators.Releases);
        Assert.Null(rig.Controller.Presenter);
    }

    [Fact]
    public async Task Stop_during_a_slow_load_cancels_it_without_waiting()
    {
        await using var rig = new ControllerRig();
        rig.Transcribers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task start = rig.Controller.StartAsync();
        await rig.WaitForAsync(s => s.Status == AppStatus.Loading);

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
        await start.WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
        Assert.Empty(rig.Pipelines.Created);
    }

    [Fact]
    public async Task A_provider_call_that_never_returns_delays_only_the_model_release()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        var stuck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Pipeline.DrainOverride = stuck.Task;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
        watch.Stop();

        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
        Assert.True(watch.Elapsed < AppController.DrainBudget + TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        Assert.Equal(0, rig.Transcribers.Releases);

        stuck.SetResult();
        await rig.Transcribers.Released.Task.WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(1, rig.Transcribers.Releases);
    }

    [Fact]
    public async Task Pause_resume_and_toggle_are_idempotent()
    {
        await using var rig = new ControllerRig();
        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);

        await rig.StartListeningAsync();
        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(1, rig.Pipeline.Pauses);

        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(1, rig.Pipeline.Resumes);
        Assert.Equal(AppStatus.Silence, rig.Controller.State.Status);

        await rig.Controller.TogglePauseAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Paused, rig.Controller.State.Status);
        await rig.Controller.TogglePauseAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Silence, rig.Controller.State.Status);
    }

    [Fact]
    public async Task Toggle_pause_starts_captions_when_they_are_off()
    {
        await using var rig = new ControllerRig();

        await rig.Controller.TogglePauseAsync().WaitAsync(ControllerRig.Bound, Token);

        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
    }

    [Fact]
    public async Task Mode_change_applies_in_place_and_saves()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        int saves = rig.Settings.Saves;

        await rig.Controller.SetModeAsync(CaptionMode.Source).WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.SetModeAsync(CaptionMode.Source).WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(CaptionMode.Source, rig.Controller.State.Mode);
        Assert.Equal(CaptionMode.Source, rig.Pipeline.Options.Mode);
        Assert.Single(rig.Pipeline.AppliedOptions);
        Assert.Equal(saves + 1, rig.Settings.Saves);
        Assert.Single(rig.Pipelines.Created);
        Assert.Equal(TranslatorKind.Local, rig.Pipeline.Options.Translator);
    }

    [Fact]
    public async Task Cycle_mode_goes_source_translation_dual()
    {
        await using var rig = new ControllerRig();
        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(CaptionMode.Dual, rig.Controller.State.Mode);

        List<CaptionMode> seen = [];
        for (int i = 0; i < 3; i++)
        {
            await rig.Controller.CycleModeAsync().WaitAsync(ControllerRig.Bound, Token);
            seen.Add(rig.Controller.State.Mode);
        }

        Assert.Equal([CaptionMode.Source, CaptionMode.Translation, CaptionMode.Dual], seen);
    }

    [Fact]
    public async Task Lock_and_show_are_idempotent_and_lock_persists()
    {
        await using var rig = new ControllerRig();
        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.True(rig.Controller.State.OverlayLocked);

        await rig.Controller.SetLockedAsync(false).WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.SetLockedAsync(false).WaitAsync(ControllerRig.Bound, Token);
        Assert.False(rig.Controller.State.OverlayLocked);
        Assert.False(rig.Settings.Current.Overlay.Locked);
        Assert.Equal(1, rig.Settings.Saves);

        await rig.Controller.ToggleLockAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.True(rig.Controller.State.OverlayLocked);

        long version = rig.Controller.State.Version;
        await rig.Controller.SetOverlayVisibleAsync(true).WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(version, rig.Controller.State.Version);
        await rig.Controller.ToggleOverlayAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.False(rig.Controller.State.OverlayVisible);
        Assert.False(rig.Controller.State.OverlayShown);
        await rig.Controller.SetOverlayVisibleAsync(false).WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(version + 1, rig.Controller.State.Version);
    }

    [Fact]
    public async Task Language_change_rebuilds_the_pipeline_on_the_loaded_speech_model()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.UpdateSettingsAsync(s =>
        {
            s.Languages.Source = "ja";
            s.Languages.Target = "vi";
        }).WaitAsync(ControllerRig.Bound, Token);

        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal(2, rig.Pipelines.Created.Count);
        Assert.True(rig.Pipelines.Created[0].Disposed);
        Assert.Equal("ja", rig.Pipeline.Options.SourceLanguage);
        Assert.Single(rig.Transcribers.Loads);
        Assert.Equal(0, rig.Transcribers.Releases);
        Assert.Equal(1, rig.Translators.Releases);
        Assert.Equal(2, rig.Translators.Loads.Count);
    }

    [Fact]
    public async Task Switching_off_translation_releases_the_translator()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.UpdateSettingsAsync(s =>
        {
            s.Translation.Provider = TranslationProvider.OpenAiCompatible;
            s.Translation.Endpoint.BaseUrl = "";
        }).WaitAsync(ControllerRig.Bound, Token);

        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Null(rig.Pipeline.Options.Translator);
        Assert.Equal(1, rig.Translators.Releases);
        Assert.Single(rig.Translators.Loads);
    }

    [Fact]
    public async Task Speech_model_change_reloads_while_running()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.UpdateSettingsAsync(s => s.Asr.ModelId = "whisper-tiny").WaitAsync(ControllerRig.Bound, Token);

        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal(["whisper-small-q5_1", "whisper-tiny"], rig.Transcribers.Loads);
        Assert.Equal(1, rig.Transcribers.Releases);
    }

    [Fact]
    public async Task Heavy_changes_while_paused_apply_on_resume()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);

        await rig.Controller.UpdateSettingsAsync(s => s.Languages.Target = "en").WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Paused, rig.Controller.State.Status);
        Assert.Single(rig.Pipelines.Created);

        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal(2, rig.Pipelines.Created.Count);
        Assert.Equal("en", rig.Pipeline.Options.TargetLanguage);
    }

    [Fact]
    public async Task Width_change_updates_the_running_pipeline_in_place()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.SetCellsPerLineAsync(30).WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.SetCellsPerLineAsync(30).WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(30, rig.Pipeline.Options.CellsPerLine);
        Assert.Single(rig.Pipeline.AppliedOptions);
    }

    [Fact]
    public async Task Settings_change_while_off_updates_the_setup_state()
    {
        await using var rig = new ControllerRig();
        rig.Models.Set("whisper-tiny", ModelReadiness.Missing);
        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, Token);

        await rig.Controller.UpdateSettingsAsync(s => s.Asr.ModelId = "whisper-tiny").WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(AppStatus.SetupRequired, rig.Controller.State.Status);
        Assert.Empty(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Navigation_fixes_are_left_to_the_window()
    {
        await using var rig = new ControllerRig();

        foreach (AppFixAction fix in new[] { AppFixAction.OpenSetup, AppFixAction.ChooseAudioSource, AppFixAction.OpenPrivacySettings, AppFixAction.OpenHistorySettings, AppFixAction.OpenTranslationSettings, AppFixAction.TestConnection, AppFixAction.FreeDiskSpace })
        {
            Assert.False(await rig.Controller.ExecuteFixAsync(fix).WaitAsync(ControllerRig.Bound, Token));
        }

        Assert.Empty(rig.Transcribers.Loads);
    }

    [Fact]
    public async Task Versions_increase_and_duplicates_are_not_published()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        rig.Pipeline.Emit(new SubFloat.Core.Pipeline.CaptionPipelineState(SubFloat.Core.Pipeline.CaptionPipelineStatus.Silence));
        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);

        List<AppState> history;
        lock (rig.History)
        {
            history = [.. rig.History];
        }

        for (int i = 1; i < history.Count; i++)
        {
            Assert.True(history[i].Version > history[i - 1].Version);
            Assert.NotEqual(history[i] with { Version = 0 }, history[i - 1] with { Version = 0 });
        }
    }

    [Fact]
    public async Task Events_from_a_replaced_pipeline_are_ignored()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        FakePipeline old = rig.Pipeline;
        await rig.Controller.UpdateSettingsAsync(s => s.Languages.Target = "en").WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);

        old.Emit(new SubFloat.Core.Pipeline.CaptionPipelineState(SubFloat.Core.Pipeline.CaptionPipelineStatus.Slow));

        Assert.Equal(AppStatus.Silence, rig.Controller.State.Status);
    }

    [Fact]
    public async Task A_throwing_subscriber_does_not_break_the_controller()
    {
        await using var rig = new ControllerRig();
        rig.Controller.StateChanged += _ => throw new InvalidOperationException("subscriber bug");

        await rig.StartListeningAsync();
        rig.Pipeline.Emit(new SubFloat.Core.Pipeline.CaptionPipelineState(SubFloat.Core.Pipeline.CaptionPipelineStatus.Listening));

        Assert.Equal(AppStatus.Listening, rig.Controller.State.Status);
    }

    [Fact]
    public async Task Dispose_stops_everything_and_later_commands_are_rejected()
    {
        var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.DisposeAsync().AsTask().WaitAsync(ControllerRig.Bound, Token);
        await rig.Controller.DisposeAsync().AsTask().WaitAsync(ControllerRig.Bound, Token);

        Assert.True(rig.Pipeline.Disposed);
        Assert.Equal(1, rig.Transcribers.Releases);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rig.Controller.StartAsync());
        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
    }

    [Fact]
    public async Task Commands_return_at_once_and_never_run_on_the_calling_thread()
    {
        await using var rig = new ControllerRig();
        rig.Transcribers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int? loadingThread = null;
        rig.Controller.StateChanged += s =>
        {
            if (s.Status == AppStatus.Loading)
            {
                loadingThread = Environment.CurrentManagedThreadId;
            }
        };

        // A dedicated thread stands in for the UI thread: it is never a thread-pool thread, so ids cannot be reused.
        int caller = 0;
        Task? start = null;
        var ui = new Thread(() =>
        {
            caller = Environment.CurrentManagedThreadId;
            start = rig.Controller.StartAsync();
        });
        ui.Start();
        Assert.True(ui.Join(ControllerRig.Bound));
        Assert.False(start!.IsCompleted);

        await rig.WaitForAsync(s => s.Status == AppStatus.Loading);
        rig.Transcribers.Hold.SetResult();
        await start.WaitAsync(ControllerRig.Bound, Token);

        Assert.NotNull(loadingThread);
        Assert.NotEqual(caller, loadingThread);
    }

    [Fact]
    public async Task Unawaited_commands_run_in_arrival_order()
    {
        await using var rig = new ControllerRig();
        CaptionMode[] modes = [.. Enumerable.Range(0, 30).Select(i => (CaptionMode)(i % 3))];
        Assert.Equal(CaptionMode.Source, modes[0]); // Differs from the Dual default, so every command saves.

        Task[] commands = [.. modes.Select(m => rig.Controller.SetModeAsync(m))];
        await Task.WhenAll(commands).WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(modes, rig.Settings.SavedModes);
        Assert.Equal(modes[^1], rig.Controller.State.Mode);
    }

    [Fact]
    public async Task Stop_then_start_ends_running_and_start_then_stop_ends_off()
    {
        await using var rig = new ControllerRig();

        Task stop = rig.Controller.StopAsync();
        Task start = rig.Controller.StartAsync();
        await Task.WhenAll(stop, start).WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Single(rig.Transcribers.Loads);

        start = rig.Controller.StartAsync();
        stop = rig.Controller.StopAsync();
        await Task.WhenAll(start, stop).WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
        Assert.Equal(1, rig.Transcribers.Releases);
    }

    [Fact]
    public async Task Stop_cancels_a_queued_start_before_it_loads_anything()
    {
        await using var rig = new ControllerRig();
        using var blocker = new QueueBlocker(rig.Controller);
        await blocker.EnteredAsync();

        Task start = rig.Controller.StartAsync();
        Task stop = rig.Controller.StopAsync();
        blocker.Release();
        await Task.WhenAll(start, stop).WaitAsync(ControllerRig.Bound, Token);

        Assert.Empty(rig.Transcribers.Loads);
        Assert.Empty(rig.Pipelines.Created);
        Assert.DoesNotContain(AppStatus.Loading, rig.Statuses());
        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
    }

    [Fact]
    public async Task Dispose_cancels_a_queued_start_before_it_loads_anything()
    {
        var rig = new ControllerRig();
        using var blocker = new QueueBlocker(rig.Controller);
        await blocker.EnteredAsync();

        Task start = rig.Controller.StartAsync();
        Task dispose = rig.Controller.DisposeAsync().AsTask();
        blocker.Release();
        await Task.WhenAll(start, dispose).WaitAsync(ControllerRig.Bound, Token);

        Assert.Empty(rig.Transcribers.Loads);
        Assert.Empty(rig.Pipelines.Created);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => rig.Controller.StartAsync());
    }

    [Fact]
    public async Task Dispose_during_a_slow_load_cancels_it_without_waiting()
    {
        var rig = new ControllerRig();
        rig.Transcribers.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task start = rig.Controller.StartAsync();
        await rig.WaitForAsync(s => s.Status == AppStatus.Loading);

        await rig.Controller.DisposeAsync().AsTask().WaitAsync(ControllerRig.Bound, Token);
        await start.WaitAsync(ControllerRig.Bound, Token);

        Assert.Empty(rig.Pipelines.Created);
        Assert.Equal(0, rig.Transcribers.Releases);
    }

    [Fact]
    public async Task Turning_history_off_while_running_stops_writes_at_once_without_a_rebuild()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.UpdateSettingsAsync(s => s.History.Enabled = false).WaitAsync(ControllerRig.Bound, Token);

        Assert.False(Assert.Single(rig.Pipeline.AppliedHistory).Enabled);
        Assert.Single(rig.Pipelines.Created);
        Assert.False(rig.Settings.Current.History.Enabled);
        Assert.Equal(AppStatus.Silence, rig.Controller.State.Status);
    }

    [Fact]
    public async Task Turning_history_on_while_running_opens_a_history_session_on_the_loaded_engines()
    {
        var settings = new AppSettings();
        settings.History.Enabled = false;
        await using var rig = new ControllerRig(settings);
        await rig.StartListeningAsync();
        FakePipeline first = rig.Pipeline;

        await rig.Controller.UpdateSettingsAsync(s => s.History.Enabled = true).WaitAsync(ControllerRig.Bound, Token);

        Assert.True(Assert.Single(first.AppliedHistory).Enabled);
        Assert.True(first.Disposed);
        Assert.Equal([false, true], rig.Pipelines.HistoryEnabled);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Single(rig.Transcribers.Loads);
        Assert.Single(rig.Translators.Loads); // The translator is kept, not reloaded.
        Assert.Same(first.Local, rig.Pipeline.Local);
        Assert.Equal(0, rig.Translators.Releases);
    }

    [Fact]
    public async Task Turning_history_on_while_paused_applies_on_resume()
    {
        var settings = new AppSettings();
        settings.History.Enabled = false;
        await using var rig = new ControllerRig(settings);
        await rig.StartListeningAsync();
        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);

        await rig.Controller.UpdateSettingsAsync(s => s.History.Enabled = true).WaitAsync(ControllerRig.Bound, Token);
        Assert.Single(rig.Pipelines.Created);
        Assert.Equal(AppStatus.Paused, rig.Controller.State.Status);

        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal([false, true], rig.Pipelines.HistoryEnabled);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
    }

    [Fact]
    public async Task Changing_the_microphone_id_does_not_touch_system_audio_capture()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        await rig.Controller.UpdateSettingsAsync(s => s.Audio.DeviceId = "mic-2").WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(0, rig.Pipeline.Swaps);
        Assert.Single(rig.Sources.Created);
        Assert.Equal("mic-2", rig.Settings.Current.Audio.DeviceId);
    }

    [Fact]
    public async Task Changing_the_microphone_id_swaps_a_running_microphone()
    {
        var settings = new AppSettings();
        settings.Audio.Source = AudioSourceKind.Microphone;
        await using var rig = new ControllerRig(settings);
        await rig.StartListeningAsync();

        await rig.Controller.UpdateSettingsAsync(s => s.Audio.DeviceId = "mic-2").WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(1, rig.Pipeline.Swaps);
        Assert.Equal("mic-2", rig.Sources.Created[^1].Settings.DeviceId);
        Assert.True(rig.Sources.Created[0].Disposed);
    }

    [Fact]
    public async Task Runtime_MiniMax_region_fallback_persists_resolved_China_region_without_reloading_translator()
    {
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        settings.Translation.Endpoint.DualRegionConsentGiven = true;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
        await using var rig = new ControllerRig(settings);
        await rig.StartListeningAsync();

        int loadsBefore = rig.Translators.Loads.Count;
        Assert.NotNull(rig.Translators.LastRegionResolvedCallback);
        rig.Translators.LastRegionResolvedCallback!(MiniMaxRegion.China);

        // Drain the controller command queue so the fire-and-forget region persistence finishes deterministically.
        AppSettings saved = await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(MiniMaxRegion.Auto, saved.Translation.Endpoint.Region);
        Assert.Equal(MiniMaxRegion.China, saved.Translation.Endpoint.ResolvedRegion);
        Assert.Equal(RemoteTranslationPresets.MiniMaxChinaBaseUrl, saved.Translation.Endpoint.BaseUrl);
        Assert.Equal(loadsBefore, rig.Translators.Loads.Count);
        Assert.Equal(0, rig.Translators.Releases);
    }

    [Fact]
    public async Task Pre_upgrade_single_host_consent_does_not_persist_alternate_MiniMax_region()
    {
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.Preset = RemoteTranslationPreset.MiniMax;
        settings.Translation.Endpoint.Region = MiniMaxRegion.Auto;
        settings.Translation.Endpoint.DualRegionConsentGiven = false;
        settings.Translation.Endpoint.BaseUrl = RemoteTranslationPresets.MiniMaxDefaultBaseUrl;
        settings.Translation.Endpoint.Model = RemoteTranslationPresets.MiniMaxDefaultModel;
        await using var rig = new ControllerRig(settings);
        await rig.StartListeningAsync();

        rig.Translators.LastRegionResolvedCallback?.Invoke(MiniMaxRegion.China);
        AppSettings saved = await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(MiniMaxRegion.Auto, saved.Translation.Endpoint.ResolvedRegion);
        Assert.Equal(RemoteTranslationPresets.MiniMaxDefaultBaseUrl, saved.Translation.Endpoint.BaseUrl);
    }

    /// <summary>Holds the command queue with a settings edit that waits (bounded) until released.</summary>
    private sealed class QueueBlocker : IDisposable
    {
        private readonly ManualResetEventSlim entered = new();
        private readonly ManualResetEventSlim release = new();

        public QueueBlocker(AppController controller) =>
            Command = controller.UpdateSettingsAsync(_ =>
            {
                entered.Set();
                release.Wait(ControllerRig.Bound);
            });

        public Task Command { get; }

        public async Task EnteredAsync() =>
            await Task.Run(() => Assert.True(entered.Wait(ControllerRig.Bound)), Token).WaitAsync(ControllerRig.Bound, Token);

        public void Release() => release.Set();

        public void Dispose()
        {
            release.Set();
            entered.Dispose();
            release.Dispose();
        }
    }
}
