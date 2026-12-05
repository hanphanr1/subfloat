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

    [Fact]
    public async Task Forty_seconds_of_random_words_and_decode_latencies_preserve_every_word()
    {
        var random = new Random(94721);
        var samples = new float[40 * Rate];
        var words = new List<string>();
        for (int frame = 0; frame < 40 * 50; frame++)
        {
            // A trough closes each scripted second. Words begin on other frames.
            if (frame % 50 == 49)
            {
                continue;
            }

            samples.AsSpan(frame * FrameSize, FrameSize).Fill(0.25f);
            if (frame % 50 == 0 || random.Next(18) == 0)
            {
                words.Add($"word{random.Next(100, 999)}");
                samples[frame * FrameSize] = words.Count;
            }
        }

        await using var run = new Run();
        run.Begin();
        var finals = new List<FinalizedEvent>();
        string? prompt = null;
        for (int second = 0; second < 40; second++)
        {
            run.Clock.Advance(1_000);
            run.Append(samples.AsMemory(second * Rate, Rate));
            var request = await run.Decoder.NextAsync();
            Assert.Equal(prompt, request.Options.Prompt);
            Complete(request);
            object caption = await run.NextCaption();
            if (caption is FinalizedEvent cut)
            {
                finals.Add(cut);
                prompt = cut.Text;
                var continuation = await run.Decoder.NextAsync();
                Assert.Equal(prompt, continuation.Options.Prompt);
                Complete(continuation);
                var partial = Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
                Assert.NotEqual(cut.SegmentId, partial.SegmentId);
            }
        }

        run.End();
        Complete(await run.Decoder.NextAsync());
        finals.Add(Assert.IsType<FinalizedEvent>(await run.NextCaption()));

        Assert.True(finals.Count >= 4, $"Expected several cuts, got {finals.Count} final(s).");
        Assert.Equal(words, finals.SelectMany(final => final.Text.Split(' ')));
        Assert.Equal(finals.Count, finals.Select(final => final.SegmentId).Distinct().Count());
        Assert.All(finals.Zip(finals.Skip(1)), pair => Assert.Equal(pair.First.End, pair.Second.Start));
        Assert.False(run.Decoder.Overlapped);

        void Complete(GatedTranscriber.Request request)
        {
            var heard = new List<string>();
            foreach (float sample in request.Samples.Span)
            {
                if (sample >= 1)
                {
                    heard.Add(words[(int)sample - 1]);
                }
            }

            run.Clock.Advance(random.Next(1, 201));
            request.Complete(string.Join(' ', heard), "en");
        }
    }

    [Fact]
    public async Task Time_cut_uses_quietest_frame_and_carries_prompt_and_uncommitted_audio()
    {
        await using var run = new Run();
        run.Begin();
        var audio = new float[Rate];
        Array.Fill(audio, 0.25f);
        for (int second = 1; second <= 12; second++)
        {
            if (second == 11)
            {
                audio.AsSpan(Rate - FrameSize, FrameSize).Clear();
            }
            else if (second == 12)
            {
                audio.AsSpan(Rate - FrameSize, FrameSize).Fill(0.25f);
            }

            run.Clock.Advance(1_000);
            run.Append(audio);
            var request = await run.Decoder.NextAsync();
            request.Complete(second == 12 ? "quiet edge next" : "quiet edge", "en");
            if (second < 12)
            {
                Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
            }
        }

        var cut = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal("quiet edge", cut.Text);
        Assert.Equal(TimeSpan.FromSeconds(11), cut.End);
        var continued = await run.Decoder.NextAsync();
        Assert.Equal("quiet edge", continued.Options.Prompt);
        Assert.Equal(Rate, continued.Samples.Length);
        continued.Complete("QUIÉT EDGE next", "en");
        var next = Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
        Assert.Equal("next", next.Tail);
        Assert.NotEqual(cut.SegmentId, next.SegmentId);
        run.End();
        (await run.Decoder.NextAsync()).Complete("QUIÉT EDGE next", "en");
        var final = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal("next", final.Text);
        Assert.Equal(cut.End, final.Start);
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

    [Fact]
    public async Task Sustained_realtime_overrun_raises_slow_and_next_fast_decode_recovers()
    {
        await using var run = new Run();
        run.Begin();
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
        run.Append(new float[9_600]);
        var request = await run.Decoder.NextAsync();

        for (int pass = 0; pass < 7; pass++)
        {
            run.Clock.Advance(900);
            run.Append(new float[FrameSize]);
            request.Complete("ordinary speech", "en");
            Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
            if (pass < 4)
            {
                Assert.False(run.HasState);
            }
            await run.Clock.AssertTimerAsync(180);
            run.Clock.Advance(180);
            request = await run.Decoder.NextAsync();
        }

        Assert.Equal(CaptionEngineState.Slow, (await run.NextState()).State);
        request.Complete("ordinary speech", "en");
        Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
        Assert.Equal(CaptionEngineState.Listening, (await run.NextState()).State);
    }

    [Fact]
    public async Task Six_seconds_of_backlog_force_finalises_and_keeps_the_newest_audio()
    {
        await using var run = new Run();
        run.Begin();
        run.Append(new float[9_600]);
        (await run.Decoder.NextAsync()).Complete("heard before the jump", "en");
        await run.NextCaption();
        run.Clock.Advance(500);
        run.Append(new float[FrameSize]);
        var stale = await run.Decoder.NextAsync();
        var frame = new float[FrameSize];
        for (int index = 1; index <= 301; index++)
        {
            run.Clock.Advance(20);
            frame.AsSpan().Fill(index);
            run.Append(frame);
        }

        await stale.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        stale.Complete("obsolete", "en");
        var forced = Assert.IsType<FinalizedEvent>(await run.NextCaption());
        Assert.Equal("heard before the jump", forced.Text);
        Assert.Equal(TimeSpan.FromMilliseconds(600), forced.End);
        var live = await run.Decoder.NextAsync();
        Assert.Equal(301f, live.Samples.Span[^1]);
        Assert.True(live.Samples.Span[0] >= 270);
        Assert.InRange(live.Samples.Length, 9_600, 10_240);
        live.Complete("now live", "en");
        Assert.NotEqual(forced.SegmentId, Assert.IsType<PartialUpdatedEvent>(await run.NextCaption()).SegmentId);
        Assert.False(run.Decoder.Overlapped);
    }

    [Fact]
    public async Task Queued_finals_older_than_six_seconds_yield_to_recent_audio()
    {
        await using var run = new Run();
        var oneSecond = new float[Rate];
        run.Begin(1);
        run.Append(oneSecond.AsMemory(0, FrameSize));
        // Hold the first final while the newer audio is submitted.
        run.End();
        var held = await run.Decoder.NextAsync();
        for (int id = 2; id <= 9; id++)
        {
            run.Begin(id);
            run.Clock.Advance(1_000);
            run.Append(oneSecond);
            run.End();
        }

        Assert.Equal(1, run.DroppedFinalCount);
        held.Complete("old in flight", "en");
        Assert.Equal(1, Assert.IsType<FinalizedEvent>(await run.NextCaption()).SegmentId);
        var next = await run.Decoder.NextAsync();
        next.Complete("next queued", "en");
        Assert.Equal(3, Assert.IsType<FinalizedEvent>(await run.NextCaption()).SegmentId);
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
    public async Task Two_hours_of_stalled_continuous_speech_reuse_audio_without_per_frame_allocations()
    {
        const int frames = 2 * 60 * 60 * 50;
        var clock = new ManualTimeProvider();
        using var decoder = new GatedTranscriber();
        await using var engine = new CaptionEngine(decoder, clock);
        try
        {
            engine.Start();
            engine.Feed(new SpeechStartedEvent(1, 0, TimeSpan.Zero));
            var frame = new float[FrameSize];
            Array.Fill(frame, 0.25f);
            int cursor = 0;
            engine.Feed(new SpeechChunkEvent(1, 0, TimeSpan.Zero, new float[9_600]));
            cursor += 9_600;
            var held = await decoder.NextAsync();
            Feed(2_000);
            long beforeHeap = GC.GetTotalMemory(forceFullCollection: true);
            long beforeAllocation = GC.GetAllocatedBytesForCurrentThread();
            Feed(frames);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAllocation;
            long growth = GC.GetTotalMemory(forceFullCollection: true) - beforeHeap;
            output.WriteLine($"Stalled feed allocated {allocated:N0} bytes for {frames:N0} frames; retained heap delta {growth:N0} bytes.");
            Assert.True(allocated < 1_500_000, $"Feed allocated {allocated:N0} bytes.");
            Assert.True(growth < 2_000_000, $"Live heap grew by {growth:N0} bytes.");
            Assert.Equal(1, decoder.CallCount);

            held.Complete("stale", "en");
            var live = await decoder.NextAsync();
            Assert.Equal(0.25f, live.Samples.Span[^1]);
            Assert.InRange(live.Samples.Length, 9_600, 105_600);
            live.Complete("live speech", "en");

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
        finally
        {
            decoder.ReleaseAll();
        }

        await engine.StopAsync();
        Assert.Equal(0, clock.ActiveTimers);
    }

    [Fact]
    public async Task Two_hours_of_live_continuous_speech_leave_bounded_heap_and_no_idle_timer()
    {
        await using var run = new Run();
        run.Begin();
        var speech = new float[Rate];
        speech.AsSpan().Fill(0.125f);
        speech.AsSpan(Rate - FrameSize).Clear();
        int finals = 0;
        await Play(24);
        long baseline = GC.GetTotalMemory(forceFullCollection: true);
        long allocationBaseline = GC.GetTotalAllocatedBytes(precise: true);
        await Play(2 * 60 * 60);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - allocationBaseline;
        long growth = GC.GetTotalMemory(forceFullCollection: true) - baseline;
        output.WriteLine($"Live speech: {finals:N0} internal finals; allocated {allocated:N0} bytes; retained heap delta {growth:N0} bytes.");
        Assert.True(finals >= 600);
        Assert.True(allocated < 100_000_000, $"Decodes allocated {allocated:N0} bytes.");
        Assert.True(growth < 2_000_000, $"Live heap grew by {growth:N0} bytes.");
        await run.StopAsync();
        Assert.Equal(0, run.Clock.ActiveTimers);

        async Task Play(int seconds)
        {
            for (int i = 0; i < seconds; i++)
            {
                run.Clock.Advance(1_000);
                run.Append(speech);
                var decode = await run.Decoder.NextAsync();
                string text = $"caption{finals} spoken";
                decode.Complete(text, "en");
                if (await run.NextCaption() is FinalizedEvent)
                {
                    finals++;
                    (await run.Decoder.NextAsync()).Complete($"caption{finals} spoken", "en");
                    Assert.IsType<PartialUpdatedEvent>(await run.NextCaption());
                }
            }
        }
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
