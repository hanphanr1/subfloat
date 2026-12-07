using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Vad;
using Xunit;

namespace SubFloat.Core.Tests.Pipeline;

public sealed class StreamingCaptionEngineTests
{
    private const int Frame = AudioFormat.CaptionFrameSize;

    [Fact]
    public void First_partial_arrives_after_one_model_chunk_and_updates_every_chunk()
    {
        var recognizer = new FakeStreamingRecognizer("GOOD", "EVENING", "EVERY", "ONE");
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Speak(milliseconds: 1_280);

        Assert.Equal(4, run.Partials.Count);
        // First partial after 320 ms of audio, then one every 320 ms: inside the 200-400 ms cadence.
        Assert.Equal([320, 640, 960, 1_280], run.PartialAudioMs);
        Assert.Equal(new PartialUpdatedEvent(1, string.Empty, "Good", "en"), run.Partials[0]);
        Assert.Equal(new PartialUpdatedEvent(1, "Good evening every", "one", "en"), run.Partials[3]);
    }

    [Fact]
    public void Every_sample_is_decoded_once()
    {
        var recognizer = new FakeStreamingRecognizer("A", "B");
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Speak(milliseconds: 5_000);
        run.End();
        run.Start(2);
        run.Speak(milliseconds: 3_000);
        run.End();

        Assert.Equal(8 * AudioFormat.CaptionSampleRate, recognizer.Accepted);
        Assert.Equal(2, recognizer.Flushes);
        Assert.Equal(1, recognizer.Created);
    }

    [Fact]
    public void Speech_end_flushes_and_publishes_a_sentence_final_then_resets()
    {
        var recognizer = new FakeStreamingRecognizer("I", "THINK", "SO");
        using var run = new EngineRun(recognizer);

        run.Start(7);
        run.Speak(milliseconds: 700);
        run.End();

        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal(7, final.SegmentId);
        Assert.Equal("I think so.", final.Text);
        Assert.Equal(TimeSpan.Zero, final.Start);
        Assert.Equal(TimeSpan.FromMilliseconds(700), final.End);
        Assert.Equal("en", final.Language);
        Assert.Equal(1, recognizer.Resets);
    }

    [Fact]
    public void A_segment_without_words_publishes_no_final()
    {
        var recognizer = new FakeStreamingRecognizer("X");
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.End();

        Assert.Empty(run.Finals);
        Assert.Empty(run.Partials);
    }

    [Fact]
    public void Continuous_speech_is_committed_every_eight_seconds_without_decoding_twice()
    {
        var recognizer = new FakeStreamingRecognizer("ON");
        using var run = new EngineRun(recognizer, cellsPerLine: 200);

        run.Start(3);
        run.Speak(milliseconds: 8_320);

        // At 8 s the complete words are committed; the last word keeps growing under a continuation id.
        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal(3, final.SegmentId);
        Assert.StartsWith("On on", final.Text, StringComparison.Ordinal);
        Assert.Equal(24, final.Text.Split(' ').Length);
        Assert.DoesNotContain('.', final.Text);
        Assert.Equal(TimeSpan.FromMilliseconds(8_000), final.End);
        PartialUpdatedEvent last = run.Partials[^1];
        Assert.True(last.SegmentId < 0);
        Assert.Equal(("on", "on"), (last.Committed, last.Tail));

        run.End();
        Assert.Equal(2, run.Finals.Count);
        Assert.Equal(last.SegmentId, run.Finals[1].SegmentId);
        Assert.Equal("on on.", run.Finals[1].Text);
        Assert.Equal(final.End, run.Finals[1].Start);
        Assert.Equal(AudioFormat.CaptionSampleRate * 8_320L / 1_000, recognizer.Accepted);
    }

    [Fact]
    public void Long_continuous_speech_rolls_the_session_over_and_keeps_every_word_once()
    {
        string[] words = [.. Enumerable.Range(0, 600).Select(static i => "W" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        var recognizer = new FakeStreamingRecognizer(words);
        using var run = new EngineRun(recognizer, cellsPerLine: 200);

        // 150 s without a pause: the pipeline never ends this VAD segment.
        run.Start(1);
        run.Speak(milliseconds: 150_000);

        // No chunk is quiet, so the first commit due after 38 s rolls each session over (commits fall every 8 s: 40,
        // 80 and 120 s).
        Assert.Equal(3, recognizer.Resets);
        Assert.Equal(3, recognizer.Flushes);
        Assert.True(recognizer.MaxTextLength <= 125 * "W599 ".Length, $"text grew to {recognizer.MaxTextLength} chars");

        run.End();
        Assert.Equal(4, recognizer.Resets);
        Assert.Equal(AudioFormat.CaptionSampleRate * 150L, recognizer.Accepted);

        // 468 whole chunks plus the flushed remainder: every word published exactly once, in order.
        string[] published = [.. run.Finals.SelectMany(static f => f.Text.TrimEnd('.').Split(' '))];
        Assert.Equal(words.Take(469).Select(static w => w.ToLowerInvariant()), published.Select(static w => w.ToLowerInvariant()));
        Assert.Equal(1, run.Finals[0].SegmentId);
        Assert.All(run.Finals.Skip(1), static f => Assert.True(f.SegmentId < 0));
        Assert.Equal(run.Finals.Count, run.Finals.Select(static f => f.SegmentId).Distinct().Count());
        for (int i = 1; i < run.Finals.Count; i++)
        {
            Assert.Equal(run.Finals[i - 1].End, run.Finals[i].Start);
            Assert.True(char.IsLower(run.Finals[i].Text[0]), "A rollover continues the sentence.");
        }

        Assert.EndsWith(".", run.Finals[^1].Text, StringComparison.Ordinal);
    }

    [Fact]
    public void After_thirty_seconds_the_session_rolls_over_at_the_first_quiet_chunk()
    {
        // Every 40th chunk adds no text, like a pause between words (at 12.8 s, 25.6 s, 38.4 s, ...).
        string[] words = [.. Enumerable.Range(0, 400).Select(static i => i % 40 == 39 ? string.Empty : "W" + i.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        var recognizer = new FakeStreamingRecognizer(words);
        using var run = new EngineRun(recognizer, cellsPerLine: 200);

        run.Start(1);
        run.Speak(milliseconds: 320 * 120);

        // The pauses at 12.8 and 25.6 s come too early; the one at 38.4 s rolls over before the forced cut.
        Assert.Equal(1, recognizer.Resets);
        string lastBeforeRollover = run.Finals[^1].Text.Split(' ')[^1];
        Assert.Equal("w118", lastBeforeRollover);

        run.End();
        string[] published = [.. run.Finals.SelectMany(static f => f.Text.TrimEnd('.').Split(' ')).Select(static w => w.ToLowerInvariant())];
        Assert.Equal(words.Take(120).Where(static w => w.Length > 0).Select(static w => w.ToLowerInvariant()), published);
    }

    [Fact]
    public void Text_without_word_boundaries_is_cut_by_a_rollover()
    {
        var recognizer = new FakeStreamingRecognizer("AB") { NoSpaces = true };
        using var run = new EngineRun(recognizer, cellsPerLine: 10);

        run.Start(1);
        run.Speak(milliseconds: 320 * 33);

        // Two lines hold 20 cells: the eleventh chunk makes 22 letters with no space to cut at, so all of it is final.
        Assert.Equal(3, recognizer.Resets);
        Assert.Equal(3, run.Finals.Count);
        Assert.All(run.Finals, static f => Assert.Equal(22, f.Text.Length));
        Assert.Equal("Ababababababababababab", run.Finals[0].Text);
        Assert.True(recognizer.MaxTextLength <= 22);
    }

    [Fact]
    public void Text_that_stops_changing_rolls_over_after_thirty_seconds()
    {
        var recognizer = new FakeStreamingRecognizer(string.Empty);
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Speak(milliseconds: 100_000);

        Assert.Equal(3, recognizer.Resets);
        Assert.Empty(run.Finals);
        Assert.Empty(run.Partials);
    }

    [Fact]
    public void Text_that_never_shows_anything_still_rolls_over_at_the_hard_cap()
    {
        // Raw text that grows but formats to nothing: no commit is ever due and no chunk is quiet.
        var recognizer = new FakeStreamingRecognizer(" ");
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Speak(milliseconds: 100_000);

        Assert.Equal(2, recognizer.Resets);
        Assert.Empty(run.Finals);
    }

    [Fact]
    public void Feature_extraction_between_decodes_counts_in_the_decode_time()
    {
        var clock = new PipelineClock();
        var recognizer = new FakeStreamingRecognizer("A") { Clock = clock, DecodeCost = 0.1, AcceptCost = TimeSpan.FromMilliseconds(1) };
        using var run = new EngineRun(recognizer, clock);

        run.Start(1);
        run.Speak(milliseconds: 3_200);

        // 10 decodes of 32 ms plus 160 accepts of 1 ms each.
        CaptionDecodeStats stats = run.Engine.DecodeStats;
        Assert.Equal(TimeSpan.FromMilliseconds(320 + 160), stats.DecodeTime);
        Assert.Equal(TimeSpan.FromMilliseconds(3_200), stats.Audio);
    }

    [Fact]
    public void A_failed_chunk_is_not_counted_in_the_next_segment()
    {
        var recognizer = new FakeStreamingRecognizer("A") { AcceptFailure = new InvalidOperationException("native") };
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Speak(milliseconds: 100);
        run.Start(2);
        run.Speak(milliseconds: 320);

        Assert.Equal(TimeSpan.FromMilliseconds(320), run.Engine.DecodeStats.Audio);
    }

    [Fact]
    public void Text_that_fills_two_lines_is_committed_early()
    {
        var recognizer = new FakeStreamingRecognizer("ALPHA", "BRAVO", "CHARLIE");
        using var run = new EngineRun(recognizer, cellsPerLine: 10);

        run.Start(1);
        run.Speak(milliseconds: 1_600);

        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal("Alpha bravo charlie", final.Text);
        Assert.Equal(("alpha", "bravo"), (run.Partials[^1].Committed, run.Partials[^1].Tail));
        Assert.True(run.Partials[^1].SegmentId < 0);
    }

    [Fact]
    public void A_failing_session_reports_an_error_and_the_next_segment_recovers()
    {
        var recognizer = new FakeStreamingRecognizer("HELLO") { AcceptFailure = new InvalidOperationException("native") };
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Speak(milliseconds: 640);
        run.End();

        Assert.Equal(CaptionEngineState.Error, run.States[^1].State);
        Assert.Equal(0, recognizer.Open);
        Assert.Empty(run.Finals);

        run.Start(2);
        run.Speak(milliseconds: 320);
        run.End();

        Assert.Equal(2, recognizer.Created);
        Assert.Equal(
            [CaptionEngineState.Listening, CaptionEngineState.Error, CaptionEngineState.Listening],
            run.States.Select(change => change.State));
        Assert.Equal("Hello.", Assert.Single(run.Finals).Text);
    }

    [Fact]
    public void A_session_that_cannot_open_is_retried_at_the_next_segment()
    {
        var recognizer = new FakeStreamingRecognizer("HI") { CreateFailure = new ObjectDisposedException("model") };
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Speak(milliseconds: 640);
        run.End();
        Assert.Equal(CaptionEngineState.Error, run.States[^1].State);
        Assert.Equal(1, run.States[^1].SegmentId);

        recognizer.CreateFailure = null;
        run.Start(2);
        run.Speak(milliseconds: 320);
        run.End();
        Assert.Equal("Hi.", Assert.Single(run.Finals).Text);
    }

    [Fact]
    public void Slow_is_reported_when_decoding_falls_behind_and_clears_when_it_recovers()
    {
        var clock = new PipelineClock();
        var recognizer = new FakeStreamingRecognizer("A") { Clock = clock, DecodeCost = 0.9 };
        using var run = new EngineRun(recognizer, clock);

        run.Start(1);
        run.Speak(milliseconds: 320 * 10);
        Assert.Equal(CaptionEngineState.Slow, run.States[^1].State);
        Assert.True(run.Engine.DecodeStats.RecentRealTimeFactor > 0.8);

        recognizer.DecodeCost = 0.1;
        run.Speak(milliseconds: 320 * StreamingCaptionEngine.RecentDecodes);
        Assert.Equal(CaptionEngineState.Listening, run.States[^1].State);
        Assert.True(run.Engine.DecodeStats.RecentRealTimeFactor < 0.7);
    }

    [Fact]
    public void Decode_stats_cover_the_audio_fed()
    {
        var clock = new PipelineClock();
        var recognizer = new FakeStreamingRecognizer("A") { Clock = clock, DecodeCost = 0.25 };
        using var run = new EngineRun(recognizer, clock);

        run.Start(1);
        run.Speak(milliseconds: 3_200);

        CaptionDecodeStats stats = run.Engine.DecodeStats;
        Assert.Equal(10, stats.Decodes);
        Assert.Equal(TimeSpan.FromMilliseconds(3_200), stats.Audio);
        Assert.Equal(0.25, stats.AverageRealTimeFactor, precision: 3);
        Assert.Equal(TimeSpan.FromMilliseconds(320), stats.LastAudio);
    }

    [Fact]
    public void No_session_is_opened_before_speech_and_dispose_closes_it()
    {
        var recognizer = new FakeStreamingRecognizer("A");
        var run = new EngineRun(recognizer);
        Assert.False(run.Engine.HasSession);

        run.Start(1);
        run.Speak(milliseconds: 320);
        Assert.Equal(1, recognizer.Open);

        run.Dispose();
        run.Dispose();
        Assert.Equal(0, recognizer.Open);
        Assert.Equal(CaptionEngineState.Stopped, run.States[^1].State);

        // Nothing is decoded after disposal.
        run.Start(2);
        run.Speak(milliseconds: 640);
        Assert.Equal(1, recognizer.Created);
    }

    [Fact]
    public void A_throwing_subscriber_does_not_stop_the_engine()
    {
        var recognizer = new FakeStreamingRecognizer("A", "B");
        using var run = new EngineRun(recognizer);
        run.Engine.PartialUpdated += _ => throw new InvalidOperationException("subscriber");

        run.Start(1);
        run.Speak(milliseconds: 640);

        Assert.Equal(2, run.Partials.Count);
    }

    [Fact]
    public void Chunks_between_model_decodes_allocate_nothing()
    {
        var recognizer = new FakeStreamingRecognizer("A");
        using var run = new EngineRun(recognizer);
        run.Start(1);
        run.Speak(milliseconds: 640);

        // 15 frames of 20 ms stay inside one 320 ms model chunk: no decode, so no text is read.
        long before = GC.GetAllocatedBytesForCurrentThread();
        run.Speak(milliseconds: 300);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, allocated);
    }

    [Fact]
    public void Chunks_of_another_segment_are_ignored()
    {
        var recognizer = new FakeStreamingRecognizer("A");
        using var run = new EngineRun(recognizer);

        run.Start(1);
        run.Engine.Feed(new SpeechChunkEvent(9, 0, TimeSpan.Zero, new float[Frame * 20]));

        Assert.Equal(0, recognizer.Accepted);
    }

    /// <summary>Drives one engine with 20 ms VAD frames and records its events with the audio time they arrived at.</summary>
    private sealed class EngineRun : IDisposable
    {
        private readonly float[] frame = new float[Frame];
        private long sample;
        private int segment;
        private long segmentStart;

        public EngineRun(FakeStreamingRecognizer recognizer, PipelineClock? clock = null, int cellsPerLine = 42)
        {
            Engine = new StreamingCaptionEngine(recognizer, clock ?? new PipelineClock(), cellsPerLine);
            Engine.PartialUpdated += value =>
            {
                Partials.Add(value);
                PartialAudioMs.Add(sample * 1_000 / AudioFormat.CaptionSampleRate);
            };
            Engine.Finalized += Finals.Add;
            Engine.StateChanged += States.Add;
            Engine.Start();
        }

        public StreamingCaptionEngine Engine { get; }

        public List<PartialUpdatedEvent> Partials { get; } = [];

        public List<long> PartialAudioMs { get; } = [];

        public List<FinalizedEvent> Finals { get; } = [];

        public List<CaptionEngineStateChange> States { get; } = [];

        public void Start(int id)
        {
            segment = id;
            segmentStart = sample;
            Engine.Feed(new SpeechStartedEvent(id, sample, Time(sample)));
        }

        public void Speak(int milliseconds)
        {
            long frames = milliseconds * (long)AudioFormat.CaptionSampleRate / 1_000 / Frame;
            for (long i = 0; i < frames; i++)
            {
                var chunk = new SpeechChunkEvent(segment, sample, Time(sample), frame);
                sample += Frame;
                Engine.Feed(chunk);
            }
        }

        public void End() =>
            Engine.Feed(new SpeechEndedEvent(segment, segmentStart, sample, Time(segmentStart), Time(sample), false));

        public void Dispose() => Engine.DisposeAsync().AsTask().GetAwaiter().GetResult();

        private static TimeSpan Time(long samples) =>
            TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / AudioFormat.CaptionSampleRate);
    }
}
