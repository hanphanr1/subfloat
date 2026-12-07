using System.Collections.Concurrent;
using System.Threading.Channels;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Transcription;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Engine;

[Collection(nameof(CaptionEngineResourceCollection))]
public sealed class CaptionEngineTests(ITestOutputHelper output)
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task First_partial_starts_at_600_ms_of_audio_and_arrives_after_a_200_ms_decode()
    {
        var clock = new EngineTimeProvider();
        var fake = new FakeTranscriber(clock, count => new(new($"samples {count}", "vi"), Ms(200)));
        await using var fixture = new Fixture(fake, clock);

        fixture.Start(1);
        fixture.Chunk(1, 0, 9_599);
        clock.Advance(599);
        Assert.Empty(fake.Calls);

        fixture.Chunk(1, 9_599, 1);
        await clock.AssertTimerAsync(200);
        Assert.Equal(Ms(599).Ticks, Assert.Single(fake.Calls).StartTimestamp);

        clock.Advance(199);
        Assert.False(fixture.Partials.Reader.TryPeek(out _));
        clock.Advance(1);
        var (partial, timestamp) = await fixture.NextPartialAsync();
        Assert.Equal(Ms(799).Ticks, timestamp);
        Assert.Equal(timestamp, Assert.Single(fake.Calls).EndTimestamp);
        Assert.Equal("samples 9600", partial.Tail);
        Assert.Equal(1, fake.MaxConcurrentCalls);
    }

    [Theory]
    [InlineData(200, 1_000)]
    [InlineData(600, 1_000)]
    [InlineData(900, 1_170)]
    public async Task Slow_decodes_skip_snapshots_and_use_the_newest_audio_at_the_next_step(
        int decodeMs, int stepMs)
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        var first = await decoder.NextAsync();
        fixture.Clock.Advance(decodeMs);
        fixture.Chunk(1, 9_600, 320);
        fixture.Chunk(1, 9_920, 320);
        fixture.Chunk(1, 10_240, 320);
        Assert.Equal(9_600, first.Samples.Length);
        first.Complete("xin chào");
        await fixture.NextPartialAsync();

        await fixture.Clock.AssertTimerAsync(stepMs - decodeMs);
        fixture.Clock.Advance(stepMs - decodeMs - 1);
        Assert.Equal(1, decoder.CallCount);
        fixture.Clock.Advance(1);
        var second = await decoder.NextAsync();
        Assert.Equal(Ms(stepMs).Ticks, fixture.Clock.GetTimestamp());
        Assert.Equal(10_560, second.Samples.Length);

        second.Complete("xin bạn");
        var (partial, _) = await fixture.NextPartialAsync();
        Assert.Equal("xin", partial.Committed);
        Assert.Equal("bạn", partial.Tail);
        fixture.End(1, 0, 10_560);
        (await decoder.NextAsync()).Complete("xin bạn");
        await fixture.NextFinalAsync();

        Assert.Equal(3, decoder.CallCount);
        Assert.False(decoder.Overlapped);
    }

    [Fact]
    public async Task Ending_waits_for_a_cancelled_partial_before_decoding_all_copied_audio_once()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1, 320);
        var reusedChunk = new float[9_600];
        reusedChunk[0] = 0.25f;
        fixture.Engine.Feed(new SpeechChunkEvent(1, 320, Ms(20), reusedChunk));
        var partial = await decoder.NextAsync();
        reusedChunk[0] = -1;
        fixture.Chunk(1, 9_920, 320, 0.75f);
        fixture.End(1, 320, 10_240);
        fixture.End(1, 320, 10_240);

        await partial.Cancelled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(1, decoder.CallCount);
        // A native decoder could finish successfully after receiving the cancellation request.
        partial.Complete("stale partial");

        var final = await decoder.NextAsync();
        Assert.Equal(9_920, final.Samples.Length);
        Assert.Equal(0.25f, final.Samples.Span[0]);
        Assert.Equal(0.75f, final.Samples.Span[^1]);
        final.Complete("whole segment", "en");

        Assert.Equal(new FinalizedEvent(1, "whole segment", Ms(20), Ms(640), "en"),
            await fixture.NextFinalAsync());
        Assert.Equal([(1, "final")], fixture.CaptionOrder.ToArray());
        Assert.Equal(2, decoder.CallCount);
        Assert.False(decoder.Overlapped);
    }

    [Fact]
    public async Task Old_final_can_finish_after_new_speech_begins_and_precedes_its_partials()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        (await decoder.NextAsync()).Complete("we saw rain", "en");
        await fixture.NextPartialAsync();
        fixture.Chunk(1, 9_600, 320);
        await fixture.Clock.AssertTimerAsync(1_000);
        fixture.Clock.Advance(1_000);
        (await decoder.NextAsync()).Complete("we saw snow", "en");
        var (second, _) = await fixture.NextPartialAsync();
        Assert.Equal("we saw", second.Committed);

        fixture.End(1, 0, 9_920);
        var oldFinal = await decoder.NextAsync();
        fixture.Start(2, 9_920);
        fixture.Chunk(2, 9_920, 9_600);
        oldFinal.Complete("it was sunny", "en");
        Assert.Equal("it was sunny", (await fixture.NextFinalAsync()).Text);

        (await decoder.NextAsync()).Complete("new speech", "en");
        var (next, _) = await fixture.NextPartialAsync();
        Assert.Equal(2, next.SegmentId);
        Assert.Empty(next.Committed);
        fixture.End(2, 9_920, 19_520);
        (await decoder.NextAsync()).Complete("new speech", "en");
        await fixture.NextFinalAsync();

        Assert.Equal([(1, "partial"), (1, "partial"), (1, "final"), (2, "partial"), (2, "final")],
            fixture.CaptionOrder.ToArray());
    }

    [Fact]
    public async Task Replacing_unended_speech_suppresses_its_inflight_partial()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        var obsolete = await decoder.NextAsync();
        fixture.Start(2, 9_600);
        fixture.Chunk(2, 9_600, 9_600);
        await obsolete.Cancelled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        obsolete.Complete("old speech");
        (await decoder.NextAsync()).Complete("new speech");

        Assert.Equal(2, (await fixture.NextPartialAsync()).Event.SegmentId);
        Assert.Equal([(2, "partial")], fixture.CaptionOrder.ToArray());
        Assert.False(decoder.Overlapped);
    }

    [Theory]
    [InlineData("ja", "vi", "ja")]
    [InlineData(null, "vi", "vi")]
    public async Task Detected_or_configured_language_flows_to_partial_and_final(
        string? detected, string configured, string expected)
    {
        var clock = new EngineTimeProvider();
        var fake = new FakeTranscriber(clock, _ => new(new("今日", detected), TimeSpan.Zero));
        await using var fixture = new Fixture(fake, clock, new(configured));
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        Assert.Equal(expected, (await fixture.NextPartialAsync()).Event.Language);
        fixture.End(1, 0, 9_600);
        Assert.Equal(expected, (await fixture.NextFinalAsync()).Language);
        Assert.All(fake.Calls, call => Assert.Equal(configured, call.Options.Language));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Decoder_error_reports_exception_and_next_segment_recovers(bool failFinal)
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        fixture.Start(1);
        fixture.Chunk(1, 0, failFinal ? 320 : 9_600);
        if (failFinal)
        {
            fixture.End(1, 0, 320);
        }

        var error = new InvalidOperationException("decoder failed");
        (await decoder.NextAsync()).Fail(error);
        var change = await fixture.NextStateAsync();
        Assert.Equal(CaptionEngineState.Error, change.State);
        Assert.Equal(1, change.SegmentId);
        Assert.Same(error, change.Error);

        fixture.Start(2, 9_600);
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        fixture.Chunk(2, 9_600, 320);
        fixture.End(2, 9_600, 9_920);
        (await decoder.NextAsync()).Complete("recovered");
        Assert.Equal(2, (await fixture.NextFinalAsync()).SegmentId);
        Assert.Equal([(2, "final")], fixture.CaptionOrder.ToArray());
    }

    [Fact]
    public async Task Fault_while_cancelling_an_ending_partial_reports_error_and_preserves_the_next_segment()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        await fixture.NextStateAsync();
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        var partial = await decoder.NextAsync();
        fixture.End(1, 0, 9_600);
        await partial.Cancelled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        fixture.Start(2, 9_600);
        fixture.Chunk(2, 9_600, 320);
        fixture.End(2, 9_600, 9_920);
        var error = new InvalidOperationException("decoder failed during cancellation");
        partial.Fail(error);

        var next = await decoder.NextAsync();
        Assert.Equal(320, next.Samples.Length);
        Assert.Equal(new CaptionEngineStateChange(CaptionEngineState.Error, 1, error), await fixture.NextStateAsync());
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        next.Complete("recovered");
        Assert.Equal(2, (await fixture.NextFinalAsync()).SegmentId);
        Assert.Equal([(2, "final")], fixture.CaptionOrder.ToArray());
    }

    [Fact]
    public async Task Stop_cancels_and_drains_a_decode_before_restarted_input_is_processed()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        var old = await decoder.NextAsync();

        var stop = fixture.Engine.StopAsync();
        await old.Cancelled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.False(stop.IsCompleted);
        fixture.Engine.Start();
        fixture.Start(1);
        fixture.Chunk(1, 0, 320);
        fixture.End(1, 0, 320);
        Assert.Equal(1, decoder.CallCount);
        old.AcknowledgeCancellation();
        await stop.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        (await decoder.NextAsync()).Complete("restarted");
        Assert.Equal("restarted", (await fixture.NextFinalAsync()).Text);
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        Assert.Equal(CaptionEngineState.Stopped, (await fixture.NextStateAsync()).State);
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        Assert.False(decoder.Overlapped);
    }

    [Fact]
    public async Task Throwing_subscribers_are_isolated_and_a_handler_can_stop_from_another_thread()
    {
        var clock = new EngineTimeProvider();
        var decoder = new FakeTranscriber(clock, _ => new(new("text"), TimeSpan.Zero));
        await using var engine = new CaptionEngine(decoder, clock);
        var observed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.PartialUpdated += _ => throw new InvalidOperationException("subscriber failed");
        engine.PartialUpdated += _ => StopFromHandler(engine, observed);
        engine.Start();
        engine.Feed(new SpeechStartedEvent(1, 0, TimeSpan.Zero));
        engine.Feed(new SpeechChunkEvent(1, 0, TimeSpan.Zero, new float[9_600]));
        await observed.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.Single(decoder.Calls);
    }

    [Fact]
    public async Task Segmenter_events_produce_a_final_with_vad_sample_timestamps()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        var segmenter = new SpeechSegmenter();
        segmenter.SpeechStarted += fixture.Engine.Feed;
        segmenter.SpeechChunk += fixture.Engine.Feed;
        segmenter.SpeechEnded += fixture.Engine.Feed;
        var voice = Enumerable.Repeat(0.25f, 320).ToArray();
        segmenter.ProcessFrame(new float[320]);
        for (int i = 0; i < 3; i++)
        {
            segmenter.ProcessFrame(voice);
        }

        segmenter.Flush();
        var final = await decoder.NextAsync();
        Assert.Equal(1_280, final.Samples.Length);
        Assert.Equal(0, final.Samples.Span[0]);
        Assert.Equal(0.25f, final.Samples.Span[^1]);
        final.Complete("hello", "en");
        Assert.Equal(new FinalizedEvent(1, "hello", TimeSpan.Zero, Ms(80), "en"), await fixture.NextFinalAsync());
        Assert.Equal(1, decoder.CallCount);
    }

    [Fact]
    public async Task Oversize_segment_is_released_and_the_next_segment_is_decoded_whole()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder, vad: new() { MaxSegmentMs = 1_000 });
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        fixture.Start(1);
        fixture.Chunk(1, 0, 27_201);
        var state = await fixture.NextStateAsync();
        Assert.Equal(CaptionEngineState.Error, state.State);
        Assert.Equal(1, state.SegmentId);
        fixture.End(1, 0, 27_201);

        fixture.Start(2, 27_201);
        fixture.Chunk(2, 27_201, 320);
        fixture.End(2, 27_201, 27_521);
        var decode = await decoder.NextAsync();
        Assert.Equal(320, decode.Samples.Length);
        decode.Complete("next");
        Assert.Equal(2, (await fixture.NextFinalAsync()).SegmentId);
        Assert.Equal(1, decoder.CallCount);
    }

    [Fact]
    public async Task Real_threads_can_feed_stop_and_dispose_while_a_decoder_is_held()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        var held = await decoder.NextAsync();

        const int threadCount = 8;
        using var phase = new Barrier(threadCount);
        var workers = new Task[threadCount];
        var drains = new ConcurrentQueue<Task>();
        for (int index = 0; index < threadCount; index++)
        {
            int lane = index;
            workers[index] = RunOnThread(() =>
            {
                Rendezvous(phase);
                for (int operation = 0; operation < 250; operation++)
                {
                    int id = 2 + (lane * 250) + operation;
                    fixture.Start(id);
                    fixture.Chunk(id, 0, 1);
                    fixture.End(id, 0, 1);
                }

                Rendezvous(phase);
                if (lane < 4)
                {
                    drains.Enqueue(fixture.Engine.StopAsync());
                }
                else if (lane < 7)
                {
                    drains.Enqueue(fixture.Engine.DisposeAsync().AsTask());
                }

                for (int operation = 0; operation < 250; operation++)
                {
                    fixture.Engine.Start();
                    fixture.Chunk(1, 9_600, 0);
                    fixture.End(1, 0, 9_600);
                }
            });
        }

        await Task.WhenAll(workers).WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        await held.Cancelled.Task.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        Assert.Equal(7, drains.Count);
        Assert.All(drains, drain => Assert.False(drain.IsCompleted));
        Assert.Equal(1, decoder.CallCount);
        held.AcknowledgeCancellation();
        await Task.WhenAll(drains).WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        Assert.Empty(fixture.CaptionOrder);
        Assert.False(decoder.Overlapped);
        Assert.Equal(1, decoder.CallCount);
    }

    [Theory]
    [InlineData(24_000, 10)]
    [InlineData(240_000, 1)]
    public async Task Stalled_decoder_keeps_one_merged_final_within_the_sample_budget(
        int samplesPerSegment, int survivors)
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        (await decoder.NextAsync()).Complete("first partial");
        await fixture.NextPartialAsync();
        fixture.End(1, 0, 9_600);
        var held = await decoder.NextAsync();

        var samples = new float[samplesPerSegment];
        FeedFinals(2, 22);
        long warmHeap = GC.GetTotalMemory(forceFullCollection: true);
        long before = GC.GetAllocatedBytesForCurrentThread();
        FeedFinals(22, 102);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        long growth = GC.GetTotalMemory(forceFullCollection: true) - warmHeap;
        output.WriteLine($"{samplesPerSegment} samples per segment, live heap growth after warm-up: {growth:N0} bytes");
        output.WriteLine($"80 overflow feeds allocated {allocated:N0} bytes");
        Assert.Equal(2, decoder.CallCount);

        // Finals that end while the decoder is busy merge into the one queued final; past the 16 s budget the
        // merged final is shed whole and counted once.
        int budget = new CaptionEngineOptions().MaxQueuedFinalSamples;
        Assert.InRange(fixture.Engine.QueuedFinalSamples, samplesPerSegment, budget);
        Assert.Equal((100 / survivors) - 1, fixture.Engine.DroppedFinalCount);

        held.Complete("first final");
        Assert.Equal(1, (await fixture.NextFinalAsync()).SegmentId);
        int firstSurvivor = 102 - survivors;
        var merged = await decoder.NextAsync();
        Assert.Equal(samples.Length * survivors, merged.Samples.Length);
        Assert.Equal(firstSurvivor, merged.Samples.Span[0]);
        Assert.Equal(101, merged.Samples.Span[samples.Length * (survivors - 1)]);
        merged.Complete("survived");
        Assert.Equal(firstSurvivor, (await fixture.NextFinalAsync()).SegmentId);

        fixture.Start(102);
        fixture.Chunk(102, 0, 9_600);
        (await decoder.NextAsync()).Complete("last partial");
        Assert.Equal(102, (await fixture.NextPartialAsync()).Event.SegmentId);
        fixture.End(102, 0, 9_600);
        (await decoder.NextAsync()).Complete("last final");
        Assert.Equal(102, (await fixture.NextFinalAsync()).SegmentId);
        Assert.Equal([(1, "partial"), (1, "final"), (firstSurvivor, "final"), (102, "partial"), (102, "final")],
            fixture.CaptionOrder.ToArray());
        Assert.False(decoder.Overlapped);
        Assert.True(growth < 2 * 1024 * 1024, $"Stalled queue retained {growth:N0} additional managed bytes.");
        // The feed would allocate tens of MiB here if evictions did not return their arrays for reuse.
        Assert.True(allocated < 2 * 1024 * 1024, $"Overflow feeds allocated {allocated:N0} bytes.");

        void FeedFinals(int start, int end)
        {
            for (int id = start; id < end; id++)
            {
                samples[0] = id;
                fixture.Start(id);
                fixture.Engine.Feed(new SpeechChunkEvent(id, 0, TimeSpan.Zero, samples));
                fixture.End(id, 0, samples.Length);
            }
        }
    }

    [Fact]
    public async Task Custom_sample_budget_keeps_the_newest_finals_that_fit()
    {
        using var decoder = new GatedTranscriber();
        var options = new CaptionEngineOptions { MaxQueuedFinalSegments = 3, MaxQueuedFinalSamples = 800 };
        await using var fixture = new Fixture(decoder, engineOptions: options);
        FeedFinal(1, 320);
        var held = await decoder.NextAsync();

        FeedFinal(2, 400);
        FeedFinal(3, 320);
        FeedFinal(4, 480);
        FeedFinal(5, 801);
        Assert.Equal(2, fixture.Engine.DroppedFinalCount);

        held.Complete("in flight");
        Assert.Equal(1, (await fixture.NextFinalAsync()).SegmentId);
        foreach (int id in new[] { 3, 4 })
        {
            var request = await decoder.NextAsync();
            Assert.Equal(id, request.Samples.Span[0]);
            request.Complete("queued");
            Assert.Equal(id, (await fixture.NextFinalAsync()).SegmentId);
        }

        await fixture.Engine.StopAsync();
        fixture.Engine.Start();
        FeedFinal(6, 320);
        var restarted = await decoder.NextAsync();
        Assert.Equal(6f, restarted.Samples.Span[0]);
        restarted.Complete("restarted");
        Assert.Equal(6, (await fixture.NextFinalAsync()).SegmentId);
        Assert.Equal(2, fixture.Engine.DroppedFinalCount);

        void FeedFinal(int id, int count)
        {
            fixture.Start(id);
            fixture.Chunk(id, 0, count, id);
            fixture.End(id, 0, count);
        }
    }

    [Fact]
    public async Task State_backlog_coalesces_lifecycle_changes_and_keeps_the_latest_error()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        fixture.Start(1);
        fixture.Chunk(1, 0, 320);
        fixture.End(1, 0, 320);
        var held = await decoder.NextAsync();
        for (int id = 2; id <= 101; id++)
        {
            _ = fixture.Engine.StopAsync();
            fixture.Engine.Start();
            fixture.Start(id);
            fixture.End(id, 0, 1);
        }

        fixture.Start(102);
        fixture.Chunk(102, 0, 320);
        fixture.End(102, 0, 320);
        held.AcknowledgeCancellation();
        (await decoder.NextAsync()).Complete("recovered");
        Assert.Equal(102, (await fixture.NextFinalAsync()).SegmentId);
        Assert.Equal(CaptionEngineState.Stopped, (await fixture.NextStateAsync()).State);
        var error = await fixture.NextStateAsync();
        Assert.Equal(CaptionEngineState.Error, error.State);
        Assert.Equal(101, error.SegmentId);
        Assert.Equal(CaptionEngineState.Listening, (await fixture.NextStateAsync()).State);
        Assert.False(fixture.HasPendingState);
    }

    [Fact]
    public async Task Inflight_snapshot_survives_growth_overflow_and_stop_until_decoder_releases_it()
    {
        using var decoder = new GatedTranscriber();
        await using var fixture = new Fixture(decoder);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600, 0.25f);
        var held = await decoder.NextAsync();

        fixture.Chunk(1, 9_600, 38_400, 0.5f);
        fixture.End(1, 0, 48_000);
        for (int id = 2; id <= 12; id++)
        {
            fixture.Start(id);
            fixture.Chunk(id, 0, 9_600, id);
            fixture.End(id, 0, 9_600);
        }

        var drain = fixture.Engine.StopAsync();
        fixture.Engine.Start();
        fixture.Start(13);
        fixture.Chunk(13, 0, 9_600, 13);
        Assert.False(drain.IsCompleted);
        foreach (float sample in held.Samples.Span)
        {
            Assert.Equal(0.25f, sample);
        }

        held.AcknowledgeCancellation();
        await drain.WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        var restarted = await decoder.NextAsync();
        Assert.Equal(13f, restarted.Samples.Span[0]);
        restarted.Complete("restarted");
        Assert.Equal(13, (await fixture.NextPartialAsync()).Event.SegmentId);
        Assert.False(decoder.Overlapped);
    }

    [Fact]
    public async Task Warm_segment_feeds_allocate_less_than_16_KiB_per_segment()
    {
        const int segmentCount = 200;
        // ArrayPool buckets are shared across feed and worker threads. Allow a few cold rents
        // while staying well below even one audio-array allocation per segment.
        const int allocationBudget = segmentCount * 16 * 1024;
        const int frames = 5 * 50;
        var clock = new EngineTimeProvider();
        var frame = new float[320];
        var decoder = new ImmediateTranscriber();
        await using var fixture = new Fixture(decoder, clock);
        long allocated = 0;
        int gen2Collections = 0;

        await RunOnThread(() =>
        {
            for (int id = 0; id < 64; id++)
            {
                FeedAndDrain(id);
            }

            int gen2Before = GC.CollectionCount(2);
            for (int id = 1; id <= segmentCount; id++)
            {
                allocated += FeedAndDrain(id);
            }

            gen2Collections = GC.CollectionCount(2) - gen2Before;
        }).WaitAsync(TestTimeout, TestContext.Current.CancellationToken);

        output.WriteLine($"{segmentCount} five-second segments, feed allocation: {allocated:N0} bytes, Gen2: {gen2Collections}");
        Assert.True(allocated < allocationBudget, $"Expected less than 16 KiB per segment, got {allocated:N0} bytes total.");

        long FeedAndDrain(int id)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            fixture.Start(id);
            for (int index = 0; index < frames; index++)
            {
                int start = index * frame.Length;
                fixture.Engine.Feed(new SpeechChunkEvent(id, start, SampleTime(start), frame));
            }

            fixture.End(id, 0, frames * frame.Length);
            long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(id, fixture.NextFinalAsync().GetAwaiter().GetResult().SegmentId);
            return bytes;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stale_timer_callback_cannot_rearm_the_next_segments_timer(bool stopFirst)
    {
        using var decoder = new GatedTranscriber();
        var clock = new EngineTimeProvider();
        await using var fixture = new Fixture(decoder, clock);
        await ArmPartialTimerAsync(1);
        var staleCallback = Assert.IsType<Action>(clock.LastTimerCallback);
        if (stopFirst)
        {
            await fixture.Engine.StopAsync();
            fixture.Engine.Start();
        }

        await ArmPartialTimerAsync(2);
        staleCallback();
        Assert.False(clock.HasTimerArm);
        clock.Advance(1_000);
        (await decoder.NextAsync()).Complete("on time");
        Assert.Equal(2, (await fixture.NextPartialAsync()).Event.SegmentId);

        async Task ArmPartialTimerAsync(int id)
        {
            fixture.Start(id);
            fixture.Chunk(id, 0, 9_600);
            var first = await decoder.NextAsync();
            fixture.Chunk(id, 9_600, 320);
            first.Complete("first");
            Assert.Equal(id, (await fixture.NextPartialAsync()).Event.SegmentId);
            await clock.AssertTimerAsync(1_000);
        }
    }

    [Fact]
    public async Task Very_long_decode_never_stretches_the_partial_step_beyond_its_cap()
    {
        using var decoder = new GatedTranscriber();
        var clock = new EngineTimeProvider();
        await using var fixture = new Fixture(decoder, clock);
        fixture.Start(1);
        fixture.Chunk(1, 0, 9_600);
        var request = await decoder.NextAsync();

        clock.SetTimestampOffset(TimeSpan.FromTicks(9_000_000_000_000_000_000));
        fixture.Chunk(1, 9_600, 320);
        request.Complete("slow");
        Assert.Equal(1, (await fixture.NextPartialAsync()).Event.SegmentId);

        // The step is capped at 2.5 s, so a decode that took longer starts the next one at once.
        var next = await decoder.NextAsync();
        Assert.Equal(9_920, next.Samples.Length);
        next.Complete("slow again");
        await fixture.Engine.StopAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(0, 1_000)]
    [InlineData(500, 1_000)]
    [InlineData(1_000, 1_300)]
    [InlineData(1_900, 2_470)]
    [InlineData(2_000, 2_500)]
    [InlineData(60_000, 2_500)]
    public void Partial_step_is_fixed_at_one_point_three_times_the_decode_within_one_and_two_and_a_half_seconds(
        int decodeMs, int stepMs) =>
        Assert.Equal(TimeSpan.FromMilliseconds(stepMs), CaptionEngine.CalculatePartialStep(TimeSpan.FromMilliseconds(decodeMs)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clock_failure_releases_the_worker_for_the_next_segment(bool failTimer)
    {
        using var decoder = new GatedTranscriber();
        var clock = new EngineTimeProvider();
        await using var fixture = new Fixture(decoder, clock);
        await fixture.NextStateAsync();
        fixture.Start(1);
        var failure = new InvalidOperationException("clock failed");
        if (!failTimer)
        {
            clock.FailNextTimestamp(failure);
        }

        fixture.Chunk(1, 0, 9_600);
        if (failTimer)
        {
            var request = await decoder.NextAsync();
            fixture.Chunk(1, 9_600, 320);
            clock.FailNextTimer(failure);
            request.Complete("before timer failure");
        }

        var error = await fixture.NextStateAsync();
        Assert.Equal(CaptionEngineState.Error, error.State);
        Assert.Equal(1, error.SegmentId);
        Assert.Same(failure, error.Error);
        await fixture.Engine.StopAsync().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        fixture.Engine.Start();
        fixture.Start(2);
        fixture.Chunk(2, 0, 320);
        fixture.End(2, 0, 320);
        (await decoder.NextAsync()).Complete("recovered");
        Assert.Equal(2, (await fixture.NextFinalAsync()).SegmentId);
    }

    private sealed class ImmediateTranscriber : ITranscriber
    {
        private static readonly Task<TranscriptionResult> Result = Task.FromResult(new TranscriptionResult("text", "vi"));

        public Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken) => Result;
    }

    private static void StopFromHandler(CaptionEngine engine, TaskCompletionSource observed)
    {
        try
        {
            Task.Run(engine.StopAsync).WaitAsync(TestTimeout).GetAwaiter().GetResult();
            observed.TrySetResult();
        }
        catch (Exception error)
        {
            observed.TrySetException(error);
        }
    }

    private static void Rendezvous(Barrier phase)
    {
        if (!phase.SignalAndWait(TestTimeout))
        {
            throw new TimeoutException("Worker did not reach the barrier.");
        }
    }

    private static Task RunOnThread(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return completion.Task;
    }

    private static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);
    private static TimeSpan SampleTime(int sample) => TimeSpan.FromTicks(sample * TimeSpan.TicksPerSecond / 16_000);

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly GatedTranscriber? gate;
        private readonly Channel<FinalizedEvent> finals = Channel.CreateUnbounded<FinalizedEvent>();
        private readonly Channel<CaptionEngineStateChange> states = Channel.CreateUnbounded<CaptionEngineStateChange>();

        public Fixture(ITranscriber decoder, EngineTimeProvider? clock = null, TranscriptionOptions? options = null,
            VadOptions? vad = null, CaptionEngineOptions? engineOptions = null)
        {
            gate = decoder as GatedTranscriber;
            Clock = clock ?? new EngineTimeProvider();
            Engine = new CaptionEngine(decoder, Clock, options, vad, engineOptions);
            Engine.PartialUpdated += value =>
            {
                CaptionOrder.Enqueue((value.SegmentId, "partial"));
                Partials.Writer.TryWrite((value, Clock.GetTimestamp()));
            };
            Engine.Finalized += value =>
            {
                CaptionOrder.Enqueue((value.SegmentId, "final"));
                finals.Writer.TryWrite(value);
            };
            Engine.StateChanged += value => states.Writer.TryWrite(value);
            Engine.Start();
        }

        public bool HasPendingState => states.Reader.TryPeek(out _);
        public CaptionEngine Engine { get; }
        public EngineTimeProvider Clock { get; }
        public Channel<(PartialUpdatedEvent Event, long Timestamp)> Partials { get; } =
            Channel.CreateUnbounded<(PartialUpdatedEvent, long)>();
        public ConcurrentQueue<(int SegmentId, string Kind)> CaptionOrder { get; } = new();

        public void Start(int id, int at = 0) => Engine.Feed(new SpeechStartedEvent(id, at, SampleTime(at)));
        public void Chunk(int id, int at, int count, float sample = 0) =>
            Engine.Feed(new SpeechChunkEvent(id, at, SampleTime(at), Enumerable.Repeat(sample, count).ToArray()));
        public void End(int id, int start, int end) =>
            Engine.Feed(new SpeechEndedEvent(id, start, end, SampleTime(start), SampleTime(end), false));

        public Task<(PartialUpdatedEvent Event, long Timestamp)> NextPartialAsync() =>
            EngineTimeProvider.ReadAsync(Partials.Reader);
        public Task<FinalizedEvent> NextFinalAsync() => EngineTimeProvider.ReadAsync(finals.Reader);
        public Task<CaptionEngineStateChange> NextStateAsync() => EngineTimeProvider.ReadAsync(states.Reader);

        public async ValueTask DisposeAsync()
        {
            var drain = Engine.DisposeAsync();
            gate?.ReleaseAll();
            await drain.AsTask().WaitAsync(TestTimeout, TestContext.Current.CancellationToken);
        }
    }
}

// Keep process-wide heap and Gen2 measurements isolated from unrelated test classes.
[CollectionDefinition(nameof(CaptionEngineResourceCollection), DisableParallelization = true)]
public sealed class CaptionEngineResourceCollection;
