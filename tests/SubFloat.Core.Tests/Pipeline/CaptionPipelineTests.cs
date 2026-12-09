using System.Diagnostics;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Translation.Primitives;
using SubFloat.Core.Translation.Scheduling;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class CaptionPipelineTests
{
    private const string QuietTranslation = "[vi] " + ScriptedTranscriber.QuietText;
    private const string LoudTranslation = "[vi] " + ScriptedTranscriber.LoudText;

    [Fact]
    public async Task Speech_produces_presenter_snapshots_and_history_entries_with_translations()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        var history = new HistoryStore(folder.Path, clock);
        var translator = new FakeTranslator(timeProvider: clock);
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            localTranslator: translator, history: history);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source, "demo");
        Assert.Equal(new CaptionPipelineState(CaptionPipelineStatus.Silence), pipeline.State);
        Assert.Equal(CaptionPillKind.Listening, pipeline.Presenter.CurrentSnapshot.Pill.Kind);
        source.Push(Speech.Tone(1_000));

        // The first partial is all unstable tail; the endpoint then finalises it.
        await probe.SnapshotAsync(snapshot => PipelineProbe.SourceText(snapshot) == ScriptedTranscriber.QuietText &&
            snapshot.SourceLines.Any(line => !line.TailSpan.IsEmpty));
        source.Push(Speech.Silence(600));
        var translated = await probe.TranslationAsync(QuietTranslation);
        Assert.Equal(ScriptedTranscriber.QuietText, PipelineProbe.SourceText(translated));
        Assert.All(translated.SourceLines.Where(line => !line.IsEmpty), line => Assert.True(line.TailSpan.IsEmpty));
        Assert.Equal(CaptionMode.Dual, translated.Mode);
        Assert.Equal(CaptionPillKind.None, translated.Pill.Kind);
        await probe.StatusAsync(CaptionPipelineStatus.Listening);
        int listening = probe.States.ToList().FindIndex(state => state.Status == CaptionPipelineStatus.Listening);
        await probe.StatusAsync(CaptionPipelineStatus.Silence, listening + 1);

        var metrics = pipeline.GetMetrics();
        Assert.Equal(1, metrics.Latency.OnsetToFirstPartial.TotalSampleCount);
        Assert.Equal(1, metrics.Latency.OnsetToFinal.TotalSampleCount);
        Assert.Equal(1, metrics.Latency.OnsetToTranslation.TotalSampleCount);
        Assert.Equal(0, metrics.DroppedAudioFrames);
        Assert.InRange(metrics.ProcessedAudioFrames, 75, 80);

        await pipeline.StopAsync();
        Assert.Equal(CaptionPipelineStatus.Stopped, pipeline.State.Status);
        Assert.False(pipeline.Presenter.CurrentSnapshot.IsOverlayVisible);
        var session = Assert.Single(history.ListSessions());
        Assert.Equal("demo", session.Title);
        Assert.Equal("vi", session.TargetLanguage);
        var entry = Assert.Single(history.ReadEntries(session.Id));
        Assert.Equal(ScriptedTranscriber.QuietText, entry.SourceText);
        Assert.Equal(QuietTranslation, entry.TranslationText);
        Assert.Equal("en", entry.SourceLanguage);
        Assert.Equal("1", entry.SegmentId);
        Assert.True(entry.StartOffset < entry.EndOffset);
        Assert.InRange(entry.EndOffset, TimeSpan.FromSeconds(1.4), TimeSpan.FromSeconds(1.7));
    }

    [Fact]
    public async Task A_slow_history_write_never_delays_the_overlay_translation()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        using var releaseWrite = new ManualResetEventSlim();
        int patchWritesStarted = 0;
        int patchWritesFinished = 0;
        var history = new HistoryStore(folder.Path, clock)
        {
            WriterStreamWrapper = inner => new HookStream(inner, bytes =>
            {
                if (System.Text.Encoding.UTF8.GetString(bytes).Contains(QuietTranslation, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref patchWritesStarted);
                    releaseWrite.Wait(TimeSpan.FromSeconds(30));
                    Interlocked.Increment(ref patchWritesFinished);
                }
            }),
        };
        var translator = new FakeTranslator(new(TranslatorKind.Remote, canAffordPartials: false, maxConcurrency: 2), clock);
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, localTranslator: translator, history: history);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        try
        {
            Speech.Utterance(source, Speech.Quiet);

            // The overlay shows the translation while its history patch is still blocked on disk.
            await probe.TranslationAsync(QuietTranslation);
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref patchWritesStarted) == 1, PipelineProbe.Timeout));
            Assert.Equal(0, Volatile.Read(ref patchWritesFinished));
        }
        finally
        {
            releaseWrite.Set();
        }

        await pipeline.StopAsync();
        HistoryEntry entry = Assert.Single(history.ReadEntries(Assert.Single(history.ListSessions()).Id));
        Assert.Equal(ScriptedTranscriber.QuietText, entry.SourceText);
        Assert.Equal(QuietTranslation, entry.TranslationText);
    }

    [Fact]
    public async Task History_keeps_segment_start_order_when_translations_finish_out_of_order()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        var latePatch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var history = new HistoryStore(folder.Path, clock)
        {
            WriterStreamWrapper = inner => new HookStream(inner, bytes =>
            {
                if (System.Text.Encoding.UTF8.GetString(bytes).Contains(QuietTranslation, StringComparison.Ordinal))
                {
                    latePatch.TrySetResult();
                }
            }),
        };
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new FakeTranslator(new(TranslatorKind.Remote, canAffordPartials: false, maxConcurrency: 2), clock)
            .SetDelayGate((request, _) => request.SourceText == ScriptedTranscriber.QuietText ? firstGate.Task : Task.CompletedTask);
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            localTranslator: translator, history: history);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source, Speech.Quiet);
        await probe.SnapshotAsync(PipelineProbe.IsFinal(ScriptedTranscriber.QuietText));
        Speech.Utterance(source, Speech.Loud);
        await probe.TranslationAsync(LoudTranslation);
        firstGate.SetResult();
        await latePatch.Task.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        await pipeline.StopAsync();

        var session = Assert.Single(history.ListSessions());
        var entries = history.ReadEntries(session.Id).ToArray();
        Assert.Equal([ScriptedTranscriber.QuietText, ScriptedTranscriber.LoudText], entries.Select(entry => entry.SourceText));
        Assert.Equal([QuietTranslation, LoudTranslation], entries.Select(entry => entry.TranslationText));
        Assert.Equal(["1", "2"], entries.Select(entry => entry.SegmentId));

        // The file is append-only in segment start order: both entries precede the out-of-order translation patches.
        string[] lines = File.ReadAllLines(Path.Combine(folder.Path, session.Id + ".jsonl"));
        int quietEntry = Array.FindIndex(lines, line => line.Contains(ScriptedTranscriber.QuietText, StringComparison.Ordinal));
        int loudEntry = Array.FindIndex(lines, line => line.Contains(ScriptedTranscriber.LoudText, StringComparison.Ordinal));
        int loudPatch = Array.FindIndex(lines, line => line.Contains(LoudTranslation, StringComparison.Ordinal));
        int quietPatch = Array.FindIndex(lines, line => line.Contains(QuietTranslation, StringComparison.Ordinal));
        Assert.True(quietEntry < loudEntry && loudEntry < loudPatch && loudPatch < quietPatch);
    }

    [Fact]
    public async Task Pause_stops_capture_decoding_and_timers_and_resume_continues_cleanly()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        var history = new HistoryStore(folder.Path, clock);
        var transcriber = new ScriptedTranscriber();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(transcriber, clock,
            localTranslator: new FakeTranslator(timeProvider: clock), history: history);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.TranslationAsync(QuietTranslation);

        await pipeline.PauseAsync();
        Assert.Equal(new CaptionPipelineState(CaptionPipelineStatus.Paused), pipeline.State);
        Assert.Equal(CaptionPillKind.Paused, pipeline.Presenter.CurrentSnapshot.Pill.Kind);
        Assert.False(pipeline.Presenter.CurrentSnapshot.HasVisibleText);
        Assert.Equal(0, source.ActiveEnumerations);
        Assert.Equal(0, pipeline.RunningLoops);
        Assert.Equal(0, clock.ActiveTimers);
        int decodes = transcriber.Calls;

        // Audio that arrives while paused is not read: nothing enumerates the source and no loop or timer runs.
        Speech.Utterance(source, Speech.Loud);
        clock.AdvanceMs(5_000);
        Assert.Equal(decodes, transcriber.Calls);
        Assert.Equal(CaptionPipelineStatus.Paused, pipeline.State.Status);

        int paused = probe.StateCount;
        await pipeline.ResumeAsync();
        await probe.StatusAsync(CaptionPipelineStatus.Silence, paused);
        Assert.Equal(2, pipeline.RunningLoops);
        await probe.TranslationAsync(LoudTranslation);
        Assert.Equal(2, source.Enumerations);
        await pipeline.StopAsync();

        var session = Assert.Single(history.ListSessions());
        var entries = history.ReadEntries(session.Id).ToArray();
        Assert.Equal(["1", "2"], entries.Select(entry => entry.SegmentId));
        Assert.True(entries[1].StartOffset >= TimeSpan.FromSeconds(5), "A resumed run continues the session timeline.");
    }

    [Fact]
    public async Task Swapping_source_mid_run_stops_the_old_source_without_leaking_tasks_or_stale_frames()
    {
        var clock = new PipelineClock();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            localTranslator: new FakeTranslator(timeProvider: clock));
        using var probe = new PipelineProbe(pipeline);
        var first = new FakeAudioSource();

        await pipeline.StartAsync(first);
        first.Push(Speech.Tone(1_000, Speech.Quiet));
        await probe.SourceAsync(ScriptedTranscriber.QuietText);
        Assert.Equal(1, pipeline.GetMetrics().Latency.TrackedSegmentCount);

        var second = new FakeAudioSource();
        await pipeline.SwapSourceAsync(second);
        int swappedAt = probe.SnapshotCount;
        Assert.Equal(0, first.ActiveEnumerations);
        Assert.Equal(2, pipeline.RunningLoops);
        Assert.False(pipeline.Presenter.CurrentSnapshot.HasVisibleText);
        Assert.Equal(0, pipeline.GetMetrics().Latency.TrackedSegmentCount);

        // The old source keeps producing, but none of it can reach the new run.
        Speech.Utterance(first, Speech.Quiet);
        Speech.Utterance(second, Speech.Loud);
        await probe.TranslationAsync(LoudTranslation);
        Assert.DoesNotContain(probe.Snapshots.Skip(swappedAt),
            snapshot => PipelineProbe.SourceText(snapshot).Contains(ScriptedTranscriber.QuietText, StringComparison.Ordinal));

        var sources = new List<FakeAudioSource> { first, second };
        for (int i = 0; i < 20; i++)
        {
            var next = new FakeAudioSource();
            sources.Add(next);
            next.Push(Speech.Tone(200, Speech.Loud));
            await pipeline.SwapSourceAsync(next);
            Assert.Equal(2, pipeline.RunningLoops);
            Assert.True(sources.Sum(item => item.ActiveEnumerations) <= 1);
        }

        await pipeline.StopAsync();
        Assert.All(sources, item => Assert.Equal(0, item.ActiveEnumerations));
        Assert.Equal(0, pipeline.RunningLoops);
        Assert.Equal(0, clock.ActiveTimers);
        await pipeline.WhenProviderCallsDrained().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(true, CaptionPipelineError.SourceUnreadable)]
    [InlineData(false, CaptionPipelineError.SourceFailed)]
    public async Task Source_failures_map_to_a_sticky_error_and_a_swap_recovers(bool malformed, CaptionPipelineError expected)
    {
        var clock = new PipelineClock();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var probe = new PipelineProbe(pipeline);
        var broken = new FakeAudioSource();

        await pipeline.StartAsync(broken);
        broken.Push(Speech.Tone(300));
        broken.Fail(malformed ? new WavFormatException("bad header") : new IOException("device removed"));
        var error = await probe.StatusAsync(CaptionPipelineStatus.Error);
        Assert.Equal(expected, error.Error);
        Assert.Equal(new CaptionPipelineState(CaptionPipelineStatus.Error, expected), pipeline.State);
        Assert.Equal(CaptionPillKind.Error, pipeline.Presenter.CurrentSnapshot.Pill.Kind);
        Assert.Equal(expected.ToString(), pipeline.Presenter.CurrentSnapshot.Pill.ReasonCode);
        Assert.Equal(0, broken.ActiveEnumerations);

        var replacement = new FakeAudioSource();
        await pipeline.SwapSourceAsync(replacement);
        Assert.Equal(new CaptionPipelineState(CaptionPipelineStatus.Silence), pipeline.State);
        Speech.Utterance(replacement);
        await probe.SourceAsync(ScriptedTranscriber.QuietText);
    }

    [Fact]
    public async Task A_missing_file_maps_to_source_unreadable()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        await using var source = new FileAudioSource(folder.Combine("missing.wav"), clock);
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        var error = await probe.StatusAsync(CaptionPipelineStatus.Error);
        Assert.Equal(CaptionPipelineError.SourceUnreadable, error.Error);
    }

    [Fact]
    public async Task A_transcriber_failure_is_reported_and_the_next_segment_recovers()
    {
        var clock = new PipelineClock();
        var transcriber = new ScriptedTranscriber { Failure = new InvalidOperationException("model corrupt") };
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(transcriber, clock);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        var error = await probe.StatusAsync(CaptionPipelineStatus.Error);
        Assert.Equal(CaptionPipelineError.TranscriptionFailed, error.Error);
        Assert.Equal(nameof(CaptionPipelineError.TranscriptionFailed), (await probe.SnapshotAsync(snapshot =>
            snapshot.Pill.Kind == CaptionPillKind.Error)).Pill.ReasonCode);

        // At least 600 ms of the first utterance was consumed, so one more second stays within the 2 s audio queue.
        transcriber.Failure = null;
        int mark = probe.StateCount;
        source.Push(Speech.Tone(1_000, Speech.Loud));
        await probe.SourceAsync(ScriptedTranscriber.LoudText);
        var recovered = await probe.StateAsync(state => state.Error == CaptionPipelineError.None, mark);
        Assert.Equal(CaptionPipelineStatus.Listening, recovered.Status);
        source.Push(Speech.Silence(600));
        Assert.Equal(CaptionPipelineError.None, (await probe.StatusAsync(CaptionPipelineStatus.Silence, mark)).Error);
    }

    [Fact]
    public async Task A_final_translation_failure_shows_source_only_with_a_badge_until_a_later_success()
    {
        var clock = new PipelineClock();
        var translator = new FakeTranslator(timeProvider: clock)
            .WhenSource(ScriptedTranscriber.QuietText, new HttpRequestException("refused"));
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, localTranslator: translator);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        var badge = await probe.StateAsync(state => state.TranslationIssue is not null);
        Assert.Equal(TranslationUnavailableReason.ProviderError, badge.TranslationIssue);
        Assert.NotEqual(CaptionPipelineStatus.Error, badge.Status);
        var shown = await probe.SnapshotAsync(snapshot => snapshot.Pill.Kind == CaptionPillKind.TranslationUnavailable);
        Assert.Equal(nameof(TranslationUnavailableReason.ProviderError), shown.Pill.ReasonCode);
        Assert.Contains(ScriptedTranscriber.QuietText, PipelineProbe.SourceText(pipeline.Presenter.CurrentSnapshot), StringComparison.Ordinal);
        Assert.Equal(string.Empty, PipelineProbe.TranslationText(pipeline.Presenter.CurrentSnapshot));

        // The scheduler's failure backoff delays the next final; it then succeeds and clears the badge.
        clock.AdvanceMs(30_000);
        int mark = probe.StateCount;
        Speech.Utterance(source, Speech.Loud);
        await probe.TranslationAsync(LoudTranslation);
        await probe.StateAsync(state => state.TranslationIssue is null, mark);
        Assert.Null(pipeline.State.TranslationIssue);
        Assert.NotEqual(CaptionPillKind.TranslationUnavailable, pipeline.Presenter.CurrentSnapshot.Pill.Kind);
    }

    [Fact]
    public async Task A_partial_translation_failure_does_not_degrade_the_state()
    {
        var clock = new PipelineClock();
        var partialCalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var translator = new FakeTranslator(new(TranslatorKind.Remote, canAffordPartials: true, maxConcurrency: 1), clock)
            .EnqueueResult(TranslationResult.FailedValidation("echo"))
            .SetDelayGate((request, _) =>
            {
                if (request.IsPartial)
                {
                    partialCalled.TrySetResult();
                }

                return Task.CompletedTask;
            });
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, localTranslator: translator);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        source.Push(Speech.Tone(1_000));
        await probe.SourceAsync(ScriptedTranscriber.QuietText);
        source.Push(Speech.Tone(500));
        clock.AdvanceMs(1_000); // The second partial decode agrees with the first and commits the words.
        await probe.SnapshotAsync(snapshot => snapshot.SourceLines.Any(line =>
            line.CommittedText.SequenceEqual(ScriptedTranscriber.QuietText)));
        await pipeline.WhenNoticesAppliedAsync();

        // The committed prefix is translated at once (no debounce).
        await partialCalled.Task.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);

        // The final is translated after the failed partial, so every earlier notification has been applied by then.
        source.Push(Speech.Silence(600));
        await probe.TranslationAsync(QuietTranslation);
        Assert.Equal(TranslationStatus.ValidationFailed, Assert.Single(translator.Calls, call => call.Request.IsPartial).OutcomeStatus);
        Assert.All(probe.States, state => Assert.Null(state.TranslationIssue));
        Assert.DoesNotContain(probe.Snapshots, snapshot => snapshot.Pill.Kind == CaptionPillKind.TranslationUnavailable);
    }

    [Fact]
    public async Task A_history_write_fault_is_reported_and_clears_after_recovery()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        var faults = new FaultSwitch();
        var history = new HistoryStore(folder.Path, clock)
        {
            WriterStreamWrapper = inner => new HookStream(inner, _ =>
            {
                if (faults.Failing)
                {
                    throw new IOException("disk full");
                }
            }),
        };
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, history: history);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        faults.Failing = true;
        Speech.Utterance(source);
        var error = await probe.StatusAsync(CaptionPipelineStatus.Error);
        Assert.Equal(CaptionPipelineError.HistoryFailed, error.Error);
        await probe.SourceAsync(ScriptedTranscriber.QuietText);

        faults.Failing = false;
        int mark = probe.StateCount;
        Speech.Utterance(source, Speech.Loud);
        await probe.SourceAsync(ScriptedTranscriber.LoudText);
        await probe.StateAsync(state => state.Error == CaptionPipelineError.None, mark);
        await pipeline.StopAsync();
        Assert.Contains(history.ReadEntries(Assert.Single(history.ListSessions()).Id),
            entry => entry.SourceText == ScriptedTranscriber.LoudText);
    }

    [Fact]
    public async Task Default_settings_translate_locally_and_make_no_http_call()
    {
        var clock = new PipelineClock();
        var handler = new RecordingHandler();
        using var remote = new HttpTranslator(handler);
        var local = new FakeTranslator(timeProvider: clock);
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            CaptionPipelineOptions.FromSettings(new AppSettings()), local, remote);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.TranslationAsync(QuietTranslation);
        await pipeline.StopAsync();

        Assert.Equal(0, handler.Requests);
        Assert.Equal(1, local.CallCount);
    }

    [Theory]
    [InlineData(true, "http://127.0.0.1:11434", 1)]
    [InlineData(false, "http://127.0.0.1:11434", 0)]
    [InlineData(true, "", 0)]
    public async Task A_remote_translator_is_used_only_with_consent_and_an_endpoint(bool consent, string baseUrl, int expectedRequests)
    {
        var clock = new PipelineClock();
        var handler = new RecordingHandler();
        using var remote = new HttpTranslator(handler);
        var local = new FakeTranslator(timeProvider: clock);
        var settings = new AppSettings();
        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        settings.Translation.ConsentGiven = consent;
        settings.Translation.Endpoint.BaseUrl = baseUrl;
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            CaptionPipelineOptions.FromSettings(settings), local, remote);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.SnapshotAsync(snapshot => PipelineProbe.SourceText(snapshot) == ScriptedTranscriber.QuietText &&
            snapshot.SourceLines.All(line => line.TailSpan.IsEmpty));
        if (expectedRequests > 0)
        {
            await probe.TranslationAsync("remote translation");
        }

        await pipeline.StopAsync();
        Assert.Equal(expectedRequests, handler.Requests);
        Assert.Equal(0, local.CallCount);
    }

    [Fact]
    public async Task Stop_while_decode_and_translation_ignore_cancellation_is_prompt_and_does_not_wait_for_them()
    {
        var elapsed = new List<TimeSpan>();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var clock = new PipelineClock();
            var transcriber = new ScriptedTranscriber();
            var translating = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var translator = new FakeTranslator(timeProvider: clock).SetDelayGate((_, _) =>
            {
                translating.TrySetResult();
                return never.Task;
            });
            var source = new FakeAudioSource();
            await using var pipeline = new CaptionPipeline(transcriber, clock, localTranslator: translator);

            await pipeline.StartAsync(source);
            Speech.Utterance(source);
            await translating.Task.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
            transcriber.Hang = true;
            source.Push(Speech.Tone(1_000));
            await transcriber.Entered.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);

            var watch = Stopwatch.StartNew();
            await pipeline.StopAsync().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
            elapsed.Add(watch.Elapsed);
            Assert.Equal(CaptionPipelineStatus.Stopped, pipeline.State.Status);
            Assert.Equal(0, pipeline.RunningLoops);
            Assert.Equal(0, source.ActiveEnumerations);
            Assert.Equal(0, clock.ActiveTimers);

            // Both provider calls are still running: Stop did not wait for them, and the drain reports them.
            var drained = pipeline.WhenProviderCallsDrained();
            Assert.False(drained.IsCompleted);
            transcriber.Release();
            never.SetResult();
            await drained.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        }

        Assert.True(elapsed.Min() < TimeSpan.FromMilliseconds(200), $"Fastest stop took {elapsed.Min().TotalMilliseconds} ms.");
    }

    [Fact]
    public async Task Start_stop_pause_and_resume_are_idempotent()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        var ignored = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StopAsync();
        await pipeline.ResumeAsync();
        await pipeline.PauseAsync();
        await pipeline.SwapSourceAsync(ignored);
        Assert.Equal(CaptionPipelineStatus.Stopped, pipeline.State.Status);
        Assert.Equal(0, probe.StateCount);

        await pipeline.StartAsync(source);
        await pipeline.StartAsync(ignored);
        await pipeline.ResumeAsync();
        Assert.Equal(2, pipeline.RunningLoops);
        Speech.Utterance(source);
        await probe.SourceAsync(ScriptedTranscriber.QuietText);
        Assert.Equal(1, source.Enumerations);

        await pipeline.PauseAsync();
        await pipeline.PauseAsync();
        Assert.Equal(CaptionPipelineStatus.Paused, pipeline.State.Status);
        await pipeline.StartAsync(ignored);
        Assert.Equal(CaptionPipelineStatus.Paused, pipeline.State.Status);
        Assert.Equal(0, pipeline.RunningLoops);

        await pipeline.ResumeAsync();
        await pipeline.ResumeAsync();
        Assert.Equal(2, pipeline.RunningLoops);
        int mark = probe.SnapshotCount;
        Speech.Utterance(source, Speech.Loud);
        await probe.SourceAsync(ScriptedTranscriber.LoudText, mark);
        Assert.Equal(2, source.Enumerations);
        Assert.Equal(0, ignored.Enumerations);

        await pipeline.StopAsync();
        await pipeline.StopAsync();
        Assert.Equal(CaptionPipelineStatus.Stopped, pipeline.State.Status);
        Assert.Equal(0, pipeline.RunningLoops);
        Assert.Single(probe.States, state => state.Status == CaptionPipelineStatus.Stopped);
    }

    [Fact]
    public async Task Concurrent_lifecycle_calls_leave_one_consistent_run()
    {
        var clock = new PipelineClock();
        var sources = Enumerable.Range(0, 8).Select(_ => new FakeAudioSource()).ToArray();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);

        await pipeline.StartAsync(sources[0]);
        var calls = new List<Task>();
        for (int i = 1; i < sources.Length; i++)
        {
            var next = sources[i];
            calls.Add(Task.Run(() => pipeline.SwapSourceAsync(next), TestContext.Current.CancellationToken));
            calls.Add(Task.Run(pipeline.PauseAsync, TestContext.Current.CancellationToken));
            calls.Add(Task.Run(pipeline.ResumeAsync, TestContext.Current.CancellationToken));
        }

        await Task.WhenAll(calls).WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        Assert.True(sources.Sum(source => source.ActiveEnumerations) <= 1);
        Assert.Equal(pipeline.State.Status == CaptionPipelineStatus.Paused ? 0 : 2, pipeline.RunningLoops);
        await pipeline.StopAsync();
        Assert.All(sources, source => Assert.Equal(0, source.ActiveEnumerations));
        Assert.Equal(0, pipeline.RunningLoops);
    }

    [Fact]
    public async Task Dispose_during_a_run_stops_everything_and_rejects_new_starts()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        var history = new HistoryStore(folder.Path, clock);
        var source = new FakeAudioSource();
        var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            localTranslator: new FakeTranslator(timeProvider: clock), history: history);

        await pipeline.StartAsync(source);
        source.Push(Speech.Tone(1_000));
        await pipeline.DisposeAsync();
        await pipeline.DisposeAsync();

        Assert.Equal(CaptionPipelineStatus.Stopped, pipeline.State.Status);
        Assert.Equal(0, source.ActiveEnumerations);
        Assert.Equal(0, pipeline.RunningLoops);
        Assert.Equal(0, clock.ActiveTimers);
        Assert.Single(history.ListSessions());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => pipeline.StartAsync(new FakeAudioSource()));
        await pipeline.StopAsync();
        await pipeline.PauseAsync();
    }

    [Fact]
    public async Task Stop_and_dispose_called_and_blocked_on_inside_a_state_callback_do_not_deadlock()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var probe = new PipelineProbe(pipeline);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.StateChanged += state =>
        {
            if (state.Status == CaptionPipelineStatus.Listening)
            {
                pipeline.StopAsync().GetAwaiter().GetResult();
                pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
                stopped.TrySetResult();
            }
        };

        await pipeline.StartAsync(source);
        source.Push(Speech.Tone(500));
        await stopped.Task.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        await probe.StatusAsync(CaptionPipelineStatus.Stopped);
        Assert.Equal(0, pipeline.RunningLoops);
        Assert.Equal(0, source.ActiveEnumerations);
        await pipeline.DisposeAsync().AsTask().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Stop_called_and_blocked_on_inside_a_snapshot_callback_does_not_deadlock()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            if (snapshot.HasVisibleText)
            {
                pipeline.StopAsync().GetAwaiter().GetResult();
                stopped.TrySetResult();
            }
        };

        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await stopped.Task.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(CaptionPipelineStatus.Stopped, pipeline.State.Status);
        Assert.False(pipeline.Presenter.CurrentSnapshot.HasVisibleText);
        Assert.Equal(0, pipeline.RunningLoops);
    }

    [Fact]
    public async Task Applying_options_updates_the_presenter_and_restarts_only_when_recognition_settings_change()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            localTranslator: new FakeTranslator(timeProvider: clock));
        using var probe = new PipelineProbe(pipeline);
        await pipeline.StartAsync(source);
        Speech.Utterance(source);
        await probe.TranslationAsync(QuietTranslation);

        var options = new CaptionPipelineOptions { Mode = CaptionMode.Source, CellsPerLine = 30 };
        await pipeline.ApplyOptionsAsync(options);
        Assert.Equal(CaptionMode.Source, pipeline.Presenter.CurrentSnapshot.Mode);
        Assert.Same(options, pipeline.Options);
        Assert.Equal(1, source.Enumerations);
        Assert.True(pipeline.Presenter.CurrentSnapshot.HasVisibleText);

        await pipeline.ApplyOptionsAsync(options with { TargetLanguage = "en" });
        Assert.False(pipeline.Presenter.CurrentSnapshot.HasVisibleText);
        int mark = probe.SnapshotCount;
        Speech.Utterance(source, Speech.Loud);
        await probe.SourceAsync(ScriptedTranscriber.LoudText, mark);
        Assert.Equal(2, source.Enumerations);
        Assert.Equal(1, source.ActiveEnumerations);
        Assert.True((await probe.SnapshotAsync(snapshot => snapshot.IsSameLanguageActive, mark)).IsSameLanguageActive);

        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = pipeline.ApplyOptionsAsync(options with { VadEndSilenceMs = 100 }); });
        Assert.Throws<ArgumentException>(() => { _ = pipeline.ApplyOptionsAsync(options with { TargetLanguage = "auto" }); });
    }

    [Fact]
    public void Options_from_settings_map_languages_vad_and_translator_choice()
    {
        var settings = new AppSettings();
        settings.Captions.Mode = CaptionMode.Translation;
        settings.Languages.Source = "ja";
        settings.Languages.Target = "en";
        settings.Asr.VadEndMs = 700;
        settings.Translation.Glossary.Add(new GlossaryEntry { Source = "GPU", Target = "card" });

        var options = CaptionPipelineOptions.FromSettings(settings);
        Assert.Equal(CaptionMode.Translation, options.Mode);
        Assert.Equal("ja", options.SourceLanguage);
        Assert.Equal("en", options.TargetLanguage);
        Assert.Equal(700, options.VadEndSilenceMs);
        Assert.Equal(TranslatorKind.Local, options.Translator);
        Assert.Equal(1, options.Glossary!.Count);

        var defaults = CaptionPipelineOptions.FromSettings(new AppSettings());
        Assert.Null(defaults.SourceLanguage);
        Assert.Equal("vi", defaults.TargetLanguage);
        Assert.Null(defaults.Glossary);
    }

    [Fact]
    public async Task A_resampled_wav_file_runs_end_to_end_and_reports_the_end_of_the_source()
    {
        using var folder = new TempDirectory();
        string path = folder.Combine("speech.wav");
        float[] samples = [.. Speech.Tone(1_000, Speech.Quiet, 48_000, 2), .. Speech.Silence(700, 48_000, 2)];
        using (var stream = File.Create(path))
        {
            WavWriter.Write(stream, new AudioFormat(48_000, 2), WavEncoding.Float32, samples);
        }

        var clock = new PipelineClock();
        await using var source = new FileAudioSource(path, clock, double.PositiveInfinity);
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        await probe.StatusAsync(CaptionPipelineStatus.SourceEnded);
        await probe.SnapshotAsync(snapshot => PipelineProbe.SourceText(snapshot) == ScriptedTranscriber.QuietText &&
            snapshot.SourceLines.All(line => line.TailSpan.IsEmpty));
        var metrics = pipeline.GetMetrics();
        Assert.Equal(0, metrics.DroppedAudioFrames);
        Assert.InRange(metrics.ProcessedAudioFrames, 84, 86);
    }

    [Fact]
    public async Task Audio_overload_drops_the_oldest_frames_and_keeps_every_buffer_bounded()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var probe = new PipelineProbe(pipeline);
        var random = new Random(1_717);
        long pushedFrames = 0;

        await pipeline.StartAsync(source);
        for (int block = 0; block < 40; block++)
        {
            // Bursts of up to 30 s arrive in one block: far more than the 2 s queue can hold.
            int frames = random.Next(1, 1_500);
            source.Push(new float[frames * AudioFormat.CaptionFrameSize]);
            pushedFrames += frames;
        }

        source.End();
        await probe.StatusAsync(CaptionPipelineStatus.SourceEnded);
        var metrics = pipeline.GetMetrics();
        Assert.Equal(pushedFrames, metrics.ProcessedAudioFrames + metrics.DroppedAudioFrames);
        Assert.InRange(pipeline.AudioBuffersCreated, 1, CaptionPipeline.AudioQueueCapacity + 2);
    }

    private sealed class FaultSwitch
    {
        private volatile bool failing;

        public bool Failing
        {
            get => failing;
            set => failing = value;
        }
    }
}
