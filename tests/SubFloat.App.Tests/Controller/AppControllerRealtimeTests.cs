using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Catalog;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>The default path runs on the streaming English model, and auto-detect reaches it once English is heard.</summary>
public sealed class AppControllerRealtimeTests
{
    [Fact]
    public async Task Setup_defaults_start_captions_on_the_streaming_engine_and_say_so_once()
    {
        // What a fresh-install Setup saves: English chosen, streaming model, local translation to Vietnamese.
        var settings = new AppSettings();
        settings.Languages.Source = FirstRunDefaults.SourceLanguage;
        settings.Languages.SourceExplicit = true;
        settings.Asr.ModelId = FirstRunDefaults.SpeechModelId;
        var log = new ListLogger();
        await using var rig = new ControllerRig(settings, logger: log);

        await rig.StartListeningAsync();

        Assert.Equal([AsrModelAdvisor.StreamingEnglish], rig.Transcribers.Loads);
        Assert.Equal("en", rig.Pipeline.Options.SourceLanguage);
        Assert.NotNull(rig.Pipeline.Local);
        string engine = Assert.Single(log.Entries, e => e.Message.StartsWith("ASR engine active:", StringComparison.Ordinal)).Message;
        Assert.Equal($"ASR engine active: StreamingZipformer ({AsrModelAdvisor.StreamingEnglish}); source en.", engine);
        Assert.Equal(LogLevel.Information, Assert.Single(log.Entries, e => e.Message == engine).Level);
    }

    [Fact]
    public async Task Auto_detect_runs_whisper_until_english_is_identified_then_locks_to_the_streaming_model_once()
    {
        var settings = new AppSettings();
        settings.Asr.ModelId = "whisper-base";
        var log = new ListLogger();
        await using var rig = new ControllerRig(settings, logger: log);

        await rig.StartListeningAsync();
        Assert.Equal(["whisper-base"], rig.Transcribers.Loads);
        Assert.Null(rig.Pipeline.Options.SourceLanguage);
        Assert.Contains(log.Entries, e => e.Message == "ASR engine active: WindowedWhisper (whisper-base); source auto.");

        FakePipeline whisper = rig.Pipeline;
        whisper.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, DetectedLanguage: "en"));
        whisper.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, DetectedLanguage: "en"));
        await rig.WaitForAsync(_ => rig.Pipelines.Created.Count == 2 && rig.Pipeline.Starts == 1);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);

        Assert.True(whisper.Disposed);
        Assert.Equal(["whisper-base", AsrModelAdvisor.StreamingEnglish], rig.Transcribers.Loads);
        Assert.Equal("en", rig.Pipeline.Options.SourceLanguage);
        Assert.Contains(log.Entries, e => e.Message == $"ASR engine active: StreamingZipformer ({AsrModelAdvisor.StreamingEnglish}); source en.");

        // The lock is per run, not a settings change: the user's auto-detect choice is kept.
        Assert.Equal(LanguageSettings.AutoDetect, rig.Settings.Current.Languages.Source);
        Assert.Equal("whisper-base", rig.Settings.Current.Asr.ModelId);

        // Further detections on the streaming run change nothing.
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, DetectedLanguage: "en"));
        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        Assert.Equal(2, rig.Pipelines.Created.Count);
    }

    [Fact]
    public async Task Stopping_ends_the_english_lock_so_the_next_start_identifies_the_language_again()
    {
        await using var rig = await LockedToEnglishAsync();

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        await rig.StartListeningAsync();

        Assert.Equal(3, rig.Pipelines.Created.Count);
        Assert.Equal(["whisper-base", AsrModelAdvisor.StreamingEnglish, "whisper-base"], rig.Transcribers.Loads);
        Assert.Null(rig.Pipeline.Options.SourceLanguage);

        // The new run can lock again once it hears English.
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, DetectedLanguage: "en"));
        await rig.WaitForAsync(_ => rig.Pipelines.Created.Count == 4 && rig.Pipeline.Starts == 1);
        Assert.Equal("en", rig.Pipeline.Options.SourceLanguage);
    }

    [Fact]
    public async Task Switching_the_audio_source_ends_the_english_lock()
    {
        await using var rig = await LockedToEnglishAsync();

        await rig.Controller.UpdateSettingsAsync(s => s.Audio.Source = AudioSourceKind.Microphone)
            .WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        await rig.WaitForAsync(_ => rig.Pipelines.Created.Count == 3 && rig.Pipeline.Starts == 1);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);

        Assert.Equal(["whisper-base", AsrModelAdvisor.StreamingEnglish, "whisper-base"], rig.Transcribers.Loads);
        Assert.Null(rig.Pipeline.Options.SourceLanguage);
        Assert.Equal(AudioSourceKind.Microphone, rig.Sources.Created[^1].Settings.Source);
        Assert.Equal(LanguageSettings.AutoDetect, rig.Settings.Current.Languages.Source);
    }

    [Fact]
    public async Task Pause_and_resume_keep_the_english_lock()
    {
        await using var rig = await LockedToEnglishAsync();
        FakePipeline streaming = rig.Pipeline;

        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        Assert.Same(streaming, rig.Pipeline);
        Assert.Equal(1, streaming.Pauses);
        Assert.Equal(1, streaming.Resumes);
        Assert.Equal(["whisper-base", AsrModelAdvisor.StreamingEnglish], rig.Transcribers.Loads);
        Assert.Equal("en", rig.Pipeline.Options.SourceLanguage);
    }

    [Theory]
    [InlineData("ja", true)]
    [InlineData("en", false)]
    public async Task Auto_detect_stays_on_whisper_for_other_languages_or_without_the_streaming_model(string detected, bool streamingInstalled)
    {
        var settings = new AppSettings();
        settings.Asr.ModelId = "whisper-base";
        var log = new ListLogger();
        await using var rig = new ControllerRig(settings, logger: log);
        if (!streamingInstalled)
        {
            rig.Models.Set(AsrModelAdvisor.StreamingEnglish, ModelReadiness.Missing);
            rig.Models.Set(AsrModelAdvisor.StreamingEnglishLight, ModelReadiness.Missing);
        }

        await rig.StartListeningAsync();
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, DetectedLanguage: detected));

        // Any queued switch would run before this start completes.
        await rig.Controller.StartAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
        Assert.Single(rig.Pipelines.Created);
        Assert.Equal(["whisper-base"], rig.Transcribers.Loads);
        Assert.Null(rig.Pipeline.Options.SourceLanguage);
    }

    [Fact]
    public async Task An_auto_detect_nobody_chose_moves_to_english_streaming_once_the_model_is_installed()
    {
        await using var rig = new ControllerRig(new AppSettings(), sourceChosen: false);
        await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        AppSettings saved = rig.Settings.Current;
        Assert.Equal("en", saved.Languages.Source);
        Assert.Equal(AsrModelAdvisor.StreamingEnglish, saved.Asr.ModelId);
        Assert.True(rig.Settings.Saves >= 1);

        await rig.StartListeningAsync();
        Assert.Equal([AsrModelAdvisor.StreamingEnglish], rig.Transcribers.Loads);
    }

    [Fact]
    public async Task A_chosen_source_is_never_migrated_and_a_changed_source_counts_as_chosen()
    {
        var chosen = new AppSettings();
        chosen.Asr.ModelId = "whisper-base";
        await using (var rig = new ControllerRig(chosen))
        {
            await rig.Controller.InitializeAsync().WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);
            Assert.Equal(LanguageSettings.AutoDetect, rig.Settings.Current.Languages.Source);
            Assert.Equal("whisper-base", rig.Settings.Current.Asr.ModelId);
        }

        var unchosen = new AppSettings();
        unchosen.Languages.Source = "ja";
        await using var other = new ControllerRig(unchosen, sourceChosen: false);
        Assert.False(other.Settings.Current.Languages.SourceExplicit);

        await other.Controller.UpdateSettingsAsync(s => s.Languages.Source = LanguageSettings.AutoDetect)
            .WaitAsync(ControllerRig.Bound, TestContext.Current.CancellationToken);

        Assert.True(other.Settings.Current.Languages.SourceExplicit);
        Assert.Equal(LanguageSettings.AutoDetect, other.Settings.Current.Languages.Source);
    }

    /// <summary>A running auto-detect session that heard English and now runs on the streaming English model.</summary>
    private static async Task<ControllerRig> LockedToEnglishAsync()
    {
        var settings = new AppSettings();
        settings.Asr.ModelId = "whisper-base";
        var rig = new ControllerRig(settings);
        await rig.StartListeningAsync();
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Listening, DetectedLanguage: "en"));
        await rig.WaitForAsync(_ => rig.Pipelines.Created.Count == 2 && rig.Pipeline.Starts == 1);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        Assert.Equal("en", rig.Pipeline.Options.SourceLanguage);
        return rig;
    }

    private sealed class ListLogger : ILogger<AppController>
    {
        private readonly Lock gate = new();
        private readonly List<(LogLevel Level, string Message)> entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get
            {
                lock (gate)
                {
                    return [.. entries];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (gate)
            {
                entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
