using System.Text;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

/// <summary>Overload, hostile input and disposal races.</summary>
public sealed class CaptionPipelineResilienceTests
{
    private const int UtteranceFrames = 80;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_terminal_source_notice_survives_a_full_notification_queue(bool fail)
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var gate = new ManualResetEventSlim();
        ListeningHold hold = BlockFirstListening(pipeline, gate);

        await pipeline.StartAsync(source);
        OverflowNotices(pipeline, source, extra: 4);
        if (fail)
        {
            source.Fail(new IOException("device removed"));
        }
        else
        {
            source.End();
        }

        Wait.Until(() => pipeline.RunningLoops == 0, "Both loops exit once the source fails or ends.");
        gate.Set();
        await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        Assert.True(hold.Released, "The notice worker must stay held until the queue overflow is verified.");

        var expected = fail
            ? new CaptionPipelineState(CaptionPipelineStatus.Error, CaptionPipelineError.SourceFailed)
            : new CaptionPipelineState(CaptionPipelineStatus.SourceEnded);
        Assert.Equal((expected.Status, expected.Error, expected.TranslationIssue),
            (pipeline.State.Status, pipeline.State.Error, pipeline.State.TranslationIssue));
        Assert.True(pipeline.GetMetrics().DroppedNotices > 0);
    }

    [Fact]
    public async Task Under_notice_pressure_disposable_notices_are_shed_before_finals()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        int written = 0;
        var history = new HistoryStore(folder.Path, clock)
        {
            WriterStreamWrapper = inner => new HookStream(inner, bytes =>
                Interlocked.Add(ref written, Occurrences(Encoding.UTF8.GetString(bytes), ScriptedTranscriber.QuietText))),
        };
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, history: history);
        using var gate = new ManualResetEventSlim();
        ListeningHold hold = BlockFirstListening(pipeline, gate);

        await pipeline.StartAsync(source);
        int utterances = OverflowNotices(pipeline, source, extra: 8);
        long dropped = pipeline.GetMetrics().DroppedNotices;
        gate.Set();

        // The engine merges finals that end while its decoder is busy, and on a loaded machine may shed them (its own
        // bound, counted separately); every final it does emit must reach history.
        long Emitted() => pipeline.EmittedFinals;
        bool all = SpinWait.SpinUntil(() => Volatile.Read(ref written) >= Emitted(), PipelineProbe.Timeout);
        Assert.True(all, $"{Volatile.Read(ref written)} of {Emitted()} emitted finals reached history " +
            $"({utterances} utterances, {pipeline.GetMetrics().DroppedNotices} notices dropped).");
        await pipeline.StopAsync();
        Assert.True(hold.Released, "The notice worker must stay held until the queue overflow is verified.");
        var entries = history.ReadEntries(Assert.Single(history.ListSessions()).Id).ToArray();
        Assert.Equal(Emitted(), entries.Length);
        Assert.True(entries.Length > 0, "The utterances produced finals.");
        Assert.True(dropped > 0, "Disposable notices were shed and counted.");
    }

    [Theory]
    [InlineData(500_000)]
    [InlineData(30_000_000)]
    public async Task A_wav_rate_the_pipeline_cannot_resample_maps_to_source_unreadable(int sampleRate)
    {
        using var folder = new TempDirectory();
        string path = folder.Combine("rate.wav");
        await File.WriteAllBytesAsync(path, WavBytes.Pcm16(sampleRate, 1, 4_000), TestContext.Current.CancellationToken);
        var clock = new PipelineClock();
        await using var source = new FileAudioSource(path, clock, double.PositiveInfinity);
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        var error = await probe.StatusAsync(CaptionPipelineStatus.Error);
        Assert.Equal(CaptionPipelineError.SourceUnreadable, error.Error);
    }

    [Fact]
    public async Task A_second_dispose_waits_for_a_disposal_started_inside_a_state_callback()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        var token = TestContext.Current.CancellationToken;
        using var gate = new ManualResetEventSlim();
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.StateChanged += state =>
        {
            if (state.Status == CaptionPipelineStatus.Listening && !disposing.Task.IsCompleted)
            {
                pipeline.DisposeAsync().AsTask().GetAwaiter().GetResult();
                disposing.TrySetResult();
                gate.Wait(PipelineProbe.Timeout);
            }
        };

        await pipeline.StartAsync(source);
        source.Push(Speech.Tone(500));
        await disposing.Task.WaitAsync(PipelineProbe.Timeout, token);

        var second = Task.Run(async () =>
        {
            await pipeline.DisposeAsync();
            return pipeline.State.Status;
        }, token);

        // The handler still holds the worker, so disposal cannot have finished yet.
        bool returnedEarly = await Task.WhenAny(second, Task.Delay(100, token)) == second;
        gate.Set();
        var statusAtReturn = await second.WaitAsync(PipelineProbe.Timeout, token);

        Assert.False(returnedEarly, "A second DisposeAsync returned while the first disposal was still running.");
        Assert.Equal(CaptionPipelineStatus.Stopped, statusAtReturn);
        Assert.Throws<ObjectDisposedException>(() => pipeline.Presenter.SetMode(CaptionMode.Source));
    }

    [Fact]
    public async Task Concurrent_disposals_all_return_after_disposal_completes()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock);
        await pipeline.StartAsync(source);
        var token = TestContext.Current.CancellationToken;

        var disposals = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            await pipeline.DisposeAsync();
            return pipeline.State.Status;
        }, token)).ToArray();

        var statuses = await Task.WhenAll(disposals).WaitAsync(PipelineProbe.Timeout, token);
        Assert.All(statuses, status => Assert.Equal(CaptionPipelineStatus.Stopped, status));
        Assert.Throws<ObjectDisposedException>(() => pipeline.Presenter.SetMode(CaptionMode.Source));
    }

    [Fact]
    public async Task A_failed_history_start_stays_reported_until_a_later_run_starts_history()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        var faults = new FaultSwitch { Failing = true };
        var history = new HistoryStore(folder.Path, clock)
        {
            WriterStreamWrapper = inner => faults.Failing ? throw new IOException("disk full") : inner,
        };
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock, history: history);
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        var failed = new CaptionPipelineState(CaptionPipelineStatus.Error, CaptionPipelineError.HistoryFailed);
        Assert.Equal(failed, pipeline.State);

        // A swap while the disk still fails keeps reporting it instead of silently dropping history.
        await pipeline.SwapSourceAsync(new FakeAudioSource());
        Assert.Equal(failed, pipeline.State);

        faults.Failing = false;
        await pipeline.PauseAsync();
        var resumed = new FakeAudioSource();
        await pipeline.SwapSourceAsync(resumed);
        await pipeline.ResumeAsync();
        Assert.Equal(new CaptionPipelineState(CaptionPipelineStatus.Silence), pipeline.State);

        Speech.Utterance(resumed);
        await probe.SnapshotAsync(PipelineProbe.IsFinal(ScriptedTranscriber.QuietText));
        await pipeline.StopAsync();
        Assert.Contains(history.ListSessions().SelectMany(session => history.ReadEntries(session.Id)),
            entry => entry.SourceText == ScriptedTranscriber.QuietText);
    }

    [Fact]
    public void Options_from_settings_trim_the_target_and_map_only_known_providers()
    {
        var settings = new AppSettings();
        settings.Languages.Target = " en ";
        Assert.Equal("en", CaptionPipelineOptions.FromSettings(settings).TargetLanguage);

        settings.Translation.Provider = (TranslationProvider)42;
        settings.Translation.ConsentGiven = true;
        settings.Translation.Endpoint.BaseUrl = "http://127.0.0.1:11434";
        Assert.Null(CaptionPipelineOptions.FromSettings(settings).Translator);

        settings.Translation.Provider = TranslationProvider.OpenAiCompatible;
        Assert.Equal(TranslatorKind.Remote, CaptionPipelineOptions.FromSettings(settings).Translator);
    }

    [Fact]
    public async Task Later_partials_of_a_segment_are_not_counted_as_ignored_latency_events()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), clock,
            localTranslator: new FakeTranslator(timeProvider: clock));
        using var probe = new PipelineProbe(pipeline);

        await pipeline.StartAsync(source);
        source.Push(Speech.Tone(1_000));
        await probe.SourceAsync(ScriptedTranscriber.QuietText);
        int mark = probe.SnapshotCount;
        source.Push(Speech.Tone(500));
        clock.AdvanceMs(1_000); // A second partial decode commits the words.
        await probe.SnapshotAsync(snapshot => snapshot.SourceLines.Any(line =>
            line.CommittedText.SequenceEqual(ScriptedTranscriber.QuietText)), mark);
        source.Push(Speech.Silence(600));

        // The final's translation (a cache hit of the committed prefix) means every earlier notice was applied.
        Wait.Until(() => pipeline.GetMetrics().Latency.OnsetToTranslation.TotalSampleCount == 1, "the final was translated");
        await pipeline.WhenNoticesAppliedAsync();

        var latency = pipeline.GetMetrics().Latency;
        Assert.Equal(1, latency.OnsetToFirstPartial.TotalSampleCount);
        Assert.Equal(1, latency.OnsetToFinal.TotalSampleCount);
        Assert.Equal(1, latency.OnsetToTranslation.TotalSampleCount);
        Assert.Equal(0, latency.IgnoredEventCount);
    }

    [Fact]
    public async Task A_dropped_speech_end_overrides_a_stale_speech_start_already_dequeued()
    {
        var clock = new PipelineClock();
        var source = new FakeAudioSource();
        var transcriber = new UniqueTranscriber();
        await using var pipeline = new CaptionPipeline(transcriber, clock,
            options: new CaptionPipelineOptions { VadEndSilenceMs = 300 });
        var token = TestContext.Current.CancellationToken;

        await pipeline.StartAsync(source);
        await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, token);

        var speechStartedDequeued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWorker = new ManualResetEventSlim();
        using var safety = CancellationTokenSource.CreateLinkedTokenSource(token);
        safety.CancelAfter(TimeSpan.FromSeconds(50));
        bool heldUntilReleased = false;
        int paused = 0;
        pipeline.BeforeApplyNotice = () =>
        {
            if (Interlocked.Exchange(ref paused, 1) == 0)
            {
                speechStartedDequeued.TrySetResult();
                heldUntilReleased = releaseWorker.Wait(TimeSpan.FromSeconds(55));
            }
        };

        // 80 ms tone + 320 ms silence (20 frames) stays under the 600 ms first-partial threshold (200 ms pre-roll +
        // 80 ms speech + 300 ms endpoint = 580 ms), so each utterance emits one Final decode and zero partials.
        float[] tone = Speech.Tone(80);
        float[] silence = Speech.Silence(320);
        const int framesPerUtterance = 20;

        try
        {
            // First SpeechStarted is dequeued by the notification worker and held right before Apply(in Notice).
            source.Push(tone);
            await speechStartedDequeued.Task.WaitAsync(PipelineProbe.Timeout, token);
            source.Push(silence);
            Wait.Until(() => pipeline.GetMetrics().ProcessedAudioFrames >= framesPerUtterance, "First utterance is segmented.");

            // Saturate all 256 capped slots with Kept (Final) notices so every Disposable notice is shed.
            // Because SerialTranscriber runs sequentially, starting call i proves call i - 1 returned and posted its Final.
            const int utterances = 261;
            for (int i = 2; i <= utterances; i++)
            {
                source.Push(tone);
                source.Push(silence);
                long expectedFrames = (long)i * framesPerUtterance;
                while (pipeline.GetMetrics().ProcessedAudioFrames < expectedFrames || transcriber.Calls < i)
                {
                    await Task.Delay(1, safety.Token);
                }
            }

            // One more utterance after all 256 slots hold Kept notices so its SpeechEnded is dropped (SpeechStale = true,
            // Speaking = false) and no SpeechEnded remains queued behind the held SpeechStarted.
            long droppedBeforeFinal = pipeline.GetMetrics().DroppedNotices;
            source.Push(tone);
            source.Push(silence);
            Wait.Until(
                () => pipeline.GetMetrics().ProcessedAudioFrames >= (long)(utterances + 1) * framesPerUtterance
                    && pipeline.GetMetrics().DroppedNotices > droppedBeforeFinal,
                "Final speech end is dropped against a queue full of kept notices.");
            Assert.Equal(0, pipeline.GetMetrics().DroppedFinalSegments);
        }
        finally
        {
            releaseWorker.Set();
        }

        await pipeline.WhenNoticesAppliedAsync().WaitAsync(PipelineProbe.Timeout, token);

        Assert.True(heldUntilReleased, "The notice worker must remain held until queue saturation is verified.");
        Assert.Equal(CaptionPipelineStatus.Silence, pipeline.State.Status);
    }

    [Fact]
    public async Task The_provider_drain_never_faults_even_when_a_tracked_drain_does()
    {
        await using var pipeline = new CaptionPipeline(new ScriptedTranscriber(), new PipelineClock());
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pipeline.Track(drain.Task);

        var drained = pipeline.WhenProviderCallsDrained();
        drain.SetException(new InvalidOperationException("engine disposal failed"));
        await drained.WaitAsync(PipelineProbe.Timeout, TestContext.Current.CancellationToken);
        Assert.True(drained.IsCompletedSuccessfully);
    }

    /// <summary>
    /// Blocks the notification worker inside the first Listening state callback until the gate opens. The safety
    /// timeout only bounds a broken test: <see cref="ListeningHold.Released"/> says the gate, not the timeout, let go.
    /// </summary>
    private static ListeningHold BlockFirstListening(CaptionPipeline pipeline, ManualResetEventSlim gate)
    {
        var hold = new ListeningHold();
        int blocked = 0;
        pipeline.StateChanged += state =>
        {
            if (state.Status == CaptionPipelineStatus.Listening && Interlocked.Exchange(ref blocked, 1) == 0)
            {
                hold.Released = gate.Wait(TimeSpan.FromSeconds(55));
            }
        };

        return hold;
    }

    private sealed class ListeningHold
    {
        private volatile bool _released;

        public bool Released
        {
            get => _released;
            set => _released = value;
        }
    }

    /// <summary>
    /// Feeds whole utterances, each fully segmented before the next so no audio is dropped, until the blocked worker's
    /// queue overflows, then <paramref name="extra"/> more. Returns the number of utterances.
    /// </summary>
    private static int OverflowNotices(CaptionPipeline pipeline, FakeAudioSource source, int extra)
    {
        int utterances = 0;
        int remaining = extra;
        while (remaining > 0)
        {
            Assert.True(utterances < 400, "The notification queue never overflowed.");
            Speech.Utterance(source);
            utterances++;
            long expected = (long)utterances * UtteranceFrames;
            Wait.Until(() => pipeline.GetMetrics().ProcessedAudioFrames >= expected, "The utterance is segmented.");
            if (pipeline.GetMetrics().DroppedNotices > 0)
            {
                remaining--;
            }
        }

        Assert.Equal(0, pipeline.GetMetrics().DroppedAudioFrames);
        return utterances;
    }

    private static int Occurrences(string text, string value)
    {
        int count = 0;
        for (int index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
             index = text.IndexOf(value, index + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    private sealed class UniqueTranscriber : ITranscriber
    {
        private int calls;

        public int Calls => Volatile.Read(ref calls);

        public Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = Interlocked.Increment(ref calls);
            return Task.FromResult(new TranscriptionResult($"utterance {n} ready", "en"));
        }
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
