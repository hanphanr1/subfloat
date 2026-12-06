using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using SubFloat.App.Features.Controller;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Metrics;
using SubFloat.Core.Pipeline;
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
        int memoryReleases = 0;
        await using var rig = new ControllerRig(releaseMemory: () => Interlocked.Increment(ref memoryReleases));
        await rig.StartListeningAsync();
        Assert.NotEmpty(rig.Translators.Loads);
        Assert.Equal(0, Volatile.Read(ref memoryReleases));

        await rig.Controller.StopAsync().WaitAsync(ControllerRig.Bound, Token);

        // Freed native and managed memory is handed back once, after the engines are released.
        Assert.Equal(1, Volatile.Read(ref memoryReleases));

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
}
