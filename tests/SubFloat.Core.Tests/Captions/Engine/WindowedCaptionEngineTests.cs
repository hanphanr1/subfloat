using System.Threading.Channels;
using SubFloat.Core.Audio;
using SubFloat.Core.Captions.Engine;
using SubFloat.Core.Pipeline;
using SubFloat.Core.Transcription;
using Xunit;

namespace SubFloat.Core.Tests.Captions.Engine;

/// <summary>
/// The windowed Whisper path fed continuously (no energy gate): music or talk opens a window at once, the first decode
/// follows within a second, windows stay within eight seconds, and only digital silence or a capture gap ends one.
/// Regression for a run that buffered 54 s of audio behind a music bed and then decoded it at 14x real time.
/// </summary>
public sealed class WindowedCaptionEngineTests
{
    private const int Rate = AudioFormat.CaptionSampleRate;
    private const int Frame = AudioFormat.CaptionFrameSize;

    [Fact]
    public async Task Audio_over_a_music_bed_is_decoded_within_a_second_without_waiting_for_silence()
    {
        using var decoder = new GatedTranscriber();
        await using var run = new Run(decoder);

        run.Play(milliseconds: 600);
        var first = await decoder.NextAsync();

        Assert.Equal(600 * Rate / 1_000, first.Samples.Length);
        Assert.Equal(TimeSpan.FromMilliseconds(600), TimeSpan.FromTicks(run.Clock.GetTimestamp()));
        first.Complete("one two three", "en");
        Assert.Equal("one two three", (await run.NextPartialAsync()).Tail);
    }

    /// <summary>Acceptance 11: LocalAgreement-2 commits the agreed prefix for translation within two decodes.</summary>
    [Fact]
    public async Task The_agreed_prefix_of_two_decodes_is_committed_for_translation()
    {
        using var decoder = new GatedTranscriber();
        await using var run = new Run(decoder);

        run.Play(milliseconds: 600);
        (await decoder.NextAsync()).Complete("one two three", "en");
        PartialUpdatedEvent first = await run.NextPartialAsync();
        Assert.Null(first.CommittedPrefix);

        run.Play(milliseconds: 1_000);
        (await decoder.NextAsync()).Complete("one two three four", "en");
        PartialUpdatedEvent second = await run.NextPartialAsync();
        Assert.Equal("one two three", second.Committed);
        Assert.Equal("one two three", second.CommittedPrefix);
    }

    /// <summary>Acceptance 11: over a minute of continuous audio no decode covers more than eight seconds.</summary>
    [Fact]
    public async Task A_minute_of_continuous_audio_never_decodes_a_window_over_eight_seconds()
    {
        var decoder = new RecordingTranscriber();
        await using var run = new Run(decoder);

        for (int second = 0; second < 60; second++)
        {
            run.Play(milliseconds: 1_000);
            run.Settle();
        }

        Assert.True(decoder.Lengths.Count >= 30, $"only {decoder.Lengths.Count} decodes");
        Assert.All(decoder.Lengths, static length => Assert.InRange(length, 1, 8 * Rate));
        Assert.True(run.Finals.Count >= 7, $"only {run.Finals.Count} finals in a minute of speech");
    }

    [Fact]
    public async Task Digital_silence_ends_the_window_and_silence_is_never_decoded()
    {
        var decoder = new RecordingTranscriber();
        await using var run = new Run(decoder);

        run.Play(milliseconds: 2_000);
        run.Settle();
        run.Silence(milliseconds: 600);
        run.Settle();
        FinalizedEvent final = Assert.Single(run.Finals);
        Assert.Equal(TimeSpan.Zero, final.Start);

        int decodes = decoder.Lengths.Count;
        run.Silence(milliseconds: 10_000);
        run.Settle();
        Assert.Equal(decodes, decoder.Lengths.Count);
        Assert.Single(run.Finals);
    }

    [Fact]
    public async Task A_capture_gap_ends_the_window_and_the_next_sound_opens_a_new_one()
    {
        var decoder = new RecordingTranscriber();
        await using var run = new Run(decoder);

        run.Play(milliseconds: 1_000);
        run.Settle();
        run.Skip(milliseconds: 1_000);
        run.Settle();
        Assert.Single(run.Finals);

        run.Play(milliseconds: 1_000);
        run.Settle();
        run.Engine.EndAudio();
        run.Settle();
        Assert.Equal(2, run.Finals.Count);
        Assert.Equal(TimeSpan.FromSeconds(2), run.Finals[1].Start);
    }

    private sealed class Run : IAsyncDisposable
    {
        private readonly Channel<PartialUpdatedEvent> partials = Channel.CreateUnbounded<PartialUpdatedEvent>();
        private readonly float[] bed = new float[Frame];
        private readonly float[] silence = new float[Frame];
        private long sample;

        public Run(ITranscriber decoder)
        {
            var noise = new Random(11);
            for (int i = 0; i < bed.Length; i++)
            {
                bed[i] = (float)((noise.NextDouble() * 2) - 1) * 0.08f;
            }

            Inner = new CaptionEngine(decoder, Clock, new TranscriptionOptions("en"));
            Engine = new WindowedCaptionEngine(Inner);
            Engine.PartialUpdated += value => partials.Writer.TryWrite(value);
            Engine.Finalized += value =>
            {
                lock (Finals)
                {
                    Finals.Add(value);
                }
            };
            Engine.Start();
        }

        public EngineTimeProvider Clock { get; } = new();

        public WindowedCaptionEngine Engine { get; }

        public CaptionEngine Inner { get; }

        public List<FinalizedEvent> Finals { get; } = [];

        public void Play(int milliseconds) => Feed(bed, milliseconds);

        public void Silence(int milliseconds) => Feed(silence, milliseconds);

        public void Skip(int milliseconds)
        {
            long samples = milliseconds * (long)Rate / 1_000;
            Engine.SkipAudio(samples);
            sample += samples;
        }

        public Task<PartialUpdatedEvent> NextPartialAsync() => EngineTimeProvider.ReadAsync(partials.Reader);

        /// <summary>
        /// Waits until the engine has no work in hand: every decode the audio so far scheduled has run and its events
        /// were raised. The flag is set when work is queued, so nothing is missed between feeding and waiting.
        /// </summary>
        public void Settle() =>
            Assert.True(SpinWait.SpinUntil(() => !Inner.WorkerRunning, TimeSpan.FromSeconds(10)), "the engine settled");

        public async ValueTask DisposeAsync() => await Engine.DisposeAsync();

        private void Feed(float[] frame, int milliseconds)
        {
            for (int i = 0; i < milliseconds / 20; i++)
            {
                var start = TimeSpan.FromTicks(sample * TimeSpan.TicksPerSecond / Rate);
                sample += Frame;
                Clock.Advance(20);
                Engine.FeedAudio(frame, start);
            }
        }
    }

    /// <summary>Completes every decode at once with growing English text and records each window's length.</summary>
    private sealed class RecordingTranscriber : ITranscriber
    {
        private readonly Lock gate = new();

        public List<int> Lengths { get; } = [];

        public Task<TranscriptionResult> TranscribeAsync(
            ReadOnlyMemory<float> samples, TranscriptionOptions options, CancellationToken cancellationToken)
        {
            lock (gate)
            {
                Lengths.Add(samples.Length);
            }

            int words = Math.Max(1, samples.Length / (Rate / 3));
            string text = string.Join(' ', Enumerable.Range(0, words).Select(static i => "word" + i));
            return Task.FromResult(new TranscriptionResult(text, "en"));
        }
    }
}
