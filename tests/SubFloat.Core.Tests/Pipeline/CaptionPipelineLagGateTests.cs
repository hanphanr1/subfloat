using System.Globalization;
using System.Threading.Channels;
using SubFloat.Core.Captions.Presentation;
using SubFloat.Core.History;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Settings;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Translation.Primitives;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class CaptionPipelineLagGateTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(TranslatorKind.Local)]
    [InlineData(TranslatorKind.Remote)]
    public async Task Matching_Vietnamese_reaches_the_Dual_overlay_within_the_p95_lag_budget(TranslatorKind kind)
    {
        const int segments = 200;
        var clock = new PipelineClock();
        var decoder = new LagTranscriber();
        var source = new FakeAudioSource();
        var translator = new LagTranslator(kind);
        await using var pipeline = CreatePipeline(decoder, clock, translator);
        var commitTicks = new long[segments + 1];
        var lagMs = new List<double>(segments);
        var shown = new bool[segments + 1];
        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long now = clock.GetTimestamp();
            foreach (CaptionLine line in snapshot.SourceLines)
            {
                if (line.SegmentId is > 0 and <= segments && line.TailSpan.IsEmpty && commitTicks[line.SegmentId] == 0)
                {
                    commitTicks[line.SegmentId] = now;
                }
            }

            foreach (CaptionLine line in snapshot.TranslationLines)
            {
                if (line.SegmentId is > 0 and <= segments && !line.IsSourceFallback && !shown[line.SegmentId] &&
                    commitTicks[line.SegmentId] > 0)
                {
                    shown[line.SegmentId] = true;
                    lagMs.Add(TimeSpan.FromTicks(now - commitTicks[line.SegmentId]).TotalMilliseconds);
                }
            }
        };

        using var probe = new PipelineProbe(pipeline);
        await pipeline.StartAsync(source);
        int[] delays = [220, 400, 650, 850, 1_100, 1_350];
        float[] tone = Speech.Tone(800);
        float[] silence = Speech.Silence(600);
        clock.AdvanceMs(1);
        for (int id = 1; id <= segments; id++)
        {
            decoder.Text = English(id);
            source.Push(tone);
            source.Push(silence);
            LagTranslator.Call call = await translator.NextAsync();
            Assert.Equal(English(id), call.Request.SourceText);
            Assert.False(call.Request.IsPartial);
            Assert.True(commitTicks[id] > 0);
            int delay = delays[(id - 1) % delays.Length];
            clock.AdvanceMs(delay);
            call.Complete(Vietnamese(id));
            try
            {
                await probe.SnapshotAsync(snapshot => ShowsTranslation(snapshot, id));
            }
            catch (TimeoutException ex)
            {
                throw new InvalidOperationException(
                    $"Segment {id} did not reach the overlay. Visible text: {PipelineProbe.TranslationText(pipeline.Presenter.CurrentSnapshot)}", ex);
            }

            clock.AdvanceMs(Math.Max(0, 1_200 - delay));
        }

        await pipeline.StopAsync();
        Assert.Equal(segments, lagMs.Count);
        lagMs.Sort();
        double p95 = lagMs[(int)Math.Ceiling(lagMs.Count * 0.95) - 1];
        TestContext.Current.TestOutputHelper?.WriteLine($"{kind} committed-to-overlay p95 {p95:F0} ms over {lagMs.Count} segments");
        Assert.InRange(p95, 0, 1_500);
        Assert.Equal(0, pipeline.GetMetrics().DroppedStaleChunks);
        Assert.Equal(0, pipeline.GetMetrics().MergedStaleChunks);
    }

    [Fact]
    public async Task Overlapping_remote_slots_with_a_slow_tail_keep_the_overlay_current_and_ordered()
    {
        const int segments = 120;
        const int arrivalMs = 600;
        const int tickMs = 100;
        const int spikeMs = 1_800;
        int[] delays = [250, 900, 500, 1_100];
        var clock = new PipelineClock();
        var decoder = new LagTranscriber();
        var source = new FakeAudioSource();
        var translator = new LagTranslator(TranslatorKind.Remote);
        await using var pipeline = CreatePipeline(decoder, clock, translator);
        var commitTicks = new long[segments + 1];
        var shown = new bool[segments + 1];
        var lagMs = new List<double>(segments);
        int highestShown = 0;
        string? regression = null;
        pipeline.Presenter.SnapshotChanged += (_, snapshot) =>
        {
            long now = clock.GetTimestamp();
            foreach (CaptionLine line in snapshot.SourceLines)
            {
                if (line.SegmentId is > 0 and <= segments && line.TailSpan.IsEmpty && commitTicks[line.SegmentId] == 0)
                {
                    commitTicks[line.SegmentId] = now;
                }
            }

            int previousLine = 0;
            foreach (CaptionLine line in snapshot.TranslationLines)
            {
                if (line.IsEmpty || line.IsSourceFallback || line.SegmentId is <= 0 or > segments)
                {
                    continue;
                }

                if (line.SegmentId < previousLine)
                {
                    regression ??= $"lines out of order: {line.SegmentId} after {previousLine}";
                }

                previousLine = (int)line.SegmentId;
                if (!shown[line.SegmentId] && commitTicks[line.SegmentId] > 0)
                {
                    shown[line.SegmentId] = true;
                    lagMs.Add(TimeSpan.FromTicks(now - commitTicks[line.SegmentId]).TotalMilliseconds);
                }
            }

            if (previousLine > 0 && previousLine < highestShown)
            {
                regression ??= $"newest line went back from {highestShown} to {previousLine}";
            }

            highestShown = Math.Max(highestShown, previousLine);
        };

        using var probe = new PipelineProbe(pipeline);
        await pipeline.StartAsync(source);
        clock.AdvanceMs(1);
        var inFlight = new List<(int Id, LagTranslator.Call Call, int DueMs)>(3);
        var spikes = new List<int>();
        int maxBehind = 0;
        int maxInFlight = 0;
        int completedHighest = 0;
        int elapsedMs = 0;
        for (int id = 1; id <= segments || inFlight.Count > 0; elapsedMs += tickMs)
        {
            // Completions first: a slot freed this tick is free for the chunk arriving on the same tick.
            for (int index = 0; index < inFlight.Count; index++)
            {
                (int doneId, LagTranslator.Call call, int dueMs) = inFlight[index];
                if (dueMs > elapsedMs)
                {
                    continue;
                }

                inFlight.RemoveAt(index--);
                call.Complete(Vietnamese(doneId));
                if (doneId > completedHighest)
                {
                    completedHighest = doneId;
                    await probe.SnapshotAsync(snapshot => ShowsTranslation(snapshot, doneId));
                }
            }

            if (id <= segments && elapsedMs == (id - 1) * arrivalMs)
            {
                decoder.Text = English(id);
                source.Push(Speech.Tone(800));
                source.Push(Speech.Silence(600));
                LagTranslator.Call call = await translator.NextAsync();
                Assert.Equal(English(id), call.Request.SourceText);
                bool spike = id % 8 == 1 && id > 1;
                if (spike)
                {
                    spikes.Add(id);
                }

                inFlight.Add((id, call, elapsedMs + (spike ? spikeMs : delays[(id - 1) % delays.Length])));
                maxInFlight = Math.Max(maxInFlight, inFlight.Count);
                id++;
            }

            maxBehind = Math.Max(maxBehind, pipeline.PendingTranslationFinalCount);
            clock.AdvanceMs(tickMs);
        }

        await pipeline.StopAsync();
        lagMs.Sort();
        double p95 = lagMs[(int)Math.Ceiling(lagMs.Count * 0.95) - 1];
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Remote overlap: {lagMs.Count} live chunks shown, p95 {p95:F0} ms, maxBehind {maxBehind}, max in flight {maxInFlight}");
        Assert.Equal(3, maxInFlight);
        Assert.InRange(maxBehind, 0, 1);
        Assert.Null(regression);
        Assert.All(spikes, spike => Assert.False(shown[spike], $"slow segment {spike} came back after newer lines"));
        Assert.InRange(lagMs.Count, segments / 2, segments);
        Assert.InRange(p95, 0, 1_500);
    }

    [Fact]
    public async Task A_stalled_local_provider_keeps_only_one_pending_committed_chunk()
    {
        var clock = new PipelineClock();
        var decoder = new LagTranscriber();
        var source = new FakeAudioSource();
        var translator = new LagTranslator(TranslatorKind.Local);
        await using var pipeline = CreatePipeline(decoder, clock, translator);
        using var probe = new PipelineProbe(pipeline);
        await pipeline.StartAsync(source);

        await CommitAsync(1);
        LagTranslator.Call stalled = await translator.NextAsync();
        await CommitAsync(2);
        Wait.Until(() => pipeline.PendingTranslationFinalCount == 1, "the one pending slot was filled");
        clock.AdvanceMs(400);
        await CommitAsync(3);
        Wait.Until(() => pipeline.GetMetrics().MergedStaleChunks == 1, "the fresh chunks were merged");
        Assert.Equal(1, pipeline.PendingTranslationFinalCount);
        clock.AdvanceMs(900);
        await CommitAsync(4);
        Wait.Until(() => pipeline.GetMetrics().DroppedStaleChunks == 1, "the stale merged chunk was replaced");
        Assert.Equal(1, pipeline.PendingTranslationFinalCount);

        stalled.Complete(Vietnamese(1));
        LagTranslator.Call newest = await translator.NextAsync();
        Assert.Equal(English(4), newest.Request.SourceText);
        newest.Complete(Vietnamese(4));
        await probe.SnapshotAsync(snapshot => ShowsTranslation(snapshot, 4));

        await pipeline.StopAsync();
        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        Assert.Equal(1, metrics.MergedStaleChunks);
        Assert.Equal(1, metrics.DroppedStaleChunks);
        Assert.Equal(0, metrics.DroppedNotices);
        TestContext.Current.TestOutputHelper?.WriteLine("maxBehind 1 pending chunk; merged 1; dropped 1");

        async Task CommitAsync(int id)
        {
            decoder.Text = English(id);
            source.Push(Speech.Tone(800));
            source.Push(Speech.Silence(600));
            await probe.SnapshotAsync(snapshot => snapshot.SourceLines.Any(line =>
                line.SegmentId == id && line.TailSpan.IsEmpty && line.Text.Contains(English(id), StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task Sentence_refinement_keeps_the_overlay_line_and_patches_history()
    {
        using var folder = new TempDirectory();
        var clock = new PipelineClock();
        var history = new HistoryStore(folder.Path, clock);
        var recognizer = new FakeStreamingRecognizer("WHEN", "THE", "GPU", "IS", "FULL", "THE", "JOB", "SLOWS", "DOWN");
        var source = new FakeAudioSource();
        var translator = new RefinementTranslator();
        var options = new CaptionPipelineOptions
        {
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Mode = CaptionMode.Dual,
            CellsPerLine = 120,
            Translator = TranslatorKind.Remote,
        };
        await using var pipeline = new CaptionPipeline(recognizer, clock, options, remoteTranslator: translator, history: history);
        using var probe = new PipelineProbe(pipeline);
        await pipeline.StartAsync(source);

        // Feed a continuous run one model chunk at a time until the streaming engine rolls the utterance over (<= 24 s hard cap).
        float[] chunk = Speech.Tone(320);
        for (int index = 0; index < 80 && pipeline.EmittedFinals == 0; index++)
        {
            long expected = recognizer.Accepted + chunk.Length;
            source.Push(chunk);
            Wait.Until(() => recognizer.Accepted >= expected, "the streaming model consumed the next chunk");
        }

        await probe.TranslationAsync("Khi GPU đầy,");
        float[] tone = Speech.Tone(960);
        long afterTone = recognizer.Accepted + tone.Length;
        source.Push(tone);
        // Drain the tone chunk before pushing 1.2 s of silence so the 2 s audio queue can never overflow under CPU load.
        Wait.Until(() => recognizer.Accepted >= afterTone, "the streaming model consumed the closing tone");
        source.Push(Speech.Silence(1_200));
        var anchorSnapshot = await probe.TranslationAsync("tác vụ chậm.");
        TranslationRequest request = await translator.RefinementStarted.Task.WaitAsync(PipelineProbe.Timeout, Ct);
        Assert.True(request.IsRefinement);
        CaptionLine original = Assert.Single(anchorSnapshot.TranslationLines, static line => !line.IsEmpty);
        const string refined = "Tác vụ chậm lại khi GPU hết bộ nhớ.";
        translator.CompleteRefinement.TrySetResult(TranslationResult.Succeeded(refined));
        CaptionPresentationSnapshot updated = await probe.TranslationAsync(refined);

        CaptionLine replacement = Assert.Single(updated.TranslationLines, static line => !line.IsEmpty);
        Assert.Equal(original.LineId, replacement.LineId);
        Assert.Equal(refined, replacement.Text);
        Assert.Equal(0, updated.TranslationScrollDelta);
        Assert.Equal(CaptionTrackTransition.Updated, updated.TranslationTransition);
        await pipeline.StopAsync();
        CaptionPipelineMetrics metrics = pipeline.GetMetrics();
        Assert.Equal(0, metrics.DroppedAudioFrames);
        Assert.Equal(1, metrics.CompletedRefinements);
        Assert.True(metrics.CompletedFinals >= 2, $"completed finals {metrics.CompletedFinals}");
        Assert.True(metrics.Latency.CommitToTranslation.TotalSampleCount >= 2,
            $"commit-to-translation samples {metrics.Latency.CommitToTranslation.TotalSampleCount}");

        var session = Assert.Single(history.ListSessions());
        string anchorId = replacement.SegmentId.ToString(CultureInfo.InvariantCulture);
        HistoryEntry entry = Assert.Single(history.ReadEntries(session.Id), item => item.SegmentId == anchorId);
        Assert.Equal(refined, entry.TranslationText);
    }

    private sealed class RefinementTranslator : ITranslator
    {
        private int _finals;

        public TranslatorCapabilities Capabilities { get; } = new(TranslatorKind.Remote, canAffordPartials: true, maxConcurrency: 3);

        public TaskCompletionSource<TranslationRequest> RefinementStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<TranslationResult> CompleteRefinement { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            if (request.IsRefinement)
            {
                RefinementStarted.TrySetResult(request);
                return await CompleteRefinement.Task.WaitAsync(cancellationToken);
            }

            return TranslationResult.Succeeded(request.IsPartial
                ? "Đang dịch." : Interlocked.Increment(ref _finals) == 1 ? "Khi GPU đầy," : "tác vụ chậm.");
        }
    }

    private static CaptionPipeline CreatePipeline(LagTranscriber decoder, PipelineClock clock, LagTranslator translator) =>
        new(decoder, clock, new CaptionPipelineOptions
        {
            SourceLanguage = "en",
            TargetLanguage = "vi",
            Mode = CaptionMode.Dual,
            CellsPerLine = 24,
            Translator = translator.Capabilities.Kind,
        }, localTranslator: translator, remoteTranslator: translator);

    private static string English(int id) => "Caption " + id.ToString(CultureInfo.InvariantCulture) + ".";

    private static string Vietnamese(int id) => "Bản dịch " + id.ToString(CultureInfo.InvariantCulture) + ".";

    private static bool ShowsTranslation(CaptionPresentationSnapshot snapshot, int id) =>
        snapshot.TranslationLines.Any(line => line.SegmentId == id && !line.IsSourceFallback) &&
        string.Join(' ', snapshot.TranslationLines.Select(static line => line.Text)).Contains(Vietnamese(id), StringComparison.Ordinal);

    private sealed class LagTranscriber : ITranscriber
    {
        public string Text { get; set; } = string.Empty;

        public Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken) =>
            Task.FromResult(new TranscriptionResult(Text, "en"));
    }

    private sealed class LagTranslator(TranslatorKind kind) : ITranslator
    {
        private readonly Channel<Call> calls = Channel.CreateBounded<Call>(4);

        public TranslatorCapabilities Capabilities { get; } = new(kind, canAffordPartials: false, maxConcurrency: 3);

        public Task<Call> NextAsync() => calls.Reader.ReadAsync(Ct).AsTask().WaitAsync(PipelineProbe.Timeout, Ct);

        public async ValueTask<TranslationResult> TranslateAsync(TranslationRequest request, CancellationToken cancellationToken = default)
        {
            var call = new Call(request);
            await calls.Writer.WriteAsync(call, cancellationToken);
            return await call.Result.Task.WaitAsync(cancellationToken);
        }

        public sealed class Call(TranslationRequest request)
        {
            public TranslationRequest Request { get; } = request;

            internal TaskCompletionSource<TranslationResult> Result { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public void Complete(string text) => Result.TrySetResult(TranslationResult.Succeeded(text));
        }
    }
}
