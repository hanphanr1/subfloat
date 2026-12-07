using System.Threading.Channels;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Tests.Settings;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Engine;

[Collection(nameof(CaptionEngineResourceCollection))]
public sealed class CaptionEngineContinuationTests(ITestOutputHelper output)
{
    private const int Rate = 16_000;
    private const int FrameSize = 320;

    [Theory]
    [InlineData(13, 0.02)]
    [InlineData(41, 0.05)]
    [InlineData(73, 0.1)]
    [InlineData(157, 0.2)]
    [InlineData(367, 0.3)]
    [InlineData(613, 0.4)]
    [InlineData(1_109, 0.5)]
    [InlineData(2_377, 0.6)]
    [InlineData(3_139, 0.15)]
    [InlineData(7_289, 0.25)]
    [InlineData(11_051, 0.35)]
    [InlineData(22_837, 0.45)]
    public async Task Forty_seconds_of_continuous_words_at_any_decode_speed_preserve_every_word(int seed, double factor)
    {
        var script = new StreamingSimulation.Script(seed, TimeSpan.FromSeconds(40));
        await using var run = new StreamingSimulation(script, factor, TimeSpan.FromMilliseconds(seed % 200));

        await run.PlayAsync();

        var finals = run.Captions.Where(caption => caption.IsFinal).ToList();
        Assert.Equal(script.Names(), run.FinalWords());
        Assert.True(finals.Count >= 4, $"Expected several commits, got {finals.Count} final(s).");
        Assert.Equal(finals.Count, finals.Select(final => final.Segment).Distinct().Count());
        Assert.All(finals.Zip(finals.Skip(1)), pair => Assert.Equal(pair.First.End, pair.Second.Start));
        Assert.Equal(0, run.Engine.DroppedFinalCount);
        Assert.False(run.Decoder.Overlapped);
    }

    [Fact]
    public async Task Forced_commit_cuts_in_a_word_gap_not_at_a_single_quiet_frame_or_mid_word()
    {
        await using var run = new Run();
        run.Begin();
        run.Append(Loud(9_600));
        (await run.Decoder.NextAsync()).Complete("first words", "en");
        Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());

        // 7.4 s more: a 100 ms word gap at 7.30–7.40 s and a quieter single-frame click at 7.80 s.
        var rest = Loud(8 * Rate - 9_600);
        rest.AsSpan(Offset(7_300), 5 * FrameSize).Fill(0.002f);
        rest.AsSpan(Offset(7_800), FrameSize).Fill(0.0001f);
        run.Append(rest);

        var final = await run.Decoder.NextAsync();
        const int cut = 7_380 * Rate / 1_000;
        Assert.Equal(cut, final.Samples.Length);
        final.Complete("first words of the sentence", "en");
        Assert.Equal(new FinalizedEvent(1, "first words of the sentence", TimeSpan.Zero, TimeSpan.FromMilliseconds(7_380), "en"),
            Assert.IsType<FinalizedEvent>(await run.NextCaption()));

        var continuation = await run.Decoder.NextAsync();
        Assert.Equal(8 * Rate - cut, continuation.Samples.Length);
        Assert.Equal("first words of the sentence", continuation.Options.Prompt);
        continuation.Complete("next words", "en");
        var partial = Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
        Assert.NotEqual(1, partial.SegmentId);
        run.End();
        (await run.Decoder.NextAsync()).Complete("next words", "en");
        var last = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal(TimeSpan.FromMilliseconds(7_380), last.Start);
        Assert.Equal(TimeSpan.FromSeconds(8), last.End);

        static int Offset(int milliseconds) => (milliseconds * Rate / 1_000) - 9_600;
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Music]")]
    [InlineData("...")]
    public async Task Filtered_final_of_a_committed_window_keeps_later_audio_and_the_earlier_prompt(string filtered)
    {
        await using var run = new Run();
        run.Begin();
        run.Append(Loud(8 * Rate));
        (await run.Decoder.NextAsync()).Complete("first sentence", "en");
        Assert.Equal("first sentence", Assert.IsType<FinalizedEvent>(await run.NextCaption()).Text);

        run.Append(Loud(8 * Rate, 0.15f));
        var music = await run.Decoder.NextAsync();
        Assert.Equal("first sentence", music.Options.Prompt);
        music.Complete(filtered, "en");

        run.Append(Loud(Rate, 0.15f));
        var next = await run.Decoder.NextAsync();
        Assert.Equal("first sentence", next.Options.Prompt);
        Assert.Equal(0.15f, next.Samples.Span[^1]);

        // Audio after the filtered window is kept; a window that only heard music keeps just its last second.
        Assert.InRange(next.Samples.Length, Rate, 17 * Rate - (8 * Rate - FrameSize) - music.Samples.Length);
        next.Complete("brand new sentence", "en");
        object caption = await run.NextCaption();
        Assert.Equal("brand new sentence", caption is PartialUpdatedEvent partial ? partial.Tail : Assert.IsType<FinalizedEvent>(caption).Text);
    }

    [Fact]
    public async Task Final_text_of_a_committed_window_becomes_the_next_prompt()
    {
        await using var run = new Run(new() { VisibleCellsPerLine = 4_096 });
        run.Begin();
        run.Append(Loud(8 * Rate));
        string text = string.Join(' ', Enumerable.Range(0, 500).Select(index => $"word{index}"));
        (await run.Decoder.NextAsync()).Complete(text, "en");
        Assert.Equal(text, Assert.IsType<FinalizedEvent>(await run.NextCaption()).Text);
        run.Append(Loud(Rate));
        var next = await run.Decoder.NextAsync();
        Assert.Equal(text, next.Options.Prompt);
        Assert.Equal(Rate + FrameSize, next.Samples.Length);
    }

    [Fact]
    public async Task Overflowing_two_lines_cuts_at_the_last_committed_timestamp()
    {
        await using var run = new Run(new() { VisibleCellsPerLine = 10 });
        run.Begin();
        var audio = new float[Rate];
        audio.AsSpan().Fill(0.25f);
        run.Append(audio);
        (await run.Decoder.NextAsync()).Complete("ocean willow lantern", "en");
        Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
        run.Clock.Advance(1_000);
        run.Append(audio);
        var decode = await run.Decoder.NextAsync();
        decode.Result.SetResult(new("ocean willow lantern bridge ", "en")
        {
            WordBoundaries = [new(5, 3_200), new(12, 8_000), new(20, 12_800), new(27, 29_000)],
        });

        var cut = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal("ocean willow lantern", cut.Text);
        Assert.Equal(TimeSpan.FromMilliseconds(800), cut.End);
        var next = await run.Decoder.NextAsync();
        Assert.Equal(Rate * 2 - 12_800, next.Samples.Length);
        Assert.Equal(cut.Text, next.Options.Prompt);
        next.Complete("bridge", "en");
        Assert.Equal("bridge", Assert.IsType<PartialUpdatedEvent>(await run.NextCaption()).Tail);
    }

    [Theory]
    [InlineData(false, null, null)]
    [InlineData(true, 30, 31)]
    public async Task Audio_context_hint_is_opt_in_and_tracks_each_window(bool enabled, int? partialHint, int? finalHint)
    {
        await using var run = new Run(new() { UseAudioContextHint = enabled });
        run.Begin();
        run.Append(new float[9_600]);
        var partial = await run.Decoder.NextAsync();
        Assert.Equal(partialHint, partial.Options.AudioContextSize);
        partial.Complete("window text", "en");
        await run.NextCaption();
        run.Append(new float[FrameSize]);
        run.End();
        var final = await run.Decoder.NextAsync();
        Assert.Equal(finalHint, final.Options.AudioContextSize);
        final.Complete("window text", "en");
        Assert.IsType<FinalizedEvent>(await run.NextCaption());
    }


    [Theory]
    [InlineData("international news report", "en", 5)]
    [InlineData("𠀀ニュース速報", "ja", 1)]
    public async Task Invalid_word_end_cannot_split_committed_text(string text, string language, int invalidEnd)
    {
        await using var run = new Run(new() { VisibleCellsPerLine = 4 });
        run.Begin();
        run.Append(Loud(Rate));
        (await run.Decoder.NextAsync()).Complete(text, language);
        Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());

        run.Clock.Advance(1_000);
        run.Append(Loud(Rate));
        var decode = await run.Decoder.NextAsync();
        decode.Result.SetResult(new(text, language)
        {
            WordBoundaries = [new(invalidEnd, 3_200)],
        });

        // Without a trustworthy word end, the window is committed at a pause and decoded again as a whole.
        Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
        var final = await run.Decoder.NextAsync();
        Assert.Equal(99 * FrameSize, final.Samples.Length);
        final.Complete(text, language);
        var cut = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal(text, cut.Text);
        Assert.Equal(TimeSpan.FromMilliseconds(1_980), cut.End);
        run.Append(Loud(Rate));
        Assert.Equal(text, (await run.Decoder.NextAsync()).Options.Prompt);
    }

    [Fact]
    public async Task Sustained_factor_above_0_8_after_warm_up_raises_slow_and_a_fast_run_recovers()
    {
        await using var run = new Run();
        run.Begin();
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
        run.Append(new float[9_600]);
        var request = await run.Decoder.NextAsync();

        // The first decode is warm-up. Four more at about 1.3 times real time are sustained slowness.
        for (int pass = 0; pass < 5; pass++)
        {
            request = await Decode(request, 900);
            Assert.Equal(pass == 4, run.HasState);
        }

        Assert.Equal(CaptionEngineState.Slow, (await run.NextState()).State);
        Assert.True(run.RecentRealTimeFactor > 0.8);
        for (int pass = 0; pass < 2; pass++)
        {
            request = await Decode(request, 100);
            Assert.False(run.HasState);
        }

        request = await Decode(request, 100);
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
        Assert.True(run.RecentRealTimeFactor < 0.7);

        async Task<GatedTranscriber.Request> Decode(GatedTranscriber.Request pending, int elapsed)
        {
            run.Clock.Advance(elapsed);
            run.Append(new float[FrameSize]);
            pending.Complete("ordinary speech", "en");
            Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
            await run.Clock.AdvanceToNextTimerAsync();
            return await run.Decoder.NextAsync();
        }
    }

    [Fact]
    public async Task One_decode_of_five_seconds_behind_its_audio_raises_slow_at_once()
    {
        await using var run = new Run();
        run.Begin();
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
        run.Append(new float[5 * Rate]);
        var held = await run.Decoder.NextAsync();
        run.Clock.Advance(5_500);
        held.Complete("ordinary speech", "en");
        Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
        Assert.Equal(CaptionEngineState.Slow, (await run.NextState()).State);
    }

    [Fact]
    public async Task Dropped_and_failed_finals_do_not_keep_earlier_windows_reachable()
    {
        await using var run = new Run();
        run.Begin();
        run.Append(Loud(9_600));
        var held = await run.Decoder.NextAsync();
        // A stalled decoder: each 8 s window is committed, merged into the one queued final, and the 16 s budget sheds it.
        for (int second = 0; second < 180; second++)
        {
            run.Append(Loud(Rate));
        }

        Assert.True(run.DroppedFinalCount >= 5);
        Assert.InRange(run.PredecessorChainLength, 0, 1);

        held.AcknowledgeCancellation();
        var oldest = await run.Decoder.NextAsync();
        oldest.Fail(new InvalidOperationException("decoder failed"));
        var next = await run.Decoder.NextAsync();
        Assert.Equal(0, run.PredecessorChainLength);
        next.Complete("recovered", "en");
        var caption = await run.NextCaption();
        Assert.Contains("recovered", caption is PartialUpdatedEvent partial ? partial.Tail : ((FinalizedEvent)caption).Text, StringComparison.Ordinal);
        Assert.Equal(0, run.PredecessorChainLength);
    }

    [Fact]
    public async Task Two_finals_in_a_row_over_ten_seconds_behind_live_raise_slow()
    {
        await using var run = new Run();
        run.Begin();
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
        run.Append(Loud(8 * Rate));
        var first = await run.Decoder.NextAsync();
        run.Append(Loud(12 * Rate));
        first.Complete("first window", "en");
        Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.False(run.HasState);

        var second = await run.Decoder.NextAsync();
        run.Append(Loud(11 * Rate));
        second.Complete("second window", "en");
        Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal(CaptionEngineState.Slow, (await run.NextState()).State);
    }

    [Fact]
    public async Task Brief_overruns_below_the_sustained_factor_never_raise_slow()
    {
        await using var run = new Run();
        run.Begin();
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
        run.Append(new float[9_600]);
        var request = await run.Decoder.NextAsync();
        for (int pass = 0; pass < 12; pass++)
        {
            run.Clock.Advance(pass % 2 == 0 ? 700 : 200);
            run.Append(new float[FrameSize]);
            request.Complete("ordinary speech", "en");
            Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
            await run.Clock.AdvanceToNextTimerAsync();
            request = await run.Decoder.NextAsync();
            Assert.False(run.HasState);
        }
    }

    [Fact]
    public async Task Window_that_outgrows_a_stalled_partial_is_committed_whole_and_the_stall_counts_as_slow()
    {
        await using var run = new Run();
        run.Begin();
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
        run.Append(Loud(9_600, 0.5f));
        var held = await run.Decoder.NextAsync();
        for (int second = 1; second <= 8; second++)
        {
            run.Clock.Advance(1_000);
            var audio = Loud(Rate, second / 100f + 0.1f);
            if (second == 7)
            {
                audio.AsSpan(8_000, 5 * FrameSize).Fill(0.001f);
            }

            run.Append(audio);
        }

        // Reaching the 8 s bound cancels the stale partial and commits up to the pause near 6.5 s; nothing is discarded.
        await held.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        held.AcknowledgeCancellation();
        Assert.Equal(CaptionEngineState.Slow, (await run.NextState()).State);
        var final = await run.Decoder.NextAsync();
        int cut = 9_600 + 6 * Rate + 8_000 + 4 * FrameSize;
        Assert.Equal(cut, final.Samples.Length);
        Assert.Equal(0.5f, final.Samples.Span[0]);
        Assert.Equal(0.11f, final.Samples.Span[9_600]);
        final.Complete("every word of eight seconds", "en");
        var committed = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal(TimeSpan.FromTicks(cut * TimeSpan.TicksPerSecond / Rate), committed.End);

        var live = await run.Decoder.NextAsync();
        Assert.Equal(9_600 + 8 * Rate - cut, live.Samples.Length);
        Assert.Equal(0.18f, live.Samples.Span[^1]);
        Assert.Equal("every word of eight seconds", live.Options.Prompt);
        Assert.Equal(0, run.DroppedFinalCount);
        Assert.False(run.Decoder.Overlapped);
    }

    [Fact]
    public async Task Finals_that_end_while_the_decoder_is_busy_merge_into_one_queued_final()
    {
        await using var run = new Run();
        var oneSecond = new float[Rate];
        run.Begin(1);
        run.Append(oneSecond.AsMemory(0, FrameSize));
        run.End();
        var held = await run.Decoder.NextAsync();
        for (int id = 2; id <= 12; id++)
        {
            run.Begin(id);
            run.Clock.Advance(1_000);
            run.Append(oneSecond);
            run.End();
        }

        Assert.Equal(0, run.DroppedFinalCount);
        held.Complete("old in flight", "en");
        Assert.Equal(1, Assert.IsType<FinalizedEvent>(await run.NextCaption()).SegmentId);

        // One decode for all eleven: no backlog can drain as a burst of finals when speech pauses.
        var merged = await run.Decoder.NextAsync();
        Assert.Equal(11 * Rate, merged.Samples.Length);
        merged.Complete("queued speech", "en");
        var final = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal(2, final.SegmentId);
        Assert.Equal(SampleTime(FrameSize + (11 * Rate)), final.End);
        Assert.Equal(2, run.Decoder.CallCount);
    }

    [Theory]
    [InlineData("no no no")]
    [InlineData("no no no, please")]
    public async Task Genuine_repeat_after_a_pause_is_kept(string utterance)
    {
        await using var run = new Run();
        var audio = new float[FrameSize];
        Array.Fill(audio, 0.25f);
        for (int id = 1; id <= 3; id++)
        {
            run.Clock.Advance(60_000);
            run.Begin(id);
            run.Append(audio);
            run.End();
            var request = await run.Decoder.NextAsync();
            Assert.Null(request.Options.Prompt);
            request.Complete(id == 3 ? "following speech" : utterance, "en");
        }

        for (int id = 1; id <= 3; id++)
        {
            var final = Assert.IsType<FinalizedEvent>(await run.NextCaption());
            Assert.Equal(id, final.SegmentId);
            Assert.Equal(id == 3 ? "following speech" : utterance, final.Text);
        }
    }

    [Theory]
    [InlineData(0.001f, false)]
    [InlineData(0.20f, true)]
    public async Task Stock_phrase_is_filtered_only_near_the_noise_floor(float sample, bool kept)
    {
        await using var run = new Run();
        run.Begin();
        run.Append(Enumerable.Repeat(sample, FrameSize).ToArray());
        run.End();
        (await run.Decoder.NextAsync()).Complete("thank you for watching", "en");
        run.Begin(2);
        run.Append(new float[FrameSize]);
        run.End();
        (await run.Decoder.NextAsync()).Complete("real words", "en");

        var observed = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal(kept ? "thank you for watching" : "real words", observed.Text);
        if (kept)
        {
            Assert.Equal("real words", Assert.IsType<FinalizedEvent>(await run.NextCaption()).Text);
        }
    }

    [Fact]
    public async Task Empty_speech_does_not_call_the_decoder()
    {
        await using var run = new Run();
        run.Begin();
        run.End();
        run.Begin(2);
        run.Append(new float[FrameSize]);
        run.End();
        var request = await run.Decoder.NextAsync();
        Assert.Equal(FrameSize, request.Samples.Length);
        request.Complete("real words", "en");
        Assert.Equal(2, Assert.IsType<FinalizedEvent>(await run.NextCaption()).SegmentId);
    }

    [Fact]
    public async Task Two_hours_of_stalled_continuous_speech_keep_bounded_audio_without_per_frame_allocations()
    {
        const int frames = 2 * 60 * 60 * 50;
        var clock = new ManualTimeProvider();
        using var decoder = new GatedTranscriber();
        await using var engine = new CaptionEngine(decoder, clock);
        var frame = new float[FrameSize];
        Array.Fill(frame, 0.25f);
        int cursor = 0;
        try
        {
            engine.Start();
            engine.Feed(new SpeechStartedEvent(1, 0, TimeSpan.Zero));
            engine.Feed(new SpeechChunkEvent(1, 0, TimeSpan.Zero, new float[9_600]));
            cursor += 9_600;
            var held = await decoder.NextAsync();
            Feed(60 * 50);
            long beforeHeap = GC.GetTotalMemory(forceFullCollection: true);
            long beforeAllocation = GC.GetAllocatedBytesForCurrentThread();
            Feed(frames);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAllocation;
            long growth = GC.GetTotalMemory(forceFullCollection: true) - beforeHeap;
            output.WriteLine($"Stalled feed allocated {allocated:N0} bytes for {frames:N0} frames; retained heap delta {growth:N0} bytes; " +
                $"{engine.DroppedFinalCount} finals shed.");
            Assert.True(allocated < 1_500_000, $"Feed allocated {allocated:N0} bytes.");
            Assert.True(growth < 2_000_000, $"Live heap grew by {growth:N0} bytes.");
            Assert.Equal(1, decoder.CallCount);
            // Only a decoder that never returns sheds audio, and then in whole committed windows.
            Assert.InRange(engine.DroppedFinalCount, frames / 50 / 20, frames / 50 / 10);

            held.Complete("stale", "en");
            var oldest = await decoder.NextAsync();
            Assert.InRange(oldest.Samples.Length, 7 * 16_000, new CaptionEngineOptions().MaxQueuedFinalSamples);
            Assert.Null(oldest.Options.Prompt);
            oldest.Complete("kept speech", "en");
        }
        finally
        {
            decoder.ReleaseAll();
        }

        await engine.StopAsync();
        Assert.Equal(0, clock.ActiveTimers);

        void Feed(int count)
        {
            for (int i = 0; i < count; i++)
            {
                engine.Feed(new SpeechChunkEvent(1, cursor, SampleTime(cursor), frame));
                cursor += FrameSize;
            }

            clock.Advance(TimeSpan.FromMilliseconds(count * 20));
        }
    }

    [Fact]
    public async Task Twenty_minutes_of_live_continuous_speech_leave_bounded_heap_and_no_idle_timer()
    {
        var script = new StreamingSimulation.Script(97, TimeSpan.FromMinutes(20));
        await using var run = new StreamingSimulation(script, 0.1, TimeSpan.FromMilliseconds(30), record: false);
        // Warm-up fills the shared array pool with the window sizes in use; after that nothing should accumulate.
        await run.PlayFramesAsync(2 * 60 * 50);
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        long allocationBaseline = GC.GetTotalAllocatedBytes(precise: true);

        await run.PlayAsync();

        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocationBaseline;
        long growth = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        output.WriteLine($"Live speech: {run.FinalCount:N0} finals, {run.Decoder.Calls:N0} decodes; allocated {allocated:N0} bytes; " +
            $"retained heap delta {growth:N0} bytes.");
        Assert.True(run.FinalCount >= 120);
        Assert.Equal(0, run.Engine.DroppedFinalCount);
        Assert.True(growth < 2_000_000, $"Live heap grew by {growth:N0} bytes.");
        Assert.True(allocated < 200_000_000, $"Twenty minutes allocated {allocated:N0} bytes.");
        await run.Engine.StopAsync();
        Assert.Equal(0, run.Clock.ActiveTimers);
    }

    private static float[] Loud(int count, float level = 0.25f)
    {
        var samples = new float[count];
        Array.Fill(samples, level);
        return samples;
    }

    private static TimeSpan SampleTime(int samples) => TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / Rate);

    private sealed class Run : IAsyncDisposable
    {
        private readonly Channel<object> captions = Channel.CreateUnbounded<object>();
        private readonly Channel<CaptionEngineStateChange> states = Channel.CreateUnbounded<CaptionEngineStateChange>();
        private readonly CaptionEngine engine;
        private int cursor;
        private int start;
        private int id;

        public Run(CaptionEngineOptions? options = null)
        {
            engine = new CaptionEngine(Decoder, Clock, engineOptions: options);
            engine.PartialUpdated += value => captions.Writer.TryWrite(value);
            engine.Finalized += value => captions.Writer.TryWrite(value);
            engine.StateChanged += value => states.Writer.TryWrite(value);
            engine.Start();
        }

        public EngineTimeProvider Clock { get; } = new();
        public GatedTranscriber Decoder { get; } = new();
        public long DroppedFinalCount => engine.DroppedFinalCount;
        public double RecentRealTimeFactor => engine.RecentRealTimeFactor;
        public int PredecessorChainLength => engine.PredecessorChainLength;
        public bool HasState => states.Reader.TryPeek(out _);

        public void Begin(int nextId = 1)
        {
            id = nextId;
            start = cursor;
            engine.Feed(new SpeechStartedEvent(id, start, SampleTime(start)));
        }

        public void Append(ReadOnlyMemory<float> audio)
        {
            engine.Feed(new SpeechChunkEvent(id, cursor, SampleTime(cursor), audio));
            cursor += audio.Length;
        }

        public void End() => engine.Feed(new SpeechEndedEvent(id, start, cursor, SampleTime(start), SampleTime(cursor), false));
        public Task StopAsync() => engine.StopAsync();
        public Task<object> NextCaption() => EngineTimeProvider.ReadAsync(captions.Reader);
        public Task<CaptionEngineStateChange> NextState() => EngineTimeProvider.ReadAsync(states.Reader);

        public async ValueTask DisposeAsync()
        {
            Decoder.ReleaseAll();
            await engine.DisposeAsync();
            Decoder.Dispose();
        }
    }
}
