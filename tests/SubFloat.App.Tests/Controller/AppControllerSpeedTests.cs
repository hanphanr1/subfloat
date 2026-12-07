using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Catalog;
using SubFloat.Core.Metrics;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using Xunit;

namespace SubFloat.App.Tests.Controller;

/// <summary>LC-P0-3: a machine too slow for its speech model switches to a faster one, and stopping frees every engine.</summary>
public sealed class AppControllerSpeedTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sustained_rtf_above_0_8_switches_once_to_the_installed_faster_model_and_logs_it()
    {
        var log = new ListLogger();
        await using var rig = new ControllerRig(logger: log);
        rig.Models.Set("whisper-base", ModelReadiness.Missing);
        await rig.StartListeningAsync();
        FakePipeline slow = rig.Pipeline;

        slow.Metrics = Metrics(recentFactor: 0.95);
        slow.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 2);

        Assert.Equal(["whisper-small-q5_1", "whisper-tiny"], rig.Transcribers.Loads);
        Assert.Equal(1, rig.Transcribers.Releases);
        Assert.Equal("whisper-tiny", rig.Settings.Current.Asr.ModelId);
        Assert.True(slow.Disposed);
        Assert.False(slow.HasStateSubscribers);
        var entry = Assert.Single(log.Entries, e => e.Message.StartsWith("Auto-downgraded ASR model", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Equal("Auto-downgraded ASR model from whisper-small-q5_1 to whisper-tiny due to sustained RTF 0.95 (limit 0.80).", entry.Message);

        // The bottom of the ladder has nowhere to go: it stays Slow with the hint, and never switches back up.
        rig.Pipeline.Metrics = Metrics(recentFactor: 0.95);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(2, rig.Transcribers.Loads.Count);
        Assert.Equal(AppStatus.Slow, rig.Controller.State.Status);
    }

    [Fact]
    public async Task A_second_step_waits_for_the_cooldown_and_a_model_left_once_is_never_left_again()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 2);
        Assert.Equal("whisper-base", rig.Settings.Current.Asr.ModelId);

        // Within the cooldown, base is not judged yet even though tiny is installed.
        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(2, rig.Transcribers.Loads.Count);

        // The user picks the accurate model again on purpose: it is slow, but the controller does not fight the choice.
        await rig.Controller.UpdateSettingsAsync(s => s.Asr.ModelId = "whisper-small-q5_1").WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 3);
        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(3, rig.Transcribers.Loads.Count);
        Assert.Equal(new AppIssue(AppIssueCode.SlowDecoding, AppFixAction.UseSmallerModel, "whisper-base"), rig.Controller.State.Issue);
    }

    [Fact]
    public async Task Without_a_faster_model_installed_slow_offers_the_one_click_download()
    {
        await using var rig = new ControllerRig();
        rig.Models.Set("whisper-base", ModelReadiness.Missing);
        rig.Models.Set("whisper-tiny", ModelReadiness.Missing);
        await rig.StartListeningAsync();

        rig.Pipeline.Metrics = Metrics(recentFactor: 0.95);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);

        AppState state = rig.Controller.State;
        Assert.Equal(AppStatus.Slow, state.Status);
        Assert.Equal(new AppIssue(AppIssueCode.SlowDecoding, AppFixAction.UseSmallerModel, "whisper-base"), state.Issue);
        Assert.Equal(["whisper-small-q5_1"], rig.Transcribers.Loads);
        Assert.Empty(rig.Models.Downloads);
    }

    [Fact]
    public async Task English_source_offers_the_english_only_model_and_logs_the_offer_once()
    {
        var log = new ListLogger();
        var settings = new AppSettings();
        settings.Languages.Source = "en";
        await using var rig = new ControllerRig(settings, logger: log);
        foreach (string id in new[] { "whisper-base", "whisper-tiny", "whisper-base.en-q5_1", "whisper-tiny.en-q5_1", AsrModelAdvisor.StreamingEnglish })
        {
            rig.Models.Set(id, ModelReadiness.Missing);
        }

        await rig.StartListeningAsync();
        for (int report = 0; report < 2; report++)
        {
            rig.Pipeline.Metrics = Metrics(recentFactor: 0.95);
            rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
            await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        }

        Assert.Equal(new AppIssue(AppIssueCode.SlowDecoding, AppFixAction.UseSmallerModel, "whisper-base.en-q5_1"),
            rig.Controller.State.Issue);
        Assert.Equal(["whisper-small-q5_1"], rig.Transcribers.Loads);
        var offer = Assert.Single(log.Entries, e => e.Message.Contains("no faster model is installed", StringComparison.Ordinal));
        Assert.Equal(
            "Decoding is slower than real time on whisper-small-q5_1 and no faster model is installed; offering whisper-base.en-q5_1.",
            offer.Message);
    }

    [Fact]
    public async Task English_source_switches_to_an_installed_english_only_model()
    {
        var settings = new AppSettings();
        settings.Languages.Source = "en";
        await using var rig = new ControllerRig(settings);
        rig.Models.Set("whisper-base", ModelReadiness.Missing);
        rig.Models.Set(AsrModelAdvisor.StreamingEnglish, ModelReadiness.Missing);
        await rig.StartListeningAsync();

        rig.Pipeline.Metrics = Metrics(recentFactor: 0.95);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 2);

        Assert.Equal(["whisper-small-q5_1", "whisper-base.en-q5_1"], rig.Transcribers.Loads);
        Assert.Equal("whisper-base.en-q5_1", rig.Settings.Current.Asr.ModelId);
    }

    [Fact]
    public async Task Slow_without_sustained_rtf_evidence_never_switches_by_itself()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();

        rig.Pipeline.Metrics = Metrics(recentFactor: 0.6);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(["whisper-small-q5_1"], rig.Transcribers.Loads);
        Assert.Equal(AppStatus.Slow, rig.Controller.State.Status);
    }

    [Fact]
    public async Task Stopping_captions_releases_and_unreferences_the_speech_model_and_translator()
    {
        var releases = new List<bool>();
        await using var rig = new ControllerRig(releaseMemory: idle =>
        {
            lock (releases)
            {
                releases.Add(idle);
            }
        });
        await rig.StartListeningAsync();
        Assert.NotEmpty(rig.Translators.Loads);
        Assert.Empty(releases);

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);

        // Freed native and managed memory is handed back once, fully, after the engines are released.
        Assert.Equal([true], releases);

        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
        Assert.Equal(1, rig.Transcribers.Releases);
        Assert.Equal(rig.Translators.Loads.Count, rig.Translators.Releases);
        Assert.True(rig.Pipeline.Disposed);
        Assert.False(rig.Pipeline.HasStateSubscribers);
        Assert.All(rig.Sources.Created, source => Assert.True(source.Disposed));
        Assert.Null(rig.Controller.Presenter);
        Collect();
        Assert.Equal(0, rig.Transcribers.Alive);
    }

    [Fact]
    public async Task A_deferred_second_step_runs_when_the_cooldown_ends_without_another_slow_report()
    {
        var clock = new ControllerClock();
        await using var rig = new ControllerRig(time: clock);
        await rig.StartListeningAsync();
        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 2);
        Assert.Equal("whisper-base", rig.Settings.Current.Asr.ModelId);

        // base is slow too, inside the cooldown: the switch waits, and Slow is not reported again during the episode.
        clock.Advance(TimeSpan.FromSeconds(10));
        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(2, rig.Transcribers.Loads.Count);
        Assert.Equal(1, clock.PendingOneShots);

        clock.Advance(TimeSpan.FromSeconds(19));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(2, rig.Transcribers.Loads.Count);

        clock.Advance(TimeSpan.FromSeconds(1));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 3);
        Assert.Equal(["whisper-small-q5_1", "whisper-base", "whisper-tiny"], rig.Transcribers.Loads);
        Assert.Equal("whisper-tiny", rig.Settings.Current.Asr.ModelId);
        Assert.Equal(0, clock.PendingOneShots);
    }

    [Fact]
    public async Task Stopping_cancels_a_pending_cooldown_recheck()
    {
        var clock = new ControllerClock();
        await using var rig = new ControllerRig(time: clock);
        await rig.StartListeningAsync();
        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 2);
        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(1, clock.PendingOneShots);

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);

        Assert.Equal(0, clock.PendingOneShots);
        Assert.Equal(0, clock.ActiveTimers);
        clock.Advance(TimeSpan.FromMinutes(1));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(2, rig.Transcribers.Loads.Count);
        Assert.Equal(AppStatus.Off, rig.Controller.State.Status);
    }

    [Fact]
    public async Task A_slow_report_that_races_a_pause_is_judged_again_after_resume()
    {
        await using var rig = new ControllerRig();
        await rig.StartListeningAsync();
        await rig.Controller.PauseAsync().WaitAsync(ControllerRig.Bound, Token);

        rig.Pipeline.Metrics = Metrics(recentFactor: 1.1);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Single(rig.Transcribers.Loads);

        await rig.Controller.ResumeAsync().WaitAsync(ControllerRig.Bound, Token);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 2);
        Assert.Equal("whisper-base", rig.Settings.Current.Asr.ModelId);
    }

    [Fact]
    public async Task A_faster_model_that_fails_to_load_keeps_the_current_model_and_its_captions()
    {
        var log = new ListLogger();
        await using var rig = new ControllerRig(logger: log);
        rig.Models.Set("whisper-base", ModelReadiness.Missing);
        rig.Transcribers.FailingModels.Add("whisper-tiny");
        await rig.StartListeningAsync();

        rig.Pipeline.Metrics = Metrics(recentFactor: 0.95);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence && rig.Transcribers.Loads.Count == 3);

        Assert.Equal(["whisper-small-q5_1", "whisper-tiny", "whisper-small-q5_1"], rig.Transcribers.Loads);
        Assert.Equal("whisper-small-q5_1", rig.Settings.Current.Asr.ModelId);
        Assert.DoesNotContain(log.Entries, e => e.Message.StartsWith("Auto-downgraded", StringComparison.Ordinal));
        var failed = Assert.Single(log.Entries, e => e.Message.StartsWith("Automatic switch", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, failed.Level);

        // The model that was left is not tried again, so a failing switch cannot loop.
        rig.Pipeline.Metrics = Metrics(recentFactor: 0.95);
        rig.Pipeline.Emit(new CaptionPipelineState(CaptionPipelineStatus.Slow));
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Equal(3, rig.Transcribers.Loads.Count);
    }

    [Fact]
    public async Task A_late_drain_never_runs_the_full_memory_release_while_captions_run()
    {
        var releases = new List<bool>();
        await using var rig = new ControllerRig(releaseMemory: idle =>
        {
            lock (releases)
            {
                releases.Add(idle);
            }
        });
        await rig.StartListeningAsync();
        var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Pipeline.DrainOverride = abandoned.Task;

        // A translation change rebuilds the pipeline on the loaded speech model: no memory release at all.
        await rig.Controller.UpdateSettingsAsync(s => s.Languages.Target = "en").WaitAsync(ControllerRig.Bound, Token);
        await rig.WaitForAsync(s => s.Status == AppStatus.Silence);
        abandoned.SetResult();
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        Assert.Empty(releases);

        // Captions stop with a call still running, then start again before it returns: only the light trim runs.
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Pipeline.DrainOverride = stalled.Task;
        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);
        await rig.StartListeningAsync();
        stalled.SetResult();
        await rig.Controller.GetSettingsAsync().WaitAsync(ControllerRig.Bound, Token);
        for (int attempt = 0; attempt < 100 && Volatile.Read(ref releases).Count == 0; attempt++)
        {
            await Task.Delay(10, Token);
        }

        lock (releases)
        {
            Assert.Equal([false], releases);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Collect()
    {
        for (int pass = 0; pass < 3; pass++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
    }

    private static CaptionPipelineMetrics Metrics(double recentFactor) => new(
        new LatencySnapshot(0, LatencyStageSnapshot.Empty, LatencyStageSnapshot.Empty, LatencyStageSnapshot.Empty, LatencyStageSnapshot.Empty, 0, 0, 0),
        ProcessedAudioFrames: 1_000,
        DroppedAudioFrames: 0,
        DroppedFinalSegments: 0,
        DroppedNotices: 0,
        new CaptionDecodeStats(8, TimeSpan.FromSeconds(8 * recentFactor), TimeSpan.FromSeconds(8),
            TimeSpan.FromSeconds(recentFactor), TimeSpan.FromSeconds(1), recentFactor));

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

    /// <summary>Manual time whose timers fire synchronously inside <see cref="Advance"/>.</summary>
    private sealed class ControllerClock : TimeProvider
    {
        private readonly Lock gate = new();
        private readonly List<Timer> timers = [];
        private DateTimeOffset now = new(2026, 12, 6, 9, 0, 0, TimeSpan.Zero);

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public int ActiveTimers
        {
            get
            {
                lock (gate)
                {
                    return timers.Count(timer => timer.Due is not null);
                }
            }
        }

        public int PendingOneShots
        {
            get
            {
                lock (gate)
                {
                    return timers.Count(timer => timer.Due is not null && timer.Period == Timeout.InfiniteTimeSpan);
                }
            }
        }

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
            {
                return now;
            }
        }

        public override long GetTimestamp() => GetUtcNow().UtcTicks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, callback, state);
            lock (gate)
            {
                timers.Add(timer);
            }

            timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan delta)
        {
            DateTimeOffset target;
            lock (gate)
            {
                target = now + delta;
            }

            while (true)
            {
                Timer? next;
                lock (gate)
                {
                    next = timers.Where(timer => timer.Due <= target).MinBy(timer => timer.Due);
                    if (next is null)
                    {
                        now = target;
                        return;
                    }

                    now = next.Due!.Value;
                    next.Due = next.Period == Timeout.InfiniteTimeSpan ? null : now + next.Period;
                }

                next.Fire();
            }
        }

        private sealed class Timer(ControllerClock owner, TimerCallback callback, object? state) : ITimer
        {
            public DateTimeOffset? Due { get; set; }

            public TimeSpan Period { get; private set; } = Timeout.InfiniteTimeSpan;

            public void Fire() => callback(state);

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (owner.gate)
                {
                    Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner.now + dueTime;
                    Period = period;
                    return true;
                }
            }

            public void Dispose()
            {
                lock (owner.gate)
                {
                    Due = null;
                    owner.timers.Remove(this);
                }
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
